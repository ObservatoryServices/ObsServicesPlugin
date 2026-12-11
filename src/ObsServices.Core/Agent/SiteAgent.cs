using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using ObsServices.Core.Imaging;
using ObsServices.Core.Logging;
using ObsServices.Core.Protocol;
using ObsServices.Core.Telemetry;

namespace ObsServices.Core.Agent;

/// <summary>
/// The hardware side of the telescope_control protocol: a site agent over the WebSocket at
/// <c>/ws/agent/{site}</c>. Subclass, override <see cref="StateAsync"/> (what your devices read right
/// now, addressed to the entities the manifest lists), <see cref="RunTaskAsync"/> (carry out an
/// observation, reporting frames as you go) and the command hooks you support, then
/// <see cref="RunAsync"/>. The base class keeps the socket up, reconnects with backoff, replays
/// telemetry that could not be sent during an outage (the service de-duplicates on timestamp),
/// publishes state at a cadence, dispatches what the service sends down and acknowledges commands.
/// Mirrors <c>observatory.agent.Agent</c> in the service's Python package.
/// </summary>
public abstract class SiteAgent {
    private const int MaxFrameBytes = 8 * 1024 * 1024;

    private readonly CancellationTokenSource stopping = new();
    private readonly SemaphoreSlim sendLock = new(1, 1);
    // the outbox: what must be heard first (task outcomes, acks, events, frame announcements), then the
    // freshest telemetry sample, then the telemetry backlog oldest first; see PeekOutbound
    private readonly List<Up> urgent = new();
    private readonly Queue<StateMsg> telemetry = new();
    private StateMsg? latestTelemetry;
    private readonly Dictionary<string, StateMsg> pendingOutcomes = new();
    private readonly SemaphoreSlim outboxSignal = new(0, int.MaxValue);
    private readonly HashSet<string> notMine = new();
    private readonly Dictionary<string, int> starts = new();
    private readonly Queue<string> startsOrder = new();
    private volatile bool stopRequested;
    private double connectedSince;
    private readonly Dictionary<string, (TaskHandle Handle, Task Run)> tasks = new();
    private readonly List<TaskHandle> queue = new();
    private readonly SemaphoreSlim queueSignal = new(0, int.MaxValue);
    private TaskHandle? current;
    private TaskRunner runner = TaskRunner.Agent;
    private readonly object gate = new();
    private readonly HashSet<string> uploading = new();
    private readonly Queue<(double T, long Bytes)> sent = new();
    private readonly List<Task> grants = new(); // uploads in flight
    private ClientWebSocket? socket;
    private HttpClient? uploadHttp;
    private HttpClient? logHttp;

    protected SiteAgent(string baseUrl, string siteId, string token) {
        BaseUrl = baseUrl.TrimEnd('/');
        SiteId = siteId;
        Token = token;
        UploadRate.Changed += _ => {
            lock (gate) RetuneRates();
        };
        Journal = new Journal();
    }

    // ---- identity and tuning ------------------------------------------------------------------

    /// <summary>Reported in <c>hello</c>.</summary>
    public string Name { get; set; } = "observatory-dotnet";

    public string Version { get; set; } = "0.1.0";

    public List<string> Capabilities { get; } = new();

    /// <summary>How often <see cref="StateAsync"/> is published.</summary>
    public TimeSpan StateInterval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Longest pause between reconnection attempts (doubles from one second).</summary>
    public TimeSpan ReconnectMax { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Give up on a handshake that has not completed in this long and retry.</summary>
    public TimeSpan ConnectTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>WebSocket ping cadence; the service answers with pongs.</summary>
    public TimeSpan KeepAliveInterval { get; set; } = TimeSpan.FromSeconds(20);

    /// <summary>
    /// A ping unanswered for this long closes the socket and triggers a reconnect, so a half-open
    /// connection (cable pulled, NAT entry gone) is noticed within about a minute instead of whenever
    /// TCP gives up. Enforced on .NET 9 and later; on .NET 8 the runtime has no such timeout and a
    /// half-open socket is only noticed when TCP reports it.
    /// </summary>
    public TimeSpan KeepAliveTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A single message not accepted by the socket within this long means the link is stalled (the service
    /// stopped reading, or the uplink is choked): the socket is abandoned and the message kept for the next
    /// session. Sampling never waits on a send, so a stall costs no readings.
    /// </summary>
    public TimeSpan SendTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>How many tasks the agent counts starts of (the attempt a frame is stamped with).</summary>
    public int FinishedMemory { get; set; } = 500;

    /// <summary>
    /// The commands this agent was sent and what came of each, and how each task ended (protocol v13; see
    /// <see cref="Agent.Journal"/>). In memory unless the host gives it one on disk before <see cref="RunAsync"/>.
    /// </summary>
    public Journal Journal {
        get => journal;
        set {
            journal = value ?? throw new ArgumentNullException(nameof(value));
            var path = value.Path;
            value.Failed = e => {
                // loud, but once a minute: every command would say it again
                var now = Now();

                if (now - journalSaidAt >= 60) {
                    journalSaidAt = now;
                    Log(Level.Error, $"journal {path}: cannot be written ({e.Message}); commands safe to repeat, and stop, park and close, are still carried out, others are refused until it can", e);
                }
            };
        }
    }

    private Journal journal = null!;
    private double journalSaidAt = double.NegativeInfinity;

    /// <summary>
    /// Who starts tasks. <see cref="TaskRunner.Agent"/>: this agent, as its turn comes (<see cref="RunTaskAsync"/>).
    /// <see cref="TaskRunner.External"/>: tasks are accepted and queued but only started by a host that claims them
    /// (<see cref="ClaimNextTaskAsync"/>), such as a sequencer instruction the user loops. Switching back to the
    /// agent starts whatever waits.
    /// </summary>
    public TaskRunner Runner {
        get => runner;
        set {
            runner = value;

            if (value == TaskRunner.Agent) {
                Pump();
            }
        }
    }

    /// <summary>In <see cref="TaskRunner.External"/> mode: true while a host is waiting for or running a task (the <c>runner</c> telemetry reads <c>sequence</c> rather than <c>waiting</c>).</summary>
    public bool ExternalRunnerActive { get; set; }

    /// <summary>
    /// The user's cap on upload bandwidth for all frame uploads together, bytes per second; null = none.
    /// Uploads share the uplink with telemetry, and an unpaced upload of a large frame can starve it.
    /// </summary>
    public long? UploadRateCapBps {
        get => UploadRate.Ceiling;
        set => UploadRate.Ceiling = value;
    }

    /// <summary>
    /// Learns the upload rate from the socket's own health (slow sends and stalls) while uploads run; on by
    /// default. Off, uploads use <see cref="UploadRateCapBps"/> alone. The learned rate is
    /// <see cref="UploadRateController.Current"/>; subscribe to its <c>Changed</c> to remember it.
    /// </summary>
    public bool UploadRateAuto { get; set; } = true;

    public UploadRateController UploadRate { get; } = new();

    /// <summary>What uploads may use right now, bytes per second; null = unlimited.</summary>
    public long? EffectiveUploadRateBps => UploadRateAuto ? UploadRate.Effective : UploadRate.Ceiling is { } c && c > 0 ? c : null;

    /// <summary>Uploads wait until the socket has been up this long, so a link that just came back carries telemetry first.</summary>
    public TimeSpan UploadSettleDelay { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How often, while connected, frames the spool still holds with no upload under way are announced again. The
    /// service grants or releases each one; a frame it never heard of (the announcement lost with the link or a
    /// restart) becomes known. Also done right after every welcome.
    /// </summary>
    public TimeSpan SpoolResyncInterval { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>At most this many re-announcements per resync, oldest first.</summary>
    public int SpoolResyncBatch { get; set; } = 50;

    /// <summary>
    /// The pipeline is fed, not just swept: once every granted frame is uploading or done and a lane is free, the
    /// next batch of held frames is announced at once, no sooner than this after the last one.
    /// </summary>
    public TimeSpan SpoolResyncMinSpacing { get; set; } = TimeSpan.FromSeconds(30);

    private double lastResync = double.NegativeInfinity;

    /// <summary>Why the last connection attempt or session ended, for status displays. Null while healthy.</summary>
    public string? LastError { get; private set; }

    /// <summary>Connection attempts that failed since the last successful one.</summary>
    public int ConsecutiveFailures { get; private set; }

    /// <summary>Telemetry messages kept for replay while the service is unreachable.</summary>
    public int BacklogLimit { get; set; } = 20_000;

    /// <summary>
    /// The frames this agent holds for the service. Attach one before <see cref="RunAsync"/> to announce
    /// frames (<see cref="AnnounceImageAsync(byte[], FrameInfo)"/>), honour upload grants and report the
    /// inventory after every reconnect; <c>hello</c> then declares <c>images:spool</c>. Null: no images.
    /// </summary>
    public FrameSpool? Spool { get; set; }

    /// <summary>
    /// Where this agent's log lines wait for the service (protocol v8). Attach one before <see cref="RunAsync"/>:
    /// <c>hello</c> then declares <c>logs</c>, a <see cref="LogShipper"/> posts the spool's batches for as long as the
    /// agent runs, and <c>log_level</c> requests from the service raise what a source sends. The host feeds the spool
    /// (<see cref="LogSpool.Write"/>); the base <see cref="Log"/> does too when nothing overrides it. Null: no logs.
    /// </summary>
    public LogSpool? Logs { get; set; }

    /// <summary>The shipper posting <see cref="Logs"/>, while <see cref="RunAsync"/> runs; for status.</summary>
    public LogShipper? LogShipper { get; private set; }

    /// <summary>
    /// <b>Telemetry's record</b> (<see cref="TelemetryRecord"/>; the site computer is its only writer): every value this agent reports
    /// is written into it at the moment it is reported, link or no link (what is said of a task excepted: that is the service's to
    /// record, as its instrument's slot), sealed on disk into hourly blocks and five-minute segments and sent on its own connection to
    /// <c>/agent/{site}/telemetry/…</c>, a block kept until the service says it is stored. The host gives it one on disk before
    /// <see cref="RunAsync"/>, which starts it and closes it (the hour so far sent as a segment). Null: no record, and the service,
    /// once it reads history from blocks, keeps nothing of this agent's channels.
    /// </summary>
    public TelemetryRecord? Record { get; set; }

    /// <summary>How long <see cref="RunAsync"/>, as it returns, gives the record to send what it holds; the rest waits on disk.</summary>
    public TimeSpan RecordCloseTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How many times an upload is retried through network trouble (5xx, resets, timeouts).</summary>
    public int UploadAttempts { get; set; } = 5;

    /// <summary>Per-request timeout of the upload client. A chunk is 8 MiB at most, so two minutes covers a slow link.</summary>
    public TimeSpan UploadTimeout { get; set; } = TimeSpan.FromMinutes(2);

    public string BaseUrl { get; }

    public string SiteId { get; }

    protected string Token { get; }

    // ---- the site as the service describes it --------------------------------------------------

    /// <summary>Set from <c>welcome</c> and every later <c>manifest</c> frame.</summary>
    public Manifest Manifest { get; private set; } = new();

    /// <summary>Service clock minus local clock, seconds, from <c>welcome</c>.</summary>
    public double ServerTimeOffset { get; private set; }

    /// <summary>Set while the socket is open and <c>hello</c> has been sent.</summary>
    public AsyncSignal Connected { get; } = new();

    /// <summary>Set once the site's manifest has arrived and <see cref="OnManifestAsync"/> has run for it.</summary>
    public AsyncSignal Ready { get; } = new();

    public bool IsConnected => Connected.IsSet;

    public IReadOnlyList<InstrumentInfo> Instruments => Manifest.Instruments;

    /// <summary>An entity by id or by assembly instance name.</summary>
    public Entity Entity(string key) => Manifest.Entity(key) ?? Manifest.Instance(key) ?? throw new KeyNotFoundException(key);

    /// <summary>By id, mount instance name or name; the first instrument when <paramref name="key"/> is null.</summary>
    public InstrumentInfo Instrument(string? key = null) {
        if (key == null) {
            return Manifest.Instruments.FirstOrDefault() ?? throw new KeyNotFoundException("this site has no instrument");
        }

        return Manifest.Instrument(key) ?? throw new KeyNotFoundException(key);
    }

    /// <summary>A stable id for a device this agent declares (see <see cref="Channels.DeviceEntityId"/>).</summary>
    public string DeviceId(string name) => Channels.DeviceEntityId(SiteId, name);

    public string SiteEntityId => Channels.SiteEntityId(SiteId);

    public string AgentEntityId => Channels.AgentEntityId(SiteId);

    /// <summary>Unix seconds now; the stamp every published message carries.</summary>
    public virtual double Now() => Timestamp.Now();

    // ---- things to implement -------------------------------------------------------------------

    /// <summary>
    /// Entities this agent adds (kind <c>device</c>, ids from <see cref="DeviceId"/>) or annotates (a
    /// known id with extra properties the library does not list). Sent in <c>hello</c>.
    /// </summary>
    protected virtual IEnumerable<Entity> Entities() => Array.Empty<Entity>();

    /// <summary>
    /// Current readings, addressed to entity ids with the property names of the manifest and
    /// <see cref="Channels"/>. Return null to publish nothing this round; the timestamp is filled in
    /// when zero. Called every <see cref="StateInterval"/> once the manifest has arrived.
    /// </summary>
    protected virtual Task<StateMsg?> StateAsync(CancellationToken cancellationToken) => Task.FromResult<StateMsg?>(null);

    /// <summary>
    /// Which agent of the site this connection is (v12, from <c>welcome</c>): the <c>agent</c> of the manifest's
    /// bindings that are this agent's own. Empty before the first welcome.
    /// </summary>
    public string AgentKey { get; private set; } = string.Empty;

    /// <summary>
    /// Say what this agent reaches now (v12): the whole list, bound or not. An agent that lists the
    /// <see cref="Endpoint.Capability"/> capability sends it after every manifest and again when the list changes;
    /// what it then reports under an endpoint's key is put on the part the endpoint is bound to.
    /// </summary>
    public Task ReportEndpointsAsync(IEnumerable<Endpoint> endpoints) => SendAsync(new EndpointsMsg { Endpoints = endpoints.ToList() });

    /// <summary>What this agent reaches now, for an agent that reports endpoints (v12); null for one that addresses the site's entities itself.</summary>
    protected virtual IReadOnlyList<Endpoint>? EndpointsNow() => null;

    /// <summary>
    /// Show which physical thing an endpoint is (v12): something harmless a person at the hardware can see. Throw
    /// <see cref="NotSupportedException"/> for one that has no such thing; any exception is said in an event.
    /// </summary>
    protected virtual Task OnIdentifyAsync(string endpoint, CancellationToken cancellationToken) => throw new NotSupportedException("this agent has no way to show which thing it is");

    /// <summary>Whether a task handed over is this agent's to run. One that is not is left alone, unanswered: the service hands it to whoever drives its instrument.</summary>
    protected virtual bool IsMine(ObservationTask task) => true;

    /// <summary>The site's entities arrived or changed. <see cref="Manifest"/> is already set.</summary>
    protected virtual Task OnManifestAsync(Manifest manifest, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// Run a task that carries a program (<c>handle.Task.Program</c>, body included). Called instead
    /// of <see cref="RunTaskAsync"/> for those. The default declines, which reports <c>skipped</c>;
    /// the service only sends program tasks to agents whose <see cref="Capabilities"/> list
    /// <c>program:&lt;format&gt;</c>.
    /// </summary>
    protected virtual Task RunProgramAsync(TaskHandle handle) =>
        throw new NotSupportedException($"this agent does not run {handle.Task.Program?.Format} programs");

    /// <summary>
    /// The service wants properties of an entity set (several at once when they belong together,
    /// like <c>ra_deg</c> and <c>dec_deg</c>). For a move that takes time return
    /// <see cref="SetReply.Accepted"/> and call <see cref="SetDoneAsync"/> or <see cref="SetFailedAsync"/>
    /// with the request id afterwards. Throw to report <c>rejected</c> with the exception's text.
    /// </summary>
    protected virtual Task<SetReply> OnSetAsync(string requestId, string entity, IReadOnlyDictionary<string, Value> values, CancellationToken cancellationToken) =>
        Task.FromResult(SetReply.Unsupported("this agent does not set properties"));

    /// <summary>
    /// Decide whether to take a task at all, before it is reported running. Return false with a
    /// reason to have it reported as <c>skipped</c> (the service hands it to another agent or leaves
    /// it to the operator). Default: accept everything.
    /// </summary>
    protected virtual bool AcceptTask(ObservationTask task, out string? reason) {
        if (task.Program is { } program && !Capabilities.Contains(ProgramRef.Capability(program.Format))) {
            reason = $"this agent does not run {program.Format} programs";
            return false;
        }

        // the service translates moving targets for agents that do not list the kind; one that arrives
        // untranslated is one this agent cannot follow
        if (task.Target.Body is { } body && !Capabilities.Contains(Body.Capability(body.Kind))) {
            reason = $"this agent does not follow {body.Kind} targets";
            return false;
        }

        reason = null;
        return true;
    }

    /// <summary>
    /// Carry out one observation. Return normally for <c>completed</c>; throw for <c>failed</c>;
    /// watch <see cref="TaskHandle.Cancelled"/> and return (or throw <see cref="OperationCanceledException"/>)
    /// when it fires, which is reported as <c>cancelled</c>.
    /// </summary>
    protected abstract Task RunTaskAsync(TaskHandle handle);

    /// <summary>
    /// Handle a command (<see cref="CommandKinds"/>). The service keeps a record of every command and what is
    /// returned here moves it on, as the answers to a set do: <see cref="CommandReply.Done"/> once the command
    /// <b>is carried out</b>; <see cref="CommandReply.Accepted"/> for one that takes time, with the work that
    /// ends when it is so (<c>accepted</c> now, <c>done</c> then, <c>rejected</c> with the exception's text if it
    /// throws, <c>superseded</c> for a <see cref="CommandSupersededException"/>). Throw
    /// <see cref="NotSupportedException"/> for kinds this agent does not do (<c>unsupported</c>); any other
    /// exception refuses it (<c>rejected</c>).
    /// </summary>
    protected virtual Task<CommandReply> OnCommandAsync(Command command, CancellationToken cancellationToken) => throw new NotSupportedException(command.Kind);

    /// <summary>The service's preferred order for the open tasks on an instrument.</summary>
    protected virtual Task OnPlanAsync(string? instrument, IReadOnlyList<string> order, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>
    /// The service wants these frames (hook). The default uploads every granted hash the spool holds,
    /// <c>max_concurrency</c> at a time, in the background, retrying through network trouble; override to
    /// schedule uploads yourself (<see cref="FrameUploader.UploadAsync"/> does one).
    /// </summary>
    protected virtual Task OnImageGrantAsync(ImageGrant grant) => RunGrantAsync(grant);

    /// <summary>
    /// The service holds these frames durably (hook, default no-op). Called with the entries still in the
    /// spool; afterwards the spool forgets them and deletes the files it owns when allowed.
    /// </summary>
    protected virtual Task OnImageReleasedAsync(IReadOnlyList<SpoolEntry> entries) => Task.CompletedTask;

    /// <summary>Diagnostics. Hosts forward these to their own log; the default writes them to <see cref="Logs"/> when attached.</summary>
    protected virtual void Log(Level level, string message, Exception? exception = null) {
        Logs?.Write(level switch { Level.Error => LogLevel.Error, Level.Warn => LogLevel.Warn, _ => LogLevel.Info }, "plugin.agent", exception == null ? message : $"{message}: {exception.Message}", CurrentTaskId);
    }

    /// <summary>The service asked for more (or less) of a log source until <paramref name="request"/>.Until (hook). The spool is already told; the default does nothing more.</summary>
    protected virtual Task OnLogLevelAsync(LogLevelRequest request, CancellationToken cancellationToken) => Task.CompletedTask;

    // ---- lifecycle ------------------------------------------------------------------------------

    /// <summary>Keep the connection up until <see cref="Stop"/> is called or the token fires.</summary>
    public async Task RunAsync(CancellationToken cancellationToken = default) {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stopping.Token);
        var ct = linked.Token;
        var delay = TimeSpan.FromSeconds(1);
        var uri = new Uri(WebSocketUrl());
        // Sampling runs for the agent's whole life, not per session: during an outage the readings
        // go into the backlog and the site's history has no hole once the service is back.
        var publisher = PublishLoopAsync(ct);
        Task? shipping = null;

        if (Logs != null) {
            // logs leave on their own connection, whatever the socket does; they are the one thing that must get out
            // when the socket is the trouble
            logHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
            LogShipper = new LogShipper(Logs, logHttp, BaseUrl, SiteId, Token) { Log = (level, message) => Log(level == LogLevel.Error ? Level.Error : Level.Warn, message) };
            shipping = LogShipper.RunAsync(ct);
        }

        if (Record is { } record) {
            // the record is written whatever the socket does, from the first value on
            record.Say ??= RecordSaid;

            try {
                record.Start();
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                Log(Level.Error, $"telemetry: the record cannot be begun ({e.Message}); what is reported now is not kept", e);
            }
        }

        while (!ct.IsCancellationRequested) {
            using var ws = new ClientWebSocket();

            try {
                ws.Options.SetRequestHeader("Authorization", $"Bearer {Token}");
                ws.Options.KeepAliveInterval = KeepAliveInterval;
#if NET9_0_OR_GREATER
                ws.Options.KeepAliveTimeout = KeepAliveTimeout;
#endif
                ws.Options.CollectHttpResponseDetails = true;

                using (var handshake = CancellationTokenSource.CreateLinkedTokenSource(ct)) {
                    handshake.CancelAfter(ConnectTimeout);

                    try {
                        await ws.ConnectAsync(uri, handshake.Token).ConfigureAwait(false);
                    } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
                        throw new TimeoutException($"no handshake within {ConnectTimeout.TotalSeconds:0}s");
                    }
                }

                delay = TimeSpan.FromSeconds(1);
                ConsecutiveFailures = 0;
                LastError = null;
                var opened = DateTime.UtcNow;

                try {
                    await SessionAsync(ws, ct).ConfigureAwait(false);
                } catch (Exception e) when (!ct.IsCancellationRequested) {
                    Log(Level.Warn, $"agent socket: session ended after {Describe(DateTime.UtcNow - opened)}: {DescribeFailure(ws, e)}");
                    throw;
                }

                LastError = "connection closed by the service";
                Log(Level.Info, $"agent socket: closed by the service after {Describe(DateTime.UtcNow - opened)}");
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                break;
            } catch (Exception e) {
                Connected.Reset();
                socket = null;

                if (ct.IsCancellationRequested) {
                    break;
                }

                ConsecutiveFailures++;
                LastError = DescribeFailure(ws, e);
                Log(Level.Warn, $"agent socket: {LastError}; reconnecting in {delay.TotalSeconds:0}s", e);

                try {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                } catch (OperationCanceledException) {
                    break;
                }

                delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, ReconnectMax.TotalSeconds));
            }
        }

        Connected.Reset();
        socket = null;
        await CancelAllAsync().ConfigureAwait(false);

        try {
            await publisher.ConfigureAwait(false);
        } catch (OperationCanceledException) {
        }

        if (Record is { } closing) {
            try {
                // the hour so far leaves as a segment; what is not sent in time stays on disk for the next run
                await closing.CloseAsync(RecordCloseTimeout).ConfigureAwait(false);
            } catch (Exception e) {
                Log(Level.Warn, $"telemetry: closing the record: {e.Message}", e);
            }
        }

        uploadHttp?.Dispose();
        uploadHttp = null;

        if (shipping != null) {
            try {
                await shipping.ConfigureAwait(false);
            } catch (OperationCanceledException) {
            }

            LogShipper = null;
            logHttp?.Dispose();
            logHttp = null;
        }
    }

    /// <summary>Ask <see cref="RunAsync"/> to return. Running tasks see their <see cref="TaskHandle.Cancelled"/> fire.</summary>
    /// <summary>Ask <see cref="RunAsync"/> to return now. Prefer <see cref="StopAsync"/>, which lets the final task statuses leave first.</summary>
    public void Stop() => stopping.Cancel();

    /// <summary>
    /// Stop gracefully: running and queued tasks are cancelled with "agent stopped" while the socket is still up,
    /// the outbox is given <paramref name="grace"/> to drain, then the connection is dropped. A status that leaves
    /// now is one the service need not hand the task over again for.
    /// </summary>
    public async Task StopAsync(TimeSpan? grace = null) {
        stopRequested = true;
        // the running and queued tasks are said cancelled ("agent stopped"), which the service takes as their end, as it
        // does from the Python agent; the journal keeps them begun, not ended, so one whose cancel never reached the
        // service and that it hands over again after a restart is carried on
        CancelRunningTasks(ended: false);
        var deadline = DateTime.UtcNow + (grace ?? TimeSpan.FromSeconds(3));

        while (DateTime.UtcNow < deadline && IsConnected && (Pending > 0 || RunningTasks.Count > 0)) {
            await Task.Delay(50).ConfigureAwait(false);
        }

        stopping.Cancel();
    }

    public bool IsStopping => stopRequested || stopping.IsCancellationRequested;

    private static string Describe(TimeSpan d) => d.TotalSeconds < 90 ? $"{d.TotalSeconds:0}s" : $"{d.TotalMinutes:0.#}min";

    /// <summary>A refused handshake names its HTTP status, so a bad token reads differently from a down server.</summary>
    private static string DescribeFailure(ClientWebSocket ws, Exception e) {
        var status = ws.HttpStatusCode;

        if (status != 0 && (int)status != 101) {
            var hint = (int)status switch {
                401 => " (the agent token was refused: mint a new one for this site)",
                403 => " (forbidden)",
                404 => " (no such site)",
                _ => string.Empty,
            };
            return $"service answered {(int)status} {status}{hint}";
        }

        return e.Message;
    }

    private string WebSocketUrl() {
        var ws = BaseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? "wss://" + BaseUrl[8..]
            : BaseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ? "ws://" + BaseUrl[7..]
            : BaseUrl;
        return $"{ws}/ws/agent/{SiteId}";
    }

    private async Task SessionAsync(ClientWebSocket ws, CancellationToken ct) {
        socket = ws;
        var capabilities = Capabilities.ToList();

        if (Spool != null && !capabilities.Contains(Images.Capability)) {
            capabilities.Add(Images.Capability);
        }

        if (Logs != null && !capabilities.Contains(Protocol.Logs.Capability)) {
            capabilities.Add(Protocol.Logs.Capability);
        }

        var hello = new Hello { Agent = Name, Version = Version, Protocol = ProtocolJson.Version, Capabilities = capabilities, Entities = Entities().ToList() };
        await SendRawAsync(ws, hello, ct).ConfigureAwait(false);

        // what this agent reaches goes out with the hello, ahead of everything the outage swallowed: the backlog says
        // its values under endpoints' keys, and the service can only put them on their parts once it knows the keys
        if (EndpointsNow() is { } reached) {
            await SendRawAsync(ws, new EndpointsMsg { Endpoints = reached.ToList() }, ct).ConfigureAwait(false);
        }

        int waiting;

        lock (gate) {
            waiting = urgent.Count + telemetry.Count + (latestTelemetry == null ? 0 : 1);
        }

        Log(Level.Info, waiting == 0 ? "agent socket: connected" : $"agent socket: connected; replaying {waiting} message(s) the outage swallowed");
        connectedSince = Now();
        Connected.Set();

        // the sender drains the outbox (the backlog first, then whatever is published from now on); when it
        // fails, the stalled socket is abandoned and the receive loop below is cut short with the sender's error
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Exception? sendError = null;
        var sender = SendLoopAsync(ws, session.Token);
        _ = sender.ContinueWith(t => {
            if (t.IsFaulted) {
                sendError = t.Exception!.GetBaseException();
            }

            session.Cancel();
        }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        try {
            await ReceiveLoopAsync(ws, session.Token).ConfigureAwait(false);
        } catch (OperationCanceledException) when (!ct.IsCancellationRequested && sendError != null) {
            throw sendError;
        } finally {
            session.Cancel();

            try {
                await sender.ConfigureAwait(false);
            } catch (Exception) {
                // reported through sendError or irrelevant once the session is over
            }

            Connected.Reset();
            socket = null;
            PruneOutbox();
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken ct) {
        try {
            var buffer = new ArraySegment<byte>(new byte[64 * 1024]);
            using var frame = new MemoryStream();

            while (!ct.IsCancellationRequested) {
                frame.SetLength(0);
                WebSocketReceiveResult result;

                do {
                    result = await ws.ReceiveAsync(buffer, ct).ConfigureAwait(false);

                    if (result.MessageType == WebSocketMessageType.Close) {
                        return;
                    }

                    frame.Write(buffer.Array!, buffer.Offset, result.Count);

                    if (frame.Length > MaxFrameBytes) {
                        throw new InvalidOperationException("frame larger than 8 MiB");
                    }
                } while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text) {
                    continue;
                }

                var text = Encoding.UTF8.GetString(frame.GetBuffer(), 0, (int)frame.Length);
                Down message;

                try {
                    message = ProtocolJson.DecodeDown(text);
                } catch (JsonException e) {
                    Log(Level.Warn, $"ignoring unreadable frame: {e.Message}", e);
                    continue;
                }

                if (DropForTest?.Invoke(message) == true) {
                    continue;
                }

                await DispatchAsync(message, ct).ConfigureAwait(false);
            }
        } finally {
            Connected.Reset();
            socket = null;
        }
    }

    private async Task PublishLoopAsync(CancellationToken ct) {
        await Ready.WaitAsync(ct).ConfigureAwait(false);

        while (!ct.IsCancellationRequested) {
            try {
                var state = await StateAsync(ct).ConfigureAwait(false);
                state = AddUploaderState(state);
                UploadRate.Tick(Now(), Uploading.Count > 0, UploadRateBps(UploadRate.Window.TotalSeconds));

                if (IsConnected && (Now() - lastResync >= SpoolResyncInterval.TotalSeconds || ResyncWouldFeedALane())) {
                    await ResyncSpoolAsync().ConfigureAwait(false);
                }

                if (state != null && state.State.Count > 0) {
                    if (state.T == 0) {
                        state.T = Now();
                    }

                    RecordState(state);
                    EnqueueTelemetry(state);
                }
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                return;
            } catch (Exception e) {
                // keep publishing even if one read fails
                Log(Level.Warn, $"state: {e.Message}", e);
            }

            await Task.Delay(StateInterval, ct).ConfigureAwait(false);
        }
    }

    // ---- sending --------------------------------------------------------------------------------

    /// <summary>Send property values now, outside the <see cref="StateAsync"/> cadence.</summary>
    public Task PublishAsync(StateMsg state) {
        if (state.T == 0) {
            state.T = Now();
        }

        RecordState(state);
        return SendAsync(state);
    }

    /// <summary>
    /// Record one sample in telemetry's record, <b>not</b> over the socket: <paramref name="channel"/> is
    /// <c>&lt;entity&gt;.&lt;property&gt;</c>, <paramref name="t"/> the moment (unix seconds; null: now). For values measured faster than
    /// the state is sent. False when not taken (no record, a number that is not finite, a name the service cannot key, stamped too
    /// far ahead, or late for an hour already sealed).
    /// </summary>
    public bool RecordSample(string channel, Value value, double? t = null) {
        try {
            return Record?.Record(channel, t ?? Now(), value) ?? false;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return false;
        }
    }

    /// <summary>What a state message says, in the record: under the part an endpoint of this agent is bound to, as the service records it.</summary>
    private void RecordState(StateMsg state) {
        if (Record is not { } record || state.OfTask || state.State.Count == 0) {
            return;
        }

        try {
            IReadOnlyDictionary<string, Dictionary<string, Value>> named = state.State;

            if (AgentKey.Length > 0 && state.State.Keys.Any(k => Manifest.BoundTo(AgentKey, k) != null)) {
                var renamed = new Dictionary<string, Dictionary<string, Value>>();

                foreach (var (key, props) in state.State) {
                    var entity = Manifest.BoundTo(AgentKey, key)?.Entity is { Length: > 0 } e ? e : key;

                    if (!renamed.TryGetValue(entity, out var into)) {
                        renamed[entity] = into = new Dictionary<string, Value>();
                    }

                    foreach (var (p, v) in props) {
                        into[p] = v;
                    }
                }

                named = renamed;
            }

            record.RecordState(state.T, named);
        } catch (Exception e) {
            // recording must never stop the agent reporting
            Log(Level.Warn, $"telemetry: state not recorded: {e.Message}", e);
        }
    }

    /// <summary>What telemetry's record must tell a person (a block lost to a full spool, a file the service refused): a log line, and an event in the site's log.</summary>
    private void RecordSaid(string level, string message) {
        var l = level switch {
            "error" => Level.Error,
            "warn" => Level.Warn,
            _ => Level.Info,
        };
        Log(l, message);

        if (l != Level.Info) {
            _ = EventAsync(message, l);
        }
    }

    /// <summary>
    /// Add or annotate entities after <c>hello</c>: for a known entity id the properties are merged
    /// (a wheel's real filter list as <c>values</c>, what the agent can set as <c>writable</c>); a new
    /// id adds a device. The service keeps the declaration with the site.
    /// </summary>
    public Task DeclareEntitiesAsync(IEnumerable<Entity> entities) => SendAsync(new EntitiesMsg { Entities = entities.ToList() });

    /// <summary>Second answer to a set that was accepted: it got there.</summary>
    public Task SetDoneAsync(string requestId, string? message = null, Dictionary<string, Value>? observed = null) =>
        AnswerAsync(requestId, SetStatus.Done, message, observed);

    /// <summary>The last answer to a set, whatever it is; a <c>done</c> goes out behind the state that shows it.</summary>
    public async Task SetEndAsync(string requestId, SetReply reply, CancellationToken ct = default) {
        if (reply.Status == SetStatus.Done) {
            await PublishStateNowAsync(ct).ConfigureAwait(false);
        }

        await AnswerAsync(requestId, reply.Status, reply.Message, reply.Observed).ConfigureAwait(false);
    }

    /// <summary>Second answer to a set that was accepted: it did not get there.</summary>
    public Task SetFailedAsync(string requestId, string message) => AnswerAsync(requestId, SetStatus.Rejected, message);

    /// <summary>
    /// An answer to a command or a set. A last word goes in the journal before it is said, so a copy of the command
    /// the service sends again (because this answer was lost) is told the same, and not carried out again.
    /// </summary>
    private Task AnswerAsync(string commandId, SetStatus status, string? message, Dictionary<string, Value>? observed = null) {
        if (status.IsTerminal()) {
            try {
                Journal.Done(commandId, status, message, observed);
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                Log(Level.Error, $"journal: could not write how command {commandId} ended: {e.Message}", e);
            }
        }

        return SendAsync(Ack.ForSet(commandId, status, message, observed, Now()));
    }

    /// <summary>Convenience: one entity's properties.</summary>
    public Task PublishAsync(string entityId, IEnumerable<KeyValuePair<string, Value>> properties) {
        var m = new StateMsg(Now());

        foreach (var (property, value) in properties) {
            m.Set(entityId, property, value);
        }

        RecordState(m);
        return SendAsync(m);
    }

    public Task EventAsync(string message, Level level = Level.Info) => SendAsync(new Event { T = Now(), Level = level, Message = message });

    /// <summary>
    /// Queue a message for the sender. Never waits on the socket: a stalled or absent link costs the caller
    /// nothing, and the message goes out when the link is back (the kinds the service replays, that is; an
    /// ack for a session that is gone is dropped with it, see <see cref="PruneOutbox"/>). Everything sent
    /// this way goes ahead of telemetry: when a struggling link only takes a few messages per session, the
    /// service hears how tasks ended and which frames exist before it hears the history.
    /// </summary>
    private Task SendAsync(Up message) {
        lock (gate) {
            while (urgent.Count >= BacklogLimit) {
                urgent.RemoveAt(0);
            }

            urgent.Add(message);
        }

        outboxSignal.Release();
        return Task.CompletedTask;
    }

    /// <summary>
    /// A task's outcome, re-published because the service handed the task over again: one such message per
    /// task waits at a time; a newer one replaces an older one still unsent.
    /// </summary>
    private void SendOutcome(string taskId, StateMsg update) {
        lock (gate) {
            if (pendingOutcomes.TryGetValue(taskId, out var old)) {
                urgent.Remove(old);
            }

            pendingOutcomes[taskId] = update;
            urgent.Add(update);
        }

        outboxSignal.Release();
    }

    /// <summary>A periodic sample: the newest one goes out ahead of the backlog, so the site's live state is current the moment the link is back.</summary>
    private void EnqueueTelemetry(StateMsg sample) {
        lock (gate) {
            if (latestTelemetry != null) {
                while (telemetry.Count >= BacklogLimit) {
                    telemetry.Dequeue();
                }

                telemetry.Enqueue(latestTelemetry);
            }

            latestTelemetry = sample;
        }

        outboxSignal.Release();
    }

    /// <summary>Messages waiting to be sent (the backlog while the link is down).</summary>
    public int Pending {
        get {
            lock (gate) return urgent.Count + telemetry.Count + (latestTelemetry == null ? 0 : 1);
        }
    }

    /// <summary>The next message to send, in priority order: urgent, the freshest sample, then the backlog oldest first. Under <see cref="gate"/>.</summary>
    internal Up? PeekOutbound() {
        if (urgent.Count > 0) {
            return urgent[0];
        }

        if (latestTelemetry != null) {
            return latestTelemetry;
        }

        return telemetry.Count > 0 ? telemetry.Peek() : null;
    }

    /// <summary>Drop <paramref name="sent"/> from whichever lane holds it, once it is on the wire. Under <see cref="gate"/>.</summary>
    internal void DequeueOutbound(Up sent) {
        if (urgent.Count > 0 && ReferenceEquals(urgent[0], sent)) {
            urgent.RemoveAt(0);

            if (sent is StateMsg m) {
                foreach (var (id, pending) in pendingOutcomes.Where(kv => ReferenceEquals(kv.Value, m)).ToList()) {
                    pendingOutcomes.Remove(id);
                }
            }
        } else if (ReferenceEquals(latestTelemetry, sent)) {
            latestTelemetry = null;
        } else if (telemetry.Count > 0 && ReferenceEquals(telemetry.Peek(), sent)) {
            telemetry.Dequeue();
        }
    }

    /// <summary>For tests: a sample into the telemetry lane, as the publish loop puts it.</summary>
    internal void EnqueueTelemetryForTest(StateMsg sample) => EnqueueTelemetry(sample);

    /// <summary>For tests: a message from the service this returns true for is lost on the way, as on a link that misbehaves.</summary>
    internal Func<Down, bool>? DropForTest { get; set; }

    /// <summary>For tests: the agent stops in the middle, as <see cref="RunAsync"/> does when it ends.</summary>
    internal Task StopForTestAsync() {
        stopRequested = true;
        stopping.Cancel();
        return CancelAllAsync();
    }

    /// <summary>For tests: take the next outbound message as the sender would.</summary>
    internal Up? TakeOutbound() {
        lock (gate) {
            var next = PeekOutbound();

            if (next != null) {
                DequeueOutbound(next);
            }

            return next;
        }
    }

    /// <summary>After a session: keep what the service replays by timestamp, drop what only made sense in that session.</summary>
    private void PruneOutbox() {
        lock (gate) {
            urgent.RemoveAll(m => m is not (StateMsg or Event or ImageCaptured));
        }
    }

    private async Task SendLoopAsync(ClientWebSocket ws, CancellationToken ct) {
        while (!ct.IsCancellationRequested) {
            Up? next;

            lock (gate) {
                next = PeekOutbound();
            }

            if (next == null) {
                await outboxSignal.WaitAsync(ct).ConfigureAwait(false);
                continue;
            }

            await SendRawAsync(ws, next, ct).ConfigureAwait(false);

            lock (gate) {
                // a message leaves its lane only once it is on the wire; a failed send leaves it for the next session
                DequeueOutbound(next);
            }
        }
    }

    private async Task SendRawAsync(ClientWebSocket ws, Up message, CancellationToken ct) {
        var bytes = Encoding.UTF8.GetBytes(ProtocolJson.Encode(message));
        await sendLock.WaitAsync(ct).ConfigureAwait(false);

        try {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(SendTimeout);

            var started = DateTime.UtcNow;

            try {
                await ws.SendAsync(bytes, WebSocketMessageType.Text, true, limit.Token).ConfigureAwait(false);
            } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
                ws.Abort();
                UploadRate.OnStall(Now());
                throw new TimeoutException($"the socket accepted nothing for {SendTimeout.TotalSeconds:0}s (stalled link)");
            }

            var took = DateTime.UtcNow - started;

            if (took >= UploadRate.SlowSend) {
                Log(Level.Warn, $"agent socket: a {bytes.Length} byte message took {took.TotalSeconds:0.0}s to send (congested link)");
            }

            UploadRate.OnSend(took, Now());
        } finally {
            sendLock.Release();
        }
    }

    /// <summary>For tests: feed the agent a message as if the service had sent it.</summary>
    internal Task InjectAsync(Down message) => DispatchAsync(message, stopping.Token);

    // ---- receiving ------------------------------------------------------------------------------

    private async Task DispatchAsync(Down message, CancellationToken ct) {
        if (message is Command { Env: { } env } sentAgain && Said(sentAgain, env) is { } said) {
            // sent again: told what came of it the first time, never carried out twice
            await SendAsync(new Ack { CommandId = sentAgain.Id, Status = said.Status, Message = said.Message, Observed = said.Observed, Seen = said.Seen, T = Now() }).ConfigureAwait(false);
            return;
        }

        switch (message) {
            case Welcome w:
                ServerTimeOffset = w.ServerTime - Now();
                AgentKey = w.Agent;
                Manifest = w.Manifest;
                // bind before anyone waiting on Ready (the publish loop, tasks, hosts) proceeds
                await OnManifestAsync(Manifest, ct).ConfigureAwait(false);
                Ready.Set();

                if (Spool != null) {
                    // what we still hold; the service grants or releases each frame accordingly, and frames it never
                    // heard of are announced again
                    await SendInventoryAsync().ConfigureAwait(false);
                    await ResyncSpoolAsync().ConfigureAwait(false);
                }

                break;

            case ManifestUpdate m:
                Manifest = m.Manifest;
                await OnManifestAsync(Manifest, ct).ConfigureAwait(false);
                break;

            case Identify identify:
                _ = Task.Run(async () => {
                    try {
                        await OnIdentifyAsync(identify.Endpoint, ct).ConfigureAwait(false);
                    } catch (NotSupportedException e) {
                        await EventAsync($"{identify.Endpoint}: {e.Message}", Level.Warn).ConfigureAwait(false);
                    } catch (Exception e) {
                        await EventAsync($"{identify.Endpoint}: could not be shown: {e.Message}", Level.Warn).ConfigureAwait(false);
                    }
                }, CancellationToken.None);
                break;

            case TaskAssign assign when !IsMine(assign.Task):
                bool first;

                lock (gate) {
                    if (notMine.Count > 10_000) {
                        notMine.Clear();
                    }

                    first = notMine.Add(assign.Task.Id);
                }

                if (first) {
                    // the service sends a hand-over again until it hears; said once
                    Log(Level.Info, $"task {assign.Task.Id} ({assign.Task.Name}) is for an instrument this agent does not drive; left to whoever does");
                }

                break;

            case TaskAssign assign:
                StartTask(assign.Task);
                break;

            case TaskCancel cancel:
                await CancelTaskAsync(cancel.TaskId, "cancelled").ConfigureAwait(false);
                break;

            case Plan plan:
                Log(Level.Info, $"plan: {plan.Order.Count} task(s) ordered by the service");
                Reorder(plan.Order);
                await OnPlanAsync(plan.Instrument, plan.Order, ct).ConfigureAwait(false);
                break;

            // a command outlives the session it came in: what it does is not cut short by the link, and its last word
            // goes in the journal however the link fares (a copy sent again in the next session is told it)
            case Command command when command.Kind == CommandKinds.Set:
                _ = Task.Run(() => HandleSetAsync(command, stopping.Token), CancellationToken.None);
                break;

            case Command command:
                _ = Task.Run(() => HandleCommandAsync(command, stopping.Token), CancellationToken.None);
                break;

            case ImageGrant grant when Spool != null:
                StartGrant(grant);
                break;

            case ImageRelease release when Spool != null:
                await HandleReleaseAsync(release).ConfigureAwait(false);
                break;

            case LogLevelRequest level:
                var lasts = level.Until - (Now() + ServerTimeOffset);
                Log(Level.Info, $"logs: the service asks for `{level.Source}` down to {level.Level.ToString().ToLowerInvariant()} for {Describe(TimeSpan.FromSeconds(Math.Max(0, lasts)))}");
                Logs?.Boost(level.Source, level.Level, level.Until - ServerTimeOffset);
                await OnLogLevelAsync(level, ct).ConfigureAwait(false);
                break;
        }
    }

    /// <summary>
    /// What the journal says of a command that carries an envelope: null to carry it out (written as begun), else the
    /// answer to send instead. A journal that cannot be written refuses only a command that is not safe to repeat
    /// (carried out unwritten, it could be carried out twice); one safe to repeat, or safer (stop, park, close), is
    /// carried out all the same.
    /// </summary>
    private JournalAnswer? Said(Command command, Envelope env) {
        try {
            var said = Journal.Take(command.Id, env);

            if (said != null && said.Status != SetStatus.Accepted) {
                Log(said.Status == SetStatus.Rejected ? Level.Error : Level.Info, $"command {command.Id} ({command.Kind}): {said.Status.ToString().ToLowerInvariant()}, not carried out ({said.Message})");
            }

            return said;
        } catch (Exception e) {
            Log(Level.Error, $"journal: command {command.Id}: {e.Message}", e);
            return env.Class == CommandClass.SafeToRepeat || env.Safer ? null : new JournalAnswer(SetStatus.Rejected, $"the agent's journal failed: {e.Message}");
        }
    }

    private async Task HandleSetAsync(Command command, CancellationToken ct) {
        SetReply reply;

        try {
            reply = await OnSetAsync(command.Id, command.SetEntity ?? string.Empty, command.SetValues(), ct).ConfigureAwait(false);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // the agent is stopping: no last word; a copy after a restart is begun again only if safe to repeat
            Journal.Release(command.Id);
            return;
        } catch (NotSupportedException e) {
            reply = SetReply.Unsupported(e.Message);
        } catch (Exception e) {
            reply = SetReply.Rejected(e.Message);
        }

        await SetEndAsync(command.Id, reply, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Every command is answered with how far it got (the service keeps a record of it and gives up on one it
    /// hears nothing of in ten seconds): <c>accepted</c> and later <c>done</c> for one that takes time,
    /// <c>done</c> at once for one that does not, and a refusal otherwise.
    /// </summary>
    private async Task HandleCommandAsync(Command command, CancellationToken ct) {
        try {
            var reply = await OnCommandAsync(command, ct).ConfigureAwait(false);

            if (reply.Until is { } until) {
                await AnswerAsync(command.Id, SetStatus.Accepted, reply.Message).ConfigureAwait(false);
                var note = await until.ConfigureAwait(false);
                await CommandEndAsync(command.Id, SetStatus.Done, note, ct).ConfigureAwait(false);
            } else {
                await CommandEndAsync(command.Id, SetStatus.Done, reply.Message, ct).ConfigureAwait(false);
            }
        } catch (CommandSupersededException e) {
            await CommandEndAsync(command.Id, SetStatus.Superseded, e.Message, ct).ConfigureAwait(false);
        } catch (NotSupportedException) {
            await CommandEndAsync(command.Id, SetStatus.Unsupported, $"{command.Kind} not supported", ct).ConfigureAwait(false);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // the agent is stopping: no last word; a copy after a restart is begun again only if safe to repeat
            Journal.Release(command.Id);
        } catch (Exception e) {
            await CommandEndAsync(command.Id, SetStatus.Rejected, e.Message, ct).ConfigureAwait(false);
        }
    }

    private async Task CommandEndAsync(string commandId, SetStatus status, string? message, CancellationToken ct) {
        if (status == SetStatus.Done) {
            await PublishStateNowAsync(ct).ConfigureAwait(false);
        }

        await AnswerAsync(commandId, status, message).ConfigureAwait(false);
    }

    /// <summary>
    /// The devices' state, sent now and ahead of what is sent next: a <c>done</c> never arrives before the values
    /// that show it.
    /// </summary>
    protected async Task PublishStateNowAsync(CancellationToken ct) {
        try {
            if (await StateAsync(ct).ConfigureAwait(false) is { } state) {
                await PublishAsync(state).ConfigureAwait(false);
            }
        } catch (Exception e) {
            Log(Level.Info, $"state before a done: {e.Message}");
        }
    }

    // ---- the task queue ------------------------------------------------------------------------
    //
    // Tasks run one at a time, in the order they arrived unless a `plan` says otherwise: the service
    // hands an instrument short tasks just in time and keeps a couple queued ahead, and a task is only
    // judged (accepted, inside its window) at the moment it is about to start, not when it arrives.

    /// <summary>
    /// A hand-over (protocol v13: <b>sent again until the agent says something of the task</b>, its status being the
    /// acknowledgement). Every copy is answered with where the task stands: one held says <c>accepted</c> (queued) or
    /// <c>running</c> and is carried on with; one that ended says how it ended and is never run again; a new one is
    /// written in the journal as begun, queued behind whatever is open and said to be <c>accepted</c>.
    /// </summary>
    private void StartTask(ObservationTask task) {
        TaskEnd? ended = null;
        var fresh = false;

        lock (gate) {
            if (tasks.TryGetValue(task.Id, out var entry) && !entry.Handle.Closed) {
                SendOutcome(task.Id, StateMsg.TaskUpdate(task.Id, ReferenceEquals(current, entry.Handle) ? ObservationStatus.Running : ObservationStatus.Accepted, null, null, Now()));
                return;
            }

            if (entry.Handle != null) {
                // ending this moment: its end is in the journal and on its way
                ended = Journal.EndedTask(task.Id);
            } else {
                try {
                    ended = Journal.TakeTask(task.Id);
                } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    Log(Level.Error, $"journal: could not write that task {task.Id} was begun: {e.Message}", e);
                }

                if (ended == null) {
                    var handle = new TaskHandle(task, this, stopping.Token);
                    tasks[task.Id] = (handle, Task.CompletedTask);
                    queue.Add(handle);
                    fresh = true;
                    SendOutcome(task.Id, StateMsg.TaskUpdate(task.Id, ObservationStatus.Accepted, null, null, Now()));
                }
            }

            if (ended != null) {
                SendOutcome(task.Id, EndWord(task.Id, ended));
            }
        }

        if (ended != null) {
            Log(Level.Info, $"task {task.Id} was handed over again; it already ended {ended.Status.AsString()} ({ended.Message})");
        } else if (fresh) {
            Log(Level.Info, $"task {task.Id} assigned: {task.Name}{(task.Have.Count > 0 ? $", {task.Have.Count} frame(s) already held" : string.Empty)}");
            queueSignal.Release();
            Pump();
        }
    }

    /// <summary>How a task ended, as the values written on its entity: what a copy of its hand-over or of its cancel is told.</summary>
    private StateMsg EndWord(string taskId, TaskEnd end) =>
        StateMsg.TaskUpdate(taskId, end.Status, end.Status == ObservationStatus.Completed ? 1.0 : null, end.Message, Now());

    /// <summary>Write how a task ended in the journal, before it is said: a copy of its hand-over or of its cancel is told it, and it is never run again.</summary>
    private void Remember(string taskId, ObservationStatus status, string message) {
        try {
            Journal.TaskEnded(taskId, status, message);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            Log(Level.Error, $"journal: could not write how task {taskId} ended: {e.Message}", e);
        }
    }

    /// <summary>How a task ended, if the journal knows it did.</summary>
    public (ObservationStatus Status, string Message)? FinishedTask(string taskId) =>
        Journal.EndedTask(taskId) is { } end ? (end.Status, end.Message ?? string.Empty) : null;

    /// <summary>Start the next queued task when none is running (agent mode only; a host claims them otherwise).</summary>
    private void Pump() {
        TaskHandle? next;

        lock (gate) {
            if (runner != TaskRunner.Agent || current != null || queue.Count == 0) {
                return;
            }

            next = TakeFront();
            var run = Task.Run(() => RunTaskWrapperAsync(next), CancellationToken.None);
            tasks[next.Task.Id] = (next, run);
        }
    }

    /// <summary>Make the front of the queue the current task and count the start. Under <see cref="gate"/>; the queue is not empty and nothing is current.</summary>
    private TaskHandle TakeFront() {
        var next = queue[0];
        queue.RemoveAt(0);
        current = next;
        // the attempt: starts this agent has seen, or at least one when the service already holds frames of it
        starts.TryGetValue(next.Task.Id, out var before);
        next.Attempt = Math.Max(before, next.Task.Have.Count > 0 ? 1 : 0);

        if (before == 0) {
            startsOrder.Enqueue(next.Task.Id);

            while (startsOrder.Count > Math.Max(1, FinishedMemory)) {
                starts.Remove(startsOrder.Dequeue());
            }
        }

        starts[next.Task.Id] = before + 1;
        return next;
    }

    // ---- external runner: a host (a sequencer instruction) claims tasks and runs them itself --------

    /// <summary>
    /// Wait up to <paramref name="wait"/> for a task to be at the front of the queue with nothing running, make it
    /// current and return its handle; null when nothing came. The host then calls <see cref="BeginClaimedAsync"/>,
    /// runs the task, and <see cref="EndClaimedAsync"/>. Only meaningful in <see cref="TaskRunner.External"/> mode.
    /// </summary>
    public async Task<TaskHandle?> ClaimNextTaskAsync(TimeSpan wait, CancellationToken ct = default) {
        var deadline = DateTime.UtcNow + wait;

        while (true) {
            lock (gate) {
                if (runner == TaskRunner.External && current == null && queue.Count > 0) {
                    return TakeFront();
                }
            }

            var remaining = deadline - DateTime.UtcNow;

            if (remaining <= TimeSpan.Zero) {
                return null;
            }

            await queueSignal.WaitAsync(remaining < TimeSpan.FromSeconds(1) ? remaining : TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Judge a claimed task at the moment it is about to start and report it <c>running</c>: false when it was
    /// declined (<see cref="AcceptTask"/>) or its window had closed, in which case it is already reported
    /// <c>skipped</c> and finished, and the host must not run it.
    /// </summary>
    public async Task<bool> BeginClaimedAsync(TaskHandle handle) {
        var id = handle.Task.Id;
        await Ready.WaitAsync(handle.Cancelled).ConfigureAwait(false);

        if (!AcceptTask(handle.Task, out var reason)) {
            EndTask(id, ObservationStatus.Skipped, reason ?? "declined by the agent");
            Finish(handle);
            return false;
        }

        // a task whose window has closed is not started late: the link may have been down while it
        // waited, and the service has moved on (the same words the other agents use)
        if (handle.Task.Constraints?.Latest is double latest && Now() > latest) {
            EndTask(id, ObservationStatus.Skipped, "its window had closed");
            Finish(handle);
            return false;
        }

        await PublishAsync(StateMsg.TaskUpdate(id, ObservationStatus.Running, 0.0, "starting", Now())).ConfigureAwait(false);
        return true;
    }

    /// <summary>Report how a claimed task ended and let the next one through.</summary>
    public Task EndClaimedAsync(TaskHandle handle, ObservationStatus status, string message) {
        handle.Closed = true;
        // the agent stopping is no end of the task: one handed over again after a restart is carried on
        EndTask(handle.Task.Id, status, message, ended: !(IsStopping && status == ObservationStatus.Cancelled));
        Finish(handle);
        return Task.CompletedTask;
    }

    /// <summary>
    /// A task is over: how it ended goes in the journal, then out, in one step under the agent's lock, so a copy of the
    /// hand-over answered meanwhile is told either where it stood before (and goes out ahead of this) or how it ended,
    /// never <c>running</c> after its end.
    /// </summary>
    private void EndTask(string taskId, ObservationStatus status, string message, bool ended = true) {
        lock (gate) {
            if (ended) {
                Remember(taskId, status, message);
            }

            SendAsync(StateMsg.TaskUpdate(taskId, status, status == ObservationStatus.Completed ? 1.0 : null, message, Now()));
        }
    }

    /// <summary>The outcome of a task run that ended with <paramref name="error"/> (null: it ran to completion).</summary>
    public (ObservationStatus Status, string Message) OutcomeOf(TaskHandle handle, Exception? error) => error switch {
        null => handle.IsCancelled ? (ObservationStatus.Cancelled, "cancelled") : (ObservationStatus.Completed, "done"),
        OperationCanceledException when handle.IsCancelled => (ObservationStatus.Cancelled, IsStopping ? "agent stopped" : "cancelled"),
        OperationCanceledException => (ObservationStatus.Cancelled, "cancelled by the host"),
        NotSupportedException e => (ObservationStatus.Skipped, e.Message),
        _ => (ObservationStatus.Failed, error.Message),
    };

    /// <summary>The service's order for the tasks not yet started; tasks it leaves out keep their relative order after the named ones.</summary>
    private void Reorder(IReadOnlyList<string> order) {
        lock (gate) {
            if (queue.Count < 2) {
                return;
            }

            var rest = queue.ToList();
            queue.Clear();

            foreach (var id in order) {
                var at = rest.FindIndex(h => h.Task.Id == id);

                if (at >= 0) {
                    queue.Add(rest[at]);
                    rest.RemoveAt(at);
                }
            }

            queue.AddRange(rest);
        }
    }

    /// <summary>
    /// A cancel (protocol v13: <b>sent again until the agent says the task is over</b>). A running task sees its token
    /// fire and says how it ended when it has unwound; a queued one is dropped and said cancelled; one that ended says
    /// how; one this agent never had is said cancelled and written in the journal, so a hand-over that arrives after
    /// the cancel is not run.
    /// </summary>
    private async Task CancelTaskAsync(string taskId, string message) {
        TaskHandle? handle;
        var queued = false;

        lock (gate) {
            handle = tasks.TryGetValue(taskId, out var entry) ? entry.Handle : null;

            if (handle != null && queue.Remove(handle)) {
                queued = true;
                tasks.Remove(taskId);
            }
        }

        if (handle != null && !queued) {
            if (!handle.IsCancelled) {
                Log(Level.Info, $"task {taskId} cancelled by the service while running");
            }

            CancelHandle(handle);
            return;
        }

        if (queued) {
            Log(Level.Info, $"task {taskId} cancelled by the service before it started");
            handle!.Closed = true;
            handle.Cancellation.Dispose();
            EndTask(taskId, ObservationStatus.Cancelled, message);
            return;
        }

        lock (gate) {
            if (Journal.EndedTask(taskId) is { } ended) {
                SendOutcome(taskId, EndWord(taskId, ended));
                return;
            }

            if (tasks.ContainsKey(taskId)) {
                return; // handed over meanwhile and ending: its end is on its way
            }

            Remember(taskId, ObservationStatus.Cancelled, message);
            SendOutcome(taskId, StateMsg.TaskUpdate(taskId, ObservationStatus.Cancelled, null, message, Now()));
        }

        Log(Level.Info, $"task {taskId} cancelled by the service before it was handed over; remembered, so it is not run if it comes");
    }

    /// <summary>Drop every queued task, reporting each as cancelled with <paramref name="message"/>; with <paramref name="ended"/> false (the agent stopping) the journal keeps them begun.</summary>
    private void DropQueued(string message, bool ended = true) {
        List<TaskHandle> dropped;

        lock (gate) {
            dropped = queue.ToList();
            queue.Clear();

            foreach (var h in dropped) {
                tasks.Remove(h.Task.Id);
            }
        }

        foreach (var h in dropped) {
            h.Closed = true;
            h.Cancellation.Dispose();
            EndTask(h.Task.Id, ObservationStatus.Cancelled, message, ended);
        }
    }

    private void Finish(TaskHandle handle) {
        lock (gate) {
            tasks.Remove(handle.Task.Id);

            if (ReferenceEquals(current, handle)) {
                current = null;
            }
        }

        handle.Cancellation.Dispose();
        queueSignal.Release();
        Pump();
    }

    private async Task RunTaskWrapperAsync(TaskHandle handle) {
        Exception? error = null;

        try {
            if (!await BeginClaimedAsync(handle).ConfigureAwait(false)) {
                return;
            }

            if (handle.Task.Program != null) {
                await RunProgramAsync(handle).ConfigureAwait(false);
            } else {
                await RunTaskAsync(handle).ConfigureAwait(false);
            }
        } catch (OperationCanceledException e) when (handle.IsCancelled) {
            error = e;
        } catch (Exception e) {
            if (e is not (OperationCanceledException or NotSupportedException)) {
                Log(Level.Error, $"task {handle.Task.Id} failed: {e.Message}", e);
            }

            error = e;
        }

        var (status, message) = OutcomeOf(handle, error);
        await EndClaimedAsync(handle, status, message).ConfigureAwait(false);
    }

    /// <summary>Stop: the running task sees its <see cref="TaskHandle.Cancelled"/> fire and reports <c>cancelled</c> as it unwinds; queued tasks are dropped and reported at once.</summary>
    protected void CancelRunningTasks(bool ended = true) {
        TaskHandle? running;

        lock (gate) {
            running = current;
        }

        DropQueued(ended ? "cancelled" : "agent stopped", ended);

        if (running != null) {
            CancelHandle(running);
        }
    }

    /// <summary>
    /// Fire a task's cancellation off the calling thread. Whatever is registered on the token runs inside Cancel():
    /// a host's abort-exposure, which may talk to a camera driver that wants its own thread and may throw. Neither
    /// a slow callback nor a failing one may take down the socket loop or the caller.
    /// </summary>
    private void CancelHandle(TaskHandle handle) {
        _ = Task.Run(() => {
            try {
                handle.Cancellation.Cancel();
            } catch (Exception e) {
                Log(Level.Warn, $"task {handle.Task.Id}: a cancellation callback failed: {e.GetBaseException().Message}", e);
            }
        });
    }

    /// <summary>The task running right now, or null: what a log line written now is about.</summary>
    public string? CurrentTaskId {
        get {
            lock (gate) {
                return current?.Task.Id;
            }
        }
    }

    /// <summary>Ids of the tasks this agent is currently running: one at most.</summary>
    public IReadOnlyList<string> RunningTasks {
        get {
            lock (gate) {
                return current == null ? Array.Empty<string>() : new[] { current.Task.Id };
            }
        }
    }

    /// <summary>Ids of the tasks waiting their turn, in the order they will start.</summary>
    public IReadOnlyList<string> QueuedTasks {
        get {
            lock (gate) {
                return queue.Select(h => h.Task.Id).ToList();
            }
        }
    }

    private async Task CancelAllAsync() {
        List<(TaskHandle Handle, Task Run)> running;
        List<Task> uploads;

        DropQueued("agent stopped", ended: false);

        lock (gate) {
            running = tasks.Values.ToList();
            uploads = grants.ToList();
        }

        foreach (var (handle, _) in running) {
            CancelHandle(handle);
        }

        try {
            await Task.WhenAll(running.Select(r => r.Run).Concat(uploads)).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
        } catch (Exception) {
            // tasks that do not honour cancellation are abandoned; uploads resume under the next grant
        }
    }

    // ---- images: the spool --------------------------------------------------------------------------

    /// <summary>
    /// A frame exists: describe it (pixel hash, header, statistics, a preview), keep a copy in the
    /// <see cref="Spool"/> and tell the service (<c>image_captured</c>). <paramref name="info"/> must name the
    /// camera entity. Queued and replayed like telemetry when the socket is down. The upload happens later,
    /// only when the service grants it. Returns the pixel hash.
    /// </summary>
    public Task<string> AnnounceImageAsync(byte[] fits, FrameInfo info) => AnnounceImageAsync(FrameDescriber.Describe(fits, info), fits);

    /// <summary>The same for an unsigned 16-bit frame still in memory, with <paramref name="fits"/> its encoding (no second decode).</summary>
    public Task<string> AnnounceImageAsync(ReadOnlyMemory<ushort> pixels, int width, int height, byte[] fits, FrameInfo info) =>
        AnnounceImageAsync(FrameDescriber.Describe(pixels, width, height, fits, info), fits);

    /// <summary>Announce an already described frame, spooling a copy of <paramref name="fits"/>.</summary>
    public async Task<string> AnnounceImageAsync(ImageCaptured described, byte[] fits) {
        var spool = Spool ?? throw new InvalidOperationException("no frame spool is attached to this agent");
        RequireAnnouncable(described);

        try {
            await Task.Run(() => spool.Add(described, fits)).ConfigureAwait(false);
        } catch (SpoolFullException e) {
            // said every time in the log, and to the service once in ten minutes
            Log(Level.Error, $"image {described.Hash[..12]}… not shared: {e.Message}");
            var now = Now();

            if (now - spoolFullSaidAt >= 600) {
                spoolFullSaidAt = now;
                await EventAsync($"frames are not being shared: {e.Message}", Level.Error).ConfigureAwait(false);
            }

            throw;
        }

        await SendAsync(described).ConfigureAwait(false);
        return described.Hash;
    }

    private double spoolFullSaidAt = double.NegativeInfinity;

    /// <summary>Announce a FITS file the host keeps itself; the spool references it and never deletes it.</summary>
    public async Task<string> AnnounceImageFileAsync(string path, FrameInfo info) {
        var spool = Spool ?? throw new InvalidOperationException("no frame spool is attached to this agent");
        var fits = await File.ReadAllBytesAsync(path).ConfigureAwait(false);
        info.FileName ??= Path.GetFileName(path);
        var described = FrameDescriber.Describe(fits, info);
        RequireAnnouncable(described);
        spool.AddReference(described, path);
        await SendAsync(described).ConfigureAwait(false);
        return described.Hash;
    }

    private static void RequireAnnouncable(ImageCaptured described) {
        if (string.IsNullOrEmpty(described.Camera)) {
            throw new ArgumentException("a frame needs the camera entity it came from");
        }

        if (!Images.IsHash(described.Hash)) {
            throw new ArgumentException("the frame has no pixel hash");
        }
    }

    /// <summary>Tell the service what the spool holds (<c>image_inventory</c>). Sent after every <c>welcome</c>.</summary>
    public Task SendInventoryAsync() {
        var spool = Spool;

        if (spool == null) {
            return Task.CompletedTask;
        }

        var inventory = new ImageInventory {
            Frames = spool.Entries.Select(e => new InventoryFrame { Hash = e.Hash, Bytes = e.Bytes }).ToList(),
            FreeBytes = spool.FreeBytes(),
        };
        return SendAsync(inventory);
    }

    /// <summary>
    /// Announce again every frame the spool still holds that has no grant pending and no upload under way, oldest
    /// first, up to <see cref="SpoolResyncBatch"/>. The service answers each with a grant or a release; one it never
    /// saw announced (the message was lost with the link, or sat in the outbox when the host restarted) is created
    /// now. Returns how many were sent.
    /// </summary>
    public Task<int> ResyncSpoolAsync() {
        lastResync = Now();
        var spool = Spool;

        if (spool == null) {
            return Task.FromResult(0);
        }

        List<SpoolEntry> idle;

        lock (gate) {
            idle = spool.Pending.Where(e => !inFlight.ContainsKey(e.Hash) && !pendingUploads.ContainsKey(e.Hash)).OrderBy(e => e.CapturedAt).Take(Math.Max(0, SpoolResyncBatch)).ToList();
        }

        var sent = 0;

        foreach (var entry in idle) {
            var described = spool.Announcement(entry.Hash);

            if (described == null) {
                Log(Level.Warn, $"spool: {entry.Hash[..12]}… cannot be announced again (file missing or unreadable); dropping it");
                spool.Release(entry.Hash);
                continue;
            }

            SendAsync(described);
            sent++;
        }

        if (sent > 0) {
            Log(Level.Info, $"spool: announced {sent} held frame(s) again so the service can grant or release them");
        }

        return Task.FromResult(sent);
    }

    /// <summary>True when held frames wait with no grant, nothing is queued for a lane, a lane is free, and the last resync is long enough ago.</summary>
    private bool ResyncWouldFeedALane() {
        var spool = Spool;

        if (spool == null || Now() - lastResync < SpoolResyncMinSpacing.TotalSeconds) {
            return false;
        }

        lock (gate) {
            if (pendingUploads.Count > 0 || inFlight.Count >= Math.Max(1, UploadConcurrency)) {
                return false;
            }
        }

        return spool.Pending.Any(e => !inFlight.ContainsKey(e.Hash));
    }

    /// <summary>Bytes per second uploaded over the last <paramref name="windowSeconds"/>.</summary>
    public double UploadRateBps(double windowSeconds = 60) {
        var cut = Now() - windowSeconds;

        lock (gate) {
            while (sent.Count > 0 && sent.Peek().T < cut) {
                sent.Dequeue();
            }

            return sent.Sum(s => s.Bytes) / windowSeconds;
        }
    }

    /// <summary>Hashes whose upload is in progress.</summary>
    public IReadOnlyList<string> Uploading {
        get { lock (gate) return uploading.ToList(); }
    }

    /// <summary>
    /// The <c>uploader</c> entities' telemetry (nothing when the site has no such component): queued frames
    /// and bytes, free space, upload rate over the last minute, age of the oldest frame waiting. Merged into
    /// every state message.
    /// </summary>
    private StateMsg? AddUploaderState(StateMsg? state) {
        var spool = Spool;

        if (spool == null) {
            return state;
        }

        var uploaders = Manifest.OfKind(EntityKind.Component).Where(e => e.Component == Channels.UploaderComponent).ToList();

        if (uploaders.Count == 0) {
            return state;
        }

        var pending = spool.Pending;
        var now = Now();
        state ??= new StateMsg(now);

        foreach (var u in uploaders) {
            state.Set(u.Id, Channels.UploaderQueuedFrames, pending.Count);
            state.Set(u.Id, Channels.UploaderQueuedBytes, pending.Sum(e => e.Bytes));
            state.Set(u.Id, Channels.UploaderRateBps, Math.Round(UploadRateBps(), 1));
            state.Set(u.Id, Channels.UploaderOldestUnsentS, pending.Count == 0 ? 0.0 : Math.Round(Math.Max(0.0, now - pending.Min(e => e.CapturedAt)), 1));

            if (spool.FreeBytes() is { } free) {
                state.Set(u.Id, Channels.UploaderFreeBytes, free);
            }
        }

        return state;
    }

    private void StartGrant(ImageGrant grant) {
        _ = Task.Run(async () => {
            try {
                await OnImageGrantAsync(grant).ConfigureAwait(false);
            } catch (OperationCanceledException) {
            } catch (Exception e) {
                Log(Level.Warn, $"image grant: {e.Message}", e);
            }
        }, CancellationToken.None);
    }

    // ---- the upload scheduler ------------------------------------------------------------------
    //
    // The service grants one hash per announcement, each grant allowing a couple of lanes. Running every
    // grant as its own worker pool meant as many uploads in flight as frames announced; instead every granted
    // hash joins one site-wide queue, oldest capture first, drained by at most UploadConcurrency lanes that
    // share the rate cap. A later grant for a queued hash refreshes its token; one for a hash in flight is
    // ignored (the current token is still good or the upload fails and the inventory asks again).

    private readonly Dictionary<string, ImageGrant> pendingUploads = new();
    private readonly Dictionary<string, (ImageGrant Lane, long? OwnRate, long OwnChunk)> inFlight = new();

    /// <summary>Lanes for all uploads together; never more than a grant's own <c>max_concurrency</c>.</summary>
    public int UploadConcurrency { get; set; } = 2;

    /// <summary>Hashes granted and waiting for a lane, in the order they will go.</summary>
    public IReadOnlyList<string> UploadQueue {
        get {
            lock (gate) return OrderedPending().ToList();
        }
    }

    private Task RunGrantAsync(ImageGrant grant) {
        var spool = Spool;

        if (spool == null) {
            return Task.CompletedTask;
        }

        lock (gate) {
            foreach (var h in grant.Hashes) {
                var held = spool.Get(h);

                if (held == null) {
                    continue;
                }

                if (held.Uploaded && !inFlight.ContainsKey(h)) {
                    // asked for again while still held (the service's store lost it): sent again. A grant that crossed
                    // the upload on the way costs one HEAD, which finds every byte already there
                    spool.MarkWantedAgain(h);
                    Log(Level.Info, $"image {h[..12]}…: the service asks for it again; sending it again");
                }

                if (inFlight.TryGetValue(h, out var running)) {
                    // the service keeps only its newest token for a frame: the upload under way switches to it
                    running.Lane.Token = grant.Token;
                    running.Lane.ExpiresAt = grant.ExpiresAt;
                    running.Lane.UploadUrl = grant.UploadUrl;
                    continue;
                }

                pendingUploads[h] = grant;
            }
        }

        PumpUploads();
        return Task.CompletedTask;
    }

    private IEnumerable<string> OrderedPending() {
        var spool = Spool;
        return pendingUploads.Keys.OrderBy(h => spool?.Get(h)?.CapturedAt ?? double.MaxValue).ThenBy(h => h, StringComparer.Ordinal);
    }

    /// <summary>Start uploads while lanes are free, oldest frame first, and share the rate cap among them.</summary>
    private void PumpUploads() {
        var spool = Spool;

        if (spool == null) {
            return;
        }

        lock (gate) {
            while (pendingUploads.Count > 0) {
                var lanes = Math.Max(1, Math.Min(UploadConcurrency, pendingUploads.Values.Concat(inFlight.Values.Select(f => f.Lane)).Min(g => Math.Max(1, g.MaxConcurrency))));

                if (inFlight.Count >= lanes) {
                    break;
                }

                var hash = OrderedPending().First();
                var grant = pendingUploads[hash];
                pendingUploads.Remove(hash);

                if (spool.Get(hash) is not { Uploaded: false }) {
                    continue;
                }

                // each upload gets its own copy of the grant so its rate can be retuned as lanes fill and empty
                var lane = new ImageGrant { Hashes = { hash }, UploadUrl = grant.UploadUrl, Token = grant.Token, ExpiresAt = grant.ExpiresAt, MaxConcurrency = grant.MaxConcurrency, MaxChunk = grant.MaxChunk, RateBps = grant.RateBps };
                inFlight[hash] = (lane, grant.RateBps, grant.MaxChunk > 0 ? Math.Min(grant.MaxChunk, Images.MaxChunk) : Images.MaxChunk);
                uploading.Add(hash);
                var run = Task.Run(() => UploadOneAsync(spool, lane, hash), CancellationToken.None);
                grants.Add(run);
                run.ContinueWith(t => {
                    lock (gate) {
                        grants.Remove(t);
                        inFlight.Remove(hash);
                        uploading.Remove(hash);
                        RetuneRates();
                    }

                    PumpUploads();
                }, TaskScheduler.Default);
            }

            RetuneRates();
        }
    }

    /// <summary>
    /// The site-wide rate split evenly over what is in flight, never above a grant's own rate; chunks sized to
    /// about two seconds at that rate so pacing and measurement stay fine-grained. Under <see cref="gate"/>.
    /// </summary>
    private void RetuneRates() {
        if (inFlight.Count == 0) {
            return;
        }

        long? share = EffectiveUploadRateBps is { } cap && cap > 0 ? Math.Max(1, cap / inFlight.Count) : null;

        foreach (var (lane, own, ownChunk) in inFlight.Values) {
            lane.RateBps = share is { } s ? (own is { } o && o > 0 ? Math.Min(o, s) : s) : own;
            // never above the grant's own max_chunk (the service answers 413 past it)
            lane.MaxChunk = lane.RateBps is { } r ? Math.Min(ownChunk, Math.Max(64 * 1024, r * 2)) : ownChunk;
        }
    }

    private async Task UploadOneAsync(FrameSpool spool, ImageGrant grant, string hash) {
        var ct = stopping.Token;
        var brief = hash[..12] + "…";
        var http = uploadHttp ??= new HttpClient { Timeout = UploadTimeout };

        try {
            for (var attempt = 1; ; attempt++) {
                var entry = spool.Get(hash);

                if (entry == null || entry.Uploaded) {
                    return;
                }

                if (grant.ExpiresAt > 0 && Now() > grant.ExpiresAt) {
                    await EventAsync($"image upload: the grant for {brief} expired before it was sent", Level.Warn).ConfigureAwait(false);
                    return;
                }

                UploadResult result;

                try {
                    await UploadGateAsync(ct).ConfigureAwait(false);
                    Log(Level.Info, $"image {brief}: uploading {entry.Bytes} bytes{(grant.RateBps is { } r ? $" at ≤{r * 8 / 1e6:0.#} Mbit/s" : string.Empty)}");
                    using var data = spool.Open(entry);
                    result = await FrameUploader.UploadAsync(http, grant, hash, data, NoteSent, UploadGateAsync, ct).ConfigureAwait(false);
                } catch (IOException e) {
                    await EventAsync($"image upload: cannot read {brief}: {e.Message}", Level.Warn).ConfigureAwait(false);
                    return;
                } catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !ct.IsCancellationRequested)) {
                    if (attempt >= UploadAttempts) {
                        await EventAsync($"image upload failed: {brief} after {attempt} attempts: {e.Message}", Level.Warn).ConfigureAwait(false);
                        return;
                    }

                    Log(Level.Warn, $"image upload {brief}: {e.Message}; retrying", e);
                    await Task.Delay(TimeSpan.FromSeconds(Math.Min(30, Math.Pow(2, attempt - 1))), ct).ConfigureAwait(false);
                    continue;
                }

                switch (result.Status) {
                    case UploadStatus.Received:
                        spool.MarkUploaded(hash);
                        Log(Level.Info, $"image {brief} received by the service ({entry.Bytes} bytes)");
                        break;
                    case UploadStatus.Missing:
                        await EventAsync($"image upload skipped: the service has no grant for {brief}", Level.Warn).ConfigureAwait(false);
                        break;
                    case UploadStatus.Refused when result.Http == 401 && attempt < UploadAttempts:
                        // a newer grant for this frame superseded the token mid-upload; it has reached the lane by now
                        Log(Level.Info, $"image upload {brief}: token superseded; retrying with the newer grant");
                        await Task.Delay(TimeSpan.FromSeconds(Math.Min(10, attempt)), ct).ConfigureAwait(false);
                        continue;
                    default:
                        await EventAsync($"image upload refused: {brief} {result.Error} (HTTP {result.Http})", Level.Warn).ConfigureAwait(false);
                        break;
                }

                return;
            }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
        } catch (Exception e) {
            Log(Level.Warn, $"image upload {brief}: {e.Message}", e);
        }
    }

    /// <summary>
    /// Before each chunk: wait until the agent socket is up and has been for <see cref="UploadSettleDelay"/>.
    /// Telemetry and task reports share the uplink with uploads; when the link is struggling they go first.
    /// </summary>
    private async Task UploadGateAsync(CancellationToken ct) {
        while (true) {
            await Connected.WaitAsync(ct).ConfigureAwait(false);
            var settled = connectedSince + UploadSettleDelay.TotalSeconds - Now();

            if (settled <= 0) {
                return;
            }

            await Task.Delay(TimeSpan.FromSeconds(Math.Min(settled, 5)), ct).ConfigureAwait(false);
        }
    }

    private void NoteSent(long bytes) {
        lock (gate) {
            sent.Enqueue((Now(), bytes));
        }
    }

    private async Task HandleReleaseAsync(ImageRelease release) {
        var spool = Spool;

        if (spool == null) {
            return;
        }

        var entries = release.Hashes.Select(spool.Get).Where(e => e != null).Select(e => e!).ToList();

        if (entries.Count == 0) {
            return;
        }

        try {
            await OnImageReleasedAsync(entries).ConfigureAwait(false);
        } catch (Exception e) {
            Log(Level.Warn, $"image release hook: {e.Message}", e);
        }

        foreach (var e in entries) {
            spool.Release(e.Hash);
        }
    }
}
