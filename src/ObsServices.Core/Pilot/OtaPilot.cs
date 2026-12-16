using System.Security.Cryptography;
using ObsServices.Core.Devices;
using ObsServices.Core.Protocol;

namespace ObsServices.Core.Pilot;

/// <summary>A slew to make, and what the journal should say of it.</summary>
/// <param name="Frame">A <see cref="SkyFrame"/> word: J2000, or of date (a place computed for the moment, a satellite's).</param>
/// <param name="By">A <see cref="SlewBy"/> word.</param>
public sealed record Aim(double RaDeg, double DecDeg, string Frame, string By) {
    public string? TaskId { get; init; }

    public string? Target { get; init; }

    /// <summary>The drive the mount will be put in once there, when the one asking will set one.</summary>
    public MountDrive? ThenDrive { get; init; }

    public static Aim J2000(double raDeg, double decDeg, string by) => new(raDeg, decDeg, SkyFrame.J2000, by);

    public static Aim OfDate(double raDeg, double decDeg, string by) => new(raDeg, decDeg, SkyFrame.OfDate, by);
}

/// <summary>A slew the host made on its own, heard of once it settled: where to, and where from when the host says (J2000).</summary>
public sealed record HostSlew(double ToRaJ2000Deg, double ToDecJ2000Deg, double? FromRaJ2000Deg = null, double? FromDecJ2000Deg = null);

/// <summary>
/// <para>
/// <b>OTA_pilot</b>: everything about putting the telescope where it is wanted. Every slew the agent makes goes
/// through it, and it hears of the host's own and of every frame, so that what the mount was asked, what it said and
/// (from frames solved after) where it really pointed are kept together in the <see cref="PointingJournal"/>.
/// </para>
/// <para>
/// For now it only slews as asked and keeps the record; the plan (docs/PLAN.md, "OTA_pilot") is for it to aim by what
/// it learns, measure where a slew landed, and correct.
/// </para>
/// <para>One pilot for the machine, kept across agents: the mount and its history do not change when the agent reconnects.</para>
/// </summary>
public sealed class OtaPilot {
    /// <summary>Slews remembered for frames to be matched to (a frame may be heard of after the next slew has begun).</summary>
    public const int SlewsKept = 16;

    private readonly object gate = new();
    private readonly Func<double> clock;
    private readonly LinkedList<SlewEntry> slews = new();

    /// <param name="journal">Where the record is kept; null keeps none (the slews are still made and remembered).</param>
    /// <param name="clock">Unix seconds now; the wall clock unless a test says otherwise.</param>
    public OtaPilot(PointingJournal? journal = null, Func<double>? clock = null) {
        Journal = journal;
        this.clock = clock ?? Timestamp.Now;
    }

    public PointingJournal? Journal { get; }

    /// <summary>The last slew heard of, settled or not.</summary>
    public SlewEntry? LastSlew {
        get {
            lock (gate) return slews.Last?.Value;
        }
    }

    /// <summary>
    /// Slew <paramref name="mount"/> as <paramref name="aim"/> says and return once it has settled, keeping what came of
    /// it; a slew that fails or is cancelled is kept too, and its exception thrown on.
    /// </summary>
    public async Task<SlewEntry> SlewAsync(IMountDevice mount, Aim aim, CancellationToken cancellationToken) {
        var before = ReadOf(mount);
        var started = clock();

        try {
            if (aim.Frame == SkyFrame.OfDate) {
                await mount.SlewOfDateAsync(aim.RaDeg, aim.DecDeg, cancellationToken).ConfigureAwait(false);
            } else {
                await mount.SlewAsync(aim.RaDeg, aim.DecDeg, cancellationToken).ConfigureAwait(false);
            }
        } catch (Exception e) {
            Keep(Slewed(mount, aim, before, started, e is OperationCanceledException ? "cancelled" : e.Message));
            throw;
        }

        return Keep(Slewed(mount, aim, before, started, null));
    }

    /// <summary>The host moved <paramref name="mount"/> on its own (N.I.N.A.'s centring, its sequencer, a person): keep it.</summary>
    public SlewEntry HostSlewed(IMountDevice mount, HostSlew slew) {
        SkyPoint? from = slew.FromRaJ2000Deg is { } fr && slew.FromDecJ2000Deg is { } fd ? new SkyPoint(fr, fd) : null;
        return Keep(new SlewEntry {
            At = clock(),
            Id = NewId(),
            By = SlewBy.Host,
            Asked = new SkyPoint(slew.ToRaJ2000Deg, slew.ToDecJ2000Deg),
            AskedFrame = SkyFrame.J2000,
            From = from,
            DistanceDeg = from == null ? null : Astro.SeparationDeg(from.RaDeg, from.DecDeg, slew.ToRaJ2000Deg, slew.ToDecJ2000Deg),
            After = ReadOf(mount),
        });
    }

    /// <summary>
    /// A frame was taken and described: keep it with the slew that had settled when its shutter opened. Calibration
    /// frames (bias, dark, flat) point nowhere and are passed over.
    /// </summary>
    public FrameEntry? Frame(ImageCaptured frame) {
        if (frame.Kind is ImageKind.Bias or ImageKind.Dark or ImageKind.Flat) {
            return null;
        }

        SlewEntry? slew;

        lock (gate) {
            slew = slews.Reverse().FirstOrDefault(s => s.At <= frame.CapturedAt);
        }

        var entry = new FrameEntry {
            At = frame.CapturedAt,
            Hash = frame.Hash,
            ImageKind = frame.Kind,
            ExposureS = frame.ExposureS,
            TaskId = frame.TaskId,
            FrameIndex = frame.FrameIndex,
            Filter = frame.Filter,
            SlewId = slew?.Id,
            SinceSlewS = slew == null ? null : Math.Round(frame.CapturedAt - slew.At, 3),
            Header = PointingJournal.Pick(frame.Header),
        };
        Journal?.Write(entry);
        return entry;
    }

    private SlewEntry Slewed(IMountDevice mount, Aim aim, MountReading? before, double started, string? error) {
        // from where the mount said it stood, in the frame the place was asked in
        var (ra, dec) = aim.Frame == SkyFrame.OfDate ? (before?.RightAscensionDeg, before?.DeclinationDeg) : (before?.RightAscensionJ2000Deg, before?.DeclinationJ2000Deg);
        double? distance = ra is { } r && dec is { } d ? Astro.SeparationDeg(r, d, aim.RaDeg, aim.DecDeg) : null;

        return new SlewEntry {
            At = clock(),
            Id = NewId(),
            By = aim.By,
            TaskId = aim.TaskId,
            Target = aim.Target,
            Asked = new SkyPoint(aim.RaDeg, aim.DecDeg),
            AskedFrame = aim.Frame,
            ThenDrive = aim.ThenDrive,
            StartedAt = started,
            DistanceDeg = distance,
            Before = before,
            After = ReadOf(mount),
            Error = error,
        };
    }

    private SlewEntry Keep(SlewEntry entry) {
        lock (gate) {
            slews.AddLast(entry);

            while (slews.Count > SlewsKept) {
                slews.RemoveFirst();
            }
        }

        Journal?.Write(entry);
        return entry;
    }

    /// <summary>What the mount says now; null when it cannot say (the record is kept without it).</summary>
    private static MountReading? ReadOf(IMountDevice mount) {
        try {
            var reading = mount.Read();
            return reading.Connected ? reading : null;
        } catch (Exception) {
            return null;
        }
    }

    private static string NewId() => Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
}
