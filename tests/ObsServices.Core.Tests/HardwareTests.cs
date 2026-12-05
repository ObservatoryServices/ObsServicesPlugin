using System.Net.Http.Json;
using System.Text.Json.Nodes;
using NUnit.Framework;
using ObsServices.Core.Agent;
using ObsServices.Core.Devices;
using ObsServices.Core.Protocol;

namespace ObsServices.Core.Tests;

/// <summary>
/// Endpoints and bindings against the real service (protocol v12), and the power switch (v11): the agent says what it
/// reaches, a person binds parts to it through the site's hardware routes, and from then on the site's parts are its
/// devices. Same ground as the Python package's <c>test_endpoints.py</c> and <c>test_power.py</c>.
/// </summary>
[NonParallelizable]
public class HardwareTests {
    private const double Lat = 37.8044;
    private const double Lon = -122.2712;

    [OneTimeSetUp]
    public void RequireServer() => ServerFixture.RequireServer();

    private static async Task<T> WaitFor<T>(Func<Task<T?>> read, TimeSpan timeout, string what) where T : class {
        var deadline = DateTime.UtcNow + timeout;

        while (true) {
            if (await read() is { } value) {
                return value;
            }

            Assert.That(DateTime.UtcNow, Is.LessThan(deadline), what);
            await Task.Delay(100);
        }
    }

    private static async Task<JsonNode> SetAsync(string siteId, string entity, object values, int seconds = 10) {
        var set = await ServerFixture.PostAsync($"/api/sites/{siteId}/set", new { entity, values });
        return await WaitFor(async () => {
            var r = await ServerFixture.GetAsync($"/api/sites/{siteId}/set/{set["id"]!.GetValue<string>()}");
            return r["status"]!.GetValue<string>() is "pending" or "accepted" ? null : r;
        }, TimeSpan.FromSeconds(seconds), "the set's end");
    }

    private static async Task<JsonNode> CommandAsync(string siteId, string kind) {
        var cmd = await ServerFixture.PostAsync($"/api/sites/{siteId}/commands", new { kind });
        return await WaitFor(async () => {
            var r = await ServerFixture.GetAsync($"/api/sites/{siteId}/commands/{cmd["command_id"]!.GetValue<string>()}");
            return r["status"]!.GetValue<string>() is "pending" or "accepted" ? null : r;
        }, TimeSpan.FromSeconds(15), $"the end of {kind}");
    }

    private static JsonNode Part(JsonNode hw, string role) => hw["parts"]!.AsArray().First(p => p!["role"]!.GetValue<string>() == role)!;

    [Test]
    public async Task ThePartsOfASiteAreBoundToWhatTheAgentReaches() {
        // an imaging train with a wheel and a camera, and a power switch beside it
        var library = Path.Combine(TelescopeServer.Locate().Library!, "assemblies", "edgehd_imaging.json");
        var assembly = JsonNode.Parse(await File.ReadAllTextAsync(library))!.AsObject();
        assembly["instances"]!["switch"] = new JsonObject { ["component"] = "web_power_switch" };
        var siteId = "cshw-" + Guid.NewGuid().ToString("N")[..8];
        await ServerFixture.PostAsync("/api/sites", new JsonObject { ["id"] = siteId, ["name"] = "hardware", ["assembly"] = assembly, ["location"] = new JsonObject { ["lat_deg"] = Lat, ["lon_deg"] = Lon } });

        try {
            var token = (await ServerFixture.PostAsync($"/api/sites/{siteId}/agent-tokens", new { label = "nina" }))["token"]!.GetValue<string>();
            var agent = TestAgent.Create(ServerFixture.BaseUrl!, siteId, token, Lat, Lon, new ObservatoryAgentOptions { CycleOff = TimeSpan.FromMilliseconds(300) });
            agent.StateInterval = TimeSpan.FromMilliseconds(200);
            using var runCts = new CancellationTokenSource();
            var runner = agent.RunAsync(runCts.Token);

            try {
                await agent.Ready.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.That(agent.AgentKey, Is.Not.Empty, "the welcome says which agent of the site this is");
                Assert.That(agent.Binding.BoundEntities, Is.Empty, "nothing is this agent's until someone binds it");

                // the service lists what the agent reaches, and offers each part the endpoint of its kind
                var hw = await WaitFor(async () => {
                    var v = await ServerFixture.GetAsync($"/api/sites/{siteId}/hardware");
                    return v["agents"]!.AsArray().FirstOrDefault()?["endpoints"]?.AsArray().Count > 0 ? v : null;
                }, TimeSpan.FromSeconds(10), "the agent's endpoints on the service");
                var me = hw["agents"]![0]!;
                Assert.That((me["key"]!.GetValue<string>(), me["reports"]!.GetValue<bool>()), Is.EqualTo((agent.AgentKey, true)));
                Assert.That(me["endpoints"]!.AsArray().Select(e => e!["role"]!.GetValue<string>()), Is.EquivalentTo(new[] { "mount", "camera", "filter_wheel", "focuser", "enclosure", "power_switch" }));
                var wheelKey = ObservatoryAgent.EndpointKey(Endpoint.FilterWheel, "fake.wheel");
                var wheelPart = Part(hw, "filter_wheel");
                Assert.That(wheelPart["candidates"]![0]!["endpoint"]!.GetValue<string>(), Is.EqualTo(wheelKey));
                Assert.That(Part(hw, "power_switch")["candidates"]![0]!["why"]!.AsArray().Select(w => w!.GetValue<string>()), Has.Some.Contains("8 outlets"), "the outlet count is how a switch is matched to its part");
                var mount = Part(hw, "mount")["entity"]!.GetValue<string>();
                var wheel = wheelPart["entity"]!.GetValue<string>();
                var sw = Part(hw, "power_switch")["entity"]!.GetValue<string>();
                var state = await ServerFixture.GetAsync($"/api/sites/{siteId}/state");
                Assert.That(state["undriven"]!.AsArray().Select(x => x!.GetValue<string>()), Does.Contain(mount), "with only an agent that reports endpoints, an unbound part is nobody's");
                var unbound = await SetAsync(siteId, mount, new { mode = "tracking" });
                Assert.That(unbound["status"]!.GetValue<string>(), Is.EqualTo("unbound"), unbound.ToJsonString());
                Assert.That(agent.Mount.Calls, Is.Empty);

                // a person binds them, and names the wheel's slots as the site calls them
                var names = new[] { "Lum", "Red", "Green", "Blue", "H-alpha" };
                await agent.BindAsync(slots: names);
                Assert.That((agent.Binding.MountEntity, agent.Binding.FilterWheelEntity, agent.Binding.PowerEntity), Is.EqualTo((mount, wheel, sw)));
                Assert.That(agent.Binding.FilterSlots, Is.EqualTo(names));
                Assert.That(agent.Binding.Outlets.Count, Is.EqualTo(8), "the switch's outlets as the manifest lists them");
                hw = await ServerFixture.GetAsync($"/api/sites/{siteId}/hardware");
                Assert.That((Part(hw, "mount")["state"]!.GetValue<string>(), Part(hw, "mount")["driven_by"]!.GetValue<string>()), Is.EqualTo(("ok", agent.AgentKey)));

                // what the agent says under its endpoints' keys is the parts', by the site's names
                state = await WaitFor(async () => {
                    var v = await ServerFixture.GetAsync($"/api/sites/{siteId}/state");
                    return v["latest"]![Channels.Channel(wheel, Channels.Filter)]?.GetValue<string>() == "Lum" && v["latest"]![Channels.Channel(mount, Channels.MountMode)] != null ? v : null;
                }, TimeSpan.FromSeconds(10), "the wheel's filter by the site's name, and the mount's mode, on their parts");
                Assert.That((state["undriven"]?.AsArray() ?? new JsonArray()).Select(x => x!.GetValue<string>()), Does.Not.Contain(mount));
                Assert.That(state["latest"]!.AsObject().Select(kv => kv.Key).Where(k => k.Contains("fake.")), Is.Empty, "no channel is named after an endpoint");
                Assert.That(state["latest"]![Channels.Channel(sw, Channels.PowerOutlet(8))]!.GetValue<string>(), Is.EqualTo("on"));

                // a task names the filter as the site does; the wheel is asked by the driver's name
                var record = await ServerFixture.PostAsync($"/api/sites/{siteId}/tasks", new {
                    name = "Vega",
                    instrument = mount,
                    target = new { name = "Vega", ra_deg = 279.23, dec_deg = 38.78 },
                    sequence = new[] { new { filter = "H-alpha", seconds = 5, count = 1 } },
                });
                var taskId = record["task"]!["id"]!.GetValue<string>();
                var done = await WaitFor(async () => {
                    var v = await ServerFixture.GetAsync($"/api/sites/{siteId}/state");
                    var t = v["tasks"]!.AsArray().FirstOrDefault(x => x!["task"]!["id"]!.GetValue<string>() == taskId);
                    return t?["status"]?.GetValue<string>() is "completed" or "failed" or "skipped" or "cancelled" ? t : null;
                }, TimeSpan.FromSeconds(30), "the task's end");
                Assert.That(done["status"]!.GetValue<string>(), Is.EqualTo("completed"), done.ToJsonString());
                Assert.That((agent.Wheel.Changes, agent.Camera.Exposures.Single().Filter), Is.EqualTo((new List<string> { "Ha" }, "H-alpha")));
                var set = await SetAsync(siteId, wheel, new { filter = "Red" });
                Assert.That((set["status"]!.GetValue<string>(), agent.Wheel.CurrentFilter), Is.EqualTo(("done", "R")), set.ToJsonString());

                // which thing is it: the wheel goes a slot on and back
                var before = agent.Wheel.Changes.Count;
                var shown = await ServerFixture.Admin.PostAsJsonAsync($"/api/sites/{siteId}/hardware/identify", new { agent = agent.AgentKey, endpoint = wheelKey });
                Assert.That(shown.IsSuccessStatusCode, Is.True, await shown.Content.ReadAsStringAsync());
                await WaitFor(() => Task.FromResult(agent.Wheel.Changes.Count >= before + 2 ? "moved" : null), TimeSpan.FromSeconds(10), "the wheel moved there and back");
                Assert.That((agent.Wheel.Changes.Skip(before).ToList(), agent.Wheel.CurrentFilter), Is.EqualTo((new List<string> { "G", "R" }, "R")));

                // the power switch: an outlet off, on again, and cycled
                var off = await SetAsync(siteId, sw, new { outlet_3 = "off" });
                Assert.That((off["status"]!.GetValue<string>(), agent.Power.Outlets[2].On), Is.EqualTo(("done", false)), off.ToJsonString());
                await WaitFor(async () => (await ServerFixture.GetAsync($"/api/sites/{siteId}/state"))["latest"]![Channels.Channel(sw, Channels.PowerOutlet(3))]?.GetValue<string>() == "off" ? "off" : null, TimeSpan.FromSeconds(5), "outlet 3 reads off");
                var cycled = await SetAsync(siteId, sw, new { outlet_3 = "cycle" }, 20);
                Assert.That((cycled["status"]!.GetValue<string>(), agent.Power.Outlets[2].On), Is.EqualTo(("done", true)), cycled.ToJsonString());
                Assert.That(agent.Power.Calls, Is.EqualTo(new[] { "3 off", "3 off", "3 on" }));

                // another driver chosen for the camera is another endpoint: the camera part's binding is missing, not followed
                agent.Camera.EndpointId = "other.camera";
                var missing = await WaitFor(async () => {
                    var v = await ServerFixture.GetAsync($"/api/sites/{siteId}/hardware");
                    return Part(v, "camera")["state"]?.GetValue<string>() == "missing" ? v : null;
                }, TimeSpan.FromSeconds(10), "the camera part's binding reads missing");
                Assert.That(Part(missing, "camera")["driven_by"], Is.Null);
                Assert.That(agent.Binding.CameraEntity, Is.Null, "and the agent does not take the new camera for the part");
            } finally {
                agent.Stop();
                runCts.Cancel();
                try { await runner.WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception) { }
                TestContext.Out.WriteLine(string.Join("\n", agent.Logged));
            }
        } finally {
            await ServerFixture.DeleteAsync($"/api/sites/{siteId}");
        }
    }

    /// <summary>Two agents serve one site, a token each: a set goes to whoever drives the part, a task to whoever drives its instrument, a command to both.</summary>
    [Test]
    public async Task TwoAgentsServeOneSite() {
        var siteId = "cstwo-" + Guid.NewGuid().ToString("N")[..8];
        await ServerFixture.PostAsync("/api/sites", new { id = siteId, name = "two agents", from_assembly = "observatory", location = new { lat_deg = Lat, lon_deg = Lon } });

        try {
            var manifest = await ServerFixture.GetAsync($"/api/sites/{siteId}/entities");
            var instruments = manifest["instruments"]!.AsArray().Select(i => i!["id"]!.GetValue<string>()).ToList();
            Assert.That(instruments.Count, Is.GreaterThanOrEqualTo(2), "the observatory has two instruments");
            var (mountA, mountB) = (instruments[0], instruments[1]);
            var tokenA = (await ServerFixture.PostAsync($"/api/sites/{siteId}/agent-tokens", new { label = "first N.I.N.A." }))["token"]!.GetValue<string>();
            var tokenB = (await ServerFixture.PostAsync($"/api/sites/{siteId}/agent-tokens", new { label = "second N.I.N.A." }))["token"]!.GetValue<string>();
            var a = TestAgent.Create(ServerFixture.BaseUrl!, siteId, tokenA, Lat, Lon);
            var b = TestAgent.Create(ServerFixture.BaseUrl!, siteId, tokenB, Lat, Lon);
            a.StateInterval = b.StateInterval = TimeSpan.FromMilliseconds(200);
            using var runCts = new CancellationTokenSource();
            var runA = a.RunAsync(runCts.Token);

            try {
                await a.BindAsync(mountA);
                var runB = b.RunAsync(runCts.Token);
                await b.BindAsync(mountB, takeOver: false);
                Assert.That(a.AgentKey, Is.Not.EqualTo(b.AgentKey), "one token is one agent");
                Assert.That((a.Binding.MountEntity, b.Binding.MountEntity), Is.EqualTo((mountA, mountB)));
                Assert.That((a.Binding.RoofEntity != null, b.Binding.RoofEntity), Is.EqualTo((true, (string?)null)), "the roof is the first agent's; the second reaches one and drives none");
                Assert.That(a.IsConnected && b.IsConnected, Is.True, "the second connects beside the first, not in its place");

                // a set goes to whoever drives the part, and to no other
                var set = await SetAsync(siteId, mountB, new { ra_deg = 37.95, dec_deg = 80.0 });
                Assert.That(set["status"]!.GetValue<string>(), Is.EqualTo("done"), set.ToJsonString());
                Assert.That(b.Mount.Calls, Does.Contain("slew 37.95 80"));
                Assert.That(a.Mount.Calls, Is.Empty);

                // a task goes to whoever drives its instrument
                var record = await ServerFixture.PostAsync($"/api/sites/{siteId}/tasks", new {
                    name = "Polaris on the second",
                    instrument = mountB,
                    target = new { name = "Polaris", ra_deg = 37.95, dec_deg = 89.26 },
                    sequence = new[] { new { filter = "L", seconds = 5, count = 2 } },
                });
                var taskId = record["task"]!["id"]!.GetValue<string>();
                var done = await WaitFor(async () => {
                    var v = await ServerFixture.GetAsync($"/api/sites/{siteId}/state");
                    var t = v["tasks"]!.AsArray().FirstOrDefault(x => x!["task"]!["id"]!.GetValue<string>() == taskId);
                    return t?["status"]?.GetValue<string>() is "completed" or "failed" or "skipped" or "cancelled" ? t : null;
                }, TimeSpan.FromSeconds(30), "the task's end");
                Assert.That(done["status"]!.GetValue<string>(), Is.EqualTo("completed"), done.ToJsonString());
                Assert.That((a.Camera.Exposures.Count, b.Camera.Exposures.Count), Is.EqualTo((0, 2)));

                // a command is the site's: the roof is opened by the agent that drives it, and the other's "not mine" is not its end
                var opened = await CommandAsync(siteId, "open_roof");
                Assert.That(opened["status"]!.GetValue<string>(), Is.EqualTo("done"), opened.ToJsonString());
                Assert.That((a.Roof.Read().Activity, b.Roof.Calls), Is.EqualTo((RoofActivity.Open, new List<string>())));
                var parked = await CommandAsync(siteId, "park");
                Assert.That(parked["status"]!.GetValue<string>(), Is.EqualTo("done"), parked.ToJsonString());
                Assert.That((a.Mount.Read().State, b.Mount.Read().State), Is.EqualTo((MountState.Parked, MountState.Parked)), "both mounts are parked");
                Assert.That(b.Mount.Calls, Does.Contain("park"));

                var hw = await ServerFixture.GetAsync($"/api/sites/{siteId}/hardware");
                var drivers = hw["parts"]!.AsArray().Where(p => p!["role"]!.GetValue<string>() == "mount").ToDictionary(p => p!["entity"]!.GetValue<string>(), p => p!["driven_by"]?.GetValue<string>());
                Assert.That((drivers[mountA], drivers[mountB]), Is.EqualTo((a.AgentKey, b.AgentKey)));
                try { runCts.Cancel(); await runB.WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception) { }
            } finally {
                a.Stop();
                b.Stop();
                runCts.Cancel();
                try { await runA.WaitAsync(TimeSpan.FromSeconds(10)); } catch (Exception) { }
                TestContext.Out.WriteLine("A\n" + string.Join("\n", a.Logged) + "\nB\n" + string.Join("\n", b.Logged));
            }
        } finally {
            await ServerFixture.DeleteAsync($"/api/sites/{siteId}");
        }
    }
}
