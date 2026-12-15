using System.Globalization;
using ObsServices.Core;
using ObsServices.Core.Sky;

namespace ObsServices.Core.Tests.Fakes;

/// <summary>Element lines made up for tests, with their checksums, so nothing reaches for a catalogue.</summary>
internal static class Satellites {
    private static readonly CultureInfo C = CultureInfo.InvariantCulture;

    /// <summary>Two element lines in the format's columns.</summary>
    public static (string Line1, string Line2) Lines(long norad, double epochUnix, double inclinationDeg, double raanDeg, double eccentricity, double argumentOfPerigeeDeg, double meanAnomalyDeg, double meanMotionRevPerDay) {
        var epoch = DateTime.UnixEpoch.AddSeconds(epochUnix);
        var day = epoch.DayOfYear + epoch.TimeOfDay.TotalDays;
        var id = norad.ToString("00000", C);
        var line1 = "1 " + id + "U 26001A   " + (epoch.Year % 100).ToString("00", C) + day.ToString("000.00000000", C) + "  .00000000  00000-0  00000-0 0  999";
        var line2 = "2 " + id + " " + inclinationDeg.ToString("0.0000", C).PadLeft(8) + " " + Astro.Wrap360(raanDeg).ToString("0.0000", C).PadLeft(8) + " "
            + ((long)Math.Round(eccentricity * 1e7)).ToString("0000000", C) + " " + Astro.Wrap360(argumentOfPerigeeDeg).ToString("0.0000", C).PadLeft(8) + " "
            + Astro.Wrap360(meanAnomalyDeg).ToString("0.0000", C).PadLeft(8) + " " + meanMotionRevPerDay.ToString("0.00000000", C).PadLeft(11) + "    1";
        return (line1 + Checksum(line1), line2 + Checksum(line2));
    }

    private static int Checksum(string line) => line.Sum(c => char.IsAsciiDigit(c) ? c - '0' : c == '-' ? 1 : 0) % 10;

    /// <summary>A geostationary satellite over <paramref name="longitudeDeg"/> (east) at the epoch, inclined a little or more.</summary>
    /// <param name="latitudeArgumentDeg">
    /// Where it is in its daily figure eight at the epoch, from the ascending node (0: crossing the equator going
    /// north, fastest in declination; 90: furthest north, slowest). Unset, the node is fixed and this follows the clock.
    /// </param>
    public static (string Line1, string Line2) Geostationary(long norad, double epochUnix, double longitudeDeg, double inclinationDeg = 0.02, double? latitudeArgumentDeg = null) {
        // a circular orbit's right ascension is Ω + ω + M; over the ground it sits at that less the sidereal time
        const double perigee = 270.0;
        var gmst = Astro.GmstDeg(Astro.JulianDate(epochUnix));
        var raan = latitudeArgumentDeg is { } u ? longitudeDeg + gmst - u : 80.0;
        return Lines(norad, epochUnix, inclinationDeg, raan, 0.0002, perigee, longitudeDeg + gmst - raan - perigee, 1.00273790);
    }

    /// <summary>A low orbit, the space station's height and inclination, passing straight over the site at the epoch.</summary>
    public static (string Line1, string Line2) Overhead(long norad, double epochUnix, double latDeg, double lonDeg) {
        const double inclination = 51.64;
        const double perigee = 90.0;
        var i = inclination * Math.PI / 180;
        // the argument of latitude that puts it over the site's latitude, going north; then the node that puts it on the meridian
        var u = Math.Asin(Math.Sin(latDeg * Math.PI / 180) / Math.Sin(i));
        var fromNode = Math.Atan2(Math.Cos(i) * Math.Sin(u), Math.Cos(u)) * 180 / Math.PI;
        return Lines(norad, epochUnix, inclination, Astro.LstDeg(epochUnix, lonDeg) - fromNode, 0.0005, perigee, u * 180 / Math.PI - perigee, 15.50);
    }
}
