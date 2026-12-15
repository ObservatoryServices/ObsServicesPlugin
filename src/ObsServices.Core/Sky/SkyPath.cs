namespace ObsServices.Core.Sky;

/// <summary>Where on the Earth the telescope stands: geodetic latitude and east longitude (degrees), height (metres, WGS84).</summary>
public sealed record SiteLocation(double LatitudeDeg, double LongitudeDeg, double ElevationM) {
    private const double Wgs84AKm = 6378.137;
    private const double Wgs84F = 1.0 / 298.257223563;

    /// <summary>Earth-fixed position, km.</summary>
    public double[] Ecef() {
        var phi = LatitudeDeg * (Math.PI / 180.0);
        var lam = LongitudeDeg * (Math.PI / 180.0);
        var e2 = Wgs84F * (2.0 - Wgs84F);
        var n = Wgs84AKm / Math.Sqrt(1.0 - e2 * Math.Sin(phi) * Math.Sin(phi));
        var h = ElevationM / 1000.0;
        return new[] { (n + h) * Math.Cos(phi) * Math.Cos(lam), (n + h) * Math.Cos(phi) * Math.Sin(lam), (n * (1.0 - e2) + h) * Math.Sin(phi) };
    }

    public override string ToString() => $"{LatitudeDeg:0.0000}°, {LongitudeDeg:0.0000}°, {ElevationM:0} m";
}

/// <summary>
/// Where a target is at one instant, seen from the site: of date (true equator and equinox, what a mount points in),
/// J2000 (what the wire and the files carry), and over the horizon. Range and sunlight are known for satellites only.
/// </summary>
public readonly record struct SkyPlace(double UnixSeconds, double RaDateDeg, double DecDateDeg, double RaJ2000Deg, double DecJ2000Deg, double AltDeg, double AzDeg, double? RangeKm = null, bool? Sunlit = null);

/// <summary>A target that moves: its place from the site at any time it covers.</summary>
public interface ISkyPath {
    /// <summary>What it is, for people: <c>NORAD 12345</c>.</summary>
    string Describe { get; }

    /// <summary>Its place at a time; throws when the path cannot say (the elements no longer describe an orbit).</summary>
    SkyPlace At(double unixSeconds);
}

/// <summary>Rates of a path, by differences either side of the time.</summary>
public static class SkyPaths {
    /// <summary>How fast the place of date moves: right ascension and declination, degrees per second.</summary>
    public static (double RaDegPerSec, double DecDegPerSec) Motion(this ISkyPath path, double unixSeconds, double halfStep = 0.5) {
        var a = path.At(unixSeconds - halfStep);
        var b = path.At(unixSeconds + halfStep);
        return (Astro.Wrap180(b.RaDateDeg - a.RaDateDeg) / (2 * halfStep), (b.DecDateDeg - a.DecDateDeg) / (2 * halfStep));
    }
}

/// <summary>
/// A satellite from its element lines, seen from the site: SGP4 as the service runs it (WGS84), then the same steps
/// it takes, so the two agree: the observer turned into TEME by the mean sidereal time, the difference taken
/// (parallax included), right ascension moved from TEME's mean equinox to the true one, then J2000 by
/// precession and nutation.
/// </summary>
public sealed class SatellitePath : ISkyPath {
    private const double EarthRadiusKm = 6371.0;
    private readonly Sgp4 sgp4;
    private readonly double[] siteEcef;

    public SatellitePath(Tle tle, SiteLocation site) {
        Tle = tle;
        Site = site;
        sgp4 = Sgp4.FromTle(tle);
        siteEcef = site.Ecef();
    }

    public Tle Tle { get; }

    public SiteLocation Site { get; }

    public string Describe => $"NORAD {Tle.NoradId}";

    public SkyPlace At(double unixSeconds) {
        var (sat, _) = sgp4.Propagate((unixSeconds - Tle.EpochUnixSeconds) / 60.0);
        var radius = Math.Sqrt(sat[0] * sat[0] + sat[1] * sat[1] + sat[2] * sat[2]);

        if (radius < 6400.0 || radius > 1.0e6) {
            throw new InvalidOperationException($"the elements put {Describe} {radius:0} km from the Earth's centre: decayed or escaped");
        }

        var gmst = Astro.GmstDeg(Frames.JulianDate(unixSeconds)) * (Math.PI / 180.0);
        var site = Frames.TurnZ(siteEcef, gmst);
        var rho = new[] { sat[0] - site[0], sat[1] - site[1], sat[2] - site[2] };
        var range = Math.Sqrt(rho[0] * rho[0] + rho[1] * rho[1] + rho[2] * rho[2]);
        var (raTeme, dec) = Frames.Spherical(rho);
        var raDate = Astro.Wrap360(raTeme + Frames.EquationOfEquinoxesDeg(unixSeconds));
        var (raJ2000, decJ2000) = Frames.ToJ2000(unixSeconds, raDate, dec);

        // over the horizon, from the Earth-fixed topocentric vector
        var r = Frames.TurnZ(rho, -gmst);
        var phi = Site.LatitudeDeg * (Math.PI / 180.0);
        var lam = Site.LongitudeDeg * (Math.PI / 180.0);
        var east = -Math.Sin(lam) * r[0] + Math.Cos(lam) * r[1];
        var north = -Math.Sin(phi) * Math.Cos(lam) * r[0] - Math.Sin(phi) * Math.Sin(lam) * r[1] + Math.Cos(phi) * r[2];
        var up = Math.Cos(phi) * Math.Cos(lam) * r[0] + Math.Cos(phi) * Math.Sin(lam) * r[1] + Math.Sin(phi) * r[2];
        var alt = Math.Asin(Math.Clamp(up / range, -1.0, 1.0)) * (180.0 / Math.PI);
        var az = Astro.Wrap360(Math.Atan2(east, north) * (180.0 / Math.PI));

        // in sunlight unless inside the Earth's shadow cylinder
        var s = SunDirection(unixSeconds);
        var along = sat[0] * s[0] + sat[1] * s[1] + sat[2] * s[2];
        var sunlit = along > 0.0 || Math.Sqrt(Math.Pow(sat[0] - along * s[0], 2) + Math.Pow(sat[1] - along * s[1], 2) + Math.Pow(sat[2] - along * s[2], 2)) > EarthRadiusKm;
        return new SkyPlace(unixSeconds, raDate, dec, raJ2000, decJ2000, alt, az, range, sunlit);
    }

    /// <summary>The Sun's direction of date, a unit vector (Meeus chapter 25, low accuracy: a hundredth of a degree is plenty for a shadow).</summary>
    internal static double[] SunDirection(double unixSeconds) {
        var t = (Frames.JulianDate(unixSeconds) - 2451545.0) / 36525.0;
        var l0 = 280.46646 + t * (36000.76983 + 0.0003032 * t);
        var m = (357.52911 + t * (35999.05029 - 0.0001537 * t)) * (Math.PI / 180.0);
        var c = (1.914602 - t * (0.004817 + 0.000014 * t)) * Math.Sin(m) + (0.019993 - 0.000101 * t) * Math.Sin(2 * m) + 0.000289 * Math.Sin(3 * m);
        var omega = (125.04 - 1934.136 * t) * (Math.PI / 180.0);
        var lambda = (l0 + c - 0.00569 - 0.00478 * Math.Sin(omega)) * (Math.PI / 180.0);
        var eps = (23.439291 - 0.0130042 * t + 0.00256 * Math.Cos(omega)) * (Math.PI / 180.0);
        return new[] { Math.Cos(lambda), Math.Cos(eps) * Math.Sin(lambda), Math.Sin(eps) * Math.Sin(lambda) };
    }
}
