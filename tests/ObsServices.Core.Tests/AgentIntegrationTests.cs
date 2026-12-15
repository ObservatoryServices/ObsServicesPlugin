using System.Text.Json.Nodes;
using NUnit.Framework;
using ObsServices.Core;
using ObsServices.Core.Agent;
using ObsServices.Core.Devices;
using ObsServices.Core.Protocol;
using ObsServices.Core.Tests.Fakes;

namespace ObsServices.Core.Tests;

/// <summary>The production agent over fake devices, with a log the tests can inspect.</summary>
internal sealed class TestAgent : ObservatoryAgent {
    public FakeClock Clock { get; } = new();
    public FakeMount Mount { get; }
    public FakeCamera Camera { get; }
    public FakeFilterWheel Wheel { get; }
    public FakeRoof Roof { get; }
    public FakeFocuser Focuser { get; }
    public FakeSequencerHost? Sequencer { get; }
    public FakePowerSwitch Power { get; }
    public List<string> Logged { get; } = new();
    public List<string> Released { get; } = new();

    /// <summary>Leave grants unanswered, to leave frames in the spool for a later agent to pick up.</summary>
    public bool IgnoreGrants { get; set; }

    private TestAgent(string baseUrl, string siteId, string token, FakeClock clock, FakeMount mount, FakeCamera camera, FakeFilterWheel wheel, FakeRoof roof, FakeFocuser focuser, FakeSequencerHost? sequencer, FakePowerSwitch power, ObservatoryAgentOptions? options)
        : base(baseUrl, siteId, token, new DeviceSet { Mount = mount, Camera = camera, FilterWheel = wheel, Roof = roof, Focuser = focuser, Sequencer = sequencer, Power = power }, options) {
        Power = power;
        Clock = clock;
        Mount = mount;
        Camera = camera;
        Wheel = wheel;
        Roof = roof;
        Focuser = focuser;
        Sequencer = sequencer;
        Name = "obsservices-test";
    }

    public static TestAgent Create(string baseUrl, string siteId, string token, double latDeg, double lonDeg, ObservatoryAgentOptions? options = null, bool withSequencer = false, string? spoolDir = null) {
        var clock = new FakeClock();
        var camera = new FakeCamera(clock);
        var agent = new TestAgent(baseUrl, siteId, token, clock, new FakeMount(clock, latDeg, lonDeg), camera, new FakeFilterWheel(clock, "L", "R", "G", "B", "Ha"), new FakeRoof(clock), new FakeFocuser(), withSequencer ? new FakeSequencerHost(clock) : null, new FakePowerSwitch(clock), options);

        if (spoolDir != null) {
            // the host's image-saved hook: every frame the camera reads out is announced through the spool
            agent.Spool = new ObsServices.Core.Imaging.FrameSpool(spoolDir);
            camera.FrameTaken = (pixels, w, h, fits, info) => agent.AnnounceFrameAsync(pixels, w, h, fits, info);
        }

        return agent;
    }

    /// <summary>
    /// Bind this agent's devices to the site's parts as a person would in the Hardware window (protocol v12: the agent
    /// only says what it reaches): its mount to <paramref name="instrument"/> (the site's first by default), its camera,
    /// wheel and focuser to the parts of their kind under that mount, and its roof, switch and sequencer to the site's
    /// first of each. Returns once the manifest that says so has arrived.
    /// </summary>
    public async Task BindAsync(string? instrument = null, IReadOnlyList<string>? slots = null, HttpClient? http = null, bool takeOver = true) {
        http ??= ServerFixture.Admin;
        await Ready.WaitAsync(TimeSpan.FromSeconds(10));
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        System.Text.Json.Nodes.JsonNode hw;
        System.Text.Json.Nodes.JsonNode? me;

        while (true) {
            hw = await ServerFixture.GetAsync(http, $"/api/sites/{SiteId}/hardware");
            me = hw["agents"]!.AsArray().FirstOrDefault(a => a!["key"]!.GetValue<string>() == AgentKey);

            if (me?["endpoints"]?.AsArray().Count > 0 || DateTime.UtcNow > deadline) {
                break;
            }

            await Task.Delay(50);
        }

        NUnit.Framework.Assert.That(me?["endpoints"]?.AsArray().Count > 0, NUnit.Framework.Is.True, $"the service lists what this agent reaches: {hw.ToJsonString()}");
        var mount = instrument ?? Manifest.Instruments.FirstOrDefault()?.Mount;
        var mine = mount == null ? new HashSet<string>() : Manifest.Under(mount).Select(e => e.Id).Append(mount).ToHashSet();
        var free = me!["endpoints"]!.AsArray().GroupBy(e => e!["role"]!.GetValue<string>()).ToDictionary(g => g.Key, g => g.First()!["key"]!.GetValue<string>());
        var bound = 0;

        foreach (var part in hw["parts"]!.AsArray()) {
            var role = part!["role"]!.GetValue<string>();
            var entity = part["entity"]!.GetValue<string>();

            if (!free.TryGetValue(role, out var key) || (role is not (Endpoint.Enclosure or Endpoint.PowerSwitch or Endpoint.Sequencer) && !mine.Contains(entity))) {
                continue;
            }

            if (!takeOver && part["binding"] != null && part["binding"]!["agent"]?.GetValue<string>() != AgentKey) {
                // another agent of the site drives it
                continue;
            }

            free.Remove(role);
            bound++;

            if (part["binding"]?["agent"]?.GetValue<string>() == AgentKey && part["binding"]?["endpoint"]?.GetValue<string>() == key) {
                continue;
            }

            object body = role == Endpoint.FilterWheel && slots != null ? new { agent = AgentKey, endpoint = key, slots } : new { agent = AgentKey, endpoint = key };
            var r = await System.Net.Http.Json.HttpClientJsonExtensions.PutAsJsonAsync(http, $"/api/sites/{SiteId}/hardware/bindings/{entity}", body);
            NUnit.Framework.Assert.That(r.IsSuccessStatusCode, NUnit.Framework.Is.True, $"bind {role} -> {(int)r.StatusCode}: {await r.Content.ReadAsStringAsync()}");
        }

        while (Binding.BoundEntities.Count() < bound && DateTime.UtcNow < deadline) {
            await Task.Delay(50);
        }

        NUnit.Framework.Assert.That(Binding.BoundEntities.Count(), NUnit.Framework.Is.GreaterThanOrEqualTo(bound), "the manifest told the agent what it is bound to");
    }

    protected override Task OnImageGrantAsync(ObsServices.Core.Protocol.ImageGrant grant) => IgnoreGrants ? Task.CompletedTask : base.OnImageGrantAsync(grant);

    /// <summary>Take tasks here instead of on the fake rig, to look at what a task arrived as.</summary>
    public Func<TaskHandle, Task>? TakeTask { get; set; }

    protected override Task RunTaskAsync(TaskHandle handle) => TakeTask?.Invoke(handle) ?? base.RunTaskAsync(handle);

    protected override Task OnImageReleasedAsync(IReadOnlyList<ObsServices.Core.Imaging.SpoolEntry> entries) {
        lock (Released) {
            Released.AddRange(entries.Select(e => e.Hash));
        }

        return Task.CompletedTask;
    }

    // a device of the agent's own, beside what the manifest lists: the hello/annotation path
    protected override IEnumerable<Entity> Entities() {
        yield return new Entity { Id = DeviceId("weather"), Kind = EntityKind.Device, Name = "weather", Properties = { PropertyInfo.Number("sky_temp_c", "C", "Sky temperature") } };
    }

    protected override async Task<StateMsg?> StateAsync(CancellationToken cancellationToken) {
        var m = await base.StateAsync(cancellationToken) ?? new StateMsg(Now());
        m.Set(DeviceId("weather"), "sky_temp_c", -18.0);
        return m;
    }

    protected override void Log(Level level, string message, Exception? exception = null) {
        base.Log(level, message, exception);

        lock (Logged) {
            Logged.Add($"{level}: {message}");
        }
    }
}


/// <summary>
/// The protocol round trip a hardware author relies on: the agent joins a site, is handed a task by
/// the service, runs it, and the service sees it complete. Same scenario as the Python package's
/// <c>test_agent.py</c>.
/// </summary>
[NonParallelizable]
public class AgentIntegrationTests {
    private const double Lat = 37.8044;
    private const double Lon = -122.2712;

    [SetUp]
    public void RequireServer() => ServerFixture.RequireServer();

    [Test]
    public async Task AgentJoinsSiteRunsTasksAndAnswersCommands() {
        var siteId = "csagent-" + Guid.NewGuid().ToString("N")[..8];
        await ServerFixture.PostAsync("/api/sites", new {
            id = siteId,
            name = "C# agent site",
            from_assembly = "observatory",
            location = new { lat_deg = Lat, lon_deg = Lon },
        });

        try {
            // what the agent will be handed in `welcome`, from the service's point of view
            var manifest = await ServerFixture.GetAsync($"/api/sites/{siteId}/entities");
            string InstrumentId(string mountInstance) => manifest["instruments"]!.AsArray()
                .Select(i => i!)
                .First(i => manifest["entities"]!.AsArray().Any(e => e!["id"]!.GetValue<string>() == i["mount"]!.GetValue<string>() && e["instance"]?.GetValue<string>() == mountInstance))["id"]!.GetValue<string>();
            string EntityId(string instance) => manifest["entities"]!.AsArray().First(e => e!["instance"]?.GetValue<string>() == instance)!["id"]!.GetValue<string>();
            var mount = InstrumentId("mount");
            var mount2 = InstrumentId("mount2");
            var shed = EntityId("shed");
            var cam2 = EntityId("cam2");

            var tokenResponse = await ServerFixture.PostAsync($"/api/sites/{siteId}/agent-tokens", new { label = "nunit agent" });
            var token = tokenResponse["token"]!.GetValue<string>();

            var agent = TestAgent.Create(ServerFixture.BaseUrl!, siteId, token, Lat, Lon, new ObservatoryAgentOptions { OpenEnclosureForTasks = true });
            agent.StateInterval = TimeSpan.FromMilliseconds(200);
            using var runCts = new CancellationTokenSource();
            var runner = agent.RunAsync(runCts.Token);

            try {
                await agent.Connected.WaitAsync(TimeSpan.FromSeconds(10));
                await agent.Ready.WaitAsync(TimeSpan.FromSeconds(10));
                await agent.BindAsync();

                // the manifest told the agent what the site is made of
                Assert.That(agent.Instruments.Select(i => i.Id), Is.EquivalentTo(new[] { mount, mount2 }));
                Assert.That(agent.Instrument("mount2").Camera, Is.EqualTo(cam2));
                Assert.That(agent.Binding.InstrumentId, Is.EqualTo(mount), "the first instrument is driven by default");
                Assert.That(agent.Binding.HaJoint, Is.EqualTo("ra"));
                Assert.That(agent.Binding.RoofEntity, Is.EqualTo(shed));

                // telemetry arrives addressed to the entities and the site shows online
                var state = await WaitForState(siteId, s => s["latest"]![Channels.Channel(mount, "ra")] != null, TimeSpan.FromSeconds(10));
                Assert.That(state["connection"]!.GetValue<string>(), Is.EqualTo("online"));
                Assert.That(state["latest"]![Channels.Channel(shed, Channels.RoofState)]!.GetValue<string>(), Is.EqualTo(Channels.RoofClosed));
                Assert.That(state["joints"]!["mount"]!["ra"]!.GetValue<double>(), Is.EqualTo(state["latest"]![Channels.Channel(mount, "ra")]!.GetValue<double>()), "joint properties drive the twin");
                Assert.That(state["latest"]![Channels.Channel(agent.DeviceId("weather"), "sky_temp_c")], Is.Not.Null, "the agent's own device");

                // a task: the agent opens the roof, unparks, slews, changes filter, exposes and reports frames on the task entity
                var record = await ServerFixture.PostAsync($"/api/sites/{siteId}/tasks", new {
                    name = "Polaris",
                    instrument = mount,
                    target = new { name = "Polaris", ra_deg = 37.95, dec_deg = 89.26 },
                    sequence = new[] { new { filter = "Ha", seconds = 10, count = 2 }, new { filter = "L", seconds = 10, count = 1 } },
                });
                var taskId = record["task"]!["id"]!.GetValue<string>();
                var done = await WaitForTask(siteId, taskId, TimeSpan.FromSeconds(30));
                Assert.That(done["status"]!.GetValue<string>(), Is.EqualTo("completed"), done.ToJsonString());
                Assert.That(done["progress"]!.GetValue<double>(), Is.EqualTo(1.0));

                state = await WaitForState(siteId, s => s["latest"]![Channels.Channel(mount, Channels.MountMode)]?.GetValue<string>() == Channels.MountModeTracking, TimeSpan.FromSeconds(5));
                Assert.That(state["latest"]![Channels.Channel(shed, Channels.RoofState)]!.GetValue<string>(), Is.EqualTo(Channels.RoofOpen));
                Assert.That(state["latest"]![Channels.Channel(mount, "dec")]!.GetValue<double>(), Is.EqualTo(89.26).Within(0.01), "normal pose: the dec axis is the sky declination");
                Assert.That(state["latest"]![Channels.Channel(mount, Channels.MountDecDeg)]!.GetValue<double>(), Is.EqualTo(89.26).Within(0.01));
                Assert.That(agent.Binding.IsGermanEquatorial, Is.True, "gem_mount declares pier_side");
                Assert.That(state["latest"]![Channels.Channel(mount, Channels.MountPierSide)]!.GetValue<string>(), Is.EqualTo(Channels.PierEast));
                Assert.That(state["latest"]![Channels.Channel(taskId, Channels.TaskFramesTotal)]!.GetValue<double>(), Is.EqualTo(3), "frames are properties of the task");
                Assert.That(state["latest"]![Channels.Channel(taskId, Channels.TaskFramesDone)]!.GetValue<double>(), Is.EqualTo(3));
                Assert.That(agent.Camera.Exposures.Select(e => e.Filter), Is.EqualTo(new[] { "Ha", "Ha", "L" }));
                Assert.That(agent.Camera.Exposures.All(e => e.TargetName == "Polaris" && e.TaskId == taskId), Is.True);
                Assert.That(agent.Wheel.Changes, Is.Empty, "this instrument has no wheel part, so the agent's wheel is bound to nothing: it is reported and not driven");
                Assert.That(agent.Mount.Calls, Does.Contain("unpark").And.Contain("slew 37.95 89.26"));
                Assert.That(state["events"]!.AsArray().Select(e => e!["message"]!.GetValue<string>()), Does.Contain("roof open"));

                // commands round-trip through the ack path
                // a command has a record: accepted when the agent takes it, done when the mount is parked, and the
                // state that shows it is there by then
                var cmd = await ServerFixture.PostAsync($"/api/sites/{siteId}/commands", new { kind = "park" });
                Assert.That(cmd["command_id"], Is.Not.Null);
                var parked = await WaitForCommand(siteId, cmd["command_id"]!.GetValue<string>(), TimeSpan.FromSeconds(10));
                Assert.That((parked["status"]!.GetValue<string>(), parked["message"]?.GetValue<string>()), Is.EqualTo(("done", "parked")), parked.ToJsonString());
                state = await ServerFixture.GetAsync($"/api/sites/{siteId}/state");
                Assert.That(state["latest"]![Channels.Channel(mount, Channels.MountMode)]!.GetValue<string>(), Is.EqualTo(Channels.MountModeParked), "done never arrives ahead of the values that show it");
                Assert.That(state["events"]!.AsArray().Select(e => e!["message"]!.GetValue<string>()).Any(m => m.Contains(cmd["command_id"]!.GetValue<string>()) && m.Contains("Accepted")), Is.True, "it was accepted first");

                // the agent annotated the wheel's carousel and what it can set; the service merged it into the manifest
                var entities = await ServerFixture.GetAsync($"/api/sites/{siteId}/entities");
                var mountEntity = entities["entities"]!.AsArray().First(e => e!["id"]!.GetValue<string>() == mount)!;
                Assert.That(mountEntity["properties"]!.AsArray().Any(p => p!["name"]!.GetValue<string>() == "ra_deg" && p["writable"]?.GetValue<bool>() == true), Is.True, "ra_deg is settable");
                // the first instrument of the observatory assembly has no wheel or focuser under it; the binding says so
                Assert.That(agent.Binding.FilterWheelEntity, Is.Null, "no wheel under the first mount");
                Assert.That(agent.Binding.FocuserEntity, Is.EqualTo(EntityId("ota")), "the Newtonian's focus joint makes it the focuser");

                // a set: slew by ra_deg/dec_deg is accepted, then done with what the mount reached
                var set = await ServerFixture.PostAsync($"/api/sites/{siteId}/set", new { entity = mount, values = new { ra_deg = 37.95, dec_deg = 80.0 } });
                var setId = set["id"]!.GetValue<string>();
                Assert.That(set["status"]!.GetValue<string>(), Is.AnyOf("pending", "accepted"));
                var setDone = await WaitForSet(siteId, setId, TimeSpan.FromSeconds(10));
                Assert.That(setDone["status"]!.GetValue<string>(), Is.EqualTo("done"), setDone.ToJsonString());
                Assert.That(setDone["observed"]!["dec_deg"]!.GetValue<double>(), Is.EqualTo(80.0).Within(0.01));
                Assert.That(setDone["observed"]!["mode"]!.GetValue<string>(), Is.EqualTo("tracking"));
                Assert.That(agent.Mount.Calls, Does.Contain("slew 37.95 80"));

                // mode through a set: parked, with the mode observed
                set = await ServerFixture.PostAsync($"/api/sites/{siteId}/set", new { entity = mount, values = new { mode = "parked" } });
                setDone = await WaitForSet(siteId, set["id"]!.GetValue<string>(), TimeSpan.FromSeconds(10));
                Assert.That(setDone["status"]!.GetValue<string>(), Is.EqualTo("done"), setDone.ToJsonString());
                Assert.That(setDone["observed"]!["mode"]!.GetValue<string>(), Is.EqualTo("parked"));
                Assert.That(agent.Mount.Read().State, Is.EqualTo(MountState.Parked));

                // the focuser, through the OTA entity that carries the focus joint
                var focuserSet = await ServerFixture.PostAsync($"/api/sites/{siteId}/set", new { entity = agent.Binding.FocuserEntity, values = new { focus = 4321 } });
                setDone = await WaitForSet(siteId, focuserSet["id"]!.GetValue<string>(), TimeSpan.FromSeconds(10));
                Assert.That(setDone["status"]!.GetValue<string>(), Is.EqualTo("done"), setDone.ToJsonString());
                Assert.That(agent.Focuser.Position, Is.EqualTo(4321));

                // the roof through its state (v10): the manifest names it as an enclosure, the service poses the joint
                Assert.That(agent.Manifest.Enclosure(shed)?.Opening.Select(o => o.Joint), Is.EqualTo(new[] { "roof" }), "the shed is the site's enclosure");
                set = await ServerFixture.PostAsync($"/api/sites/{siteId}/set", new { entity = shed, values = new { state = "open" } });
                setDone = await WaitForSet(siteId, set["id"]!.GetValue<string>(), TimeSpan.FromSeconds(10));
                Assert.That(setDone["status"]!.GetValue<string>(), Is.EqualTo("done"), setDone.ToJsonString());
                Assert.That(agent.Roof.Read().Activity, Is.EqualTo(RoofActivity.Open));
                state = await WaitForState(siteId, s => s["latest"]![Channels.Channel(shed, "roof")]?.GetValue<double>() > 1000, TimeSpan.FromSeconds(5));
                Assert.That(state["latest"]![Channels.Channel(shed, "roof")]!.GetValue<double>(), Is.EqualTo(agent.Manifest.Enclosure(shed)!.Opening[0].Open), "the service posed the roof at its open value from the state alone");

                // an unsupported command is acked as such, not dropped
                cmd = await ServerFixture.PostAsync($"/api/sites/{siteId}/commands", new { kind = "set_time_scale", factor = 10 });
                var unsupported = await WaitForCommand(siteId, cmd["command_id"]!.GetValue<string>(), TimeSpan.FromSeconds(5));
                Assert.That(unsupported["status"]!.GetValue<string>(), Is.EqualTo("unsupported"), unsupported.ToJsonString());
                Assert.That(unsupported["message"]!.GetValue<string>(), Does.Contain("not supported"));

                // a failing command is acked with its reason: the roof is already open, closing it works, opening a closed one works
                cmd = await ServerFixture.PostAsync($"/api/sites/{siteId}/commands", new { kind = "close_roof" });
                var closed = await WaitForCommand(siteId, cmd["command_id"]!.GetValue<string>(), TimeSpan.FromSeconds(10));
                Assert.That((closed["status"]!.GetValue<string>(), closed["message"]?.GetValue<string>()), Is.EqualTo(("done", "closed")), closed.ToJsonString());
                state = await ServerFixture.GetAsync($"/api/sites/{siteId}/state");
                Assert.That(state["latest"]![Channels.Channel(shed, Channels.RoofState)]!.GetValue<string>(), Is.EqualTo(Channels.RoofClosed));

                // a close while the roof opens cuts the open short: it ends superseded, the close is done
                agent.Roof.TravelSeconds = 400;
                var opening = await ServerFixture.PostAsync($"/api/sites/{siteId}/commands", new { kind = "open_roof" });
                await WaitFor(() => ServerFixture.GetAsync($"/api/sites/{siteId}/commands/{opening["command_id"]!.GetValue<string>()}"), r => r["status"]!.GetValue<string>() != "pending", TimeSpan.FromSeconds(5));
                agent.Roof.TravelSeconds = 20;
                cmd = await ServerFixture.PostAsync($"/api/sites/{siteId}/commands", new { kind = "close_roof" });
                var cut = await WaitForCommand(siteId, opening["command_id"]!.GetValue<string>(), TimeSpan.FromSeconds(10));
                Assert.That(cut["status"]!.GetValue<string>(), Is.EqualTo("superseded"), cut.ToJsonString());
                closed = await WaitForCommand(siteId, cmd["command_id"]!.GetValue<string>(), TimeSpan.FromSeconds(10));
                Assert.That(closed["status"]!.GetValue<string>(), Is.EqualTo("done"), closed.ToJsonString());
                Assert.That(agent.Roof.Read().Activity, Is.EqualTo(RoofActivity.Closed));

                // cancelling a long task stops it (real-time exposures from here on)
                agent.Clock.TimeScale = 1.0;
                record = await ServerFixture.PostAsync($"/api/sites/{siteId}/tasks", new {
                    name = "Polaris again",
                    instrument = mount,
                    target = new { name = "Polaris", ra_deg = 37.95, dec_deg = 89.26 },
                    sequence = new[] { new { filter = "L", seconds = 600, count = 10 } },
                });
                taskId = record["task"]!["id"]!.GetValue<string>();
                await WaitForState(siteId, s => s["tasks"]!.AsArray().Any(t => t!["task"]!["id"]!.GetValue<string>() == taskId && t["status"]!.GetValue<string>() == "running"), TimeSpan.FromSeconds(10));
                await ServerFixture.DeleteAsync($"/api/sites/{siteId}/tasks/{taskId}");
                done = await WaitForTask(siteId, taskId, TimeSpan.FromSeconds(20));
                Assert.That(done["status"]!.GetValue<string>(), Is.EqualTo("cancelled"), done.ToJsonString());
                Assert.That(agent.RunningTasks, Is.Empty);
                Assert.That(agent.Camera.Read().Activity, Is.EqualTo(CameraActivity.Idle), "the exposure in progress was aborted");

                // safe: park and close the roof
                await agent.Roof.OpenAsync(default);
                cmd = await ServerFixture.PostAsync($"/api/sites/{siteId}/commands", new { kind = "safe" });
                agent.Clock.TimeScale = 0.01;
                var safe = await WaitForCommand(siteId, cmd["command_id"]!.GetValue<string>(), TimeSpan.FromSeconds(15));
                Assert.That((safe["status"]!.GetValue<string>(), safe["message"]?.GetValue<string>()), Is.EqualTo(("done", "parked and closed")), safe.ToJsonString());
                state = await ServerFixture.GetAsync($"/api/sites/{siteId}/state");
                Assert.That((state["latest"]![Channels.Channel(mount, Channels.MountMode)]!.GetValue<string>(), state["latest"]![Channels.Channel(shed, Channels.RoofState)]!.GetValue<string>()), Is.EqualTo((Channels.MountModeParked, Channels.RoofClosed)));
            } finally {
                agent.Stop();
                runCts.Cancel();

                try {
                    await runner.WaitAsync(TimeSpan.FromSeconds(10));
                } catch (Exception) {
                }

                TestContext.Out.WriteLine(string.Join("\n", agent.Logged));
            }
        } finally {
            await ServerFixture.DeleteAsync($"/api/sites/{siteId}");
        }
    }

    [Test]
    public async Task TelemetryOnlyAgentPublishesButSkipsTasksAndRefusesCommands() {
        var siteId = "csro-" + Guid.NewGuid().ToString("N")[..8];
        await ServerFixture.PostAsync("/api/sites", new { id = siteId, name = "telemetry only", from_assembly = "observatory", location = new { lat_deg = Lat, lon_deg = Lon } });

        try {
            var manifest = await ServerFixture.GetAsync($"/api/sites/{siteId}/entities");
            var mount = manifest["instruments"]![0]!["id"]!.GetValue<string>();
            var token = (await ServerFixture.PostAsync($"/api/sites/{siteId}/agent-tokens", new { label = "ro" }))["token"]!.GetValue<string>();
            var options = new ObservatoryAgentOptions { TelemetryOnly = true };
            var agent = TestAgent.Create(ServerFixture.BaseUrl!, siteId, token, Lat, Lon, options);
            agent.StateInterval = TimeSpan.FromMilliseconds(200);
            using var runCts = new CancellationTokenSource();
            var runner = agent.RunAsync(runCts.Token);

            try {
                await agent.Ready.WaitAsync(TimeSpan.FromSeconds(10));
                await agent.BindAsync();
                Assert.That(agent.Capabilities, Does.Contain(ObservatoryAgent.TelemetryOnlyCapability));

                // state still flows
                var state = await WaitForState(siteId, s => s["latest"]![Channels.Channel(mount, "ra")] != null, TimeSpan.FromSeconds(10));
                Assert.That(state["connection"]!.GetValue<string>(), Is.EqualTo("online"));

                // a task is handed back as skipped, with the reason, and the hardware never moved
                var record = await ServerFixture.PostAsync($"/api/sites/{siteId}/tasks", new {
                    name = "Polaris", instrument = mount,
                    target = new { name = "Polaris", ra_deg = 37.95, dec_deg = 89.26 },
                    sequence = new[] { new { filter = "L", seconds = 10, count = 1 } },
                });
                var taskId = record["task"]!["id"]!.GetValue<string>();
                var done = await WaitForTask(siteId, taskId, TimeSpan.FromSeconds(10));
                Assert.That(done["status"]!.GetValue<string>(), Is.EqualTo("skipped"), done.ToJsonString());
                Assert.That(done["message"]!.GetValue<string>(), Does.Contain("telemetry-only"));
                Assert.That(agent.Mount.Calls, Is.Empty);
                Assert.That(agent.Camera.Exposures, Is.Empty);

                // a command is refused in its ack, which the service records as an event
                var refusedCmd = await ServerFixture.PostAsync($"/api/sites/{siteId}/commands", new { kind = "park" });
                var refusal = await WaitForCommand(siteId, refusedCmd["command_id"]!.GetValue<string>(), TimeSpan.FromSeconds(5));
                Assert.That(refusal["status"]!.GetValue<string>(), Is.EqualTo("rejected"), refusal.ToJsonString());
                Assert.That(refusal["message"]!.GetValue<string>(), Does.Contain("telemetry-only"));
                Assert.That(agent.Mount.Calls, Is.Empty);

                // the switch is live: turning it off makes the next command go through
                options.TelemetryOnly = false;
                await agent.Mount.UnparkAsync(default);
                var parkCmd = await ServerFixture.PostAsync($"/api/sites/{siteId}/commands", new { kind = "park" });
                var parkedNow = await WaitForCommand(siteId, parkCmd["command_id"]!.GetValue<string>(), TimeSpan.FromSeconds(10));
                Assert.That(parkedNow["status"]!.GetValue<string>(), Is.EqualTo("done"), parkedNow.ToJsonString());
                Assert.That(agent.Mount.Calls, Does.Contain("park"));
            } finally {
                agent.Stop();
                runCts.Cancel();

                try {
                    await runner.WaitAsync(TimeSpan.FromSeconds(10));
                } catch (Exception) {
                }
            }
        } finally {
            await ServerFixture.DeleteAsync($"/api/sites/{siteId}");
        }
    }

    /// <summary>
    /// Observation requests hand an instrument short tasks in quick succession and keep a couple queued ahead.
    /// They must run one after another in the order received (or the order of the last <c>plan</c>), never two
    /// at once, and a task whose window closed while it waited is skipped with the words the other agents use
    /// (mirrors <c>a_task_whose_window_has_closed_is_skipped_not_run_late</c> in the service's own tests).
    /// </summary>
    [Test]
    public async Task TasksRunOneAtATimeInOrderAndAClosedWindowIsSkipped() {
        var siteId = "csqueue-" + Guid.NewGuid().ToString("N")[..8];
        await ServerFixture.PostAsync("/api/sites", new { id = siteId, name = "queue", from_assembly = "observatory", location = new { lat_deg = Lat, lon_deg = Lon } });

        try {
            var manifest = await ServerFixture.GetAsync($"/api/sites/{siteId}/entities");
            var mount = manifest["instruments"]![0]!["id"]!.GetValue<string>();
            var token = (await ServerFixture.PostAsync($"/api/sites/{siteId}/agent-tokens", new { label = "queue" }))["token"]!.GetValue<string>();
            var agent = TestAgent.Create(ServerFixture.BaseUrl!, siteId, token, Lat, Lon);
            agent.StateInterval = TimeSpan.FromMilliseconds(200);
            agent.Clock.TimeScale = 0.1; // slow enough that the first task is still running when the plan arrives
            using var runCts = new CancellationTokenSource();
            var runner = agent.RunAsync(runCts.Token);

            try {
                await agent.Ready.WaitAsync(TimeSpan.FromSeconds(10));
                await agent.BindAsync();
                var now = agent.Now();
                var target = new { name = "Polaris", ra_deg = 37.95, dec_deg = 89.26 };

                async Task<string> Post(string name, double seconds, int count, object? constraints = null) {
                    var record = await ServerFixture.PostAsync($"/api/sites/{siteId}/tasks", new {
                        name, instrument = mount, target,
                        sequence = new[] { new { filter = "L", seconds, count } },
                        constraints = constraints ?? new { latest = now + 86400 },
                    });
                    return record["task"]!["id"]!.GetValue<string>();
                }

                // four tasks within a second: one whose window closed an hour ago, then three live ones
                var late = await Post("late", 10, 1, new { earliest = now - 7200, latest = now - 60 });
                var first = await Post("first", 10, 2);
                var second = await Post("second", 1, 2);
                var third = await Post("third", 1, 1);

                // the service's order for the queue: third before second (first is already running or about to)
                await WaitForState(siteId, s => Status(s, first) == "running", TimeSpan.FromSeconds(10));
                await ServerFixture.PostAsync($"/api/sites/{siteId}/plan", new { instrument = mount, order = new[] { third, second } });
                var planDeadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);

                while (!agent.QueuedTasks.SequenceEqual(new[] { third, second }) && DateTime.UtcNow < planDeadline) {
                    await Task.Delay(50); // the assign and the plan travel the socket after the HTTP replies
                }

                Assert.That(agent.QueuedTasks, Is.EqualTo(new[] { third, second }), "the plan reordered the queue");

                // watch the whole run: never two tasks running, and note the order they start in
                var started = new List<string>();
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(40);
                JsonNode state;

                do {
                    state = await ServerFixture.GetAsync($"/api/sites/{siteId}/state");
                    var running = state["tasks"]!.AsArray().Where(t => t!["status"]!.GetValue<string>() == "running").Select(t => t!["task"]!["id"]!.GetValue<string>()).ToList();
                    Assert.That(running.Count, Is.LessThanOrEqualTo(1), $"two tasks running at once: {string.Join(", ", running)}");
                    Assert.That(agent.RunningTasks.Count, Is.LessThanOrEqualTo(1));

                    foreach (var id in running.Where(id => !started.Contains(id))) {
                        started.Add(id);
                    }

                    await Task.Delay(100);
                } while (!(IsTerminal(Status(state, third)) && IsTerminal(Status(state, second))) && DateTime.UtcNow < deadline);

                var tasks = state["tasks"]!.AsArray().ToDictionary(t => t!["task"]!["id"]!.GetValue<string>(), t => t!);
                Assert.That(tasks[late]["status"]!.GetValue<string>(), Is.EqualTo("skipped"), tasks[late].ToJsonString());
                Assert.That(tasks[late]["message"]!.GetValue<string>(), Is.EqualTo("its window had closed"));
                Assert.That(tasks[first]["status"]!.GetValue<string>(), Is.EqualTo("completed"), tasks[first].ToJsonString());
                Assert.That(tasks[second]["status"]!.GetValue<string>(), Is.EqualTo("completed"), tasks[second].ToJsonString());
                Assert.That(tasks[third]["status"]!.GetValue<string>(), Is.EqualTo("completed"), tasks[third].ToJsonString());

                // the late task never moved the hardware; the others ran strictly in turn, in the planned order
                Assert.That(agent.Camera.Exposures.Select(e => e.TaskId), Is.EqualTo(new[] { first, first, third, second, second }));
                Assert.That(agent.Mount.Calls.Count(c => c.StartsWith("slew")), Is.EqualTo(1), "one slew: the second and third tasks found the mount already tracking Polaris");
                Assert.That(agent.Logged.Count(m => m.Contains("already on Polaris")), Is.EqualTo(2), "and said so for each");
                Assert.That(started.Take(1), Is.EqualTo(new[] { first }));
                Assert.That(started.Skip(1).Where(id => id == third || id == second), Is.EqualTo(new[] { third, second }), "the plan put third before second");
                Assert.That(agent.QueuedTasks, Is.Empty);
                Assert.That(agent.RunningTasks, Is.Empty);

                // a finished task handed over again (its report was lost with the link) is answered, not re-run
                var exposures = agent.Camera.Exposures.Count;
                Assert.That(agent.FinishedTask(first), Is.EqualTo((ObservationStatus.Completed, "done")));
                await agent.InjectAsync(new TaskAssign { Task = new ObservationTask { Id = first, Name = "first again", Instrument = mount, Target = new Target { Name = "Polaris", RaDeg = 37.95, DecDeg = 89.26 }, Sequence = { new Exposure { Filter = "L", Seconds = 1, Count = 1 } } } });
                await Task.Delay(500);
                Assert.That(agent.Camera.Exposures.Count, Is.EqualTo(exposures), "no new exposure");
                Assert.That(agent.RunningTasks.Concat(agent.QueuedTasks), Is.Empty);
                Assert.That(Status(await ServerFixture.GetAsync($"/api/sites/{siteId}/state"), first), Is.EqualTo("completed"));

                // every exposure named its slot and the first attempt
                Assert.That(agent.Camera.Exposures.Where(e => e.TaskId == first).Select(e => e.FrameIndex), Is.EqualTo(new[] { 0, 1 }));
                Assert.That(agent.Camera.Exposures.All(e => e.Attempt == 0), Is.True);

                // v7 `have`: a task handed over again with frames the service already holds takes only the others, as attempt 1
                var partial = new ObservationTask { Id = "re-" + Guid.NewGuid().ToString("N")[..8], Name = "partial", Instrument = mount, Target = new Target { Name = "Polaris", RaDeg = 37.95, DecDeg = 89.26 }, Sequence = { new Exposure { Filter = "L", Seconds = 1, Count = 3 } }, Have = { 0, 2 } };
                await agent.InjectAsync(new TaskAssign { Task = partial });

                for (var waited = 0; agent.FinishedTask(partial.Id) == null && waited < 200; waited++) {
                    await Task.Delay(50);
                }

                Assert.That(agent.FinishedTask(partial.Id)?.Status, Is.EqualTo(ObservationStatus.Completed));
                var taken = agent.Camera.Exposures.Where(e => e.TaskId == partial.Id).ToList();
                Assert.That(taken.Select(e => e.FrameIndex), Is.EqualTo(new[] { 1 }), "only the exposure the service lacks");
                Assert.That(taken[0].Attempt, Is.EqualTo(1), "held frames mean this is not the first start");

                // and with everything held it completes at once, moving nothing
                var slews = agent.Mount.Calls.Count(c => c.StartsWith("slew"));
                var full = new ObservationTask { Id = "re-" + Guid.NewGuid().ToString("N")[..8], Name = "full", Instrument = mount, Target = new Target { Name = "Vega", RaDeg = 279.23, DecDeg = 38.78 }, Sequence = { new Exposure { Filter = "L", Seconds = 1, Count = 2 } }, Have = { 0, 1 } };
                await agent.InjectAsync(new TaskAssign { Task = full });

                for (var waited = 0; agent.FinishedTask(full.Id) == null && waited < 200; waited++) {
                    await Task.Delay(50);
                }

                Assert.That(agent.FinishedTask(full.Id)?.Status, Is.EqualTo(ObservationStatus.Completed));
                Assert.That(agent.Camera.Exposures.Any(e => e.TaskId == full.Id), Is.False);
                Assert.That(agent.Mount.Calls.Count(c => c.StartsWith("slew")), Is.EqualTo(slews), "no slew for a task with nothing left to take");

                // the roof was closed throughout: a task does not open it unless asked to (a closed dome is often deliberate), and it said so
                Assert.That(agent.Roof.Calls, Does.Not.Contain("open"));
                Assert.That(agent.Roof.Read().Activity, Is.EqualTo(RoofActivity.Closed));
                var events = (await ServerFixture.GetAsync($"/api/sites/{siteId}/state"))["events"]!.AsArray().Select(e => e!["message"]!.GetValue<string>()).ToList();
                Assert.That(events.Any(m => m.Contains("the enclosure is closed; exposing anyway")), Is.True, string.Join(" | ", events));
            } finally {
                agent.Stop();
                runCts.Cancel();

                try {
                    await runner.WaitAsync(TimeSpan.FromSeconds(10));
                } catch (Exception) {
                }

                TestContext.Out.WriteLine(string.Join("\n", agent.Logged));
            }
        } finally {
            await ServerFixture.DeleteAsync($"/api/sites/{siteId}");
        }
    }

    private static string Status(JsonNode state, string taskId) =>
        state["tasks"]!.AsArray().FirstOrDefault(t => t!["task"]!["id"]!.GetValue<string>() == taskId)?["status"]?.GetValue<string>() ?? "unknown";

    /// <summary>A command's record once it is over (or as it stands when the wait runs out).</summary>
    private static async Task<JsonNode> WaitForCommand(string siteId, string commandId, TimeSpan timeout) {
        var deadline = DateTime.UtcNow + timeout;

        while (true) {
            var rec = await ServerFixture.GetAsync($"/api/sites/{siteId}/commands/{commandId}");

            if (rec["status"]!.GetValue<string>() is not ("pending" or "accepted") || DateTime.UtcNow > deadline) {
                return rec;
            }

            await Task.Delay(100);
        }
    }

    private static async Task<JsonNode> WaitFor(Func<Task<JsonNode>> read, Func<JsonNode, bool> until, TimeSpan timeout) {
        var deadline = DateTime.UtcNow + timeout;

        while (true) {
            var value = await read();

            if (until(value) || DateTime.UtcNow > deadline) {
                return value;
            }

            await Task.Delay(100);
        }
    }

    private static async Task<JsonNode> WaitForSet(string siteId, string requestId, TimeSpan timeout) {
        var deadline = DateTime.UtcNow + timeout;
        JsonNode rec;

        while (true) {
            rec = await ServerFixture.GetAsync($"/api/sites/{siteId}/set/{requestId}");
            var status = rec["status"]!.GetValue<string>();

            if (status is not ("pending" or "accepted") || DateTime.UtcNow > deadline) {
                return rec;
            }

            await Task.Delay(150);
        }
    }

    private static async Task<JsonNode> WaitForState(string siteId, Func<JsonNode, bool> ready, TimeSpan timeout) {
        var deadline = DateTime.UtcNow + timeout;
        JsonNode state;

        while (true) {
            state = await ServerFixture.GetAsync($"/api/sites/{siteId}/state");

            if (ready(state) || DateTime.UtcNow > deadline) {
                break;
            }

            await Task.Delay(150);
        }

        Assert.That(ready(state), Is.True, $"state did not reach the expected shape within {timeout.TotalSeconds}s: {state.ToJsonString()}");
        return state;
    }

    private static async Task<JsonNode> WaitForTask(string siteId, string taskId, TimeSpan timeout) {
        var state = await WaitForState(siteId, s => s["tasks"]!.AsArray().Any(t => t!["task"]!["id"]!.GetValue<string>() == taskId && IsTerminal(t["status"]!.GetValue<string>())), timeout);
        return state["tasks"]!.AsArray().First(t => t!["task"]!["id"]!.GetValue<string>() == taskId)!;
    }

    private static bool IsTerminal(string status) => status is "completed" or "failed" or "cancelled" or "skipped";
}
