using System.IO;
using System.ComponentModel;
using System.ComponentModel.Composition;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using CommunityToolkit.Mvvm.Input;
using NINA.Core.Utility;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Plugin;
using NINA.Plugin.Interfaces;
using NINA.Profile.Interfaces;
using NINA.Sequencer.Interfaces.Mediator;
using NINA.WPF.Base.Interfaces.Mediator;
using ObsServices.Core.Agent;
using ObsServices.Core.Devices;
using ObsServices.Core.Imaging;
using ObsServices.Core.Logging;
using ObsServices.Core.Pilot;
using ObsServices.Core.Protocol;
using ObsServices.Core.Telemetry;
using ObsServices.Core.Update;
using ObsServicesPlugin.Nina;
using ObsServicesPlugin.Sequencer;

namespace ObsServicesPlugin;

/// <summary>
/// The plugin manifest and the host of one site agent. N.I.N.A. constructs it through MEF with the
/// mediators it needs, calls <see cref="Initialize"/> after all plugins are loaded and
/// <see cref="Teardown"/> on shutdown. The options page binds to this object.
/// </summary>
[Export(typeof(IPluginManifest))]
public sealed class Plugin : PluginBase, INotifyPropertyChanged {
    private readonly IProfileService profiles;
    private readonly IDeviceSet devices;
    private readonly NinaSequencerHost? sequencerHost;
    private readonly NinaFrameSource? frameSource;
    private readonly ISequenceMediator? sequenceMediator;
    private readonly object gate = new();
    private NinaSiteAgent? agent;
    private FrameSpool? spool;
    private LogSpool? logs;

    /// <summary>Telemetry's record of each service and site connected to since N.I.N.A. started, by directory (never two on one).</summary>
    private readonly Dictionary<string, TelemetryRecord> records = new();
    private readonly Dictionary<string, Journal> journals = new();
    private NinaLogSink? logSink;
    private Timer? logStatusTimer;
    private ObservatoryAgentOptions? agentOptions;
    private Task? runner;
    private CancellationTokenSource? runCts;
    private string status = "Disconnected";
    private string lastMessage = string.Empty;

    [ImportingConstructor]
    public Plugin(IProfileService profiles, ITelescopeMediator telescope, ICameraMediator camera, IImagingMediator imaging, IImageSaveMediator imageSave, IFilterWheelMediator filterWheel, IDomeMediator dome, IFocuserMediator focuser, ISequenceMediator sequence, ISwitchMediator switches)
        : this(profiles, Compose(profiles, telescope, camera, imaging, imageSave, filterWheel, dome, focuser, sequence, switches), imageSave, sequence) {
    }

    private static DeviceSet Compose(IProfileService profiles, ITelescopeMediator telescope, ICameraMediator camera, IImagingMediator imaging, IImageSaveMediator imageSave, IFilterWheelMediator filterWheel, IDomeMediator dome, IFocuserMediator focuser, ISequenceMediator sequence, ISwitchMediator switches) =>
        new() {
            Mount = new NinaMount(telescope, profiles),
            Camera = new NinaCamera(camera, imaging, imageSave, profiles),
            FilterWheel = new NinaFilterWheel(filterWheel, profiles),
            Roof = new NinaRoof(dome, profiles),
            Focuser = new NinaFocuser(focuser, profiles),
            Power = new NinaSwitch(switches, profiles),
            Sequencer = new NinaSequencerHost(sequence, imageSave, profiles),
        };

    /// <summary>For tests and other hosts: any device set; frames are shared only when an image save mediator is given.</summary>
    public Plugin(IProfileService profiles, IDeviceSet devices, IImageSaveMediator? imageSave = null, ISequenceMediator? sequence = null) {
        this.profiles = profiles;
        this.devices = devices;
        sequenceMediator = sequence;
        sequencerHost = devices.Sequencer as NinaSequencerHost;
        Settings = new Settings(profiles, Guid.Parse(Identifier));
        Current = this;
        Build = InstalledBuild.Of(typeof(Plugin).Assembly);
        Updater = new NinaUpdater(() => Settings, profiles, sequence, typeof(Plugin).Assembly, Name);
        Pilot = new OtaPilot(OpenPointingJournal());

        if (devices.Mount is NinaMount ninaMount) {
            // N.I.N.A.'s own slews are kept too, whether or not the agent is connected
            ninaMount.HostSlewed += slew => Pilot.HostSlewed(ninaMount, slew);
        }

        if (imageSave != null) {
            frameSource = new NinaFrameSource(imageSave, () => agent, () => new FrameSharing(Settings.ShareFrames, Settings.ShareCalibrationFrames, Settings.ShareSnapshots), start => Slots.Resolve(start));
            frameSource.Changed += () => Raise(nameof(SpoolStatus));
        }

        ConnectCommand = new AsyncRelayCommand(ConnectAsync, () => !IsConnected);
        DisconnectCommand = new AsyncRelayCommand(DisconnectAsync, () => IsConnected);
        InstallTemplateCommand = new AsyncRelayCommand(InstallTemplateAsync);
        profiles.ProfileChanged += OnProfileChanged;
    }

    public Settings Settings { get; private set; }

    /// <summary>The one plugin instance in this N.I.N.A., for sequencer instructions (MEF gives them no way to find it).</summary>
    public static Plugin? Current { get; private set; }

    /// <summary>The device wrappers the agent drives; the sequencer block tells the camera about exposures N.I.N.A. takes for it.</summary>
    public IDeviceSet Devices => devices;

    /// <summary>OTA_pilot for this machine: every agent's slews go through it, and it keeps the pointing journal.</summary>
    public OtaPilot Pilot { get; }

    /// <summary>The running agent, or null while disconnected.</summary>
    public NinaSiteAgent? Agent {
        get {
            lock (gate) return agent;
        }
    }

    /// <summary>Which task slot the exposure N.I.N.A.'s own instruction is taking belongs to; the frame hook asks it for frames without a stamped slot.</summary>
    public SlotRegistry Slots { get; } = new();

    /// <summary>The commit this build came from, when the build stamped it.</summary>
    public InstalledBuild Build { get; }

    /// <summary>The "Update from branch" panel.</summary>
    public NinaUpdater Updater { get; }

    /// <summary>What the agent reports as its version: the file version plus the commit when known.</summary>
    public string AgentVersion => Build.Known ? $"{Build.Version}+{Build.Branch}.{Build.Short}{(Build.Dirty ? ".dirty" : string.Empty)}" : Version?.ToString() ?? "0.0.0.0";

    public ICommand ConnectCommand { get; }

    public ICommand DisconnectCommand { get; }

    /// <summary>True while an agent is running (connected or retrying).</summary>
    public bool IsConnected => runner is { IsCompleted: false };

    public string Status {
        get => status;
        private set => Set(ref status, value);
    }

    public string LastMessage {
        get => lastMessage;
        private set => Set(ref lastMessage, value);
    }

    // ---- settings surfaced for binding (the page edits this object) --------------------------------

    public string ServiceUrl {
        get => Settings.ServiceUrl;
        set { Settings.ServiceUrl = value; Raise(); }
    }

    public string SiteId {
        get => Settings.SiteId;
        set { Settings.SiteId = value; Raise(); }
    }

    public string AgentToken {
        get => Settings.AgentToken;
        set { Settings.AgentToken = value; Raise(); }
    }

    /// <summary>
    /// What N.I.N.A. reaches and which part of the site each is bound to, for the options page. The binding is made on
    /// the service (the site's Hardware window), never here: this only shows it.
    /// </summary>
    public string HardwareStatus {
        get {
            NinaSiteAgent? a;

            lock (gate) {
                a = agent;
            }

            if (a == null || !IsConnected) {
                return "Connect to see what N.I.N.A. reaches and what each device is bound to.";
            }

            try {
                var rows = a.BindingReport();
                return rows.Count == 0
                    ? "No device is chosen in N.I.N.A.'s equipment tab."
                    : string.Join("\n", rows.Select(r => $"{r.Role.Replace('_', ' ')}: {r.Label}{(r.Present ? string.Empty : " (not connected)")} → {r.Part ?? "bound to nothing"}"));
            } catch (Exception e) {
                return $"Could not be read: {e.Message}";
            }
        }
    }

    public bool AutoConnect {
        get => Settings.AutoConnect;
        set { Settings.AutoConnect = value; Raise(); }
    }

    /// <summary>Live: the running agent follows the switch.</summary>
    public bool OpenRoofForTasks {
        get => Settings.OpenRoofForTasks;
        set {
            Settings.OpenRoofForTasks = value;

            if (agentOptions != null) {
                agentOptions.OpenEnclosureForTasks = value;
            }

            Raise();
        }
    }

    /// <summary>Takes effect immediately, also on a running agent.</summary>
    public bool TelemetryOnly {
        get => Settings.TelemetryOnly;
        set {
            Settings.TelemetryOnly = value;

            lock (gate) {
                if (agentOptions != null) {
                    agentOptions.TelemetryOnly = value;
                }
            }

            Raise();
            Raise(nameof(ModeDescription));
        }
    }

    public string ModeDescription => TelemetryOnly
        ? "Telemetry only: the service sees this rig but cannot move it. Tasks are skipped, commands refused."
        : "Full control: the service may assign observations and send stop, park, unpark, roof and safe commands.";

    public double StateIntervalSeconds {
        get => Settings.StateIntervalSeconds;
        set { Settings.StateIntervalSeconds = value; Raise(); }
    }


    public double SameTargetArcmin {
        get => Settings.SameTargetArcmin;
        set {
            Settings.SameTargetArcmin = value;

            lock (gate) {
                if (agentOptions != null) {
                    agentOptions.SlewToleranceArcmin = Settings.SameTargetArcmin; // the running agent reads its options live
                }
            }

            Raise();
        }
    }

    /// <summary>Takes effect immediately, also on a running agent: switching back to the agent starts whatever waits.</summary>
    public bool TasksRunBySequence {
        get => Settings.TasksRunBySequence;
        set {
            Settings.TasksRunBySequence = value;

            lock (gate) {
                if (agent != null) {
                    agent.Runner = value ? TaskRunner.External : TaskRunner.Agent;
                }
            }

            Raise();
            Raise(nameof(RunnerDescription));
        }
    }

    public string RunnerDescription => TasksRunBySequence
        ? "Tasks wait in the queue until a \"Run next observation\" instruction in the Advanced Sequencer claims them; loop it, and your own start and end steps bracket the night."
        : "The agent runs tasks itself: roof, unpark, slew, filter, exposures through N.I.N.A.'s mediators.";

    /// <summary>Takes effect immediately.</summary>
    public bool AllowWholeSequences {
        get => Settings.AllowWholeSequences;
        set {
            Settings.AllowWholeSequences = value;

            if (sequencerHost != null) {
                sequencerHost.AllowWholeSequences = value;
            }

            Raise();
        }
    }

    /// <summary>The program formats this N.I.N.A. announces to the service.</summary>
    public string ProgramFormats => devices.Sequencer == null ? "none" : string.Join(", ", devices.Sequencer.Formats);

    // ---- frames ----------------------------------------------------------------------------------

    /// <summary>Takes effect at the next connect (the capability is declared in hello); the kind switches below are live.</summary>
    public bool ShareFrames {
        get => Settings.ShareFrames;
        set { Settings.ShareFrames = value; Raise(); Raise(nameof(SpoolStatus)); }
    }

    public bool ShareCalibrationFrames {
        get => Settings.ShareCalibrationFrames;
        set { Settings.ShareCalibrationFrames = value; Raise(); }
    }

    public bool ShareSnapshots {
        get => Settings.ShareSnapshots;
        set { Settings.ShareSnapshots = value; Raise(); }
    }

    public string SpoolDirectory {
        get => Settings.SpoolDirectory;
        set { Settings.SpoolDirectory = value; Raise(); }
    }

    /// <summary>Takes effect immediately on the running spool.</summary>
    public double SpoolCapGb {
        get => Settings.SpoolCapGb;
        set {
            Settings.SpoolCapGb = value;

            lock (gate) {
                if (spool != null) {
                    spool.MaxBytes = CapBytes(value);
                }
            }

            Raise();
            Raise(nameof(SpoolStatus));
        }
    }

    /// <summary>Takes effect at the next grant.</summary>
    public double UploadRateMbps {
        get => Settings.UploadRateMbps;
        set {
            Settings.UploadRateMbps = value;

            lock (gate) {
                if (agent != null) {
                    agent.UploadRateCapBps = RateCapBps(value);
                }
            }

            Raise();
        }
    }

    private static long? RateCapBps(double mbps) => mbps <= 0 ? null : (long)(mbps * 1e6 / 8);

    /// <summary>Takes effect immediately.</summary>
    public bool UploadRateAuto {
        get => Settings.UploadRateAuto;
        set {
            Settings.UploadRateAuto = value;

            lock (gate) {
                if (agent != null) {
                    agent.UploadRateAuto = value;
                }
            }

            Raise();
            Raise(nameof(SpoolStatus));
        }
    }

    /// <summary>Takes effect immediately on the running spool.</summary>
    public bool DeleteOnRelease {
        get => Settings.DeleteOnRelease;
        set {
            Settings.DeleteOnRelease = value;

            lock (gate) {
                if (spool != null) {
                    spool.DeleteOnRelease = value;
                }
            }

            Raise();
        }
    }

    /// <summary>What the spool is doing, for the options page.</summary>
    public string SpoolStatus {
        get {
            FrameSpool? s;

            lock (gate) {
                s = spool;
            }

            if (frameSource == null) {
                return "Frames are not available in this host.";
            }

            if (!Settings.ShareFrames) {
                return "Frames stay on this machine.";
            }

            if (s == null) {
                return IsConnected ? "Sharing starts at the next connect." : "Frames will be shared once connected.";
            }

            var pending = s.Pending;
            var waiting = pending.Count == 0 ? "nothing waiting for upload" : $"{pending.Count} frame(s), {pending.Sum(e => e.Bytes) / 1048576.0:0.#} MB waiting for upload";
            var held = s.Count - pending.Count;

            if (held > 0) {
                waiting += $"; {held} sent and kept until the service has them stored";
            }

            if (s.OverCap) {
                waiting += $"; over the cap ({s.OwnedBytes / 1073741824.0:0.#} GB): nothing is dropped, make room or wait for the service";
            }

            if (s.BelowFloor) {
                waiting = $"DISK NEARLY FULL ({(s.FreeBytes() ?? 0) / 1073741824.0:0.#} GB free, floor {s.MinFreeBytes / 1073741824.0:0.#} GB): new frames are NOT being shared; {waiting}";
            }
            var queue = frameSource.Queued > 0 ? $", {frameSource.Queued} being prepared" : string.Empty;
            var error = frameSource.LastError == null ? string.Empty : $" — last error: {frameSource.LastError}";
            NinaSiteAgent? a;

            lock (gate) {
                a = agent;
            }

            var uploading = a == null ? string.Empty : a.Uploading.Count == 0 ? ", none uploading" : $", {a.Uploading.Count} uploading";
            var rate = a?.EffectiveUploadRateBps is { } bps ? $" at ≤{bps * 8 / 1e6:0.#} Mbit/s{(a.UploadRateAuto ? " (learned)" : string.Empty)}" : a == null ? string.Empty : " unpaced";
            return $"{frameSource.Announced} new frame(s) this session, {waiting}{queue}{uploading}{rate}, spool at {s.Directory}{error}";
        }
    }

    // ---- updates -----------------------------------------------------------------------------------

    public string UpdateRepositoryUrl {
        get => Settings.UpdateRepositoryUrl;
        set { Settings.UpdateRepositoryUrl = value; Raise(); }
    }

    public string UpdateBranch {
        get => Settings.UpdateBranch;
        set { Settings.UpdateBranch = value; Raise(); }
    }

    public string UpdateSourceDirectory {
        get => Settings.UpdateSourceDirectory;
        set { Settings.UpdateSourceDirectory = value; Raise(); Raise(nameof(UpdateSourceDescription)); }
    }

    public bool CheckUpdatesOnConnect {
        get => Settings.CheckUpdatesOnConnect;
        set { Settings.CheckUpdatesOnConnect = value; Raise(); }
    }

    public string UpdateSourceDescription => Updater.Managed
        ? $"Builds from the plugin's own clone at {Updater.SourceDirectory}; it is reset to the branch on every update."
        : $"Builds from your checkout at {Updater.SourceDirectory}; it is only fast-forwarded and left alone when it has uncommitted changes.";

    /// <summary>The spool directory in use: the setting, or N.I.N.A.'s local app data.</summary>
    public static string ResolveSpoolDirectory(string setting) =>
        string.IsNullOrWhiteSpace(setting) ? Path.Combine(CoreUtil.APPLICATIONTEMPPATH, "ObsServices", "spool") : Environment.ExpandEnvironmentVariables(setting);

    private static long? CapBytes(double gb) => gb <= 0 ? null : (long)(gb * (1L << 30));

    /// <summary>
    /// Where the pointing journal is kept, in N.I.N.A.'s local app data: one for the machine, since it is the record of
    /// this mount and telescope, whichever service or site they are connected to.
    /// </summary>
    public static string PointingDirectory => Path.Combine(CoreUtil.APPLICATIONTEMPPATH, "ObsServices", "pointing");

    private PointingJournal OpenPointingJournal() {
        var journal = new PointingJournal(PointingDirectory);
        journal.Failed += message => {
            Logger.Warning($"[ObsServices] {message}");
            LastMessage = $"pointing journal: {message}";
        };
        return journal;
    }

    /// <summary>
    /// The agent's journal of commands and tasks (protocol v13), in N.I.N.A.'s local app data: one file per service and
    /// site, since the service's sessions and lanes are numbered for one agent connection and mean nothing elsewhere.
    /// </summary>
    public static string JournalPath(string serviceUrl, string siteId) =>
        Path.Combine(CoreUtil.APPLICATIONTEMPPATH, "ObsServices", "journal", $"{ServiceAndSite(serviceUrl, siteId)}.jsonl");

    /// <summary>
    /// Where the addresses the service gave for the site are kept between runs (protocol v14), in N.I.N.A.'s local app data: one file
    /// per service and site, like the journal.
    /// </summary>
    public static string NodesPath(string serviceUrl, string siteId) =>
        Path.Combine(CoreUtil.APPLICATIONTEMPPATH, "ObsServices", "nodes", $"{ServiceAndSite(serviceUrl, siteId)}.json");

    /// <summary>
    /// Where telemetry's record is written until the service has it (its hour journals, sealed blocks and segments, what the service
    /// refused), in N.I.N.A.'s local app data: one directory per service and site, like the journal.
    /// </summary>
    public static string TelemetryDirectory(string serviceUrl, string siteId) =>
        Path.Combine(CoreUtil.APPLICATIONTEMPPATH, "ObsServices", "telemetry", ServiceAndSite(serviceUrl, siteId));

    /// <summary>
    /// A service and site as a name for its files. The service is the first address the setting gives (v14: it may give several), so
    /// adding addresses after it keeps the journal, the record and the list where they were.
    /// </summary>
    private static string ServiceAndSite(string serviceUrl, string siteId) {
        var first = (serviceUrl ?? string.Empty).Split(new[] { ',', ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? string.Empty;
        var url = first.Trim().TrimEnd('/').ToLowerInvariant();
        var tag = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url)))[..8].ToLowerInvariant();
        var site = new string((siteId ?? string.Empty).Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '_').ToArray());
        return $"{(site.Length == 0 ? "site" : site)}-{tag}";
    }

    // ---- lifecycle ---------------------------------------------------------------------------------

    public override Task Initialize() {
        OpenLogs();
        Logger.Info($"[ObsServices] plugin {AgentVersion} loaded from {Updater.PluginDirectory}");

        try {
            // an update N.I.N.A. installed at this start may have left assemblies an older build shipped
            Updater.RemoveStaleFiles();
        } catch (Exception e) {
            Logger.Warning($"[ObsServices] stale file sweep failed: {e.Message}");
        }

        if (Settings.AutoConnect && Settings.IsComplete) {
            return ConnectAsync();
        }

        return Task.CompletedTask;
    }

    public override async Task Teardown() {
        profiles.ProfileChanged -= OnProfileChanged;
        frameSource?.Dispose();
        await DisconnectAsync();
        CloseLogs();
    }

    // ---- sequence template -------------------------------------------------------------------------

    public ICommand InstallTemplateCommand { get; }

    private string templateStatus = string.Empty;

    /// <summary>What the last template install did, for the options page.</summary>
    public string TemplateStatus {
        get => templateStatus;
        private set {
            templateStatus = value;
            Raise();
        }
    }

    /// <summary>Write the "Telescope Control observe" template into N.I.N.A.'s template folder (overwriting an earlier copy).</summary>
    public async Task InstallTemplateAsync() {
        if (sequenceMediator == null) {
            TemplateStatus = "The sequencer is not available in this host.";
            return;
        }

        try {
            var path = await ObsServicesPlugin.Sequencer.SequenceTemplates.InstallObserveTemplateAsync(profiles, sequenceMediator, CancellationToken.None);
            TemplateStatus = $"Installed {Path.GetFileName(path)} in {Path.GetDirectoryName(path)}. It appears under the sequencer's templates (restart N.I.N.A. if it does not).";
            Logger.Info($"[ObsServices] sequence template written to {path}");
        } catch (Exception e) {
            TemplateStatus = $"Could not install the template: {e.Message}";
            Logger.Warning($"[ObsServices] sequence template: {e.Message}");
        }
    }

    // ---- logs --------------------------------------------------------------------------------------

    /// <summary>The log folder in use: the setting, or N.I.N.A.'s local app data.</summary>
    public static string ResolveLogDirectory(string setting) =>
        string.IsNullOrWhiteSpace(setting) ? Path.Combine(CoreUtil.APPLICATIONTEMPPATH, "ObsServices", "logs") : Environment.ExpandEnvironmentVariables(setting);

    /// <summary>The setting as a level; anything unreadable is info.</summary>
    public static LogLevel ParseLogLevel(string setting) => setting?.Trim().ToLowerInvariant() switch {
        "trace" => LogLevel.Trace,
        "debug" => LogLevel.Debug,
        "warn" or "warning" => LogLevel.Warn,
        "error" => LogLevel.Error,
        _ => LogLevel.Info,
    };

    public IReadOnlyList<string> LogLevelChoices { get; } = new[] { "trace", "debug", "info", "warn", "error" };

    private void OpenLogs() {
        lock (gate) {
            if (!Settings.ShipLogs || logs != null) {
                return;
            }

            try {
                var s = new LogSpool(ResolveLogDirectory(Settings.LogDirectory));
                ApplyLogLevel(s);
                logSink = NinaLogSink.Install(s, () => agent?.CurrentTaskId, () => Settings.ShipNinaLog);
                logs = s;
                logStatusTimer = new Timer(_ => Raise(nameof(LogStatus)), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
            } catch (Exception e) {
                Logger.Warning($"[ObsServices] cannot open the log spool; logs are not shipped: {e.Message}");
            }
        }
    }

    private void CloseLogs() {
        lock (gate) {
            logStatusTimer?.Dispose();
            logStatusTimer = null;
            logSink?.Dispose();
            logSink = null;
            logs?.MarkEnded();
            logs?.Dispose();
            logs = null;
        }
    }

    private void ApplyLogLevel(LogSpool s) {
        var level = ParseLogLevel(Settings.LogLevelSent);
        s.DefaultLevel = level;
        s.SetLevel("nina", level);
        s.SetLevel("plugin", level);
    }

    public bool ShipLogs {
        get => Settings.ShipLogs;
        set {
            Settings.ShipLogs = value;

            if (value) {
                OpenLogs();
            } else if (!IsConnected) {
                CloseLogs();
            }

            Raise();
            Raise(nameof(LogStatus));
        }
    }

    public bool ShipNinaLog {
        get => Settings.ShipNinaLog;
        set { Settings.ShipNinaLog = value; Raise(); }
    }

    public string LogLevelSent {
        get => Settings.LogLevelSent;
        set {
            Settings.LogLevelSent = value;

            lock (gate) {
                if (logs != null) {
                    ApplyLogLevel(logs);
                    logSink?.Refresh();
                }
            }

            Raise();
            Raise(nameof(LogStatus));
        }
    }

    public string LogDirectory {
        get => Settings.LogDirectory;
        set { Settings.LogDirectory = value; Raise(); }
    }

    /// <summary>What the log spool and shipper are doing, for the options page.</summary>
    public string LogStatus {
        get {
            LogSpool? s;
            LogShipper? shipper;

            lock (gate) {
                s = logs;
                shipper = agent?.LogShipper;
            }

            if (s == null) {
                return Settings.ShipLogs ? "The log spool is not open; see N.I.N.A.'s log." : "Logs stay on this machine.";
            }

            var now = Timestamp.Now();
            var waiting = s.PendingBytes < 1024 ? $"{s.PendingBytes} B" : $"{s.PendingBytes / 1024.0:0} KB";
            var text = shipper == null
                ? $"{waiting} waiting for a connection"
                : $"{shipper.Sent} line(s) sent this session, {waiting} waiting" + (shipper.LastError != null ? $"; {shipper.LastError}" : shipper.LastAckAt > 0 ? $"; last acknowledged {now - shipper.LastAckAt:0} s ago" : string.Empty);

            if (s.ServiceFloor is { } floor && s.ServiceFloorUntil > now) {
                text += $"; the service keeps only {floor.ToString().ToLowerInvariant()} and above until its daily budget resets";
            }

            foreach (var (source, level, until) in s.Boosts) {
                text += $"; `{source}` sent down to {level.ToString().ToLowerInvariant()} for another {(until - now) / 60:0} min";
            }

            return text + $". Run {s.Run}, folder {s.Directory}.";
        }
    }

    public Task ConnectAsync() {
        if (!Settings.IsComplete) {
            Status = "Not configured";
            LastMessage = "Set the service URL, site id and agent token first.";
            return Task.CompletedTask;
        }

        List<string> addresses;

        try {
            // one address or several (protocol v14), each an origin
            addresses = NodeAddress.Parse(Settings.ServiceUrl);
        } catch (ArgumentException e) {
            Status = "Not configured";
            LastMessage = $"Service URL: {e.Message}";
            return Task.CompletedTask;
        }

        lock (gate) {
            if (IsConnected) {
                return Task.CompletedTask;
            }

            var options = new ObservatoryAgentOptions {
                SlewToleranceArcmin = Settings.SameTargetArcmin,
                TelemetryOnly = Settings.TelemetryOnly,
                OpenEnclosureForTasks = Settings.OpenRoofForTasks,
            };

            if (sequencerHost != null) {
                sequencerHost.AllowWholeSequences = Settings.AllowWholeSequences;
            }
            var a = new NinaSiteAgent(Settings.ServiceUrl, Settings.SiteId, Settings.AgentToken, devices, options, AgentVersion) {
                StateInterval = TimeSpan.FromSeconds(Settings.StateIntervalSeconds),
                UploadRateCapBps = RateCapBps(Settings.UploadRateMbps),
                UploadRateAuto = Settings.UploadRateAuto,
                Runner = Settings.TasksRunBySequence ? TaskRunner.External : TaskRunner.Agent,
                // the service's list of addresses for the site, kept between runs (v14)
                NodesFile = NodesPath(Settings.ServiceUrl, Settings.SiteId),
                Pilot = Pilot,
            };

            try {
                // written before each command and task is carried out: a copy sent again after a restart is never carried out twice.
                // One journal a file for the life of N.I.N.A., like the records: an agent still finishing a command and the next
                // one share it, where two would each keep half of what was carried out
                var path = JournalPath(Settings.ServiceUrl, Settings.SiteId);

                lock (gate) {
                    if (!journals.TryGetValue(path, out var journal)) {
                        journals[path] = journal = new Journal(path);
                    }

                    a.Journal = journal;
                }
            } catch (Exception e) {
                Logger.Error($"[ObsServices] cannot open the agent's journal; commands are kept in memory only: {e.Message}");
                LastMessage = $"journal: {e.Message}";
            }

            try {
                // every value reported, kept on disk until the service says it is stored: the service keeps no history of this
                // site's channels that it does not get this way. One record a directory for the life of N.I.N.A.: an agent that is
                // still closing and the next one share it, where two would write one hour's journal at once
                var directory = TelemetryDirectory(Settings.ServiceUrl, Settings.SiteId);

                lock (gate) {
                    if (!records.TryGetValue(directory, out var record)) {
                        // (sent where the agent is: it points the record at each node that welcomes it)
                        records[directory] = record = new TelemetryRecord(addresses[0], Settings.SiteId, Settings.AgentToken, directory);
                    }

                    record.Token = Settings.AgentToken;
                    a.Record = record;
                }
            } catch (Exception e) {
                Logger.Error($"[ObsServices] cannot open telemetry's record; this site's history is not kept: {e.Message}");
                LastMessage = $"telemetry: {e.Message}";
            }

            if (Settings.LearnedUploadRateBps > 0) {
                a.UploadRate.Reset((long)Settings.LearnedUploadRateBps);
            }

            a.UploadRate.Changed += bps => {
                Settings.LearnedUploadRateBps = bps;
                Raise(nameof(SpoolStatus));
            };
            a.Logged += (level, message) => LastMessage = $"{level}: {message}";

            if (logs != null) {
                ApplyLogLevel(logs);
                a.Logs = logs;
                a.LogLevelAsked += _ => {
                    logSink?.Refresh();
                    Raise(nameof(LogStatus));
                };
            }

            if (frameSource != null && Settings.ShareFrames) {
                try {
                    var s = new FrameSpool(ResolveSpoolDirectory(Settings.SpoolDirectory)) { MaxBytes = CapBytes(Settings.SpoolCapGb), DeleteOnRelease = Settings.DeleteOnRelease };
                    s.Changed += () => Raise(nameof(SpoolStatus));
                    a.Spool = s;
                    spool = s;
                } catch (Exception e) {
                    Logger.Error($"[ObsServices] cannot open the frame spool; frames are not shared: {e.Message}");
                    LastMessage = $"spool: {e.Message}";
                }
            }

            a.TelemetryOnlyChanged += on => {
                Settings.TelemetryOnly = on;
                Raise(nameof(TelemetryOnly));
                Raise(nameof(ModeDescription));
            };
            runCts = new CancellationTokenSource();
            agentOptions = options;
            a.BindingChanged += () => Raise(nameof(HardwareStatus));
            agent = a;
            runner = Task.Run(() => RunAgentAsync(a, runCts.Token));
        }

        Status = $"Connecting to {Settings.SiteId}";
        RaiseConnectionChanged();

        if (Settings.CheckUpdatesOnConnect && !Updater.Busy) {
            _ = Updater.CheckAsync();
        }

        return Task.CompletedTask;
    }

    public async Task DisconnectAsync() {
        Task? running;

        NinaSiteAgent? stopping;

        lock (gate) {
            running = runner;
            stopping = agent;
        }

        if (stopping != null) {
            // final task statuses leave while the socket is still up, so the service need not hand them over again
            await stopping.StopAsync(TimeSpan.FromSeconds(3));
        }

        lock (gate) {
            runCts?.Cancel();
        }

        if (running != null) {
            try {
                await running.WaitAsync(TimeSpan.FromSeconds(10));
            } catch (Exception e) {
                Logger.Warning($"[ObsServices] agent did not stop cleanly: {e.Message}");
            }
        }

        lock (gate) {
            runner = null;
            agent = null;
            agentOptions = null;
            spool = null;
            runCts?.Dispose();
            runCts = null;
        }

        Status = "Disconnected";
        RaiseConnectionChanged();
        Raise(nameof(SpoolStatus));

        if (!Settings.ShipLogs) {
            CloseLogs();
        }

        Raise(nameof(LogStatus));
    }

    private async Task RunAgentAsync(NinaSiteAgent a, CancellationToken ct) {
        var watcher = WatchConnectionAsync(a, ct);

        try {
            await a.RunAsync(ct);
        } catch (Exception e) {
            Logger.Error("[ObsServices] agent stopped unexpectedly", e);
            LastMessage = $"error: {e.Message}";
        } finally {
            try {
                await watcher;
            } catch (OperationCanceledException) {
            }
        }
    }

    private async Task WatchConnectionAsync(NinaSiteAgent a, CancellationToken ct) {
        while (!ct.IsCancellationRequested) {
            await a.Connected.WaitAsync(ct);
            // (which node, when the service names them: protocol v14)
            var via = a.Node.Length > 0 ? $" via {a.Node}" : string.Empty;
            Status = $"Connected to {a.SiteId}{via}";
            await a.Ready.WaitAsync(ct);
            Status = a.Binding.MountEntity == null ? $"Connected to {a.SiteId}{via} (no instrument bound)" : $"Online: {a.SiteId}, instrument {a.Binding.InstrumentId}{via}";
            Raise(nameof(SpoolStatus));

            // wait for the connection to drop, then report and loop
            while (a.IsConnected && !ct.IsCancellationRequested) {
                await Task.Delay(500, ct);
            }

            Status = $"Reconnecting to {a.SiteId}";
        }
    }

    private void OnProfileChanged(object? sender, EventArgs e) {
        // settings live in the profile: the page must re-read, and a running agent belongs to the old profile
        Settings = new Settings(profiles, Guid.Parse(Identifier));
        Raise(nameof(Settings));

        foreach (var name in new[] { nameof(ServiceUrl), nameof(SiteId), nameof(AgentToken), nameof(HardwareStatus), nameof(AllowWholeSequences), nameof(TasksRunBySequence), nameof(RunnerDescription), nameof(AutoConnect), nameof(TelemetryOnly), nameof(ModeDescription), nameof(OpenRoofForTasks), nameof(StateIntervalSeconds), nameof(SameTargetArcmin), nameof(ShareFrames), nameof(ShareCalibrationFrames), nameof(ShareSnapshots), nameof(SpoolDirectory), nameof(SpoolCapGb), nameof(DeleteOnRelease), nameof(UploadRateMbps), nameof(UploadRateAuto), nameof(SpoolStatus), nameof(UpdateRepositoryUrl), nameof(UpdateBranch), nameof(UpdateSourceDirectory), nameof(UpdateSourceDescription), nameof(CheckUpdatesOnConnect), nameof(ShipLogs), nameof(ShipNinaLog), nameof(LogLevelSent), nameof(LogDirectory), nameof(LogStatus) }) {
            Raise(name);
        }

        if (IsConnected) {
            _ = DisconnectAsync().ContinueWith(_ => {
                if (Settings.AutoConnect && Settings.IsComplete) {
                    return ConnectAsync();
                }

                return Task.CompletedTask;
            }, TaskScheduler.Default).Unwrap();
        }
    }

    // ---- INotifyPropertyChanged --------------------------------------------------------------------

    public event PropertyChangedEventHandler? PropertyChanged;

    private void RaiseConnectionChanged() {
        Raise(nameof(IsConnected));
        ((IRelayCommand)ConnectCommand).NotifyCanExecuteChanged();
        ((IRelayCommand)DisconnectCommand).NotifyCanExecuteChanged();
    }

    private void Raise([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null) {
        if (!EqualityComparer<T>.Default.Equals(field, value)) {
            field = value;
            Raise(name);
        }
    }
}
