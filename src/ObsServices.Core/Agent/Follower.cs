using System.Globalization;
using ObsServices.Core.Devices;
using ObsServices.Core.Imaging;
using ObsServices.Core.Pilot;
using ObsServices.Core.Sky;

namespace ObsServices.Core.Agent;

/// <summary>
/// What a frame of a followed target should record: where the target is at mid-exposure, how far the mount was
/// expected to be from it then (NaN when it never got a reading to judge by), how fast and how far the target drifts
/// against the mount during the exposure, and the drive.
/// </summary>
public sealed record FollowedFrame(ISkyPath Path, SkyPlace Middle, double OffArcsec, double DriftArcsecPerSec, double SmearArcsec, MountDrive Drive, bool Repointed) {
    /// <summary>The rates the mount was set for the frame (right ascension of date and declination, degrees per second), when <see cref="Drive"/> is <see cref="MountDrive.Rates"/>.</summary>
    public (double RaDegPerSec, double DecDegPerSec)? Rates { get; init; }

    /// <summary>The drive's word in a header: <c>stopped</c>, <c>sidereal</c>, <c>lunar</c>….</summary>
    public static string DriveWord(MountDrive drive) => MountDrives.Word(drive);

    /// <summary>
    /// Header cards for the frame, beside the target's mid-exposure J2000 place (which goes where any target's
    /// coordinates go): what the target is, when and where the place is for, and how the mount followed it.
    /// </summary>
    public IReadOnlyList<FitsCard> Cards {
        get {
            var cards = new List<FitsCard>();

            if (Path is SatellitePath satellite) {
                cards.Add(new FitsCard("NORADID", satellite.Tle.NoradId, "satellite catalogue number"));
                cards.Add(new FitsCard("TLEEPOCH", Iso(satellite.Tle.EpochUnixSeconds), "epoch of its element lines, UTC"));
            }

            cards.Add(new FitsCard("TGTTIME", Iso(Middle.UnixSeconds), "target place is for: planned mid-exposure, UTC"));
            cards.Add(new FitsCard("TGTALT", Math.Round(Middle.AltDeg, 4), "target altitude then, deg, no refraction"));
            cards.Add(new FitsCard("TGTAZ", Math.Round(Middle.AzDeg, 4), "target azimuth then, deg east of north"));

            if (Middle.RangeKm is { } range) {
                cards.Add(new FitsCard("TGTRANGE", Math.Round(range, 3), "target distance then, km"));
            }

            if (Middle.Sunlit is { } sunlit) {
                cards.Add(new FitsCard("TGTLIT", sunlit, "target in sunlight then"));
            }

            cards.Add(new FitsCard("MNTDRIVE", DriveWord(Drive), "mount drive through the exposure"));

            if (Rates is { } rates) {
                cards.Add(new FitsCard("RATERA", Math.Round(rates.RaDegPerSec * 3600, 4), "mount RA rate set, against the stars, arcsec/s"));
                cards.Add(new FitsCard("RATEDEC", Math.Round(rates.DecDegPerSec * 3600, 4), "mount Dec rate set, arcsec/s"));
            }

            cards.Add(new FitsCard("DRIFT", Math.Round(DriftArcsecPerSec, 4), "target drift against the mount, arcsec/s"));
            cards.Add(new FitsCard("SMEAR", Math.Round(SmearArcsec, 2), "target drift over the exposure, arcsec"));

            if (!double.IsNaN(OffArcsec)) {
                cards.Add(new FitsCard("AIMOFF", Math.Round(OffArcsec, 1), "predicted mount-target offset mid-exp, arcsec"));
            }

            return cards;
        }
    }

    private static string Iso(double unixSeconds) =>
        DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Round(unixSeconds * 1000)).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture);
}

/// <summary>
/// <para>
/// Keeps a mount on a target that moves against the stars. It does not know what kind of target it has: it measures
/// how fast the target moves under each drive the mount offers and puts the mount in the one it moves least under
/// (stopped, for a geostationary satellite; sidereal, for a planet). Before each exposure it predicts where the mount
/// and the target will be at mid-exposure and re-points when they would be further apart than the tolerance. A slew
/// leaves the mount tracking the stars until the drive is set, so a re-point aims ahead by what the follower has
/// learned re-pointing costs this mount. What the drive cannot remove (the drift) smears the frame, and is reported.
/// </para>
/// <para>
/// A mount that takes rates is set, before each frame, to the target's own motion over that frame, when the best of
/// its own drives would smear the target by more than <see cref="RatesWorthArcsec"/>: what is left is only how the
/// target's motion bends during the frame. The follower checks that the mount moved at the rates it was set; rates it
/// refused, or did not keep to, are not set again (nor any as fast) and it follows by pointing again instead.
/// </para>
/// </summary>
public sealed class Follower {
    private readonly IMountDevice mount;
    private readonly Func<double> clock;
    private bool following;
    // what the mount should have done under rates since it was last judged: what it is checked against
    private RatesTrail? trail;

    /// <summary>
    /// Where the mount stood when rates were first set (or it was last judged), and where the rates set since have taken
    /// it, by each in turn: rates are set again every frame, and a mount is judged over several.
    /// </summary>
    private sealed record RatesTrail(double SinceAt, double SinceRaDeg, double SinceDecDeg, double At, double RaDeg, double DecDeg, double RaRate, double DecRate) {
        public (double RaDeg, double DecDeg) Expected(double t) => (Astro.Wrap360(RaDeg + RaRate * (t - At)), DecDeg + DecRate * (t - At));

        public static RatesTrail From(double t, double raDeg, double decDeg, double raRate, double decRate) => new(t, raDeg, decDeg, t, raDeg, decDeg, raRate, decRate);
    }

    /// <param name="toleranceArcsec">How far apart the mount and the target may be at mid-exposure before a re-point.</param>
    /// <param name="clock">Unix seconds now; the wall clock unless a test says otherwise.</param>
    /// <param name="costs">What re-pointing this mount is known to cost, from followers before; a fresh guess otherwise.</param>
    /// <param name="pilot">What slews the mount and keeps the record of it; one of its own, keeping none, otherwise.</param>
    public Follower(IMountDevice mount, ISkyPath path, double toleranceArcsec, Func<double>? clock = null, SlewCosts? costs = null, OtaPilot? pilot = null) {
        this.mount = mount;
        Path = path;
        ToleranceArcsec = toleranceArcsec > 0 ? toleranceArcsec : 60.0;
        this.clock = clock ?? Protocol.Timestamp.Now;
        Costs = costs ?? new SlewCosts();
        Pilot = pilot ?? new OtaPilot(clock: this.clock);
    }

    /// <summary>What its slews go through.</summary>
    public OtaPilot Pilot { get; }

    /// <summary>The task it follows for, said with each slew in the pointing journal.</summary>
    public string? TaskId { get; set; }

    /// <summary>The mount it drives.</summary>
    public IMountDevice Mount => mount;

    public ISkyPath Path { get; private set; }

    public double ToleranceArcsec { get; }

    /// <summary>The drive the follower last put the mount in.</summary>
    public MountDrive Drive { get; private set; } = MountDrive.Sidereal;

    /// <summary>The rates last set (right ascension of date and declination, degrees per second) while <see cref="Drive"/> is <see cref="MountDrive.Rates"/>; zero otherwise.</summary>
    public (double RaDegPerSec, double DecDegPerSec) Rates { get; private set; }

    /// <summary>
    /// Rates are set only when the best of the mount's own drives would smear the target by more than this over a
    /// frame, arcseconds: a drive is set once and does not drift, rates are set again every frame.
    /// </summary>
    public double RatesWorthArcsec { get; set; } = 1.0;

    /// <summary>
    /// How far, arcseconds, a mount may be from where the rates it was set would have taken it, besides how far they take
    /// it in <see cref="RatesSlackSeconds"/> and <see cref="RatesSlackFraction"/> of how far they took it; more, and it
    /// is taken not to keep to them.
    /// </summary>
    public double RatesSlackArcsec { get; set; } = 30.0;

    /// <summary>See <see cref="RatesSlackArcsec"/>: a reading may be a polling interval old (N.I.N.A.'s is 2 s unless set otherwise).</summary>
    public double RatesSlackSeconds { get; set; } = 2.0;

    /// <summary>See <see cref="RatesSlackArcsec"/>.</summary>
    public double RatesSlackFraction { get; set; } = 0.3;

    /// <summary>Seconds after rates are set before the mount is judged by them (as little as one, when it is about to be pointed again anyway).</summary>
    public double RatesJudgedAfterSeconds { get; set; } = 3.0;

    /// <summary>How many times it has slewed.</summary>
    public int Repoints { get; private set; }

    /// <summary>Seconds from a frame being ready to its shutter opening.</summary>
    public double LeadSeconds { get; set; } = 1.0;

    /// <summary>Re-points tried for one frame before it is taken wherever the mount is.</summary>
    public int MaxRepoints { get; set; } = 4;

    /// <summary>What re-pointing is learned to cost: settling, and slewing speed.</summary>
    public SlewCosts Costs { get; }

    /// <summary>Follow a new path for the same target (fresher lines) without re-acquiring it.</summary>
    public void Follow(ISkyPath path) => Path = path;

    /// <summary>Forget that the mount is on the target, so the next frame acquires it again.</summary>
    public void Lose() => following = false;

    /// <summary>How fast the target drifts against a mount in <paramref name="drive"/> at a time, arcseconds per second.</summary>
    public static double DriftArcsecPerSec(ISkyPath path, MountDrive drive, double unixSeconds) {
        var (raRate, decRate) = path.Motion(unixSeconds);
        var dec = path.At(unixSeconds).DecDateDeg;
        var across = (raRate - MountDrives.RaRateDegPerSec(drive)) * Math.Cos(dec * Math.PI / 180.0);
        return Math.Sqrt(across * across + decRate * decRate) * 3600.0;
    }

    /// <summary>The drive of the mount's own the target drifts least under.</summary>
    public MountDrive BestDrive(double unixSeconds) {
        var drives = mount.Drives.Where(d => d != MountDrive.Rates).ToList();
        return (drives.Count > 0 ? drives : new List<MountDrive> { MountDrive.Sidereal }).MinBy(d => DriftArcsecPerSec(Path, d, unixSeconds));
    }

    /// <summary>Rates within this fraction of ones refused or not kept to are not tried either.</summary>
    public const double RatesLimitMargin = 0.8;

    /// <summary>
    /// How the mount should be driven through a frame opening at <paramref name="opens"/>: the best of its own drives,
    /// or rates set to the target's motion over the frame when that drive would smear it by more than
    /// <see cref="RatesWorthArcsec"/>, the mount takes rates, and none nearly as fast were refused or not kept to.
    /// </summary>
    public (MountDrive Drive, (double RaDegPerSec, double DecDegPerSec) Rates) Choose(double opens, double exposureSeconds, bool allowRates = true) {
        var seconds = Math.Max(exposureSeconds, 0.0);
        var middle = opens + seconds / 2;
        var best = BestDrive(middle);

        if (!allowRates || !mount.CanSetRates || DriftArcsecPerSec(Path, best, middle) * Math.Max(seconds, 1.0) <= RatesWorthArcsec) {
            return (best, default);
        }

        var rates = MeanMotion(opens, seconds);
        return Costs.RatesLimitDegPerSec is { } limit && OnSky(rates, Path.At(middle).DecDateDeg) >= limit * RatesLimitMargin ? (best, default) : (MountDrive.Rates, rates);
    }

    /// <summary>The target's motion from the shutter opening to its closing (at the moment, for a frame shorter than half a second): right ascension of date and declination, degrees per second.</summary>
    public (double RaDegPerSec, double DecDegPerSec) MeanMotion(double opens, double exposureSeconds) {
        if (exposureSeconds < 0.5) {
            return Path.Motion(opens + exposureSeconds / 2);
        }

        var a = Path.At(opens);
        var b = Path.At(opens + exposureSeconds);
        return (Astro.Wrap180(b.RaDateDeg - a.RaDateDeg) / exposureSeconds, (b.DecDateDeg - a.DecDateDeg) / exposureSeconds);
    }

    /// <summary>How fast rates move a mount across the sky at a declination, degrees per second.</summary>
    public static double OnSky((double RaDegPerSec, double DecDegPerSec) rates, double decDeg) {
        var across = rates.RaDegPerSec * Math.Cos(decDeg * Math.PI / 180.0);
        return Math.Sqrt(across * across + rates.DecDegPerSec * rates.DecDegPerSec);
    }

    /// <summary>
    /// What is left of the target's motion against a mount set to <paramref name="rates"/> as the shutter opens: how
    /// fast it drifts at mid-exposure, and how far it wanders over the frame (the widest the trail is, arcseconds).
    /// </summary>
    public (double DriftArcsecPerSec, double SmearArcsec) Residual((double RaDegPerSec, double DecDegPerSec) rates, double opens, double exposureSeconds) {
        var seconds = Math.Max(exposureSeconds, 0.0);
        var (raRate, decRate) = Path.Motion(opens + seconds / 2);
        var dec = Path.At(opens + seconds / 2).DecDateDeg;
        var drift = OnSky((raRate - rates.RaDegPerSec, decRate - rates.DecDegPerSec), dec) * 3600.0;
        var first = Path.At(opens);
        var cos = Math.Cos(first.DecDateDeg * Math.PI / 180.0);
        // where the target is against the mount, east and north arcseconds, through the frame
        var points = Enumerable.Range(0, 9).Select(i => {
            var t = seconds * i / 8.0;
            var at = Path.At(opens + t);
            return (East: Astro.Wrap180(at.RaDateDeg - first.RaDateDeg - rates.RaDegPerSec * t) * cos * 3600.0, North: (at.DecDateDeg - first.DecDateDeg - rates.DecDegPerSec * t) * 3600.0);
        }).ToList();
        var smear = points.SelectMany(a => points.Select(b => Math.Sqrt((a.East - b.East) * (a.East - b.East) + (a.North - b.North) * (a.North - b.North)))).Max();
        return (drift, smear);
    }

    /// <summary>
    /// The first time from <paramref name="from"/> to <paramref name="until"/> the target stands at least
    /// <paramref name="minAltitudeDeg"/> high, to the second; null when it does not.
    /// </summary>
    public double? RisesAt(double from, double until, double minAltitudeDeg) {
        if (Path.At(from).AltDeg >= minAltitudeDeg) {
            return from;
        }

        const double step = 10.0;

        for (var t = from + step; t <= until + step; t += step) {
            if (Path.At(Math.Min(t, until)).AltDeg >= minAltitudeDeg) {
                var lo = t - step;
                var hi = Math.Min(t, until);

                while (hi - lo > 1.0) {
                    var mid = (lo + hi) / 2;

                    if (Path.At(mid).AltDeg >= minAltitudeDeg) {
                        hi = mid;
                    } else {
                        lo = mid;
                    }
                }

                return hi;
            }
        }

        return null;
    }

    /// <summary>
    /// Make ready for an exposure of <paramref name="exposureSeconds"/> starting about now: re-point when the target
    /// would be off by more than the tolerance at mid-exposure (always, the first time), and put the mount in the drive
    /// for the frame (setting rates again, under rates). Returns what the frame should record. A frame that stays off
    /// after <see cref="MaxRepoints"/> is taken anyway and says how far.
    /// </summary>
    public async Task<FollowedFrame> ReadyAsync(double exposureSeconds, CancellationToken cancellationToken) {
        var repointed = false;
        var off = double.NaN;
        // refused rates once this frame: not tried again for it
        var refused = false;
        SkyPlace middle;
        double opens;

        for (var attempt = 0; ; attempt++) {
            var now = clock();
            opens = now + LeadSeconds;
            var tMid = opens + exposureSeconds / 2;
            middle = Path.At(tMid);
            var reading = mount.Read();

            if (!reading.Connected) {
                throw new InvalidOperationException("mount is not connected");
            }

            if (following && Drive == MountDrive.Rates) {
                Judge(reading, now);
            }

            var (drive, rates) = Choose(opens, exposureSeconds, allowRates: !refused);

            if (following && InDrive(reading) && reading.RightAscensionDeg is { } ra && reading.DeclinationDeg is { } dec) {
                // where the mount will point then, from where it is, in the drive (or at the rates) for this frame
                var (raRate, decRate) = drive == MountDrive.Rates ? rates : (MountDrives.RaRateDegPerSec(drive), 0.0);
                var raThen = Astro.Wrap360(ra + raRate * (tMid - now));
                var decThen = dec + decRate * (tMid - now);
                off = Astro.SeparationDeg(raThen, decThen, middle.RaDateDeg, middle.DecDateDeg) * 3600.0;

                if (off <= ToleranceArcsec) {
                    if (await HoldAsync(drive, rates, middle.DecDateDeg, cancellationToken).ConfigureAwait(false)) {
                        break;
                    }

                    // the rates were refused: what to do instead is chosen again
                    refused = true;
                    continue;
                }
            }

            if (attempt >= MaxRepoints) {
                break;
            }

            if (following && Drive == MountDrive.Rates) {
                // off under rates: judged on what there is before the trail is left for a new one
                Judge(reading, now, minimumSeconds: 1.0);
            }

            await PointAsync(reading, exposureSeconds, cancellationToken).ConfigureAwait(false);
            repointed = true;
        }

        if (Drive == MountDrive.Rates) {
            var (drift, smear) = Residual(Rates, opens, exposureSeconds);
            return new FollowedFrame(Path, middle, off, drift, smear, Drive, repointed) { Rates = Rates };
        }

        var driftOf = DriftArcsecPerSec(Path, Drive, middle.UnixSeconds);
        return new FollowedFrame(Path, middle, off, driftOf, driftOf * exposureSeconds, Drive, repointed);
    }

    /// <summary>
    /// Leave rates, if the mount was set any: it tracks the stars from where it stands. A followed task ends so, or the
    /// mount would wander off along the target's last motion.
    /// </summary>
    public async Task ReleaseAsync(CancellationToken cancellationToken) {
        if (Drive != MountDrive.Rates) {
            return;
        }

        trail = null;
        await mount.SetRatesAsync(0, 0, cancellationToken).ConfigureAwait(false);
        Drive = MountDrive.Sidereal;
        Rates = default;
    }

    private bool InDrive(MountReading reading) => Drive == MountDrive.Stopped ? reading.State == MountState.Stopped : reading.State == MountState.Tracking;

    /// <summary>Keep the mount where it is and put it in <paramref name="drive"/> for the next frame (rates are set every frame); false when it refused the rates.</summary>
    private async Task<bool> HoldAsync(MountDrive drive, (double RaDegPerSec, double DecDegPerSec) rates, double decDeg, CancellationToken cancellationToken) {
        if (drive == MountDrive.Rates) {
            if (!await TrySetRatesAsync(rates, decDeg, cancellationToken).ConfigureAwait(false)) {
                return false;
            }
        } else if (drive != Drive) {
            trail = null;
            await mount.SetDriveAsync(drive, cancellationToken).ConfigureAwait(false);
        }

        Drive = drive;
        Rates = drive == MountDrive.Rates ? rates : default;
        return true;
    }

    private async Task<bool> TrySetRatesAsync((double RaDegPerSec, double DecDegPerSec) rates, double decDeg, CancellationToken cancellationToken) {
        try {
            await mount.SetRatesAsync(rates.RaDegPerSec, rates.DecDegPerSec, cancellationToken).ConfigureAwait(false);
        } catch (Exception e) when (e is not OperationCanceledException) {
            trail = null;
            Costs.RatesFailed(OnSky(rates, decDeg), $"the mount refused rates of {MountDrives.DescribeRates(rates.RaDegPerSec, rates.DecDegPerSec)}: {e.Message}");
            return false;
        }

        var t = clock();

        if (trail is { } was) {
            // on from where the rates before should have taken it
            var (raThen, decThen) = was.Expected(t);
            trail = was with { At = t, RaDeg = raThen, DecDeg = decThen, RaRate = rates.RaDegPerSec, DecRate = rates.DecDegPerSec };
        } else {
            // from where it stood as they took
            var after = mount.Read();
            trail = after.RightAscensionDeg is { } ra && after.DeclinationDeg is { } dec ? RatesTrail.From(t, ra, dec, rates.RaDegPerSec, rates.DecDegPerSec) : null;
        }

        return true;
    }

    /// <summary>
    /// Did the mount move at the rates it was set? Judged once they have run long enough; one that strayed further than
    /// the slack allows has its rates (and any as fast) given up, with what it did said.
    /// </summary>
    private void Judge(MountReading reading, double now, double? minimumSeconds = null) {
        if (trail is not { } t || reading.State != MountState.Tracking || reading.RightAscensionDeg is not { } ra || reading.DeclinationDeg is not { } dec) {
            return;
        }

        var elapsed = now - t.SinceAt;

        if (elapsed < (minimumSeconds ?? RatesJudgedAfterSeconds)) {
            return;
        }

        var (expectedRa, expectedDec) = t.Expected(now);
        var stray = Astro.SeparationDeg(ra, dec, expectedRa, expectedDec) * 3600.0;
        var asked = Astro.SeparationDeg(t.SinceRaDeg, t.SinceDecDeg, expectedRa, expectedDec) * 3600.0;
        var stale = OnSky((t.RaRate, t.DecRate), dec) * 3600.0 * RatesSlackSeconds;

        if (stray <= RatesSlackArcsec + stale + RatesSlackFraction * asked) {
            // judged from here on
            trail = RatesTrail.From(now, ra, dec, t.RaRate, t.DecRate);
            return;
        }

        trail = null;
        var askedRates = (Astro.Wrap180(expectedRa - t.SinceRaDeg) / elapsed, (expectedDec - t.SinceDecDeg) / elapsed);
        var moved = MountDrives.DescribeRates(Astro.Wrap180(ra - t.SinceRaDeg) / elapsed, (dec - t.SinceDecDeg) / elapsed);
        Costs.RatesFailed(OnSky(askedRates, t.SinceDecDeg), $"the mount did not keep to the rates it was set: asked {MountDrives.DescribeRates(askedRates.Item1, askedRates.Item2)}, it moved {moved} over {elapsed:0} s");
        // where it is now is no longer where the follower thinks: point again
        following = false;
    }

    private async Task PointAsync(MountReading reading, double exposureSeconds, CancellationToken cancellationToken) {
        var start = clock();
        var now = Path.At(start);
        var distance = reading.RightAscensionDeg is { } ra && reading.DeclinationDeg is { } dec ? Astro.SeparationDeg(ra, dec, now.RaDateDeg, now.DecDateDeg) : 90.0;
        // when the drive will be set: the slew, then its settling, as learned
        var driveAt = start + Costs.SecondsFor(distance);
        var opens = driveAt + LeadSeconds;
        var tMid = opens + exposureSeconds / 2;
        var (drive, rates) = Choose(opens, exposureSeconds);
        var then = Path.At(tMid);
        // the mount tracks the stars until the drive is set, then its pointing runs at the drive's rate (or the rates set)
        var (raRate, decRate) = drive == MountDrive.Rates ? rates : (MountDrives.RaRateDegPerSec(drive), 0.0);
        var aimRa = Astro.Wrap360(then.RaDateDeg - raRate * (tMid - driveAt));
        var aimDec = Math.Clamp(then.DecDateDeg - decRate * (tMid - driveAt), -90.0, 90.0);
        trail = null;
        await Pilot.SlewAsync(mount, Aim.OfDate(aimRa, aimDec, SlewBy.Follow) with { TaskId = TaskId, Target = Path.Describe, ThenDrive = drive }, cancellationToken).ConfigureAwait(false);
        // the drive takes as it is asked for; a host may take a while longer to say so (N.I.N.A.: a polling interval)
        var took = clock() - start;

        if (drive == MountDrive.Rates && !await TrySetRatesAsync(rates, then.DecDateDeg, cancellationToken).ConfigureAwait(false)) {
            // refused: aimed for rates, so likely off; the next look says
            drive = BestDrive(tMid);
            rates = default;
            await mount.SetDriveAsync(drive, cancellationToken).ConfigureAwait(false);
        } else if (drive != MountDrive.Rates) {
            await mount.SetDriveAsync(drive, cancellationToken).ConfigureAwait(false);
        }

        Costs.Learn(distance, took);
        Drive = drive;
        Rates = rates;
        following = true;
        Repoints++;
    }
}

/// <summary>
/// What re-pointing a mount is learned to cost, kept for the mount across the targets it follows: how long it takes to
/// settle after a slew, and how fast it slews. Each starts as a guess and is measured by the follower's own slews (a
/// short one teaches settling, a long one speed); only a measured one is told to the service. Kept with them: the
/// rates the mount refused or did not keep to.
/// </summary>
public sealed class SlewCosts {
    private readonly object gate = new();
    private double settleSeconds = 5.0;
    private double slewDegPerSec = 2.0;
    private bool settleMeasured;
    private bool slewMeasured;
    private double? ratesLimit;
    private string? ratesFailure;

    /// <summary>Rates at least this fast across the sky (degrees per second) were refused or not kept to, and are not set again; null while none were.</summary>
    public double? RatesLimitDegPerSec { get { lock (gate) return ratesLimit; } }

    /// <summary>What went wrong with rates last, for people; null while nothing has.</summary>
    public string? RatesFailure { get { lock (gate) return ratesFailure; } }

    /// <summary>Rates <paramref name="onSkyDegPerSec"/> fast were refused or not kept to: none as fast are set again.</summary>
    public void RatesFailed(double onSkyDegPerSec, string why) {
        lock (gate) {
            ratesLimit = Math.Min(ratesLimit ?? double.PositiveInfinity, Math.Max(onSkyDegPerSec, 0.0));
            ratesFailure = why;
        }
    }

    public double SettleSeconds { get { lock (gate) return settleSeconds; } }

    public double SlewDegPerSec { get { lock (gate) return slewDegPerSec; } }

    /// <summary>The settling time, once a slew has measured it; null while it is the first guess.</summary>
    public double? MeasuredSettleSeconds { get { lock (gate) return settleMeasured ? settleSeconds : null; } }

    /// <summary>The slewing speed, once a slew has measured it; null while it is the first guess.</summary>
    public double? MeasuredSlewDegPerSec { get { lock (gate) return slewMeasured ? slewDegPerSec : null; } }

    /// <summary>Seconds from starting a slew of <paramref name="distanceDeg"/> to the mount being settled, as learned.</summary>
    public double SecondsFor(double distanceDeg) {
        lock (gate) return settleSeconds + distanceDeg / slewDegPerSec;
    }

    /// <summary>A slew of <paramref name="distanceDeg"/> took <paramref name="tookSeconds"/> until the mount was settled.</summary>
    public void Learn(double distanceDeg, double tookSeconds) {
        lock (gate) {
            if (distanceDeg < 1.0) {
                settleSeconds = Math.Clamp(tookSeconds - distanceDeg / slewDegPerSec, 0.2, 120.0);
                settleMeasured = true;
            } else {
                slewDegPerSec = Math.Clamp(distanceDeg / Math.Max(tookSeconds - settleSeconds, 1.0), 0.2, 20.0);
                slewMeasured = true;
            }
        }
    }

    public override string ToString() {
        lock (gate) return $"settle {settleSeconds:0.0} s{(settleMeasured ? "" : " (guessed)")}, slew {slewDegPerSec:0.00}°/s{(slewMeasured ? "" : " (guessed)")}";
    }
}
