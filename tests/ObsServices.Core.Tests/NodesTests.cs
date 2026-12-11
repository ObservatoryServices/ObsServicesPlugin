using System.Diagnostics;
using System.Text.Json.Nodes;
using NUnit.Framework;
using ObsServices.Core.Agent;
using ObsServices.Core.Protocol;

namespace ObsServices.Core.Tests;

/// <summary>
/// Protocol v14: an agent reaches any of several nodes. The rules first (the service's <c>python/tests/test_nodes.py</c>), then real
/// servers sharing one store: a node standing by sends the agent on, the node that serves gives it the list, and when that node falls
/// silent the agent is on the next within seconds, where commands still work.
/// </summary>
[NonParallelizable]
public class NodesTests {
    private const double Lat = 37.8044;
    private const double Lon = -122.2712;
    private string dir = null!;

    [SetUp]
    public void SetUp() {
        dir = Path.Combine(Path.GetTempPath(), "obsservices-nodes-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
    }

    [TearDown]
    public void TearDown() {
        try {
            Directory.Delete(dir, recursive: true);
        } catch (IOException) {
        }
    }

    // ---- the wire -------------------------------------------------------------------------------------

    [Test]
    public void AgentsAreToldTheirNodesBeatenAndSentOn() {
        Assert.That(ProtocolJson.Version, Is.EqualTo(14));
        var w = (Welcome)ProtocolJson.DecodeDown("""{"type":"welcome","site_id":"s","server_time":1.0,"manifest":{"entities":[]},"agent":"","node":"n2","nodes":["https://n2.example.org","https://n1.example.org"]}""");
        Assert.That((w.Node, w.Nodes), Is.EqualTo(("n2", new List<string> { "https://n2.example.org", "https://n1.example.org" })));
        // a welcome that says neither (a service before v14): no node, and the list the agent has is kept
        var bare = (Welcome)ProtocolJson.DecodeDown("""{"type":"welcome","site_id":"s","server_time":1.0,"manifest":{"entities":[]}}""");
        Assert.That((bare.Node, bare.Nodes.Count), Is.EqualTo(((string?)null, 0)));
        Assert.That(ProtocolJson.DecodeDown("""{"type":"beat"}"""), Is.InstanceOf<Beat>());
        Assert.That(ProtocolJson.Encode(new Beat()), Is.EqualTo("""{"type":"beat"}"""));
        var go = (GoTo)ProtocolJson.DecodeDown("""{"type":"go_to","nodes":["https://n1.example.org"]}""");
        Assert.That(go.Nodes, Is.EqualTo(new[] { "https://n1.example.org" }));
        Assert.That(ProtocolJson.Encode(go), Is.EqualTo("""{"type":"go_to","nodes":["https://n1.example.org"]}"""));
        Assert.That((NodeAddress.MinAgentProtocol, NodeAddress.BeatMs, NodeAddress.SilenceMs), Is.EqualTo((14, 1000, 4000)));
    }

    // ---- the rules ------------------------------------------------------------------------------------

    [Test]
    public void AnAddressIsAnOrigin() {
        Assert.That(NodeAddress.Origin("https://Warmroom.dev/"), Is.EqualTo("https://warmroom.dev"));
        Assert.That(NodeAddress.Origin("http://127.0.0.1:7421"), Is.EqualTo("http://127.0.0.1:7421"));
        Assert.That(NodeAddress.Origin(" https://n1.warmroom.dev:8443 "), Is.EqualTo("https://n1.warmroom.dev:8443"));

        foreach (var bad in new[] { "ftp://warmroom.dev", "https://warmroom.dev/api", "https://u:p@warmroom.dev", "https://warmroom.dev?x=1", "https://warmroom.dev?", "https://warmroom.dev#top", "warmroom.dev", "https://", "https://h:port", "", "ws://warmroom.dev" }) {
            Assert.That(NodeAddress.Origin(bad), Is.Null, bad);
        }

        Assert.That(NodeAddress.Parse("https://warmroom.dev, https://n1.warmroom.dev/ https://warmroom.dev"), Is.EqualTo(new[] { "https://warmroom.dev", "https://n1.warmroom.dev" }));
        Assert.Throws<ArgumentException>(() => NodeAddress.Parse("https://warmroom.dev/agents"));
        Assert.Throws<ArgumentException>(() => NodeAddress.Parse(" , "));
        Assert.That(NodeAddress.AgentSocket("https://warmroom.dev", "s1").ToString(), Is.EqualTo("wss://warmroom.dev/ws/agent/s1"));
        Assert.That(NodeAddress.AgentSocket("http://127.0.0.1:7421", "s1").ToString(), Is.EqualTo("ws://127.0.0.1:7421/ws/agent/s1"));
    }

    [Test]
    public void AnAgentTakesOnlyAddressesUnderTheOnesItWasGiven() {
        var given = new[] { "https://warmroom.dev", "http://127.0.0.1:7421" };

        foreach (var ok in new[] { "https://warmroom.dev", "https://n1.warmroom.dev", "https://a.b.warmroom.dev:8443", "http://127.0.0.1:7499", "https://127.0.0.1:1" }) {
            Assert.That(NodeAddress.Accepted(ok, given), Is.True, ok);
        }

        foreach (var bad in new[] { "https://evilwarmroom.dev", "https://warmroom.dev.evil.org", "http://n1.warmroom.dev", "https://0.0.1", "https://10.127.0.0.1", "https://example.org", "https://n1.warmroom.dev/x" }) {
            Assert.That(NodeAddress.Accepted(bad, given), Is.False, bad);
        }

        // an IP address has nothing under it
        Assert.That(NodeAddress.Accepted("https://1.127.0.0.1", new[] { "https://127.0.0.1" }), Is.False);
    }

    [Test]
    public void AnAgentGoesThroughItsListStartingWhereItIs() {
        var a = TestAgent.Create("https://warmroom.dev", "s1", "tok", Lat, Lon);
        Assert.That((a.BaseUrl, a.Nodes.Count), Is.EqualTo(("https://warmroom.dev", 0)));
        a.SetNodesForTest("https://n2.warmroom.dev", new[] { "https://n1.warmroom.dev", "https://n2.warmroom.dev" });
        Assert.That(a.Round(true), Is.EqualTo(new[] { "https://n2.warmroom.dev", "https://warmroom.dev", "https://n1.warmroom.dev" }), "first where it is: it stays");
        Assert.That(a.Round(false), Is.EqualTo(new[] { "https://warmroom.dev", "https://n1.warmroom.dev", "https://n2.warmroom.dev" }), "after a failure, the one after it first");
        a.SetNodesForTest("https://n2.warmroom.dev", new[] { "https://n1.warmroom.dev", "https://n2.warmroom.dev" }, sentTo: new[] { "https://n1.warmroom.dev" });
        Assert.That(a.Round(false)[0], Is.EqualTo("https://n1.warmroom.dev"), "where it was sent first");
        Assert.That(a.Round(false)[0], Is.EqualTo("https://warmroom.dev"), "and only once");
        Assert.That(TestAgent.Create("https://a.example.org, https://b.example.org/", "s1", "tok", Lat, Lon).Addresses, Is.EqualTo(new[] { "https://a.example.org", "https://b.example.org" }));
        Assert.Throws<ArgumentException>(() => TestAgent.Create("https://warmroom.dev/agents", "s1", "tok", Lat, Lon));
    }

    [Test]
    public async Task AKeptListIsReadBackFiltered() {
        var file = Path.Combine(dir, "nodes", "n.json");
        File.WriteAllText(Path.Combine(dir, "garbage.json"), "{");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, """{"node":"n1","nodes":["https://n1.warmroom.dev","https://elsewhere.org",7,"http://n2.warmroom.dev","https://N3.warmroom.dev/"]}""");
        // an agent that cannot reach anything: it reads the list, and starts where the list says
        var b = TestAgent.Create("https://warmroom.dev", "s1", "tok", Lat, Lon);
        b.NodesFile = file;
        b.ConnectTimeout = TimeSpan.FromMilliseconds(1);
        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(300))) {
            await b.RunAsync(cts.Token);
        }

        Assert.That(b.Nodes, Is.EqualTo(new[] { "https://n1.warmroom.dev", "https://n3.warmroom.dev" }), "only what it takes; http where it was given https is not");
        Assert.That(b.Logged, Has.Some.Contains("https://n1.warmroom.dev"), "the first address tried is the list's first");
        // a file that cannot be read is no list
        var c = TestAgent.Create("https://warmroom.dev", "s1", "tok", Lat, Lon);
        c.NodesFile = Path.Combine(dir, "garbage.json");
        c.ConnectTimeout = TimeSpan.FromMilliseconds(1);
        using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200))) {
            await c.RunAsync(cts.Token);
        }

        Assert.That(c.Nodes, Is.Empty);
    }

    // ---- real servers on one store ----------------------------------------------------------------------

    [Test]
    public async Task AnAgentIsSentOnToldItsNodesAndGoesToTheNextWhenItsNodeFallsSilent() {
        var (bin, library, problem) = TelescopeServer.Locate();

        if (problem != null) {
            Assert.Ignore(problem);
        }

        if (!OperatingSystem.IsLinux()) {
            Assert.Ignore("a node is frozen with SIGSTOP");
        }

        var store = "sqlite:" + Path.Combine(dir, "shared.db");
        var ports = Enumerable.Range(0, 3).Select(_ => TelescopeServer.FreePort()).ToArray();
        var (A, B, C) = ($"http://127.0.0.1:{ports[0]}", $"http://127.0.0.1:{ports[1]}", $"http://127.0.0.1:{ports[2]}");
        var list = $"{A},{B}";
        using var a = new TelescopeServer(bin!, library!, store, ports[0]) { Settings = { ["TELESCOPE_NODE"] = "a", ["TELESCOPE_NODE_URLS"] = list } };
        await a.StartAsync();
        string siteId, token;

        using (var admin = await a.AdminClientAsync()) {
            siteId = "csnodes-" + Guid.NewGuid().ToString("N")[..8];
            await ServerFixture.PostAsync(admin, "/api/sites", new { id = siteId, name = "two nodes", from_assembly = "observatory", location = new { lat_deg = Lat, lon_deg = Lon } });
            token = (await ServerFixture.PostAsync(admin, $"/api/sites/{siteId}/agent-tokens", new { label = "nodes" }))["token"]!.GetValue<string>();
            // the agent's devices bound to the site's parts, so it is given commands
            var first = TestAgent.Create(A, siteId, token, Lat, Lon);
            using var firstCts = new CancellationTokenSource();
            var firstRunner = first.RunAsync(firstCts.Token);

            try {
                await first.BindAsync(http: admin);
            } finally {
                await Stop(first, firstCts, firstRunner);
            }
        }

        // (each node reads the sites when it starts: these two start once the site is there, and bound)
        using var b = new TelescopeServer(bin!, library!, store, ports[1]) { Settings = { ["TELESCOPE_NODE"] = "b", ["TELESCOPE_NODE_URLS"] = list } };
        using var c = new TelescopeServer(bin!, library!, store, ports[2]) { Settings = { ["TELESCOPE_NODE"] = "c", ["TELESCOPE_AGENTS_GO_TO"] = A } };
        await b.StartAsync();
        await c.StartAsync();
        var file = Path.Combine(dir, "nodes.json");

        // given only the node standing by: sent on to A, which gives it the list
        var agent = TestAgent.Create(C, siteId, token, Lat, Lon);
        agent.NodesFile = file;
        agent.StateInterval = TimeSpan.FromMilliseconds(500);
        using var runCts = new CancellationTokenSource();
        var runner = agent.RunAsync(runCts.Token);

        try {
            await agent.Ready.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.That((agent.Node, agent.BaseUrl, agent.Nodes), Is.EqualTo(("a", A, new List<string> { A, B })));
            Assert.That(agent.Logged, Has.Some.Contains($"{C}: sent on to {A}"));
            Assert.That(JsonNode.Parse(File.ReadAllText(file))!["nodes"]!.AsArray().Select(n => n!.GetValue<string>()), Is.EqualTo(new[] { A, B }));

            // A falls silent (frozen: its socket stays open, nothing comes): on B within seconds
            a.Freeze();
            var moving = Stopwatch.StartNew();
            await WaitUntil(() => agent.Node == "b" && agent.IsConnected, TimeSpan.FromSeconds(20), "the agent is on B");
            TestContext.Out.WriteLine($"moved to B {moving.Elapsed.TotalSeconds:0.0} s after A fell silent");
            Assert.That(moving.Elapsed, Is.LessThan(agent.SilenceTimeout + TimeSpan.FromSeconds(4)));
            Assert.That(agent.Logged, Has.Some.Contains("nothing from the service for").And.Some.Contains("taken as gone"));

            // and B serves it: a command through B is carried out
            using (var adminB = await b.AdminClientAsync()) {
                var cmd = await ServerFixture.PostAsync(adminB, $"/api/sites/{siteId}/commands", new { kind = "park" });
                var id = cmd["command_id"]!.GetValue<string>();
                JsonNode? done = null;
                await WaitUntil(async () => (done = await ServerFixture.GetAsync(adminB, $"/api/sites/{siteId}/commands/{id}"))["status"]!.GetValue<string>() is "done" or "rejected" or "unsupported", TimeSpan.FromSeconds(20), "the park is answered");
                Assert.That(done!["status"]!.GetValue<string>(), Is.EqualTo("done"), done.ToJsonString());
            }

            // A comes back: the agent stays where it is
            a.Thaw();
            await Task.Delay(3000);
            Assert.That((agent.Node, agent.BaseUrl, agent.IsConnected), Is.EqualTo(("b", B, true)));
        } finally {
            a.Thaw();
            await Stop(agent, runCts, runner);
        }

        // the node standing by is gone; an agent given only its address goes by the list it kept
        c.Kill();
        var again = TestAgent.Create(C, siteId, token, Lat, Lon);
        again.NodesFile = file;
        using var againCts = new CancellationTokenSource();
        var againRunner = again.RunAsync(againCts.Token);

        try {
            await again.Ready.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.That(again.Node, Is.AnyOf("a", "b"));
            Assert.That(again.BaseUrl, Is.AnyOf(A, B));
        } finally {
            await Stop(again, againCts, againRunner);
        }
    }

    [Test]
    public async Task ASlowHandlerIsNotTakenForASilentService() {
        ServerFixture.RequireServer();
        var siteId = "csslow-" + Guid.NewGuid().ToString("N")[..8];
        await ServerFixture.PostAsync("/api/sites", new { id = siteId, name = "slow", from_assembly = "observatory", location = new { lat_deg = Lat, lon_deg = Lon } });
        var token = (await ServerFixture.PostAsync($"/api/sites/{siteId}/agent-tokens", new { label = "slow" }))["token"]!.GetValue<string>();
        // the first manifest takes three times the silence to handle (binding hardware can take that long)
        var agent = new SlowAgent(ServerFixture.BaseUrl!, siteId, token) { SilenceTimeout = TimeSpan.FromSeconds(2), Slow = TimeSpan.FromSeconds(6) };
        using var cts = new CancellationTokenSource();
        var runner = agent.RunAsync(cts.Token);

        try {
            await agent.Ready.WaitAsync(TimeSpan.FromSeconds(20));
            await Task.Delay(1000);
            Assert.That(agent.IsConnected, Is.True);
            List<string> said;

            lock (agent.Said) {
                said = agent.Said.ToList();
            }

            Assert.That(said.Count(l => l.Contains("connected to")), Is.EqualTo(1), string.Join("\n", said));
            Assert.That(said, Has.None.Contains("taken as gone"));
        } finally {
            cts.Cancel();
            await runner.WaitAsync(TimeSpan.FromSeconds(20));
            await ServerFixture.DeleteAsync($"/api/sites/{siteId}");
        }
    }

    private sealed class SlowAgent : SiteAgent {
        private int manifests;

        public SlowAgent(string baseUrl, string siteId, string token) : base(baseUrl, siteId, token) {
        }

        public TimeSpan Slow { get; init; }

        public List<string> Said { get; } = new();

        protected override async Task OnManifestAsync(Protocol.Manifest manifest, CancellationToken cancellationToken) {
            if (Interlocked.Increment(ref manifests) == 1) {
                await Task.Delay(Slow, cancellationToken);
            }
        }

        protected override Task RunTaskAsync(TaskHandle handle) => throw new NotSupportedException();

        protected override void Log(Level level, string message, Exception? exception = null) {
            lock (Said) Said.Add(message);
        }
    }

    private static async Task Stop(SiteAgent agent, CancellationTokenSource cts, Task runner) {
        agent.Stop();
        cts.Cancel();

        try {
            await runner.WaitAsync(TimeSpan.FromSeconds(20));
        } catch (Exception) {
        }
    }

    private static Task WaitUntil(Func<bool> condition, TimeSpan timeout, string what) => WaitUntil(() => Task.FromResult(condition()), timeout, what);

    private static async Task WaitUntil(Func<Task<bool>> condition, TimeSpan timeout, string what) {
        var deadline = DateTime.UtcNow + timeout;

        while (!await condition()) {
            if (DateTime.UtcNow > deadline) {
                Assert.Fail($"timed out after {timeout.TotalSeconds:0}s waiting until {what}");
            }

            await Task.Delay(100);
        }
    }
}
