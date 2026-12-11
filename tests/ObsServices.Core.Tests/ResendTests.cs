using System.Text.Json.Nodes;
using NUnit.Framework;
using ObsServices.Core.Agent;
using ObsServices.Core.Protocol;

namespace ObsServices.Core.Tests;

/// <summary>
/// Protocol v13 against the service: a hand-over, a cancel, a command and a set whose first copy is lost on the way
/// are sent again until the agent answers, and each is carried out once. The same ground as telescope_control's
/// <c>test_agent.py::test_a_lost_hand_over_and_a_lost_cancel_are_sent_again</c>.
/// </summary>
[NonParallelizable]
public class ResendTests {
    private const double Lat = 37.8044;
    private const double Lon = -122.2712;

    [OneTimeSetUp]
    public void RequireServer() => ServerFixture.RequireServer();

    private static async Task<JsonNode> Until(Func<Task<JsonNode>> read, Func<JsonNode, bool> done, TimeSpan timeout) {
        var deadline = DateTime.UtcNow + timeout;

        while (true) {
            var value = await read();

            if (done(value) || DateTime.UtcNow > deadline) {
                return value;
            }

            await Task.Delay(150);
        }
    }

    private static string TaskStatus(JsonNode state, string taskId) =>
        state["tasks"]!.AsArray().FirstOrDefault(t => t!["task"]!["id"]!.GetValue<string>() == taskId)?["status"]?.GetValue<string>() ?? "unknown";

    private static bool Over(string status) => status is "completed" or "failed" or "cancelled" or "skipped";

    [Test]
    public async Task WhatIsLostOnTheWayIsSentAgainAndCarriedOutOnce() {
        var siteId = "csresend-" + Guid.NewGuid().ToString("N")[..8];
        await ServerFixture.PostAsync("/api/sites", new { id = siteId, name = "lossy link", from_assembly = "observatory", location = new { lat_deg = Lat, lon_deg = Lon } });

        try {
            var token = (await ServerFixture.PostAsync($"/api/sites/{siteId}/agent-tokens", new { label = "lossy" }))["token"]!.GetValue<string>();
            var agent = TestAgent.Create(ServerFixture.BaseUrl!, siteId, token, Lat, Lon);
            agent.StateInterval = TimeSpan.FromMilliseconds(200);

            // the first copy of every hand-over, cancel and command is lost
            var seen = new HashSet<string>();
            var dropped = new List<string>();
            agent.DropForTest = m => {
                var key = m switch {
                    TaskAssign a => "task_assign " + a.Task.Id,
                    TaskCancel c => "task_cancel " + c.TaskId,
                    Command c => "command " + c.Id,
                    _ => null,
                };

                lock (seen) {
                    if (key == null || !seen.Add(key)) {
                        return false;
                    }

                    dropped.Add(key);
                    return true;
                }
            };

            using var runCts = new CancellationTokenSource();
            var runner = agent.RunAsync(runCts.Token);

            try {
                await agent.Ready.WaitAsync(TimeSpan.FromSeconds(10));
                await agent.BindAsync();
                var mount = agent.Binding.MountEntity!;

                // a command: sent again, carried out once, and its record says so
                var park = await ServerFixture.PostAsync($"/api/sites/{siteId}/commands", new { kind = "park" });
                var parkId = park["command_id"]!.GetValue<string>();
                var parked = await Until(() => ServerFixture.GetAsync($"/api/sites/{siteId}/commands/{parkId}"), r => r["status"]!.GetValue<string>() is not ("pending" or "accepted"), TimeSpan.FromSeconds(20));
                Assert.That(parked["status"]!.GetValue<string>(), Is.EqualTo("done"), parked.ToJsonString());
                Assert.That(dropped, Does.Contain("command " + parkId), "its first copy was lost, and it came again");
                Assert.That(agent.Mount.Calls.Count(c => c == "park"), Is.EqualTo(1));

                // unpark, then a set the same way
                var unpark = await ServerFixture.PostAsync($"/api/sites/{siteId}/commands", new { kind = "unpark" });
                var unparkId = unpark["command_id"]!.GetValue<string>();
                await Until(() => ServerFixture.GetAsync($"/api/sites/{siteId}/commands/{unparkId}"), r => r["status"]!.GetValue<string>() == "done", TimeSpan.FromSeconds(20));
                var set = await ServerFixture.PostAsync($"/api/sites/{siteId}/set", new { entity = mount, values = new { ra_deg = 37.95, dec_deg = 80.0 } });
                var setId = set["id"]!.GetValue<string>();
                var setDone = await Until(() => ServerFixture.GetAsync($"/api/sites/{siteId}/set/{setId}"), r => r["status"]!.GetValue<string>() is not ("pending" or "accepted"), TimeSpan.FromSeconds(20));
                Assert.That(setDone["status"]!.GetValue<string>(), Is.EqualTo("done"), setDone.ToJsonString());
                Assert.That(agent.Mount.Calls.Count(c => c.StartsWith("slew 37.95 80")), Is.EqualTo(1), string.Join(", ", agent.Mount.Calls));

                // a task whose first hand-over is lost
                var rec = await ServerFixture.PostAsync($"/api/sites/{siteId}/tasks", new { name = "Polaris", instrument = mount, target = new { name = "Polaris", ra_deg = 37.95, dec_deg = 89.26 }, sequence = new[] { new { filter = "L", seconds = 1, count = 1 } } });
                var taskId = rec["task"]!["id"]!.GetValue<string>();
                var state = await Until(() => ServerFixture.GetAsync($"/api/sites/{siteId}/state"), s => Over(TaskStatus(s, taskId)), TimeSpan.FromSeconds(40));
                Assert.That(TaskStatus(state, taskId), Is.EqualTo("completed"));
                Assert.That(dropped, Does.Contain("task_assign " + taskId), "its first hand-over was lost, and it came again");
                Assert.That(agent.Camera.Exposures.Count, Is.EqualTo(1), "run once");

                // a long one, whose first cancel is lost
                rec = await ServerFixture.PostAsync($"/api/sites/{siteId}/tasks", new { name = "Polaris again", instrument = mount, target = new { name = "Polaris", ra_deg = 37.95, dec_deg = 89.26 }, sequence = new[] { new { filter = "L", seconds = 600, count = 10 } } });
                var longId = rec["task"]!["id"]!.GetValue<string>();
                await Until(() => ServerFixture.GetAsync($"/api/sites/{siteId}/state"), s => TaskStatus(s, longId) == "running", TimeSpan.FromSeconds(30));
                await ServerFixture.DeleteAsync($"/api/sites/{siteId}/tasks/{longId}");
                state = await Until(() => ServerFixture.GetAsync($"/api/sites/{siteId}/state"), s => Over(TaskStatus(s, longId)), TimeSpan.FromSeconds(30));
                Assert.That(TaskStatus(state, longId), Is.EqualTo("cancelled"));
                Assert.That(dropped, Does.Contain("task_cancel " + longId), "its first cancel was lost, and it came again");
                Assert.That(agent.FinishedTask(longId)?.Status, Is.EqualTo(ObservationStatus.Cancelled), "and the journal keeps how it ended");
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
}
