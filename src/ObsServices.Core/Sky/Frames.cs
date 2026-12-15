namespace ObsServices.Core.Sky;

/// <summary>
/// J2000 (the wire's frame) and the true equator and equinox of date (the mount's), as the service bridges them:
/// IAU 1976 precession and IAU 1980 nutation (Meeus, chapters 21 and 22). No aberration: a satellite's place is
/// geometric, and for anything else it is common to the whole field.
/// </summary>
public static class Frames {
    /// <summary>2000-01-01T12:00 as unix seconds: the epoch the service and the propagator count Julian years from.</summary>
    public const double J2000Unix = 946_728_000.0;

    public static double JulianDate(double unixSeconds) => Astro.JulianDate(unixSeconds);

    /// <summary>ΔT = TT − UT, seconds (the Espenak–Meeus polynomial the service uses, valid 2005–2050).</summary>
    public static double DeltaTSeconds(double julianDateUt) {
        var t = (julianDateUt - 2451545.0) / 365.25;
        return 62.92 + 0.32217 * t + 0.005589 * t * t;
    }

    private static double Jde(double julianDateUt) => julianDateUt + DeltaTSeconds(julianDateUt) / 86400.0;

    /// <summary>Mean obliquity of the ecliptic, radians (IAU, Meeus 22.2).</summary>
    public static double MeanObliquity(double jde) {
        var t = (jde - 2451545.0) / 36525.0;
        return (23.0 + 26.0 / 60.0 + 21.448 / 3600.0 - (46.8150 * t + 0.00059 * t * t - 0.001813 * t * t * t) / 3600.0) * (Math.PI / 180.0);
    }

    // IAU 1980 nutation, Meeus table 22.A: multiples of D, M, M′, F, Ω; then Δψ and Δε in 0.0001″ with their
    // changes per century (in 0.1 of those units), as the service's astro crate carries them
    private static readonly int[,] NutationTerms = {
        { 0, 0, 0, 0, 1, -171996, -1742, 92025, 89 }, { -2, 0, 0, 2, 2, -13187, -16, 5736, -31 }, { 0, 0, 0, 2, 2, -2274, -2, 977, -5 },
        { 0, 0, 0, 0, 2, 2062, 2, -895, 5 }, { 0, 1, 0, 0, 0, 1426, -34, 54, -1 }, { 0, 0, 1, 0, 0, 712, 1, -7, 0 },
        { -2, 1, 0, 2, 2, -517, 12, 224, -6 }, { 0, 0, 0, 2, 1, -386, -4, 200, 0 }, { 0, 0, 1, 2, 2, -301, 0, 129, -1 },
        { -2, -1, 0, 2, 2, 217, -5, -95, 3 }, { -2, 0, 1, 0, 0, -158, 0, 0, 0 }, { -2, 0, 0, 2, 1, 129, 1, -70, 0 },
        { 0, 0, -1, 2, 2, 123, 0, -53, 0 }, { 2, 0, 0, 0, 0, 63, 0, 0, 0 }, { 0, 0, 1, 0, 1, 63, 1, -33, 0 },
        { 2, 0, -1, 2, 2, -59, 0, 26, 0 }, { 0, 0, -1, 0, 1, -58, -1, 32, 0 }, { 0, 0, 1, 2, 1, -51, 0, 27, 0 },
        { -2, 0, 2, 0, 0, 48, 0, 0, 0 }, { 0, 0, -2, 2, 1, 46, 0, -24, 0 }, { 2, 0, 0, 2, 2, -38, 0, 16, 0 },
        { 0, 0, 2, 2, 2, -31, 0, 13, 0 }, { 0, 0, 2, 0, 0, 29, 0, 0, 0 }, { -2, 0, 1, 2, 2, 29, 0, -12, 0 },
        { 0, 0, 0, 2, 0, 26, 0, 0, 0 }, { -2, 0, 0, 2, 0, -22, 0, 0, 0 }, { 0, 0, -1, 2, 1, 21, 0, -10, 0 },
        { 0, 2, 0, 0, 0, 17, -1, 0, 0 }, { 2, 0, -1, 0, 1, 16, 0, -8, 0 }, { -2, 2, 0, 2, 2, -16, 1, 7, 0 },
        { 0, 1, 0, 0, 1, -15, 0, 9, 0 }, { -2, 0, 1, 0, 1, -13, 0, 7, 0 }, { 0, -1, 0, 0, 1, -12, 0, 6, 0 },
        { 0, 0, 2, -2, 0, 11, 0, 0, 0 }, { 2, 0, -1, 2, 1, -10, 0, 5, 0 }, { 2, 0, 1, 2, 2, -8, 0, 3, 0 },
        { 0, 1, 0, 2, 2, 7, 0, -3, 0 }, { -2, 1, 1, 0, 0, -7, 0, 0, 0 }, { 0, -1, 0, 2, 2, -7, 0, 3, 0 },
        { 2, 0, 0, 2, 1, -7, 0, 3, 0 }, { 2, 0, 1, 0, 0, 6, 0, 0, 0 }, { -2, 0, 2, 2, 2, 6, 0, -3, 0 },
        { -2, 0, 1, 2, 1, 6, 0, -3, 0 }, { 2, 0, -2, 0, 1, -6, 0, 3, 0 }, { 2, 0, 0, 0, 1, -6, 0, 3, 0 },
        { 0, -1, 1, 0, 0, 5, 0, 0, 0 }, { -2, -1, 0, 2, 1, -5, 0, 3, 0 }, { -2, 0, 0, 0, 1, -5, 0, 3, 0 },
        { 0, 0, 2, 2, 1, -5, 0, 3, 0 }, { -2, 0, 2, 0, 1, 4, 0, 0, 0 }, { -2, 1, 0, 2, 1, 4, 0, 0, 0 },
        { 0, 0, 1, -2, 0, 4, 0, 0, 0 }, { -1, 0, 1, 0, 0, -4, 0, 0, 0 }, { -2, 1, 0, 0, 0, -4, 0, 0, 0 },
        { 1, 0, 0, 0, 0, -4, 0, 0, 0 }, { 0, 0, 1, 2, 0, 3, 0, 0, 0 }, { 0, 0, -2, 2, 2, -3, 0, 0, 0 },
        { -1, -1, 1, 0, 0, -3, 0, 0, 0 }, { 0, 1, 1, 0, 0, -3, 0, 0, 0 }, { 0, -1, 1, 2, 2, -3, 0, 0, 0 },
        { 2, -1, -1, 2, 2, -3, 0, 0, 0 }, { 0, 0, 3, 2, 2, -3, 0, 0, 0 }, { 2, -1, 0, 2, 2, -3, 0, 0, 0 },
    };

    /// <summary>Nutation in longitude and in obliquity, radians.</summary>
    public static (double DeltaPsi, double DeltaEpsilon) Nutation(double jde) {
        var t = (jde - 2451545.0) / 36525.0;
        double Arg(double x) => Astro.Wrap360(x) * (Math.PI / 180.0);
        var mMoon = Arg(134.96298 + t * (477198.867398 + t * (0.0086972 + t / 56250.0)));
        var mSun = Arg(357.52772 + t * (35999.05034 - t * (0.0001603 + t / 300000.0)));
        var d = Arg(297.85036 + t * (445267.11148 - t * (0.0019142 - t / 189474.0)));
        var f = Arg(93.27191 + t * (483202.017538 - t * (0.0036825 - t / 327270.0)));
        var om = Arg(125.04452 - t * (1934.136261 - t * (0.0020708 + t / 450000.0)));
        double dpsi = 0, deps = 0;

        for (var i = 0; i < NutationTerms.GetLength(0); i++) {
            var arg = NutationTerms[i, 0] * d + NutationTerms[i, 1] * mSun + NutationTerms[i, 2] * mMoon + NutationTerms[i, 3] * f + NutationTerms[i, 4] * om;
            dpsi += (NutationTerms[i, 5] + t * NutationTerms[i, 6] / 10.0) * Math.Sin(arg);
            deps += (NutationTerms[i, 7] + t * NutationTerms[i, 8] / 10.0) * Math.Cos(arg);
        }

        const double unit = 0.0001 / 3600.0 * (Math.PI / 180.0);
        return (dpsi * unit, deps * unit);
    }

    /// <summary>The equation of the equinoxes, degrees: true equinox minus mean, along the equator.</summary>
    public static double EquationOfEquinoxesDeg(double unixSeconds) {
        var jde = Jde(JulianDate(unixSeconds));
        var (dpsi, deps) = Nutation(jde);
        return dpsi * Math.Cos(MeanObliquity(jde) + deps) * (180.0 / Math.PI);
    }

    /// <summary>Greenwich apparent sidereal time, degrees: hour angles taken from it match places of date.</summary>
    public static double GastDeg(double unixSeconds) => Astro.Wrap360(Astro.GmstDeg(JulianDate(unixSeconds)) + EquationOfEquinoxesDeg(unixSeconds));

    /// <summary>The rotation taking J2000 vector components to the true equator and equinox of date (row-major).</summary>
    public static double[,] J2000ToDate(double unixSeconds) {
        var jde = Jde(JulianDate(unixSeconds));
        var t = (jde - 2451545.0) / 36525.0;
        const double arcsec = Math.PI / 180.0 / 3600.0;
        var zeta = (2306.2181 * t + 0.30188 * t * t + 0.017998 * t * t * t) * arcsec;
        var z = (2306.2181 * t + 1.09468 * t * t + 0.018203 * t * t * t) * arcsec;
        var theta = (2004.3109 * t - 0.42665 * t * t - 0.041833 * t * t * t) * arcsec;
        // precession: turn by ζ about the pole, tilt by θ, turn by z
        var p = Multiply(RotZ(z), Multiply(RotY(theta), RotZ(zeta)));
        var (dpsi, deps) = Nutation(jde);
        var eps0 = MeanObliquity(jde);
        // nutation: to the ecliptic, along it by Δψ, back with the true obliquity
        var n = Multiply(RotX(eps0 + deps), Multiply(RotZ(dpsi), RotX(-eps0)));
        return Multiply(n, p);
    }

    /// <summary>A J2000 place as a place of date (precession and nutation).</summary>
    public static (double RaDeg, double DecDeg) ToDate(double unixSeconds, double raJ2000Deg, double decJ2000Deg) =>
        Spherical(Apply(J2000ToDate(unixSeconds), Unit(raJ2000Deg, decJ2000Deg)));

    /// <summary>A place of date back to J2000.</summary>
    public static (double RaDeg, double DecDeg) ToJ2000(double unixSeconds, double raDateDeg, double decDateDeg) =>
        Spherical(ApplyTransposed(J2000ToDate(unixSeconds), Unit(raDateDeg, decDateDeg)));

    internal static double[] Unit(double raDeg, double decDeg) {
        var ra = raDeg * (Math.PI / 180.0);
        var dec = decDeg * (Math.PI / 180.0);
        return new[] { Math.Cos(dec) * Math.Cos(ra), Math.Cos(dec) * Math.Sin(ra), Math.Sin(dec) };
    }

    internal static (double RaDeg, double DecDeg) Spherical(double[] v) {
        var r = Math.Max(Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]), 1e-300);
        return (Astro.Wrap360(Math.Atan2(v[1], v[0]) * (180.0 / Math.PI)), Math.Asin(Math.Clamp(v[2] / r, -1.0, 1.0)) * (180.0 / Math.PI));
    }

    /// <summary>Components turned by <paramref name="angle"/> radians about z (counter-clockwise seen from +z).</summary>
    internal static double[] TurnZ(double[] v, double angle) {
        var (s, c) = Math.SinCos(angle);
        return new[] { v[0] * c - v[1] * s, v[0] * s + v[1] * c, v[2] };
    }

    private static double[,] RotX(double a) {
        var (s, c) = Math.SinCos(a);
        return new[,] { { 1, 0, 0 }, { 0, c, -s }, { 0, s, c } };
    }

    private static double[,] RotY(double a) {
        var (s, c) = Math.SinCos(a);
        return new[,] { { c, 0, -s }, { 0, 1, 0 }, { s, 0, c } };
    }

    private static double[,] RotZ(double a) {
        var (s, c) = Math.SinCos(a);
        return new[,] { { c, -s, 0 }, { s, c, 0 }, { 0, 0, 1 } };
    }

    private static double[,] Multiply(double[,] a, double[,] b) {
        var m = new double[3, 3];

        for (var i = 0; i < 3; i++) {
            for (var j = 0; j < 3; j++) {
                m[i, j] = a[i, 0] * b[0, j] + a[i, 1] * b[1, j] + a[i, 2] * b[2, j];
            }
        }

        return m;
    }

    private static double[] Apply(double[,] m, double[] v) => new[] {
        m[0, 0] * v[0] + m[0, 1] * v[1] + m[0, 2] * v[2],
        m[1, 0] * v[0] + m[1, 1] * v[1] + m[1, 2] * v[2],
        m[2, 0] * v[0] + m[2, 1] * v[1] + m[2, 2] * v[2],
    };

    private static double[] ApplyTransposed(double[,] m, double[] v) => new[] {
        m[0, 0] * v[0] + m[1, 0] * v[1] + m[2, 0] * v[2],
        m[0, 1] * v[0] + m[1, 1] * v[1] + m[2, 1] * v[2],
        m[0, 2] * v[0] + m[1, 2] * v[1] + m[2, 2] * v[2],
    };
}
