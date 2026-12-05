using System.Net.Http.Json;
using System.Text.Json.Nodes;
using NUnit.Framework;
using ObsServices.Core.Agent;
using ObsServices.Core.Logging;
using ObsServices.Core.Protocol;

namespace ObsServices.Core.Tests;

/// <summary>Logs against the real service: hello lists the capability, batches land, the website can ask for more.</summary>
public class LogShippingTests {
    private const double Lat = 34.0;
    private const double Lon = -118.0;

    [Test]
    public async Task LinesReachTheServiceAndAVerbosityRequestIsHonoured() {
        ServerFixture.RequireServer();
        var siteId = "cslog-" + Guid.NewGuid().ToString("N")[..8];
        await ServerFixture.PostAsync("/api/sites", new { id = siteId, name = "logs", from_assembly = "observatory", location = new { lat_deg = Lat, lon_deg = Lon } });
        var dir = Path.Combine(Path.GetTempPath(), "obs-logship-" + Guid.NewGuid().ToString("N")[..8]);

        try {
            var token = (await ServerFixture.PostAsync($"/api/sites/{siteId}/agent-tokens", new { label = "logs" }))["token"]!.GetValue<string>();

            // a run that died before this one, with debug lines in its last minutes
            using (var dead = new LogSpool(dir, run: "dead-run")) {
                dead.SetLevel("nina", LogLevel.Info);
                dead.Write(LogLevel.Debug, "nina.camera", "the detail before the end");
                dead.Write(LogLevel.Info, "nina", "the last line of the dead run");
            }

            using var spool = new LogSpool(dir);
            spool.SetLevel("nina", LogLevel.Info);
            spool.SetLevel("plugin", LogLevel.Info);
            var agent = TestAgent.Create(ServerFixture.BaseUrl!, siteId, token, Lat, Lon, new ObservatoryAgentOptions { TelemetryOnly = true });
            agent.Logs = spool;
            agent.StateInterval = TimeSpan.FromMilliseconds(500);
            using var runCts = new CancellationTokenSource();
            var runner = agent.RunAsync(runCts.Token);

            try {
                await agent.Ready.WaitAsync(TimeSpan.FromSeconds(10));
                await agent.BindAsync();
                agent.LogShipper!.Interval = TimeSpan.FromMilliseconds(300);

                spool.Write(LogLevel.Info, "nina.sequence", "exposing M 34", task: "not-a-task");
                spool.Write(LogLevel.Debug, "nina.sequence", "unasked detail");
                spool.Write(LogLevel.Warn, "plugin.frames", "an upload stalled");
                spool.Write(LogLevel.Info, "Nina.Odd Source!", "cleaned");

                async Task<List<JsonNode>> Rows(string query = "") {
                    var page = await ServerFixture.GetAsync($"/api/sites/{siteId}/logs?fold=0&limit=200{query}");
                    return page["rows"]!.AsArray().Select(r => r!).ToList();
                }

                await WaitUntil(async () => (await Rows()).Any(r => r["msg"]!.GetValue<string>() == "cleaned"), TimeSpan.FromSeconds(15), "the batch to land");
                var rows = await Rows();
                var msgs = rows.Select(r => r["msg"]!.GetValue<string>()).ToList();
                Assert.That(msgs, Does.Contain("exposing M 34").And.Contain("an upload stalled").And.Contain("the last line of the dead run").And.Contain("the detail before the end"), "this run, the dead run, and the dead run's detail");
                Assert.That(msgs, Does.Not.Contain("unasked detail"), "under the floor: not sent");
                Assert.That(msgs, Has.Some.StartsWith("agent socket: connected"), "the agent's own lines go through the base Log");
                var odd = rows.Single(r => r["msg"]!.GetValue<string>() == "cleaned");
                Assert.That(odd["source"]!.GetValue<string>(), Is.EqualTo("nina.odd-source-"));
                var stalled = rows.Single(r => r["msg"]!.GetValue<string>() == "an upload stalled");
                Assert.That(stalled["level"]!.GetValue<string>(), Is.EqualTo("warn"));
                Assert.That((await Rows("&source=nina.camera")).Select(r => r["msg"]!.GetValue<string>()), Is.EqualTo(new[] { "the detail before the end" }), "filtered by source on the service");

                var hist = await ServerFixture.GetAsync($"/api/sites/{siteId}/logs/hist?step=60");
                Assert.That(hist["levels"]!["nina"]!.GetValue<string>(), Is.EqualTo("info"), "what the source sends unasked, as declared in meta");
                Assert.That(agent.LogShipper.Sent, Is.GreaterThanOrEqualTo(5));
                Assert.That(agent.LogShipper.LastError, Is.Null);
                Assert.That(Directory.GetFiles(dir, "dead-run*"), Is.Empty, "the dead run and its detail are shipped and gone");

                // the website asks for more of nina for a while: the agent lists `logs`, so the service passes it on
                var boost = await ServerFixture.PostAsync($"/api/sites/{siteId}/logs/level", new { source = "nina", level = "trace", minutes = 5 });
                Assert.That(boost["level"]!.GetValue<string>(), Is.EqualTo("trace"));
                await WaitUntil(() => Task.FromResult(spool.FloorFor("nina.sequence") == LogLevel.Trace), TimeSpan.FromSeconds(5), "the boost to arrive");
                spool.Write(LogLevel.Debug, "nina.sequence", "asked-for detail");
                spool.Write(LogLevel.Debug, "plugin.frames", "not asked for");
                await WaitUntil(async () => (await Rows()).Any(r => r["msg"]!.GetValue<string>() == "asked-for detail"), TimeSpan.FromSeconds(15), "the boosted line to land");
                Assert.That((await Rows()).Select(r => r["msg"]!.GetValue<string>()), Does.Not.Contain("not asked for"));
                Assert.That((await ServerFixture.GetAsync($"/api/sites/{siteId}/logs/hist?step=60"))["levels"]!["nina"]!.GetValue<string>(), Is.EqualTo("trace"), "the boost shows as what nina sends now");
                Assert.That(agent.Logged, Has.Some.Contains("asks for `nina` down to trace"));
            } finally {
                runCts.Cancel();

                try {
                    await runner;
                } catch (OperationCanceledException) {
                }
            }
        } finally {
            await ServerFixture.DeleteAsync($"/api/sites/{siteId}");

            try {
                Directory.Delete(dir, true);
            } catch (IOException) {
            }
        }
    }

    [Test]
    public async Task WithoutTheCapabilityTheServiceRefusesToAsk() {
        ServerFixture.RequireServer();
        var siteId = "csnolog-" + Guid.NewGuid().ToString("N")[..8];
        await ServerFixture.PostAsync("/api/sites", new { id = siteId, name = "no logs", from_assembly = "observatory", location = new { lat_deg = Lat, lon_deg = Lon } });

        try {
            var token = (await ServerFixture.PostAsync($"/api/sites/{siteId}/agent-tokens", new { label = "nologs" }))["token"]!.GetValue<string>();
            var agent = TestAgent.Create(ServerFixture.BaseUrl!, siteId, token, Lat, Lon, new ObservatoryAgentOptions { TelemetryOnly = true });
            using var runCts = new CancellationTokenSource();
            var runner = agent.RunAsync(runCts.Token);

            try {
                await agent.Ready.WaitAsync(TimeSpan.FromSeconds(10));
                await agent.BindAsync();
                var response = await ServerFixture.Admin.PostAsJsonAsync($"/api/sites/{siteId}/logs/level", new { source = "nina", level = "debug", minutes = 1 });
                Assert.That((int)response.StatusCode, Is.EqualTo(409));
                Assert.That(await response.Content.ReadAsStringAsync(), Does.Contain("does not ship logs"));
            } finally {
                runCts.Cancel();

                try {
                    await runner;
                } catch (OperationCanceledException) {
                }
            }
        } finally {
            await ServerFixture.DeleteAsync($"/api/sites/{siteId}");
        }
    }

    private static async Task WaitUntil(Func<Task<bool>> condition, TimeSpan timeout, string what) {
        var deadline = DateTime.UtcNow + timeout;

        while (DateTime.UtcNow < deadline) {
            if (await condition()) {
                return;
            }

            await Task.Delay(100);
        }

        Assert.Fail($"timed out waiting for {what}");
    }
}
