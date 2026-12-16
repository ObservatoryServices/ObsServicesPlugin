using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using ObsServices.Core.Devices;
using ObsServices.Core.Protocol;

namespace ObsServices.Core.Pilot;

/// <summary>A place on the sky, degrees.</summary>
public sealed record SkyPoint(double RaDeg, double DecDeg);

/// <summary>Who moved the mount, as the pointing journal says it.</summary>
public static class SlewBy {
    /// <summary>The agent, to a task's target.</summary>
    public const string Task = "task";

    /// <summary>The agent, on a person's or the service's <c>ra_deg</c>/<c>dec_deg</c>.</summary>
    public const string GoTo = "goto";

    /// <summary>The follower, onto a target that moves against the stars.</summary>
    public const string Follow = "follow";

    /// <summary>The host on its own: N.I.N.A.'s centring, its sequencer, a person at its screen.</summary>
    public const string Host = "host";
}

/// <summary>The frame a slew's place was given in.</summary>
public static class SkyFrame {
    public const string J2000 = "j2000";

    /// <summary>True equator and equinox of date (as <see cref="MountReading.RightAscensionDeg"/>).</summary>
    public const string OfDate = "date";
}

/// <summary>
/// One line of the pointing journal. A line names its kind first (<c>"kind":"slew"</c>); kinds and fields are only
/// ever added, so a reader skips a kind it does not know and a field it does not know.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(SlewEntry), "slew")]
[JsonDerivedType(typeof(FrameEntry), "frame")]
public abstract record PointingEntry {
    /// <summary>When, unix seconds: a slew's settling (or failing), a frame's shutter opening.</summary>
    public double At { get; init; }
}

/// <summary>
/// The mount was moved. What was asked and what the mount said before and after; the mount's say is its own model's
/// belief, so where it really pointed comes from a measurement (a solved frame after it, joined by <see cref="FrameEntry.SlewId"/>).
/// </summary>
public sealed record SlewEntry : PointingEntry {
    /// <summary>The slew's own name, for frames to point back to.</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>Who moved it: a <see cref="SlewBy"/> word.</summary>
    public string By { get; init; } = SlewBy.Host;

    public string? TaskId { get; init; }

    /// <summary>What it was moved onto, as the one who asked named it.</summary>
    public string? Target { get; init; }

    /// <summary>The place asked for.</summary>
    public SkyPoint? Asked { get; init; }

    /// <summary>The frame <see cref="Asked"/> is in: a <see cref="SkyFrame"/> word.</summary>
    public string? AskedFrame { get; init; }

    /// <summary>The drive it was to be put in once there (a follower's), when not the stars'.</summary>
    public MountDrive? ThenDrive { get; init; }

    /// <summary>Where the slew began, J2000, when only that is known (a host's slew: N.I.N.A. says no more).</summary>
    public SkyPoint? From { get; init; }

    /// <summary>When it was asked for, unix seconds; null for a host's slew, which is heard of once it has settled.</summary>
    public double? StartedAt { get; init; }

    /// <summary>How far it was from where the mount said it stood to the place asked, degrees.</summary>
    public double? DistanceDeg { get; init; }

    /// <summary>What the mount said just before; null for a host's slew.</summary>
    public MountReading? Before { get; init; }

    /// <summary>What the mount said once settled.</summary>
    public MountReading? After { get; init; }

    /// <summary>Why it did not get there: the error, or <c>cancelled</c>; null for a slew that settled.</summary>
    public string? Error { get; init; }
}

/// <summary>
/// A frame was taken. Its pixel hash is the service's name for it, so the service's solve of it joins here; the
/// header cards that say where the mount and target were and what state the optics were in come along.
/// </summary>
public sealed record FrameEntry : PointingEntry {
    /// <summary>The pixel hash the service knows the frame by.</summary>
    public string Hash { get; init; } = string.Empty;

    public ImageKind ImageKind { get; init; }

    public double ExposureS { get; init; }

    public string? TaskId { get; init; }

    public int? FrameIndex { get; init; }

    public string? Filter { get; init; }

    /// <summary>The last slew that had settled when the shutter opened.</summary>
    public string? SlewId { get; init; }

    /// <summary>Seconds from that slew settling to the shutter opening.</summary>
    public double? SinceSlewS { get; init; }

    /// <summary>The frame's header cards that bear on pointing (<see cref="PointingJournal.HeaderKeys"/>), as the host wrote them.</summary>
    public JsonObject? Header { get; init; }
}

/// <summary>
/// <para>
/// <b>Every slew and every frame, on disk</b>: the record OTA_pilot learns this mount from. A line of JSON for each, in
/// a file for each night (<c>pointing-2026-12-15.jsonl</c> holds the night that began on the evening of the 15th, local
/// time: noon to noon), appended as they happen and never rewritten, so anything may read the files at any time.
/// </para>
/// <para>
/// It is the hardware's record, not a service's: one for the machine, kept whether or not the agent is connected, and
/// never sent anywhere. Nothing in it is needed to observe; a journal that cannot write says so (<see cref="Failed"/>)
/// and the slews and frames go on.
/// </para>
/// </summary>
public sealed class PointingJournal {
    /// <summary>The header cards kept with a frame: the mount's and target's places, the pose, the optics, the site, and a solve when the host made one.</summary>
    public static readonly IReadOnlyList<string> HeaderKeys = new[] {
        "DATE-OBS", "DATE-AVG", "EXPTIME", "EXPOSURE",
        "OBJECT", "RA", "DEC", "OBJCTRA", "OBJCTDEC", "EQUINOX",
        "PIERSIDE", "CENTALT", "CENTAZ", "OBJCTALT", "OBJCTAZ", "AIRMASS",
        "FOCALLEN", "FOCRATIO", "XPIXSZ", "YPIXSZ", "XBINNING", "YBINNING", "NAXIS1", "NAXIS2",
        "FOCPOS", "FOCUSPOS", "FOCTEMP", "FOCUSTEM", "AMBTEMP", "PRESSURE", "HUMIDITY",
        "ROTATANG", "OBJCTROT", "TELESCOP", "INSTRUME",
        "SITELAT", "SITELONG", "SITEELEV",
        "CTYPE1", "CTYPE2", "CRVAL1", "CRVAL2", "CRPIX1", "CRPIX2", "CD1_1", "CD1_2", "CD2_1", "CD2_2", "CDELT1", "CDELT2", "CROTA2",
        // a followed target's (FollowedFrame.Cards)
        "NORADID", "TLEEPOCH", "TGTTIME", "TGTALT", "TGTAZ", "TGTRANGE", "TGTLIT", "MNTDRIVE", "RATERA", "RATEDEC", "DRIFT", "SMEAR", "AIMOFF",
    };

    public static readonly JsonSerializerOptions Json = new() {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false);
    private readonly object gate = new();
    private readonly TimeZoneInfo zone;
    private string? lastError;

    /// <param name="directory">Where the night files are; made when the first line is written.</param>
    /// <param name="zone">Whose noon divides one night from the next; the machine's own unless a test says otherwise.</param>
    public PointingJournal(string directory, TimeZoneInfo? zone = null) {
        Directory = directory;
        this.zone = zone ?? TimeZoneInfo.Local;
    }

    public string Directory { get; }

    /// <summary>Why the last line could not be written; null once one has been.</summary>
    public string? LastError { get { lock (gate) return lastError; } }

    /// <summary>A line could not be written, said once until one is (a disk that stays full is not said of every slew).</summary>
    public event Action<string>? Failed;

    /// <summary>The night <paramref name="unixSeconds"/> belongs to, as its evening's date: <c>2026-12-15</c> runs from noon on the 15th to noon on the 16th.</summary>
    public string NightOf(double unixSeconds) {
        var local = TimeZoneInfo.ConvertTime(DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Floor(unixSeconds * 1000)), zone);
        return local.AddHours(-12).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    }

    /// <summary>The file of the night <paramref name="unixSeconds"/> belongs to.</summary>
    public string PathOf(double unixSeconds) => Path.Combine(Directory, $"pointing-{NightOf(unixSeconds)}.jsonl");

    /// <summary>Append a line for <paramref name="entry"/> to its night's file. Never throws: see <see cref="Failed"/>.</summary>
    public bool Write(PointingEntry entry) {
        string? said = null;
        bool written;

        lock (gate) {
            try {
                var line = JsonSerializer.Serialize(entry, Json);
                System.IO.Directory.CreateDirectory(Directory);
                File.AppendAllText(PathOf(entry.At), line + "\n", Utf8);
                lastError = null;
                written = true;
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or JsonException or ArgumentException) {
                if (lastError != e.Message) {
                    said = e.Message;
                }

                lastError = e.Message;
                written = false;
            }
        }

        if (said != null) {
            Failed?.Invoke($"the pointing journal in {Directory} cannot be written: {said}");
        }

        return written;
    }

    /// <summary>Every entry of every night, oldest night first, each night's in the order written.</summary>
    public IEnumerable<PointingEntry> Read() {
        if (!System.IO.Directory.Exists(Directory)) {
            return Array.Empty<PointingEntry>();
        }

        return System.IO.Directory.GetFiles(Directory, "pointing-*.jsonl").OrderBy(p => p, StringComparer.Ordinal).SelectMany(ReadFile);
    }

    /// <summary>The entries of one file; a line that is not one (cut short, or of a kind this reader does not know) is passed over.</summary>
    public static IEnumerable<PointingEntry> ReadFile(string path) {
        foreach (var line in File.ReadLines(path, Utf8)) {
            if (string.IsNullOrWhiteSpace(line)) {
                continue;
            }

            PointingEntry? entry;

            try {
                entry = JsonSerializer.Deserialize<PointingEntry>(line, Json);
            } catch (Exception e) when (e is JsonException or NotSupportedException) {
                continue;
            }

            if (entry != null) {
                yield return entry;
            }
        }
    }

    /// <summary>The cards of <paramref name="header"/> named in <see cref="HeaderKeys"/>; null when it has none of them.</summary>
    public static JsonObject? Pick(JsonObject? header) {
        if (header == null) {
            return null;
        }

        var picked = new JsonObject();

        foreach (var key in HeaderKeys) {
            if (header.TryGetPropertyValue(key, out var value)) {
                picked[key] = value?.DeepClone();
            }
        }

        return picked.Count > 0 ? picked : null;
    }
}
