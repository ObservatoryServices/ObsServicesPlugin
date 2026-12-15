using System.Security.Cryptography;
using System.Text;

namespace ObsServices.Core;

/// <summary>
/// Property names shared with the service, and the addressing helpers. Telemetry is addressed to a
/// property of an entity; the flat form <c>"{entityId}.{property}"</c> is what graphs, history
/// queries and CSV exports use. The manifest an agent receives in <c>welcome</c> is the source of
/// truth for a given site; these are the names the service's virtual agent publishes and the UI reads.
/// Units are degrees, millimetres and seconds.
/// </summary>
public static class Channels {
    // ---- mounts (plus the joint properties: ra/dec or azimuth/elevation) -----------------------

    /// <summary><c>parked</c> | <c>slewing</c> | <c>tracking</c> | <c>stopped</c>.</summary>
    public const string MountMode = "mode";

    /// <summary>Sky right ascension the mount is on, degrees. Informational: the <c>ra</c> joint is the hour angle.</summary>
    public const string MountRaDeg = "ra_deg";

    /// <summary>Sky declination the mount is on, degrees. The <c>dec</c> joint is the axis angle, which is past ±90° on a flipped German equatorial.</summary>
    public const string MountDecDeg = "dec_deg";

    /// <summary>German equatorials: <c>east</c> (normal pose, dec axis within ±90°) | <c>west</c> (flipped, both axes through 180°).</summary>
    public const string MountPierSide = "pier_side";

    public const string PierEast = "east";
    public const string PierWest = "west";

    /// <summary>Where the mount is aimed, altitude (used for the reticle when no optics are declared).</summary>
    public const string MountTargetAltDeg = "target_alt_deg";

    public const string MountTargetAzDeg = "target_az_deg";

    public const string MountModeParked = "parked";
    public const string MountModeSlewing = "slewing";
    public const string MountModeTracking = "tracking";
    public const string MountModeStopped = "stopped";

    // ---- what a mount can do (telescope_protocol::mount): on the mount's entity, which is its instrument's ----------
    // Declared as the values of drives and follow, the way a camera declares its binning modes; the numbers are
    // reported like any value. What is not said is not known: the service assumes nothing, and refuses nothing by these.

    /// <summary>The rate it is tracking at; its declared values are the rates it can (<see cref="MountDriveWords"/>).</summary>
    public const string MountDrives = "drives";

    /// <summary>How it follows a target that moves; its declared values are the ways it can (<see cref="MountFollowWays"/>).</summary>
    public const string MountFollow = "follow";

    /// <summary>The fastest a target may cross the sky (degrees a second, in altitude and azimuth) and still be followed without trailing; 0: it can only point again.</summary>
    public const string MountFollowMaxRate = "follow_max_rate_deg_s";

    /// <summary>How fast it slews, degrees a second, as measured.</summary>
    public const string MountSlewRate = "slew_rate_deg_s";

    /// <summary>How long it takes to settle after a slew, seconds, as measured.</summary>
    public const string MountSettle = "settle_s";

    /// <summary>A value of <see cref="MountDrives"/>: any right ascension and declination rate asked.</summary>
    public const string DriveRates = "rates";

    /// <summary>The values <see cref="MountDrives"/> may have, in the protocol's order.</summary>
    public static readonly string[] MountDriveWords = { "sidereal", "lunar", "solar", "king", MountModeStopped, DriveRates };

    /// <summary>A way to follow: stop the mount and point it again before each frame.</summary>
    public const string FollowRepoint = "repoint";

    /// <summary>A way to follow: drive the axes at the target's rates.</summary>
    public const string FollowRates = "rates";

    /// <summary>A way to follow: the mount's own satellite tracking.</summary>
    public const string FollowNative = "native";

    /// <summary>The values <see cref="MountFollow"/> may have.</summary>
    public static readonly string[] MountFollowWays = { FollowRepoint, FollowRates, FollowNative };

    // ---- cameras -------------------------------------------------------------------------------

    /// <summary><c>idle</c> | <c>exposing &lt;filter&gt;</c> | <c>reading out</c>.</summary>
    public const string CameraState = "state";

    /// <summary>Length of the exposure in progress, seconds (0 when idle).</summary>
    public const string CameraExposureS = "exposure_s";

    public const string CameraExposureRemainingS = "exposure_remaining_s";

    public const string CameraTemperatureC = "temperature_c";

    /// <summary>
    /// What a camera's cooler is doing: <c>off</c> | <c>on</c> | <c>warming</c>; set to say what it should do
    /// (<c>warming</c> brings the sensor gently back to the air's temperature, after which it is <c>off</c>).
    /// Mirrors <c>telescope_protocol::camera</c>.
    /// </summary>
    public const string CameraCooler = "cooler";

    public const string CoolerOff = "off";
    public const string CoolerOn = "on";
    public const string CoolerWarming = "warming";

    public static readonly string[] CoolerStates = { CoolerOff, CoolerOn, CoolerWarming };

    /// <summary>The temperature the cooler is asked to hold; set to change it. <see cref="CameraTemperatureC"/> is what the sensor measures and is never set.</summary>
    public const string CameraCoolerSetpointC = "cooler_setpoint_c";

    /// <summary>How hard the cooler is working, 0 to 100.</summary>
    public const string CameraCoolerPowerPct = "cooler_power_pct";

    public const string CameraStateIdle = "idle";
    public const string CameraStateReadingOut = "reading out";

    public static string CameraStateExposing(string filter) => $"exposing {filter}";

    /// <summary>The binning mode the sensor reads out in, <c>2x2</c>; the property's values are the modes the camera has (v9).</summary>
    public const string CameraBinning = "binning";

    /// <summary>The part of the sensor read out: <c>full</c>, or <c>x,y,width,height</c> in the sensor's own pixels (v9).</summary>
    public const string CameraRoi = "roi";

    public const string RoiFull = "full";

    /// <summary>Among the <c>roi</c> property's values: the camera reads out any part asked for.</summary>
    public const string RoiFree = "free";

    /// <summary>The coarsest binning an exposure may ask for.</summary>
    public const int MaxBinning = 16;

    /// <summary>The mode as a camera's <c>binning</c> property writes it: <c>2x2</c>.</summary>
    public static string BinningMode(int x, int y) => $"{x}x{y}";

    public static string BinningMode(int n) => BinningMode(n, n);

    /// <summary>The square mode a <c>binning</c> value names (<c>2x2</c>, <c>2×2</c>, <c>2</c> → 2); null when not square or not a mode.</summary>
    public static int? BinningOf(string? mode) {
        if (string.IsNullOrWhiteSpace(mode)) {
            return null;
        }

        var m = mode.Trim().ToLowerInvariant().Replace('×', 'x');
        var cut = m.IndexOf('x');
        var a = cut < 0 ? m : m[..cut];
        var b = cut < 0 ? m : m[(cut + 1)..];

        if (!int.TryParse(a.Trim(), out var ax) || !int.TryParse(b.Trim(), out var by)) {
            return null;
        }

        return ax == by && ax >= 1 && ax <= MaxBinning ? ax : null;
    }

    // ---- power switches (v11) --------------------------------------------------------------------

    /// <summary>What an outlet is reported as and set to. Mirrors <c>telescope_protocol::power</c>.</summary>
    public const string PowerOn = "on";

    public const string PowerOff = "off";

    /// <summary>Only ever asked for: off, a wait, and on again. Answered <c>accepted</c>, then <c>done</c> once it is on.</summary>
    public const string PowerCycle = "cycle";

    /// <summary>The property of a power switch that is its outlet <paramref name="n"/> (from 1): <c>outlet_3</c>.</summary>
    public static string PowerOutlet(int n) => $"outlet_{n}";

    /// <summary>Which outlet a property is, when it is one.</summary>
    public static int? PowerOutletOf(string property) =>
        property.StartsWith("outlet_", StringComparison.Ordinal) && int.TryParse(property.AsSpan(7), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n >= 1 ? n : null;

    // ---- enclosures (roofs, clamshells, domes), filter wheels, focusers -------------------------

    /// <summary>
    /// Every enclosure's <c>state</c>: <c>closed</c> | <c>opening</c> | <c>open</c> | <c>closing</c> | <c>error</c>
    /// (v10). Set <c>open</c> or <c>closed</c> to move it. The agent reports the state and never the joints that open
    /// it; the service poses the twin from the manifest's <c>enclosures</c>.
    /// </summary>
    public const string RoofState = "state";

    public const string RoofClosed = "closed";
    public const string RoofOpening = "opening";
    public const string RoofOpen = "open";
    public const string RoofClosing = "closing";

    /// <summary>The driver says the shutter is in a fault, or does not know where it is.</summary>
    public const string RoofError = "error";

    public static readonly string[] RoofStates = { RoofClosed, RoofOpening, RoofOpen, RoofClosing, RoofError };

    /// <summary>An enclosure that turns (a dome) is turning to a bearing; its bearing is the property the manifest names.</summary>
    public const string EnclosureSlewing = "slewing";

    /// <summary>It follows the telescope; set to start or stop.</summary>
    public const string EnclosureFollowing = "following";

    public const string EnclosureAtPark = "at_park";

    public const string EnclosureAtHome = "at_home";

    /// <summary>Filter wheels: the filter in the light path.</summary>
    public const string Filter = "filter";

    /// <summary>Focusers: the joint property of the same name.</summary>
    public const string Focus = "focus";

    // ---- tasks (every task is an entity whose id is the task id) -------------------------------

    /// <summary>Writing it moves the task record: see <see cref="Protocol.ObservationStatus"/>.</summary>
    public const string TaskStatus = "status";

    public const string TaskProgress = "progress";

    public const string TaskMessage = "message";

    public const string TaskFramesDone = "frames_done";

    public const string TaskFramesTotal = "frames_total";

    // ---- sequencers (the `sequencer` component: software that runs programs on an instrument) ----

    /// <summary>Library component id an agent that runs programs binds to.</summary>
    public const string SequencerComponent = "sequencer";

    public const string SequencerSoftware = "software";
    public const string SequencerVersion = "version";
    public const string SequencerProfile = "profile";

    /// <summary><c>disconnected</c> | <c>idle</c> | <c>running</c>.</summary>
    public const string SequencerState = "state";

    public const string SequencerStateDisconnected = "disconnected";
    public const string SequencerStateIdle = "idle";
    public const string SequencerStateRunning = "running";

    /// <summary>The loaded program: its name, or the service's program id when it is one of ours.</summary>
    public const string SequencerProgram = "program";

    public const string SequencerRunningItem = "running_item";

    /// <summary>Who starts the service's tasks: <c>agent</c> (the agent itself), <c>sequence</c> (a sequencer instruction is pulling them), <c>waiting</c> (hand-off mode but no instruction is running).</summary>
    public const string SequencerRunner = "runner";

    public const string SequencerRunnerAgent = "agent";
    public const string SequencerRunnerSequence = "sequence";
    public const string SequencerRunnerWaiting = "waiting";

    /// <summary>Mount entity id of the instrument the sequencer drives.</summary>
    public const string SequencerInstrument = "instrument";

    /// <summary>Installed add-ons, comma separated; a program digest's extensions are checked against it.</summary>
    public const string SequencerExtensions = "extensions";

    public const string SequencerTelemetryOnly = "telemetry_only";

    // ---- uploaders (the `uploader` component: the frame spool on the control computer) ----------

    /// <summary>Library component id an agent with a frame spool publishes its telemetry to.</summary>
    public const string UploaderComponent = "uploader";

    /// <summary>Frames announced but not yet received by the service.</summary>
    public const string UploaderQueuedFrames = "queued_frames";

    public const string UploaderQueuedBytes = "queued_bytes";

    /// <summary>Free space on the spool's disk.</summary>
    public const string UploaderFreeBytes = "free_bytes";

    /// <summary>Upload throughput over the last minute.</summary>
    public const string UploaderRateBps = "rate_bps";

    /// <summary>Age of the oldest frame still waiting.</summary>
    public const string UploaderOldestUnsentS = "oldest_unsent_s";

    // ---- the site and the agent (built-in entities) ---------------------------------------------

    public const string SiteLstDeg = "lst_deg";

    public const string AgentTimeScale = "time_scale";

    /// <summary>Simulated agents only: their clock, which the site view follows.</summary>
    public const string AgentSimTime = "sim_time";

    // ---- addressing -----------------------------------------------------------------------------

    /// <summary><c>Channel("6f1c…", "ra") == "6f1c….ra"</c>: the flat address of a property.</summary>
    public static string Channel(string entityId, string property) => $"{entityId}.{property}";

    /// <summary>Inverse of <see cref="Channel"/>. A channel without a dot is all property.</summary>
    public static (string Entity, string Property) SplitChannel(string channel) {
        var i = channel.LastIndexOf('.');
        return i < 0 ? (string.Empty, channel) : (channel[..i], channel[(i + 1)..]);
    }

    /// <summary>
    /// A stable entity id from a site id and a name, the same way the service derives the ids of a
    /// site's own entity (<c>"site"</c>), its agent (<c>"agent"</c>) and the virtual agent's devices
    /// (<c>"device:&lt;name&gt;"</c>). Use it for devices your agent declares so they keep their
    /// identity across restarts without storing anything.
    /// </summary>
    public static string DerivedEntityId(string siteId, string name) {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"telescope-entity:{siteId}:{name}"));
        return UuidFrom(digest, 5);
    }

    public static string SiteEntityId(string siteId) => DerivedEntityId(siteId, "site");

    public static string AgentEntityId(string siteId) => DerivedEntityId(siteId, "agent");

    public static string DeviceEntityId(string siteId, string deviceName) => DerivedEntityId(siteId, $"device:{deviceName}");

    private static string UuidFrom(ReadOnlySpan<byte> digest, int version) {
        Span<byte> b = stackalloc byte[16];
        digest[..16].CopyTo(b);
        b[6] = (byte)((b[6] & 0x0F) | (version << 4));
        b[8] = (byte)((b[8] & 0x3F) | 0x80);
        var h = Convert.ToHexString(b).ToLowerInvariant();
        return $"{h[0..8]}-{h[8..12]}-{h[12..16]}-{h[16..20]}-{h[20..32]}";
    }
}
