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
/// Keeps a mount on a target that moves against the stars. It does not know what kind of target it has: it measures
/// how fast the target moves under each drive the mount offers and puts the mount in the one it moves least under
/// (stopped, for a geostationary satellite; sidereal, for a planet). Before each exposure it predicts where the mount
/// and the target will be at mid-exposure and re-points when they would be further apart than the tolerance. A slew
/// leaves the mount tracking the stars until the drive is set, so a re-point aims ahead by what the follower has
/// learned re-pointing costs this mount. What the drive cannot remove (the drift) smears the frame, and is reported.
/// </summary>
public sealed class Follower {
    private readonly IMountDevice mount;
    private readonly Func<double> clock;
    private bool following;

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

    /// <summary>The drive of the mount's the target drifts least under.</summary>
    public MountDrive BestDrive(double unixSeconds) {
        var drives = mount.Drives.Count > 0 ? mount.Drives : new[] { MountDrive.Sidereal };
        return drives.MinBy(d => DriftArcsecPerSec(Path, d, unixSeconds));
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
    /// would be off by more than the tolerance at mid-exposure (always, the first time). Returns what the frame
    /// should record. A frame that stays off after <see cref="MaxRepoints"/> is taken anyway and says how far.
    /// </summary>
    public async Task<FollowedFrame> ReadyAsync(double exposureSeconds, CancellationToken cancellationToken) {
        var repointed = false;
        var off = double.NaN;
        SkyPlace middle;

        for (var attempt = 0; ; attempt++) {
            var now = clock();
            var tMid = now + LeadSeconds + exposureSeconds / 2;
            middle = Path.At(tMid);
            var reading = mount.Read();

            if (!reading.Connected) {
                throw new InvalidOperationException("mount is not connected");
            }

            if (following && InDrive(reading) && reading.RightAscensionDeg is { } ra && reading.DeclinationDeg is { } dec) {
                // where the mount will point then, holding its drive
                var raThen = Astro.Wrap360(ra + MountDrives.RaRateDegPerSec(Drive) * (tMid - now));
                off = Astro.SeparationDeg(raThen, dec, middle.RaDateDeg, middle.DecDateDeg) * 3600.0;

                if (off <= ToleranceArcsec) {
                    break;
                }
            }

            if (attempt >= MaxRepoints) {
                break;
            }

            await PointAsync(reading, exposureSeconds, cancellationToken).ConfigureAwait(false);
            repointed = true;
        }

        var drift = DriftArcsecPerSec(Path, Drive, middle.UnixSeconds);
        return new FollowedFrame(Path, middle, off, drift, drift * exposureSeconds, Drive, repointed);
    }

    private bool InDrive(MountReading reading) => Drive == MountDrive.Stopped ? reading.State == MountState.Stopped : reading.State == MountState.Tracking;

    private async Task PointAsync(MountReading reading, double exposureSeconds, CancellationToken cancellationToken) {
        var start = clock();
        var drive = BestDrive(start + LeadSeconds + exposureSeconds / 2);
        var now = Path.At(start);
        var distance = reading.RightAscensionDeg is { } ra && reading.DeclinationDeg is { } dec ? Astro.SeparationDeg(ra, dec, now.RaDateDeg, now.DecDateDeg) : 90.0;
        // when the drive will be set: the slew, then its settling, as learned
        var driveAt = start + Costs.SecondsFor(distance);
        var tMid = driveAt + LeadSeconds + exposureSeconds / 2;
        var then = Path.At(tMid);
        // the mount tracks the stars until the drive is set, then its pointing runs at the drive's rate
        var aimRa = Astro.Wrap360(then.RaDateDeg - MountDrives.RaRateDegPerSec(drive) * (tMid - driveAt));
        await Pilot.SlewAsync(mount, Aim.OfDate(aimRa, then.DecDateDeg, SlewBy.Follow) with { TaskId = TaskId, Target = Path.Describe, ThenDrive = drive }, cancellationToken).ConfigureAwait(false);
        // the drive takes as it is asked for; a host may take a while longer to say so (N.I.N.A.: a polling interval)
        var took = clock() - start;
        await mount.SetDriveAsync(drive, cancellationToken).ConfigureAwait(false);
        Costs.Learn(distance, took);
        Drive = drive;
        following = true;
        Repoints++;
    }
}

/// <summary>
/// What re-pointing a mount is learned to cost, kept for the mount across the targets it follows: how long it takes to
/// settle after a slew, and how fast it slews. Each starts as a guess and is measured by the follower's own slews (a
/// short one teaches settling, a long one speed); only a measured one is told to the service.
/// </summary>
public sealed class SlewCosts {
    private readonly object gate = new();
    private double settleSeconds = 5.0;
    private double slewDegPerSec = 2.0;
    private bool settleMeasured;
    private bool slewMeasured;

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
