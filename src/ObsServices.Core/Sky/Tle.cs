using System.Globalization;

namespace ObsServices.Core.Sky;

/// <summary>
/// A two-line element set, read by the format's fixed columns. The epoch is computed the way the sgp4 crate does it
/// (the service's propagator), so the two start from the same instant.
/// </summary>
public sealed class Tle {
    private Tle(string line1, string line2) {
        Line1 = line1;
        Line2 = line2;
    }

    public string Line1 { get; }

    public string Line2 { get; }

    /// <summary>The NORAD catalogue number (the Alpha-5 form, a letter for the first digit, read too).</summary>
    public long NoradId { get; private init; }

    /// <summary>The epoch, unix seconds.</summary>
    public double EpochUnixSeconds { get; private init; }

    /// <summary>The epoch as Julian years from 2000-01-01T12:00, which is what the propagator takes.</summary>
    public double EpochYearsSinceJ2000 { get; private init; }

    public double InclinationDeg { get; private init; }

    public double RightAscensionDeg { get; private init; }

    public double Eccentricity { get; private init; }

    public double ArgumentOfPerigeeDeg { get; private init; }

    public double MeanAnomalyDeg { get; private init; }

    /// <summary>Revolutions per day (Kozai).</summary>
    public double MeanMotionRevPerDay { get; private init; }

    /// <summary>B*, per Earth radius.</summary>
    public double DragTerm { get; private init; }

    /// <summary>
    /// Read two element lines. Throws <see cref="FormatException"/> naming the field that does not read. The
    /// checksums are not enforced: the service hands lines on as it was given them.
    /// </summary>
    public static Tle Parse(string line1, string line2) {
        ArgumentNullException.ThrowIfNull(line1);
        ArgumentNullException.ThrowIfNull(line2);
        line1 = line1.TrimEnd();
        line2 = line2.TrimEnd();

        if (line1.Length < 61 || line1[0] != '1') {
            throw new FormatException("line 1 is not a TLE's first line");
        }

        if (line2.Length < 63 || line2[0] != '2') {
            throw new FormatException("line 2 is not a TLE's second line");
        }

        var norad = Catalogue(line1.Substring(2, 5), "line 1 catalogue number");

        if (Catalogue(line2.Substring(2, 5), "line 2 catalogue number") != norad) {
            throw new FormatException("the two lines are for different satellites");
        }

        var yy = Integer(line1.Substring(18, 2), "epoch year");
        var year = yy < 57 ? 2000 + yy : 1900 + yy;
        var day = Number(line1.Substring(20, 12), "epoch day");

        if (day < 1.0 || day >= (DateTime.IsLeapYear(year) ? 367.0 : 366.0)) {
            throw new FormatException("the epoch day is outside the year");
        }

        // as the crate: whole seconds into the day and the rest rounded to nanoseconds
        var dayFraction = day - Math.Floor(day);
        var secondsOfDay = dayFraction * 86400.0;
        var wholeSeconds = (long)secondsOfDay;
        var nanoseconds = (long)Math.Round((secondsOfDay - Math.Floor(secondsOfDay)) * 1e9);

        if (nanoseconds >= 1_000_000_000) {
            nanoseconds -= 1_000_000_000;
            wholeSeconds += 1;
        }

        var date = new DateTime(year, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddDays(Math.Floor(day) - 1.0);
        int y = date.Year, m = date.Month, d = date.Day;
        var years = (367 * y - 7 * (y + (m + 9) / 12) / 4 + 275 * m / 9 + d - 730531) / 365.25
            + (wholeSeconds - 43200) / (24.0 * 60.0 * 60.0 * 365.25)
            + nanoseconds / (24.0 * 60.0 * 60.0 * 1e9 * 365.25);
        var unix = (date - DateTime.UnixEpoch).TotalSeconds + wholeSeconds + nanoseconds / 1e9;

        return new Tle(line1, line2) {
            NoradId = norad,
            EpochUnixSeconds = unix,
            EpochYearsSinceJ2000 = years,
            DragTerm = Assumed(line1.Substring(53, 6), "B*") * Math.Pow(10, Integer(line1.Substring(59, 2), "B* exponent")),
            InclinationDeg = Number(line2.Substring(8, 8), "inclination"),
            RightAscensionDeg = Number(line2.Substring(17, 8), "right ascension of the ascending node"),
            Eccentricity = Assumed(line2.Substring(26, 7), "eccentricity"),
            ArgumentOfPerigeeDeg = Number(line2.Substring(34, 8), "argument of perigee"),
            MeanAnomalyDeg = Number(line2.Substring(43, 8), "mean anomaly"),
            MeanMotionRevPerDay = Number(line2.Substring(52, 11), "mean motion"),
        };
    }

    private static long Catalogue(string field, string what) {
        var f = field.Trim();

        if (f.Length == 5 && char.IsAsciiLetterUpper(f[0]) && f[0] is not ('I' or 'O')) {
            // Alpha-5: A = 10 … H = 17, J = 18 … N = 22, P = 23 … Z = 33
            var lead = f[0] - 'A' + 10 - (f[0] > 'I' ? 1 : 0) - (f[0] > 'O' ? 1 : 0);
            return lead * 10000L + Integer(f[1..], what);
        }

        return Integer(f, what);
    }

    private static int Integer(string field, string what) =>
        int.TryParse(field.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var v) ? v : throw new FormatException($"the {what} does not read as a whole number");

    private static double Number(string field, string what) =>
        double.TryParse(field.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : throw new FormatException($"the {what} does not read as a number");

    /// <summary>A field with its decimal point assumed in front: <c>" 28098"</c> is 0.28098, <c>"-11606"</c> is -0.11606.</summary>
    private static double Assumed(string field, string what) {
        var f = field.Trim();
        var sign = "";

        if (f.StartsWith('-') || f.StartsWith('+')) {
            sign = f[..1];
            f = f[1..];
        }

        if (f.Length == 0) {
            throw new FormatException($"the {what} is empty");
        }

        return Number(sign + "0." + f, what);
    }
}
