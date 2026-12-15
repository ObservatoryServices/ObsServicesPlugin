// SGP4 and SDP4, ported from the Rust crate sgp4 2.4.0 (https://github.com/neuromorphicsystems/sgp4), the propagator
// the telescope_control service uses, which follows Vallado, Crawford, Hujsak and Kelso, "Revisiting Spacetrack
// Report #3" (AIAA 2006-6753). The crate's structure and names are kept so the two can be read side by side.
//
// The crate's licence:
//
// MIT License
//
// Copyright (c) 2020 International Centre for Neuromorphic Systems
//
// Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
// documentation files (the "Software"), to deal in the Software without restriction, including without limitation the
// rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit
// persons to whom the Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
// Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
// WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
// COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
// OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.

namespace ObsServices.Core.Sky;

/// <summary>The Earth's gravity model SGP4 runs with: radius (km), <c>√(GM)</c> in Earth radii³ᐟ² per minute, zonal harmonics.</summary>
public sealed record Geopotential(double Ae, double Ke, double J2, double J3, double J4) {
    /// <summary>What the service propagates with (the crate's <c>Constants::from_elements</c>).</summary>
    public static readonly Geopotential Wgs84 = new(6378.137, 0.07436685316871385, 0.00108262998905, -0.00000253215306, -0.00000161098761);

    /// <summary>What element lines were fitted with, and what the published verification cases use.</summary>
    public static readonly Geopotential Wgs72 = new(6378.135, 0.07436691613317342, 0.001082616, -0.00000253881, -0.00000165597);
}

/// <summary>Why a propagation failed: the elements no longer describe an orbit at that time.</summary>
public enum Sgp4Failure {
    OutOfRangeEccentricity,
    OutOfRangePerturbedEccentricity,
    NegativeSemiLatusRectum,
}

public sealed class Sgp4Exception : Exception {
    public Sgp4Exception(Sgp4Failure failure, double minutes, string message) : base(message) {
        Failure = failure;
        Minutes = minutes;
    }

    public Sgp4Failure Failure { get; }

    /// <summary>Minutes from the epoch the propagation failed at.</summary>
    public double Minutes { get; }
}

/// <summary>
/// One set of element lines made ready to propagate: <see cref="Propagate"/> gives the position (km) and velocity
/// (km/s) in TEME (true equator, mean equinox of date) at a time in minutes from the epoch.
/// </summary>
public sealed class Sgp4 {
    private const double TwoPi = 2.0 * Math.PI;

    private readonly Geopotential geopotential;
    private readonly Orbit orbit0;
    private readonly double rightAscensionDot;
    private readonly double argumentOfPerigeeDot;
    private readonly double meanAnomalyDot;
    private readonly double c1;
    private readonly double c4;
    private readonly double k0;
    private readonly double k1;
    private readonly bool afspc;

    private readonly NearEarthTerms? nearEarth;
    private readonly DeepSpaceTerms? deepSpace;

    /// <summary>The crate's <c>Orbit</c>: angles in radians, mean motion in radians per minute.</summary>
    private readonly record struct Orbit(double Inclination, double RightAscension, double Eccentricity, double ArgumentOfPerigee, double MeanAnomaly, double MeanMotion);

    /// <summary>Propagate as the service does: WGS84 and the IAU sidereal time (the crate's <c>from_elements</c>).</summary>
    public static Sgp4 FromTle(Tle tle) => new(tle, Geopotential.Wgs84, IauEpochToSiderealTime, afspc: false);

    /// <summary>The published verification mode: WGS72 and the AFSPC sidereal time (the crate's <c>..._afspc_compatibility_mode</c>).</summary>
    public static Sgp4 FromTleAfspc(Tle tle) => new(tle, Geopotential.Wgs72, AfspcEpochToSiderealTime, afspc: true);

    public bool IsDeepSpace => deepSpace != null;

    private Sgp4(Tle tle, Geopotential geopotential, Func<double, double> epochToSiderealTime, bool afspc) {
        const double degrees = Math.PI / 180.0;
        this.geopotential = geopotential;
        this.afspc = afspc;
        var epoch = tle.EpochYearsSinceJ2000;
        var dragTerm = tle.DragTerm;
        var orbit = FromKozaiElements(geopotential, tle.InclinationDeg * degrees, tle.RightAscensionDeg * degrees, tle.Eccentricity, tle.ArgumentOfPerigeeDeg * degrees, tle.MeanAnomalyDeg * degrees, tle.MeanMotionRevPerDay * (Math.PI / 720.0));
        orbit0 = orbit;

        if (orbit.Eccentricity < 0.0 || orbit.Eccentricity >= 1.0) {
            throw new ArgumentException($"the epoch eccentricity ({orbit.Eccentricity}) is outside the range [0, 1[");
        }

        var p1 = Math.Cos(orbit.Inclination);
        var p2 = 1.0 - Sq(orbit.Eccentricity);
        var k6 = 3.0 * Sq(p1) - 1.0;
        var a0 = Math.Pow(geopotential.Ke / orbit.MeanMotion, 2.0 / 3.0);
        var p3 = a0 * (1.0 - orbit.Eccentricity);
        double s;
        double p6;
        {
            var p4 = geopotential.Ae * (p3 - 1.0);
            var p5 = p4 < 98.0 ? 20.0 : p4 < 156.0 ? p4 - 78.0 : 78.0;
            s = p5 / geopotential.Ae + 1.0;
            p6 = Fourth((120.0 - p5) / geopotential.Ae);
        }

        var xi = 1.0 / (a0 - s);
        var p7 = p6 * Fourth(xi);
        var eta = a0 * orbit.Eccentricity * xi;
        var p8 = Math.Abs(1.0 - Sq(eta));
        var p9 = p7 / Math.Pow(p8, 3.5);
        c1 = dragTerm * (p9 * orbit.MeanMotion * (a0 * (1.0 + 1.5 * Sq(eta) + orbit.Eccentricity * eta * (4.0 + Sq(eta)))
            + 0.375 * geopotential.J2 * xi / p8 * k6 * (8.0 + 3.0 * Sq(eta) * (8.0 + Sq(eta)))));
        var p10 = 1.0 / Sq(a0 * p2);
        var b0 = Math.Sqrt(p2);
        var p11 = 1.5 * geopotential.J2 * p10 * orbit.MeanMotion;
        var p12 = 0.5 * p11 * geopotential.J2 * p10;
        var p13 = -0.46875 * geopotential.J4 * Sq(p10) * orbit.MeanMotion;
        var p14 = -p11 * p1 + (0.5 * p12 * (4.0 - 19.0 * Sq(p1)) + 2.0 * p13 * (3.0 - 7.0 * Sq(p1))) * p1;
        var k14 = -0.5 * p11 * (1.0 - 5.0 * Sq(p1)) + 0.0625 * p12 * (7.0 - 114.0 * Sq(p1) + 395.0 * Fourth(p1))
            + p13 * (3.0 - 36.0 * Sq(p1) + 49.0 * Fourth(p1));
        var p15 = orbit.MeanMotion + 0.5 * p11 * b0 * k6 + 0.0625 * p12 * b0 * (13.0 - 78.0 * Sq(p1) + 137.0 * Fourth(p1));
        c4 = dragTerm * (2.0 * orbit.MeanMotion * p9 * a0 * p2 * (eta * (2.0 + 0.5 * Sq(eta)) + orbit.Eccentricity * (0.5 + 2.0 * Sq(eta))
            - geopotential.J2 * xi / (a0 * p8) * (-3.0 * k6 * (1.0 - 2.0 * orbit.Eccentricity * eta + Sq(eta) * (1.5 - 0.5 * orbit.Eccentricity * eta))
                + 0.75 * (1.0 - Sq(p1)) * (2.0 * Sq(eta) - orbit.Eccentricity * eta * (1.0 + Sq(eta))) * Math.Cos(2.0 * orbit.ArgumentOfPerigee))));
        k0 = 3.5 * p2 * (-p11 * p1) * c1;
        k1 = 1.5 * c1;

        if (orbit.MeanMotion > 2.0 * Math.PI / 225.0) {
            rightAscensionDot = p14;
            argumentOfPerigeeDot = k14;
            meanAnomalyDot = p15;
            nearEarth = NearEarthTerms.Of(geopotential, dragTerm, orbit, p1, a0, s, xi, eta, c1, c4, k6, p2, p3, p7, p9);
        } else {
            var (terms, raDot, apDot, maDot) = DeepSpaceTerms.Of(geopotential, epochToSiderealTime, epoch, orbit, p1, a0, b0, k14, p2, p14, p15);
            deepSpace = terms;
            rightAscensionDot = raDot;
            argumentOfPerigeeDot = apDot;
            meanAnomalyDot = maDot;
        }
    }

    private static double Sq(double x) => x * x;

    // Rust's powi, which the crate uses for whole powers, multiplies by repeated squaring: x·x² and (x²)²
    private static double Cube(double x) => x * (x * x);

    private static double Fourth(double x) {
        var x2 = x * x;
        return x2 * x2;
    }

    private static double RemEuclid(double x, double m) {
        var r = x % m;
        return r < 0.0 ? r + Math.Abs(m) : r;
    }

    private static Orbit FromKozaiElements(Geopotential g, double inclination, double rightAscension, double eccentricity, double argumentOfPerigee, double meanAnomaly, double kozaiMeanMotion) {
        if (kozaiMeanMotion <= 0.0) {
            throw new ArgumentException("the Kozai mean motion calculated from the elements is negative");
        }

        var a1 = Math.Pow(g.Ke / kozaiMeanMotion, 2.0 / 3.0);
        var p0 = 0.75 * g.J2 * (3.0 * Sq(Math.Cos(inclination)) - 1.0) / Math.Pow(1.0 - Sq(eccentricity), 3.0 / 2.0);
        var d1 = p0 / Sq(a1);
        var d0 = p0 / Sq(a1 * (1.0 - Sq(d1) - d1 * (1.0 / 3.0 + 134.0 * Sq(d1) / 81.0)));
        var meanMotion = kozaiMeanMotion / (1.0 + d0);

        if (meanMotion <= 0.0) {
            throw new ArgumentException("the Brouwer mean motion calculated from the elements is negative");
        }

        return new Orbit(inclination, rightAscension, eccentricity, argumentOfPerigee, meanAnomaly, meanMotion);
    }

    /// <summary>Sidereal time at the epoch (Julian years since J2000), the IAU expression.</summary>
    public static double IauEpochToSiderealTime(double epoch) {
        var c2000 = epoch / 100.0;
        var theta = (-6.2e-6 * Cube(c2000) + 0.093104 * Sq(c2000) + (876600.0 * 3600.0 + 8640184.812866) * c2000 + 67310.54841) * (Math.PI / 180.0) / 240.0;
        return RemEuclid(theta, TwoPi);
    }

    /// <summary>Sidereal time at the epoch, the AFSPC expression the verification cases were made with.</summary>
    public static double AfspcEpochToSiderealTime(double epoch) {
        var d1970 = (epoch + 30.0) * 365.25 + 1.0;
        var theta = 1.7321343856509374 + 1.72027916940703639e-2 * Math.Floor(d1970 + 1.0e-8)
            + (1.72027916940703639e-2 + TwoPi) * (d1970 - Math.Floor(d1970 + 1.0e-8))
            + Sq(d1970) * 5.07551419432269442e-15;
        return RemEuclid(theta, TwoPi);
    }

    /// <summary>
    /// Position (km) and velocity (km/s) in TEME <paramref name="minutes"/> from the epoch. Throws
    /// <see cref="Sgp4Exception"/> when the elements no longer describe an orbit then.
    /// </summary>
    public (double[] Position, double[] Velocity) Propagate(double minutes) {
        if (!double.IsFinite(minutes)) {
            throw new ArgumentOutOfRangeException(nameof(minutes), "the time must be finite");
        }

        var t = minutes;
        var g = geopotential;
        var p22 = orbit0.RightAscension + rightAscensionDot * t + k0 * Sq(t);
        var p23 = orbit0.ArgumentOfPerigee + argumentOfPerigeeDot * t;
        var (orbit, a, p32, p33, p34, p35, p36) = nearEarth != null ? NearEarthElements(nearEarth, t, p22, p23) : DeepSpaceElements(deepSpace!, t, p22, p23);

        var p37 = 1.0 / (a * (1.0 - Sq(orbit.Eccentricity)));
        var axn = orbit.Eccentricity * Math.Cos(orbit.ArgumentOfPerigee);
        var ayn = orbit.Eccentricity * Math.Sin(orbit.ArgumentOfPerigee) + p37 * p32;
        var p38 = (orbit.MeanAnomaly + orbit.ArgumentOfPerigee + p37 * p35 * axn) % TwoPi;
        var ew = p38;

        for (var i = 0; i < 10; i++) {
            var delta = (p38 - ayn * Math.Cos(ew) + axn * Math.Sin(ew) - ew) / (1.0 - Math.Cos(ew) * axn - Math.Sin(ew) * ayn);

            if (Math.Abs(delta) < 1.0e-12) {
                break;
            }

            ew += Math.Clamp(delta, -0.95, 0.95);
        }

        var p39 = Sq(axn) + Sq(ayn);
        var pl = a * (1.0 - p39);

        if (pl < 0.0) {
            throw new Sgp4Exception(Sgp4Failure.NegativeSemiLatusRectum, t, $"the propagated semi-latus rectum is negative {t} minutes after the epoch");
        }

        var p40 = axn * Math.Sin(ew) - ayn * Math.Cos(ew);
        var r = a * (1.0 - (axn * Math.Cos(ew) + ayn * Math.Sin(ew)));
        var rDot = Math.Sqrt(a) * p40 / r;
        var b = Math.Sqrt(1.0 - p39);
        var p41 = p40 / (1.0 + b);
        var p42 = a / r * (Math.Sin(ew) - ayn - axn * p41);
        var p43 = a / r * (Math.Cos(ew) - axn + ayn * p41);
        var u = Math.Atan2(p42, p43);
        var p44 = 2.0 * p43 * p42;
        var p45 = 1.0 - 2.0 * Sq(p42);
        var p46 = 0.5 * g.J2 / pl / pl;
        var rk = r * (1.0 - 1.5 * p46 * b * p36) + 0.5 * (0.5 * g.J2 / pl) * p33 * p45;
        var uk = u - 0.25 * p46 * p34 * p44;
        var inclinationK = orbit.Inclination + 1.5 * p46 * Math.Cos(orbit.Inclination) * Math.Sin(orbit.Inclination) * p45;
        var rightAscensionK = orbit.RightAscension + 1.5 * p46 * Math.Cos(orbit.Inclination) * p44;
        var rkDot = rDot - orbit.MeanMotion * (0.5 * g.J2 / pl) * p33 * p44 / g.Ke;
        var rfkDot = Math.Sqrt(pl) / r + orbit.MeanMotion * (0.5 * g.J2 / pl) * (p33 * p45 + 1.5 * p36) / g.Ke;
        var (sinRa, cosRa) = Math.SinCos(rightAscensionK);
        var (sinI, cosI) = Math.SinCos(inclinationK);
        var (sinU, cosU) = Math.SinCos(uk);
        var u0 = -sinRa * cosI * sinU + cosRa * cosU;
        var u1 = cosRa * cosI * sinU + sinRa * cosU;
        var u2 = sinI * sinU;
        var v = g.Ae * g.Ke / 60.0;
        return (
            new[] { rk * u0 * g.Ae, rk * u1 * g.Ae, rk * u2 * g.Ae },
            new[] {
                (rkDot * u0 + rfkDot * (-sinRa * cosI * cosU - cosRa * sinU)) * v,
                (rkDot * u1 + rfkDot * (cosRa * cosI * cosU - sinRa * sinU)) * v,
                (rkDot * u2 + rfkDot * (sinI * cosU)) * v,
            });
    }

    // ---- near Earth (periods under 225 minutes) -------------------------------------------------------------

    private sealed class NearEarthTerms {
        public double A0, K2, K3, K4, K5, K6;
        public bool HighAltitude;
        public double C5, D2, D3, D4, Eta, K7, K8, K9, K10;
        public bool Elliptic;
        public double K11, K12, K13;

        public static NearEarthTerms Of(Geopotential g, double dragTerm, Orbit orbit0, double p1, double a0, double s, double xi, double eta, double c1, double c4, double k6, double p2, double p3, double p7, double p9) {
            var n = new NearEarthTerms {
                A0 = a0,
                K2 = -0.5 * (g.J3 / g.J2) * Math.Sin(orbit0.Inclination),
                K3 = 1.0 - Sq(p1),
                K4 = 7.0 * Sq(p1) - 1.0,
                K5 = Math.Abs(1.0 + p1) > 1.5e-12
                    ? -0.25 * (g.J3 / g.J2) * Math.Sin(orbit0.Inclination) * (3.0 + 5.0 * p1) / (1.0 + p1)
                    : -0.25 * (g.J3 / g.J2) * Math.Sin(orbit0.Inclination) * (3.0 + 5.0 * p1) / 1.5e-12,
                K6 = k6,
            };

            if (p3 < 220.0 / g.Ae + 1.0) {
                return n;
            }

            var d2 = 4.0 * a0 * xi * Sq(c1);
            var p16 = d2 * xi * c1 / 3.0;
            var d3 = (17.0 * a0 + s) * p16;
            var d4 = 0.5 * p16 * a0 * xi * (221.0 * a0 + 31.0 * s) * c1;
            n.HighAltitude = true;
            n.C5 = dragTerm * (2.0 * p9 * a0 * p2 * (1.0 + 2.75 * (Sq(eta) + eta * orbit0.Eccentricity) + eta * orbit0.Eccentricity * Sq(eta)));
            n.D2 = d2;
            n.D3 = d3;
            n.D4 = d4;
            n.Eta = eta;
            n.K7 = Math.Sin(orbit0.MeanAnomaly);
            n.K8 = d2 + 2.0 * Sq(c1);
            n.K9 = 0.25 * (3.0 * d3 + c1 * (12.0 * d2 + 10.0 * Sq(c1)));
            n.K10 = 0.2 * (3.0 * d4 + 12.0 * c1 * d3 + 6.0 * Sq(d2) + 15.0 * Sq(c1) * (2.0 * d2 + Sq(c1)));

            if (orbit0.Eccentricity > 1.0e-4) {
                n.Elliptic = true;
                n.K11 = Cube(1.0 + eta * Math.Cos(orbit0.MeanAnomaly));
                n.K12 = dragTerm * (-2.0 * p7 * xi * (g.J3 / g.J2) * orbit0.MeanMotion * Math.Sin(orbit0.Inclination) / orbit0.Eccentricity) * Math.Cos(orbit0.ArgumentOfPerigee);
                n.K13 = -2.0 / 3.0 * p7 * dragTerm / (orbit0.Eccentricity * eta);
            }

            _ = c4;
            return n;
        }
    }

    private (Orbit, double, double, double, double, double, double) NearEarthElements(NearEarthTerms n, double t, double p22, double p23) {
        var p24 = orbit0.MeanAnomaly + meanAnomalyDot * t;
        double argumentOfPerigee;
        double meanAnomaly;
        double a;
        double p27;

        if (!n.HighAltitude) {
            argumentOfPerigee = p23;
            meanAnomaly = p24 + orbit0.MeanMotion * k1 * Sq(t);
            a = n.A0 * Sq(1.0 - c1 * t);
            p27 = orbit0.Eccentricity - c4 * t;
        } else {
            double p26;

            if (n.Elliptic) {
                var p25 = n.K13 * (Cube(1.0 + n.Eta * Math.Cos(p24)) - n.K11) + n.K12 * t;
                argumentOfPerigee = p23 - p25;
                p26 = p24 + p25;
            } else {
                argumentOfPerigee = p23;
                p26 = p24;
            }

            meanAnomaly = p26 + orbit0.MeanMotion * (k1 * Sq(t) + n.K8 * Cube(t) + Fourth(t) * (n.K9 + t * n.K10));
            a = n.A0 * Sq(1.0 - c1 * t - n.D2 * Sq(t) - n.D3 * Cube(t) - n.D4 * Fourth(t));
            p27 = orbit0.Eccentricity - (c4 * t + n.C5 * (Math.Sin(p26) - n.K7));
        }

        if (!(p27 >= -0.001 && p27 < 1.0)) {
            throw new Sgp4Exception(Sgp4Failure.OutOfRangeEccentricity, t, $"the propagated eccentricity ({p27}) is outside the range [0, 1[ {t} minutes after the epoch");
        }

        var eccentricity = Math.Max(p27, 1.0e-6);
        var orbit = new Orbit(orbit0.Inclination, p22, eccentricity, argumentOfPerigee, meanAnomaly, geopotential.Ke / Math.Pow(a, 1.5));
        return (orbit, a, n.K2, n.K3, n.K4, n.K5, n.K6);
    }

    // ---- deep space (periods of 225 minutes and more) -------------------------------------------------------

    private const double SiderealSpeed = 4.37526908801129966e-3;
    private const double SolarEccentricity = 0.01675;
    private const double LunarEccentricity = 0.05490;
    private const double SolarMeanMotion = 1.19459e-5;
    private const double LunarMeanMotion = 1.5835218e-4;
    private const double SolarPerturbationCoefficient = 2.9864797e-6;
    private const double LunarPerturbationCoefficient = 4.7968065e-7;
    private const double DeltaT = 720.0;
    private const double Lambda31 = 0.13130908;
    private const double Lambda22 = 2.8843198;
    private const double Lambda33 = 0.37448087;
    private const double G22 = 5.7686396;
    private const double G32 = 0.95240898;
    private const double G44 = 1.8014998;
    private const double G52 = 1.0508330;
    private const double G54 = 4.4108898;

    private enum Resonance {
        None,
        OneDay,
        HalfDay,
    }

    private sealed class DeepSpaceTerms {
        public double A0;
        public double EccentricityDot;
        public double InclinationDot;
        public ThirdBody Solar = null!;
        public ThirdBody Lunar = null!;
        public Resonance Resonance;
        public double Lambda0, LambdaDot0, SiderealTime0;
        public double Dr1, Dr2, Dr3;
        public double D2201, D2211, D3210, D3222, D4410, D4422, D5220, D5232, D5421, D5433, K14;

        public static (DeepSpaceTerms, double RightAscensionDot, double ArgumentOfPerigeeDot, double MeanAnomalyDot) Of(
            Geopotential g, Func<double, double> epochToSiderealTime, double epoch, Orbit orbit0, double p1, double a0, double b0, double k14, double p2, double p14, double p15) {
            var d1900 = (epoch + 100.0) * 365.25;
            var (solar, solarDots) = ThirdBody.Of(orbit0.Inclination, orbit0.Eccentricity, orbit0.ArgumentOfPerigee, orbit0.MeanMotion,
                0.39785416, 0.91744867, Math.Sin(orbit0.RightAscension), Math.Cos(orbit0.RightAscension),
                SolarEccentricity, -0.98088458, 0.1945905, SolarPerturbationCoefficient, SolarMeanMotion,
                (6.2565837 + 0.017201977 * d1900) % TwoPi, p2, b0);
            var lunarRightAscensionEpsilon = (4.5236020 - 9.2422029e-4 * d1900) % TwoPi;
            var lunarInclinationCosine = 0.91375164 - 0.03568096 * Math.Cos(lunarRightAscensionEpsilon);
            var lunarInclinationSine = Math.Sqrt(1.0 - Sq(lunarInclinationCosine));
            var lunarRightAscensionSine = 0.089683511 * Math.Sin(lunarRightAscensionEpsilon) / lunarInclinationSine;
            var lunarRightAscensionCosine = Math.Sqrt(1.0 - Sq(lunarRightAscensionSine));
            var lunarArgumentOfPerigee = 5.8351514 + 0.001944368 * d1900
                + Math.Atan2(0.39785416 * Math.Sin(lunarRightAscensionEpsilon) / lunarInclinationSine,
                    lunarRightAscensionCosine * Math.Cos(lunarRightAscensionEpsilon) + 0.91744867 * lunarRightAscensionSine * Math.Sin(lunarRightAscensionEpsilon))
                - lunarRightAscensionEpsilon;
            var (lunar, lunarDots) = ThirdBody.Of(orbit0.Inclination, orbit0.Eccentricity, orbit0.ArgumentOfPerigee, orbit0.MeanMotion,
                lunarInclinationSine, lunarInclinationCosine,
                Math.Sin(orbit0.RightAscension) * lunarRightAscensionCosine - Math.Cos(orbit0.RightAscension) * lunarRightAscensionSine,
                lunarRightAscensionCosine * Math.Cos(orbit0.RightAscension) + lunarRightAscensionSine * Math.Sin(orbit0.RightAscension),
                LunarEccentricity, Math.Sin(lunarArgumentOfPerigee), Math.Cos(lunarArgumentOfPerigee), LunarPerturbationCoefficient, LunarMeanMotion,
                (-1.1151842 + 0.228027132 * d1900) % TwoPi, p2, b0);

            var d = new DeepSpaceTerms {
                A0 = a0,
                EccentricityDot = solarDots.Eccentricity + lunarDots.Eccentricity,
                InclinationDot = solarDots.Inclination + lunarDots.Inclination,
                Solar = solar,
                Lunar = lunar,
                K14 = k14,
            };

            var n0 = orbit0.MeanMotion;
            var e = orbit0.Eccentricity;
            var oneDay = n0 < 0.0052359877 && n0 > 0.0034906585;
            var halfDay = n0 >= 8.26e-3 && n0 <= 9.24e-3 && e >= 0.5;

            if (oneDay || halfDay) {
                var siderealTime0 = epochToSiderealTime(epoch);
                d.SiderealTime0 = siderealTime0;
                var sinI = Math.Sin(orbit0.Inclination);

                if (oneDay) {
                    d.Resonance = Resonance.OneDay;
                    d.Lambda0 = (orbit0.MeanAnomaly + orbit0.RightAscension + orbit0.ArgumentOfPerigee - siderealTime0) % TwoPi;
                    d.LambdaDot0 = p15 + (k14 + p14) - SiderealSpeed
                        + (solarDots.MeanAnomaly + lunarDots.MeanAnomaly)
                        + (solarDots.ArgumentOfPerigee + lunarDots.ArgumentOfPerigee)
                        + (solarDots.RightAscension + lunarDots.RightAscension)
                        - n0;
                    var p17 = 3.0 * Sq(n0 / a0);
                    d.Dr1 = p17 * (0.9375 * Sq(sinI) * (1.0 + 3.0 * p1) - 0.75 * (1.0 + p1)) * (1.0 + 2.0 * Sq(e)) * 2.1460748e-6 / a0;
                    d.Dr2 = 2.0 * p17 * (0.75 * Sq(1.0 + p1)) * (1.0 + Sq(e) * (-2.5 + 0.8125 * Sq(e))) * 1.7891679e-6;
                    d.Dr3 = 3.0 * p17 * (1.875 * Cube(1.0 + p1)) * (1.0 + Sq(e) * (-6.0 + 6.60937 * Sq(e))) * 2.2123015e-7 / a0;
                } else {
                    d.Resonance = Resonance.HalfDay;
                    d.Lambda0 = (orbit0.MeanAnomaly + orbit0.RightAscension + orbit0.RightAscension - siderealTime0 - siderealTime0) % TwoPi;
                    d.LambdaDot0 = p15 + (solarDots.MeanAnomaly + lunarDots.MeanAnomaly)
                        + 2.0 * (p14 + (solarDots.RightAscension + lunarDots.RightAscension) - SiderealSpeed)
                        - n0;
                    var p18 = 3.0 * Sq(n0) * Sq(1.0 / a0);
                    var p19 = p18 * (1.0 / a0);
                    var p20 = p19 * (1.0 / a0);
                    var p21 = p20 * (1.0 / a0);
                    var f220 = 0.75 * (1.0 + 2.0 * p1 + Sq(p1));
                    var e2 = Sq(e);
                    var e3 = e2 * e;
                    double g211, g310, g322, g410, g422;

                    if (e <= 0.65) {
                        g211 = 3.616 - 13.247 * e + 16.29 * e2;
                        g310 = -19.302 + 117.39 * e - 228.419 * e2 + 156.591 * e3;
                        g322 = -18.9068 + 109.7927 * e - 214.6334 * e2 + 146.5816 * e3;
                        g410 = -41.122 + 242.694 * e - 471.094 * e2 + 313.953 * e3;
                        g422 = -146.407 + 841.88 * e - 1629.014 * e2 + 1083.435 * e3;
                    } else {
                        g211 = -72.099 + 331.819 * e - 508.738 * e2 + 266.724 * e3;
                        g310 = -346.844 + 1582.851 * e - 2415.925 * e2 + 1246.113 * e3;
                        g322 = -342.585 + 1554.908 * e - 2366.899 * e2 + 1215.972 * e3;
                        g410 = -1052.797 + 4758.686 * e - 7193.992 * e2 + 3651.957 * e3;
                        g422 = -3581.69 + 16178.11 * e - 24462.77 * e2 + 12422.52 * e3;
                    }

                    var g520 = e <= 0.65 ? -532.114 + 3017.977 * e - 5740.032 * e2 + 3708.276 * e3
                        : e < 0.715 ? 1464.74 - 4664.75 * e + 3763.64 * e2
                        : -5149.66 + 29936.92 * e - 54087.36 * e2 + 31324.56 * e3;
                    double g532, g521, g533;

                    if (e < 0.7) {
                        g532 = -853.666 + 4690.25 * e - 8624.77 * e2 + 5341.4 * e3;
                        g521 = -822.71072 + 4568.6173 * e - 8491.4146 * e2 + 5337.524 * e3;
                        g533 = -919.2277 + 4988.61 * e - 9064.77 * e2 + 5542.21 * e3;
                    } else {
                        g532 = -40023.88 + 170470.89 * e - 242699.48 * e2 + 115605.82 * e3;
                        g521 = -51752.104 + 218913.95 * e - 309468.16 * e2 + 146349.42 * e3;
                        g533 = -37995.78 + 161616.52 * e - 229838.2 * e2 + 109377.94 * e3;
                    }

                    d.D2201 = p18 * 1.7891679e-6 * f220 * (-0.306 - (e - 0.64) * 0.44);
                    d.D2211 = p18 * 1.7891679e-6 * (1.5 * Sq(sinI)) * g211;
                    d.D3210 = p19 * 3.7393792e-7 * (1.875 * sinI * (1.0 - 2.0 * p1 - 3.0 * Sq(p1))) * g310;
                    d.D3222 = p19 * 3.7393792e-7 * (-1.875 * sinI * (1.0 + 2.0 * p1 - 3.0 * Sq(p1))) * g322;
                    d.D4410 = 2.0 * p20 * 7.3636953e-9 * (35.0 * Sq(sinI) * f220) * g410;
                    d.D4422 = 2.0 * p20 * 7.3636953e-9 * (39.375 * Fourth(sinI)) * g422;
                    d.D5220 = p21 * 1.1428639e-7 * (9.84375 * sinI * (Sq(sinI) * (1.0 - 2.0 * p1 - 5.0 * Sq(p1)) + 0.33333333 * (-2.0 + 4.0 * p1 + 6.0 * Sq(p1)))) * g520;
                    d.D5232 = p21 * 1.1428639e-7 * (sinI * (4.92187512 * Sq(sinI) * (-2.0 - 4.0 * p1 + 10.0 * Sq(p1)) + 6.56250012 * (1.0 + 2.0 * p1 - 3.0 * Sq(p1)))) * g532;
                    d.D5421 = 2.0 * p21 * 2.1765803e-9 * (29.53125 * sinI * (2.0 - 8.0 * p1 + Sq(p1) * (-12.0 + 8.0 * p1 + 10.0 * Sq(p1)))) * g521;
                    d.D5433 = 2.0 * p21 * 2.1765803e-9 * (29.53125 * sinI * (-2.0 - 8.0 * p1 + Sq(p1) * (12.0 + 8.0 * p1 - 10.0 * Sq(p1)))) * g533;
                }
            }

            _ = g;
            return (d,
                p14 + (solarDots.RightAscension + lunarDots.RightAscension),
                k14 + (solarDots.ArgumentOfPerigee + lunarDots.ArgumentOfPerigee),
                p15 + (solarDots.MeanAnomaly + lunarDots.MeanAnomaly));
        }
    }

    /// <summary>The resonance integration, from the epoch out to <paramref name="t"/> in 720-minute steps: (a, mean anomaly).</summary>
    private (double, double) Integrate(DeepSpaceTerms d, double t, double p22, double p23) {
        var stateT = 0.0;
        var stateMeanMotion = orbit0.MeanMotion;
        var stateLambda = d.Lambda0;
        var siderealTime = (d.SiderealTime0 + t * 4.37526908801129966e-3) % TwoPi;
        var deltaT = t > 0.0 ? DeltaT : -DeltaT;

        while (true) {
            var lambdaDot = stateMeanMotion + d.LambdaDot0;
            double niDot;
            double niDdot;

            if (d.Resonance == Resonance.OneDay) {
                niDot = d.Dr1 * Math.Sin(stateLambda - Lambda31) + d.Dr2 * Math.Sin(2.0 * (stateLambda - Lambda22)) + d.Dr3 * Math.Sin(3.0 * (stateLambda - Lambda33));
                niDdot = (d.Dr1 * Math.Cos(stateLambda - Lambda31) + 2.0 * d.Dr2 * Math.Cos(2.0 * (stateLambda - Lambda22)) + 3.0 * d.Dr3 * Math.Cos(3.0 * (stateLambda - Lambda33))) * lambdaDot;
            } else {
                var w = orbit0.ArgumentOfPerigee + d.K14 * stateT;
                var l = stateLambda;
                niDot = d.D2201 * Math.Sin(2.0 * w + l - G22) + d.D2211 * Math.Sin(l - G22)
                    + d.D3210 * Math.Sin(w + l - G32) + d.D3222 * Math.Sin(-w + l - G32)
                    + d.D4410 * Math.Sin(2.0 * w + 2.0 * l - G44) + d.D4422 * Math.Sin(2.0 * l - G44)
                    + d.D5220 * Math.Sin(w + l - G52) + d.D5232 * Math.Sin(-w + l - G52)
                    + d.D5421 * Math.Sin(w + 2.0 * l - G54) + d.D5433 * Math.Sin(-w + 2.0 * l - G54);
                niDdot = (d.D2201 * Math.Cos(2.0 * w + l - G22) + d.D2211 * Math.Cos(l - G22)
                    + d.D3210 * Math.Cos(w + l - G32) + d.D3222 * Math.Cos(-w + l - G32)
                    + d.D5220 * Math.Cos(w + l - G52) + d.D5232 * Math.Cos(-w + l - G52)
                    + 2.0 * (d.D4410 * Math.Cos(2.0 * w + 2.0 * l - G44) + d.D4422 * Math.Cos(2.0 * l - G44)
                        + d.D5421 * Math.Cos(w + 2.0 * l - G54) + d.D5433 * Math.Cos(-w + 2.0 * l - G54))) * lambdaDot;
            }

            var last = t > 0.0 ? t - deltaT < stateT : t - deltaT > stateT;

            if (last) {
                var dt = t - stateT;
                var a = Math.Pow(geopotential.Ke / (stateMeanMotion + niDot * dt + niDdot * Sq(dt) * 0.5), 2.0 / 3.0);
                var m = d.Resonance == Resonance.OneDay
                    ? stateLambda + lambdaDot * dt + niDot * Sq(dt) * 0.5 - p22 - p23 + siderealTime
                    : stateLambda + lambdaDot * dt + niDot * Sq(dt) * 0.5 - 2.0 * p22 + 2.0 * siderealTime;
                return (a, m);
            }

            stateT += deltaT;
            stateMeanMotion += niDot * deltaT + niDdot * (DeltaT * DeltaT / 2.0);
            stateLambda += lambdaDot * deltaT + niDot * (DeltaT * DeltaT / 2.0);
        }
    }

    private (Orbit, double, double, double, double, double, double) DeepSpaceElements(DeepSpaceTerms d, double t, double p22, double p23) {
        double p28;
        double p29;

        if (d.Resonance == Resonance.None) {
            p28 = d.A0;
            p29 = orbit0.MeanAnomaly + meanAnomalyDot * t;
        } else {
            (p28, p29) = Integrate(d, t, p22, p23);
        }

        var (solarDeltaEccentricity, solarDeltaInclination, solarDeltaMeanMotion, ps4, ps5) = d.Solar.LongPeriodPeriodicEffects(SolarEccentricity, SolarMeanMotion, t);
        var (lunarDeltaEccentricity, lunarDeltaInclination, lunarDeltaMeanMotion, pl4, pl5) = d.Lunar.LongPeriodPeriodicEffects(LunarEccentricity, LunarMeanMotion, t);
        var inclination = orbit0.Inclination + d.InclinationDot * t + (solarDeltaInclination + lunarDeltaInclination);
        double rightAscension;
        double argumentOfPerigee;

        if (inclination >= 0.2) {
            rightAscension = p22 + (ps5 + pl5) / Math.Sin(inclination);
            argumentOfPerigee = p23 + (ps4 + pl4) - Math.Cos(inclination) * ((ps5 + pl5) / Math.Sin(inclination));
        } else {
            var deltaInclination = solarDeltaInclination + lunarDeltaInclination;
            var p30 = Math.Atan2(
                Math.Sin(inclination) * Math.Sin(p22) + ((ps5 + pl5) * Math.Cos(p22) + deltaInclination * Math.Cos(inclination) * Math.Sin(p22)),
                Math.Sin(inclination) * Math.Cos(p22) + (-(ps5 + pl5) * Math.Sin(p22) + deltaInclination * Math.Cos(inclination) * Math.Cos(p22)));
            var p22Mod = p22 % TwoPi;
            rightAscension = p30 < p22Mod - Math.PI ? p30 + TwoPi
                : p30 > p22Mod + Math.PI ? p30 - TwoPi
                : p30;
            argumentOfPerigee = p23 + (ps4 + pl4) + Math.Cos(inclination) * (p22Mod - rightAscension)
                - deltaInclination * (afspc ? RemEuclid(p22, TwoPi) : p22Mod) * Math.Sin(inclination);
        }

        var p31 = orbit0.Eccentricity + d.EccentricityDot * t - c4 * t;

        if (!(p31 >= -0.001 && p31 < 1.0)) {
            throw new Sgp4Exception(Sgp4Failure.OutOfRangeEccentricity, t, $"the propagated eccentricity ({p31}) is outside the range [0, 1[ {t} minutes after the epoch");
        }

        var eccentricity = Math.Max(p31, 1.0e-6) + (solarDeltaEccentricity + lunarDeltaEccentricity);

        if (!(eccentricity >= 0.0 && eccentricity <= 1.0)) {
            throw new Sgp4Exception(Sgp4Failure.OutOfRangePerturbedEccentricity, t, $"the propagated eccentricity ({eccentricity}) is outside the range [0, 1[ {t} minutes after the epoch, with the Sun and Moon");
        }

        var a = p28 * Sq(1.0 - c1 * t);
        var orbit = new Orbit(inclination, rightAscension, eccentricity, argumentOfPerigee,
            p29 + (solarDeltaMeanMotion + lunarDeltaMeanMotion) + orbit0.MeanMotion * k1 * Sq(t),
            geopotential.Ke / Math.Pow(a, 1.5));
        var j = geopotential.J3 / geopotential.J2;
        var cosI = Math.Cos(inclination);
        var sinI = Math.Sin(inclination);
        return (orbit, a,
            -0.5 * j * sinI,
            1.0 - Sq(cosI),
            7.0 * Sq(cosI) - 1.0,
            Math.Abs(1.0 + cosI) > 1.5e-12 ? -0.25 * j * sinI * (3.0 + 5.0 * cosI) / (1.0 + cosI) : -0.25 * j * sinI * (3.0 + 5.0 * cosI) / 1.5e-12,
            3.0 * Sq(cosI) - 1.0);
    }

    // ---- the Sun's and the Moon's pull ---------------------------------------------------------------------

    private readonly record struct Dots(double Inclination, double RightAscension, double Eccentricity, double ArgumentOfPerigee, double MeanAnomaly);

    private sealed class ThirdBody {
        private double kx0, kx1, kx2, kx3, kx4, kx5, kx6, kx7, kx8, kx9, kx10, kx11;
        private double meanAnomaly0;

        /// <remarks><paramref name="p1"/> is the crate's name: callers pass 1 − e².</remarks>
        public static (ThirdBody, Dots) Of(
            double inclination0, double eccentricity0, double argumentOfPerigee0, double n0,
            double inclinationSine, double inclinationCosine, double deltaRightAscensionSine, double deltaRightAscensionCosine,
            double eccentricity, double argumentOfPerigeeSine, double argumentOfPerigeeCosine,
            double perturbationCoefficient, double meanMotion, double meanAnomaly0, double p1, double b0) {
            var ax1 = argumentOfPerigeeCosine * deltaRightAscensionCosine + argumentOfPerigeeSine * inclinationCosine * deltaRightAscensionSine;
            var ax3 = -argumentOfPerigeeSine * deltaRightAscensionCosine + argumentOfPerigeeCosine * inclinationCosine * deltaRightAscensionSine;
            var ax7 = -argumentOfPerigeeCosine * deltaRightAscensionSine + argumentOfPerigeeSine * inclinationCosine * deltaRightAscensionCosine;
            var ax8 = argumentOfPerigeeSine * inclinationSine;
            var ax9 = argumentOfPerigeeSine * deltaRightAscensionSine + argumentOfPerigeeCosine * inclinationCosine * deltaRightAscensionCosine;
            var ax10 = argumentOfPerigeeCosine * inclinationSine;
            var (sinI0, cosI0) = Math.SinCos(inclination0);
            var ax2 = cosI0 * ax7 + sinI0 * ax8;
            var ax4 = cosI0 * ax9 + sinI0 * ax10;
            var ax5 = -sinI0 * ax7 + cosI0 * ax8;
            var ax6 = -sinI0 * ax9 + cosI0 * ax10;
            var (sinW, cosW) = Math.SinCos(argumentOfPerigee0);
            var xx1 = ax1 * cosW + ax2 * sinW;
            var xx2 = ax3 * cosW + ax4 * sinW;
            var xx3 = -ax1 * sinW + ax2 * cosW;
            var xx4 = -ax3 * sinW + ax4 * cosW;
            var xx5 = ax5 * sinW;
            var xx6 = ax6 * sinW;
            var xx7 = ax5 * cosW;
            var xx8 = ax6 * cosW;
            var e2 = Sq(eccentricity0);
            var zx31 = 12.0 * Sq(xx1) - 3.0 * Sq(xx3);
            var zx32 = 24.0 * xx1 * xx2 - 6.0 * xx3 * xx4;
            var zx33 = 12.0 * Sq(xx2) - 3.0 * Sq(xx4);
            var zx11 = -6.0 * ax1 * ax5 + e2 * (-24.0 * xx1 * xx7 - 6.0 * xx3 * xx5);
            var zx13 = -6.0 * ax3 * ax6 + e2 * (-24.0 * xx2 * xx8 - 6.0 * xx4 * xx6);
            var zx21 = 6.0 * ax2 * ax5 + e2 * (24.0 * xx1 * xx5 - 6.0 * xx3 * xx7);
            var zx23 = 6.0 * ax4 * ax6 + e2 * (24.0 * xx2 * xx6 - 6.0 * xx4 * xx8);
            var zx1 = (3.0 * (Sq(ax1) + Sq(ax2)) + zx31 * e2) * 2.0 + p1 * zx31;
            var zx3 = (3.0 * (Sq(ax3) + Sq(ax4)) + zx33 * e2) * 2.0 + p1 * zx33;
            var px0 = perturbationCoefficient / n0;
            var px1 = -0.5 * px0 / b0;
            var px2 = px0 * b0;
            var px3 = -15.0 * eccentricity0 * px2;
            var rightAscensionDot = !(inclination0 >= 5.2359877e-2 && inclination0 <= Math.PI - 5.2359877e-2)
                ? 0.0
                : -meanMotion * px1 * (zx21 + zx23) / sinI0;
            var body = new ThirdBody {
                kx0 = 2.0 * px3 * (xx2 * xx3 + xx1 * xx4),
                kx1 = 2.0 * px3 * (xx2 * xx4 - xx1 * xx3),
                kx2 = 2.0 * px1 * (-6.0 * (ax1 * ax6 + ax3 * ax5) + e2 * (-24.0 * (xx2 * xx7 + xx1 * xx8) - 6.0 * (xx3 * xx6 + xx4 * xx5))),
                kx3 = 2.0 * px1 * (zx13 - zx11),
                kx4 = -2.0 * px0 * ((6.0 * (ax1 * ax3 + ax2 * ax4) + zx32 * e2) * 2.0 + p1 * zx32),
                kx5 = -2.0 * px0 * (zx3 - zx1),
                kx6 = -2.0 * px0 * (-21.0 - 9.0 * e2) * eccentricity,
                kx7 = 2.0 * px2 * zx32,
                kx8 = 2.0 * px2 * (zx33 - zx31),
                kx9 = -18.0 * px2 * eccentricity,
                kx10 = -2.0 * px1 * (6.0 * (ax4 * ax5 + ax2 * ax6) + e2 * (24.0 * (xx2 * xx5 + xx1 * xx6) - 6.0 * (xx4 * xx7 + xx3 * xx8))),
                kx11 = -2.0 * px1 * (zx23 - zx21),
                meanAnomaly0 = meanAnomaly0,
            };
            var dots = new Dots(
                px1 * meanMotion * (zx11 + zx13),
                rightAscensionDot,
                px3 * meanMotion * (xx1 * xx3 + xx2 * xx4),
                px2 * meanMotion * (zx31 + zx33 - 6.0) - cosI0 * rightAscensionDot,
                -meanMotion * px0 * (zx1 + zx3 - 14.0 - 6.0 * e2));
            return (body, dots);
        }

        public (double, double, double, double, double) LongPeriodPeriodicEffects(double eccentricity, double meanMotion, double t) {
            var meanAnomaly = meanAnomaly0 + meanMotion * t;
            var fx = meanAnomaly + 2.0 * eccentricity * Math.Sin(meanAnomaly);
            var (sinF, cosF) = Math.SinCos(fx);
            var fx2 = 0.5 * Sq(sinF) - 0.25;
            var fx3 = -0.5 * sinF * cosF;
            return (
                kx0 * fx2 + kx1 * fx3,
                kx2 * fx2 + kx3 * fx3,
                kx4 * fx2 + kx5 * fx3 + kx6 * sinF,
                kx7 * fx2 + kx8 * fx3 + kx9 * sinF,
                kx10 * fx2 + kx11 * fx3);
        }
    }
}
