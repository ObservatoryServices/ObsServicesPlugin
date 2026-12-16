using ObsServices.Core.Protocol;

namespace ObsServices.Core.Devices;

/// <summary>
/// The hardware the generic agent drives, as small interfaces so the N.I.N.A. plugin, a simulator
/// and the tests can each implement them. Readings are snapshots of the latest known state; the
/// agent samples them on its publish cadence. Angles are degrees; right ascension is in degrees too.
/// </summary>
public enum MountState {
    Disconnected,
    Parked,
    Slewing,
    Tracking,
    Stopped,
}

/// <summary>
/// How a mount is driven between slews: at one of the tracking rates, or not at all. A slew leaves a mount at the
/// sidereal rate; the follower puts it in whichever drive a moving target drifts least under (stopped, for a
/// geostationary satellite).
/// </summary>
public enum MountDrive {
    Sidereal,
    Lunar,
    Solar,
    King,
    Stopped,
    /// <summary>
    /// Tracking the stars and moving against them at rates set for the target (<see cref="IMountDevice.SetRatesAsync"/>),
    /// for a mount that <see cref="IMountDevice.CanSetRates"/>. Never among <see cref="IMountDevice.Drives"/>: the rates
    /// are the follower's to choose, frame by frame.
    /// </summary>
    Rates,
}

public static class MountDrives {
    /// <summary>The sidereal rate, degrees per second: how fast a stopped mount's right ascension runs.</summary>
    public const double SiderealDegPerSec = 360.98564736629 / 86400.0;

    /// <summary>
    /// How fast the pointing's right ascension of date runs under a drive, degrees per second; the stars' own is 0.
    /// The other rates are ASCOM's, in arcseconds of hour angle a second: lunar 14.685, solar 15.0, King 15.0369.
    /// </summary>
    public static double RaRateDegPerSec(MountDrive drive) => drive switch {
        MountDrive.Sidereal => 0.0,
        MountDrive.Stopped => SiderealDegPerSec,
        MountDrive.Lunar => SiderealDegPerSec - 14.685 / 3600.0,
        MountDrive.Solar => SiderealDegPerSec - 15.0 / 3600.0,
        MountDrive.King => SiderealDegPerSec - 15.0369 / 3600.0,
        MountDrive.Rates => throw new ArgumentException("rates are whatever they were set to", nameof(drive)),
        _ => throw new ArgumentOutOfRangeException(nameof(drive)),
    };

    public static string Describe(MountDrive drive) => drive switch {
        MountDrive.Stopped => "tracking stopped",
        MountDrive.Sidereal => "sidereal tracking",
        MountDrive.Rates => "rates set for the target",
        _ => drive.ToString().ToLowerInvariant() + " tracking",
    };

    /// <summary>Rates as people read them: <c>RA +15.04″/s, Dec -0.12″/s</c> (of the coordinates, not across the sky).</summary>
    public static string DescribeRates(double raDegPerSec, double decDegPerSec) =>
        string.Create(System.Globalization.CultureInfo.InvariantCulture, $"RA {raDegPerSec * 3600:+0.###;-0.###;0}″/s, Dec {decDegPerSec * 3600:+0.###;-0.###;0}″/s");

    /// <summary>The protocol's word for a drive (a value of <see cref="Channels.MountDrives"/>).</summary>
    public static string Word(MountDrive drive) => drive.ToString().ToLowerInvariant();
}

/// <summary>
/// Which side of the pier the tube is on, for German equatorials. Same meaning as ASCOM's
/// SideOfPier: East is the normal pose (used west of the meridian), West the flipped pose.
/// </summary>
public enum PierSide {
    Unknown,
    East,
    West,
}

/// <summary>What a mount reports right now. Nulls mean "not available".</summary>
public sealed record MountReading(
    bool Connected,
    MountState State,
    /// <summary>Local apparent sidereal time, degrees.</summary>
    double? SiderealTimeDeg,
    /// <summary>Right ascension of date (the frame the sidereal time applies to), degrees.</summary>
    double? RightAscensionDeg,
    /// <summary>Declination of date, degrees.</summary>
    double? DeclinationDeg,
    /// <summary>Right ascension in J2000, degrees, for display next to catalogue targets.</summary>
    double? RightAscensionJ2000Deg,
    double? DeclinationJ2000Deg,
    double? AltitudeDeg,
    double? AzimuthDeg,
    /// <summary>German equatorials: which side the tube is on. Unknown for other mounts or when the driver cannot say.</summary>
    PierSide PierSide = PierSide.Unknown) {
    public static readonly MountReading Disconnected = new(false, MountState.Disconnected, null, null, null, null, null, null, null);
}

/// <summary>
/// What a device says of itself so the service can list it as an endpoint (protocol v12): the agent no longer decides
/// which device is which part of the site, it says what it reaches and a person binds it.
/// </summary>
/// <param name="Id">The host's own stable name for the device among those of its kind (a driver id). The endpoint's key is the role and this.</param>
/// <param name="Label">What the driver calls it, for a person to read.</param>
/// <param name="Identity">Every identifying fact the host could read; a driver's name is weak, a serial or a network address strong.</param>
/// <param name="Present">It answers now; false for one that is chosen and not connected.</param>
public sealed record EndpointInfo(string Id, string Label, IReadOnlyList<Protocol.Identity> Identity, bool Present = true) {
    /// <summary>Facts that help match it to a part (<c>model</c>); the agent adds what the device's kind implies (sensor size, outlet count).</summary>
    public IReadOnlyDictionary<string, Protocol.Value> Facts { get; init; } = new Dictionary<string, Protocol.Value>();

    /// <summary>A device known by its driver's name only.</summary>
    public static EndpointInfo ByDriver(string id, string label, bool present = true) => new(id, label, new[] { new Protocol.Identity(Protocol.IdentityBy.Driver, id) }, present);
}

public interface IEndpointDevice {
    /// <summary>The device as an endpoint; null when the host has none of this kind chosen.</summary>
    EndpointInfo? Endpoint { get; }
}

public interface IMountDevice : IEndpointDevice {
    MountReading Read();

    /// <summary>Slew to J2000 coordinates and return once the mount has settled.</summary>
    Task SlewAsync(double raJ2000Deg, double decJ2000Deg, CancellationToken cancellationToken);

    Task SetTrackingAsync(bool enabled, CancellationToken cancellationToken);

    Task ParkAsync(CancellationToken cancellationToken);

    Task UnparkAsync(CancellationToken cancellationToken);

    /// <summary>Abort any slew and hold position.</summary>
    Task StopAsync(CancellationToken cancellationToken);

    /// <summary>Where the mount stands, as the host has it (N.I.N.A.'s profile); null when it does not know.</summary>
    Sky.SiteLocation? Location => null;

    /// <summary>The drives the mount can be put in: sidereal always, stopped when its tracking can be turned off.</summary>
    IReadOnlyList<MountDrive> Drives => new[] { MountDrive.Sidereal, MountDrive.Stopped };

    /// <summary>
    /// The driver takes a right ascension and a declination rate, so the mount can track at any rate asked
    /// (<see cref="SetRatesAsync"/>; said to the service as the drive <c>rates</c>).
    /// </summary>
    bool CanSetRates => false;

    /// <summary>
    /// Track the stars and move against them at these rates besides, from where the mount stands: right ascension of
    /// date and declination, degrees per second, as rates of the coordinates (right ascension's is not narrowed by the
    /// cosine of the declination). Kept until set again. 0 and 0 is the stars' own rate, and how rates are cleared;
    /// <see cref="SetDriveAsync"/> clears them too. Throws when the mount does not take them, or not these.
    /// </summary>
    Task SetRatesAsync(double raDegPerSec, double decDegPerSec, CancellationToken cancellationToken) =>
        Task.FromException(new NotSupportedException("this mount does not take rates"));

    /// <summary>Put the mount in one of its own drives (it stays where it points); rates set before are cleared.</summary>
    Task SetDriveAsync(MountDrive drive, CancellationToken cancellationToken) => drive switch {
        MountDrive.Sidereal => SetTrackingAsync(true, cancellationToken),
        MountDrive.Stopped => SetTrackingAsync(false, cancellationToken),
        MountDrive.Rates => throw new ArgumentException("rates are set with SetRatesAsync", nameof(drive)),
        _ => throw new NotSupportedException($"this mount has no {drive.ToString().ToLowerInvariant()} rate"),
    };

    /// <summary>
    /// Slew to a place of date (true equator and equinox, as <see cref="MountReading.RightAscensionDeg"/>) and return
    /// once settled, tracking the stars as after any slew. For targets whose place is computed for the moment (a
    /// satellite's): a J2000 slew would have the host add aberration that is the stars', not theirs.
    /// </summary>
    Task SlewOfDateAsync(double raDeg, double decDeg, CancellationToken cancellationToken) {
        var (ra, dec) = Sky.Frames.ToJ2000(Timestamp.Now(), raDeg, decDeg);
        return SlewAsync(ra, dec, cancellationToken);
    }
}

public enum CameraActivity {
    Disconnected,
    Idle,
    Exposing,
    ReadingOut,
}

public enum CoolerActivity {
    Off,
    On,
    /// <summary>Being brought gently back to the air's temperature, after which it is off.</summary>
    Warming,
}

/// <summary>A camera's cooler: what it is doing, what it is asked to hold and how hard it works (0 to 100).</summary>
public sealed record CoolerReading(CoolerActivity Activity, double? SetpointC, double? PowerPct);

/// <param name="BinX">The binning the camera is set to now (0 = unknown).</param>
/// <param name="Roi">The part of the sensor the camera is set to read out; null = the whole frame.</param>
/// <param name="Cooler">The cooler; null on a camera that has none.</param>
public sealed record CameraReading(bool Connected, CameraActivity Activity, double? TemperatureC, double ExposureSeconds, double ExposureRemainingSeconds, int BinX = 0, int BinY = 0, Roi? Roi = null, CoolerReading? Cooler = null) {
    public static readonly CameraReading Disconnected = new(false, CameraActivity.Disconnected, null, 0, 0);
}

/// <summary>
/// What the camera can do, as the agent declares it (v9): the binning modes it has, whether it reads out a part of
/// the sensor on request, and the sensor's size in its own pixels. Empty while the camera is not connected.
/// </summary>
/// <param name="CanSetCooler">The cooler can be switched and given a temperature to hold.</param>
public sealed record CameraCapabilities(IReadOnlyList<(int X, int Y)> BinningModes, bool CanSubSample, int SensorWidth, int SensorHeight, bool CanSetCooler = false) {
    public static readonly CameraCapabilities Unknown = new(Array.Empty<(int, int)>(), false, 0, 0);

    /// <summary>The modes as the camera's <c>binning</c> property lists them (<c>1x1</c>, <c>2x2</c>, …; non-square ones too, the service skips those).</summary>
    public IEnumerable<string> BinningValues => BinningModes.Select(m => Channels.BinningMode(m.X, m.Y));

    /// <summary>The <c>roi</c> property's values: <c>full</c>, plus <c>free</c> when any part can be asked for.</summary>
    public IEnumerable<string> RoiValues => CanSubSample ? new[] { Channels.RoiFull, Channels.RoiFree } : new[] { Channels.RoiFull };

    public bool HasBinning(int n) => BinningModes.Any(m => m.X == n && m.Y == n);
}

/// <summary>One frame to take, with the context the host may want to write into the file.</summary>
/// <param name="FrameIndex">Which exposure of the task this is, 0-based through the sequence with every count expanded; the frame's slot (v7 <c>frame_index</c>).</param>
/// <param name="Attempt">How many times the task had been started before this run; 0 the first time (v7 <c>attempt</c>).</param>
/// <param name="Binning">n for n×n (v9); null = as the camera stands.</param>
/// <param name="Roi">The part of the sensor to read out (v9); null = the whole frame.</param>
/// <param name="Gain">Camera gain; null = the camera's own.</param>
/// <param name="Offset">Camera offset; null = the camera's own.</param>
/// <param name="RaJ2000Deg">The target's J2000 place; for a followed target, its place at mid-exposure.</param>
/// <param name="Cards">More header cards for the frame (a followed target's: see <see cref="Agent.FollowedFrame.Cards"/>); null = none.</param>
public sealed record ExposureRequest(double Seconds, string Filter, string TargetName, double RaJ2000Deg, double DecJ2000Deg, string TaskId, string TaskName, int FrameIndex, int FrameCount, int Attempt = 0, int? Binning = null, Roi? Roi = null, int? Gain = null, int? Offset = null, IReadOnlyList<Imaging.FitsCard>? Cards = null);

public interface ICameraDevice : IEndpointDevice {
    CameraReading Read();

    /// <summary>What the camera can do; <see cref="CameraCapabilities.Unknown"/> until it is connected.</summary>
    CameraCapabilities Capabilities { get; }

    /// <summary>Take and store one frame; returns when it is downloaded. Cancellation aborts the exposure.</summary>
    Task ExposeAsync(ExposureRequest request, CancellationToken cancellationToken);

    /// <summary>Change the temperature the cooler holds, whatever the camera is doing; returns what the driver then reports. Kept while the cooler is off.</summary>
    Task<double> SetCoolerSetpointAsync(double celsius, CancellationToken cancellationToken);

    /// <summary>
    /// Say what the cooler should do, whatever the camera is doing; returns what it is then doing.
    /// <see cref="CoolerActivity.Warming"/> starts a warm-up and returns at once (the cooler is off when it ends;
    /// one that is off already stays off); on or off ends a warm-up under way.
    /// </summary>
    Task<CoolerActivity> SetCoolerAsync(CoolerActivity to, CancellationToken cancellationToken);
}

public interface IFilterWheelDevice : IEndpointDevice {
    bool Connected { get; }

    IReadOnlyList<string> Filters { get; }

    string? CurrentFilter { get; }

    Task ChangeFilterAsync(string filter, CancellationToken cancellationToken);
}

public enum RoofActivity {
    Unknown,
    Closed,
    Opening,
    Open,
    Closing,
    /// <summary>The driver reports a shutter fault.</summary>
    Error,
}

/// <summary>
/// What an enclosure reports (v10): the shutter or roof's state, and for one that turns, its bearing and flags.
/// </summary>
/// <param name="AzimuthDeg">Compass bearing of the opening, 0 north, 90 east; null when it does not turn or does not say.</param>
/// <param name="CanSetShutter">The driver opens and closes on request.</param>
/// <param name="CanSetAzimuth">The driver turns to a bearing on request.</param>
/// <param name="CanFollow">The driver can follow the telescope.</param>
public sealed record RoofReading(RoofActivity Activity, double? AzimuthDeg = null, bool Slewing = false, bool Following = false, bool AtPark = false, bool AtHome = false, bool CanSetShutter = true, bool CanSetAzimuth = false, bool CanFollow = false) {
    public static readonly RoofReading Unknown = new(RoofActivity.Unknown, CanSetShutter: false);
}

/// <summary>
/// An enclosure: a roll-off roof, a clamshell or a dome, whatever stands between the telescope and the sky. The two
/// bearing actions are for one that turns; a roof throws <see cref="NotSupportedException"/> from them.
/// </summary>
public interface IRoofDevice : IEndpointDevice {
    bool Connected { get; }

    RoofReading Read();

    Task OpenAsync(CancellationToken cancellationToken);

    Task CloseAsync(CancellationToken cancellationToken);

    /// <summary>Turn the opening to a compass bearing; this stops following.</summary>
    Task SlewToAzimuthAsync(double degrees, CancellationToken cancellationToken);

    /// <summary>Start or stop following the telescope.</summary>
    Task SetFollowingAsync(bool on, CancellationToken cancellationToken);
}

public interface IFocuserDevice : IEndpointDevice {
    bool Connected { get; }

    int? Position { get; }

    /// <summary>Move to an absolute position and return once there.</summary>
    Task MoveAsync(int position, CancellationToken cancellationToken);
}

/// <summary>What the sequencing software reports about itself.</summary>
public sealed record SequencerReading(
    bool Connected,
    /// <summary><c>N.I.N.A.</c>, <c>Ekos</c>, …</summary>
    string Software,
    string Version,
    string? Profile,
    bool Running,
    /// <summary>Name of the loaded program, or the service's program id when it is one of ours.</summary>
    string? Program,
    /// <summary>What the sequencer is doing right now.</summary>
    string? RunningItem,
    /// <summary>Installed add-ons (plugin assemblies, modules) a program digest's extensions are checked against.</summary>
    IReadOnlyList<string> Extensions) {
    public static readonly SequencerReading Disconnected = new(false, string.Empty, string.Empty, null, false, null, null, Array.Empty<string>());
}

/// <summary>
/// The sequencing software on site (N.I.N.A.'s advanced sequencer, a script runner): the thing that
/// runs programs. Binds to the site's <c>sequencer</c> component when there is one.
/// </summary>
public interface ISequencerHost : IEndpointDevice {
    SequencerReading Read();

    /// <summary>Program formats this host runs; each becomes a <c>program:&lt;format&gt;</c> capability.</summary>
    IReadOnlyList<string> Formats { get; }

    /// <summary>
    /// Run one program to completion. The body is in <c>program.Body</c>. Return normally for
    /// completed, throw for failed; honour <paramref name="cancellationToken"/>, which fires on cancel.
    /// <paramref name="progress"/> takes frames done so far.
    /// </summary>
    Task RunProgramAsync(Protocol.ProgramRef program, Protocol.ObservationTask task, IProgress<int> progress, CancellationToken cancellationToken);
}

/// <summary>What a host has plugged in. Any member may be null (not present) or report disconnected.</summary>
/// <summary>One outlet of a power switch as its driver has it: the driver's name for it and whether it is on.</summary>
public sealed record OutletReading(string Name, bool On);

/// <summary>A power switch (v11): outlets that are on or off, in the driver's own order.</summary>
public interface IPowerSwitchDevice : IEndpointDevice {
    bool Connected { get; }

    /// <summary>The outlets, first to last; outlet 1 of the site's part is the first.</summary>
    IReadOnlyList<OutletReading> Outlets { get; }

    /// <summary>Switch outlet <paramref name="outlet"/> (from 1); returns when the driver has taken it.</summary>
    Task SwitchAsync(int outlet, bool on, CancellationToken cancellationToken);
}

/// <summary>
/// A filter wheel speaking the site's names for its slots (v12): the site says what each position of a bound wheel is
/// called, by position, and the agent uses those names in everything it says of the part. With no names from the site
/// the driver's stand.
/// </summary>
public sealed class SiteNamedWheel : IFilterWheelDevice {
    private readonly IFilterWheelDevice wheel;
    private readonly IReadOnlyList<string> siteNames;

    public SiteNamedWheel(IFilterWheelDevice wheel, IReadOnlyList<string>? siteNames) {
        this.wheel = wheel;
        this.siteNames = siteNames ?? Array.Empty<string>();
    }

    public EndpointInfo? Endpoint => wheel.Endpoint;

    public bool Connected => wheel.Connected;

    public IReadOnlyList<string> Filters => wheel.Filters.Select((name, i) => SiteNameAt(i) ?? name).ToList();

    public string? CurrentFilter => wheel.CurrentFilter is { } name ? ToSite(name) : null;

    public Task ChangeFilterAsync(string filter, CancellationToken cancellationToken) => wheel.ChangeFilterAsync(ToDriver(filter), cancellationToken);

    private string? SiteNameAt(int i) => i >= 0 && i < siteNames.Count && !string.IsNullOrWhiteSpace(siteNames[i]) ? siteNames[i] : null;

    /// <summary>The site's name for the slot the driver calls <paramref name="driverName"/>; the name itself when it is no slot of the driver's.</summary>
    public string ToSite(string driverName) {
        var filters = wheel.Filters;

        for (var i = 0; i < filters.Count; i++) {
            if (string.Equals(filters[i], driverName, StringComparison.OrdinalIgnoreCase)) {
                return SiteNameAt(i) ?? filters[i];
            }
        }

        return driverName;
    }

    /// <summary>The driver's name for the slot the site calls <paramref name="siteName"/>; the name itself when the site has not named it.</summary>
    public string ToDriver(string siteName) {
        var filters = wheel.Filters;

        for (var i = 0; i < filters.Count; i++) {
            if (string.Equals(SiteNameAt(i), siteName, StringComparison.OrdinalIgnoreCase)) {
                return filters[i];
            }
        }

        return siteName;
    }
}

public interface IDeviceSet {
    IPowerSwitchDevice? Power { get; }

    IMountDevice? Mount { get; }

    ICameraDevice? Camera { get; }

    IFilterWheelDevice? FilterWheel { get; }

    IRoofDevice? Roof { get; }

    IFocuserDevice? Focuser { get; }

    ISequencerHost? Sequencer { get; }
}

/// <summary>A plain bag of devices for hosts that compose them by hand.</summary>
public sealed class DeviceSet : IDeviceSet {
    public IPowerSwitchDevice? Power { get; init; }

    public IMountDevice? Mount { get; init; }

    public ICameraDevice? Camera { get; init; }

    public IFilterWheelDevice? FilterWheel { get; init; }

    public IRoofDevice? Roof { get; init; }

    public IFocuserDevice? Focuser { get; init; }

    public ISequencerHost? Sequencer { get; init; }
}
