using System.Text.Json.Nodes;
using NUnit.Framework;
using ObsServices.Core.Agent;
using ObsServices.Core.Protocol;

namespace ObsServices.Core.Tests;

/// <summary>
/// The hand-off mode behind the "Run next observation" sequencer instruction: the agent accepts and queues tasks but a
/// host claims and runs them, judging each at the moment it starts and reporting through the same handle.
/// </summary>
public class ExternalRunnerTests {
    private const double Lat = 34.0;
    private const double Lon = -118.0;

    [Test]
    public async Task AHostClaimsRunsAndFinishesTasksTheAgentHandsOff() {
        var siteId = "csext-" + Guid.NewGuid().ToString("N")[..8];
        await ServerFixture.PostAsync("/api/sites", new { id = siteId, name = "external runner", from_assembly = "observatory", location = new { lat_deg = Lat, lon_deg = Lon } });

        try {
            var manifest = await ServerFixture.GetAsync($"/api/sites/{siteId}/entities");
            var mount = manifest["instruments"]![0]!["id"]!.GetValue<string>();
            var token = (await ServerFixture.PostAsync($"/api/sites/{siteId}/agent-tokens", new { label = "ext" }))["token"]!.GetValue<string>();
            var agent = TestAgent.Create(ServerFixture.BaseUrl!, siteId, token, Lat, Lon);
            agent.StateInterval = TimeSpan.FromMilliseconds(200);
            agent.Runner = TaskRunner.External;
            using var runCts = new CancellationTokenSource();
            var runner = agent.RunAsync(runCts.Token);

            try {
                await agent.Ready.WaitAsync(TimeSpan.FromSeconds(10));
                await agent.BindAsync();
                var target = new { name = "Polaris", ra_deg = 37.95, dec_deg = 89.26 };

                async Task<string> Post(string name, object? constraints = null) {
                    var record = await ServerFixture.PostAsync($"/api/sites/{siteId}/tasks", new { name, instrument = mount, target, sequence = new[] { new { filter = "Ha", seconds = 2, count = 2 } }, constraints = constraints ?? new { } });
                    return record["task"]!["id"]!.GetValue<string>();
                }

                // the task is accepted and queued, and stays there: nobody has claimed it
                var id = await Post("handed off");
                await WaitUntil(() => agent.QueuedTasks.Contains(id), TimeSpan.FromSeconds(5), "queued");
                await Task.Delay(700);
                Assert.That(agent.RunningTasks, Is.Empty, "the agent does not start it");
                Assert.That(agent.Camera.Exposures, Is.Empty);
                var state = await ServerFixture.GetAsync($"/api/sites/{siteId}/state");
                Assert.That(Status(state, id), Is.Not.EqualTo("running"));

                // the host claims it, sees the plan, begins, "runs" it, ends it
                var handle = await agent.ClaimNextTaskAsync(TimeSpan.FromSeconds(5));
                Assert.That(handle, Is.Not.Null);
                Assert.That(handle!.Task.Id, Is.EqualTo(id));
                Assert.That(agent.RunningTasks, Is.EqualTo(new[] { id }));
                Assert.That(agent.QueuedTasks, Is.Empty);
                var plan = agent.PlanTask(handle);
                Assert.That(plan.NeedsSlew, Is.True, "the mount is parked");
                Assert.That(plan.Exposures.Select(e => (e.Index, e.Seconds, e.Filter)), Is.EqualTo(new[] { (0, 2.0, "Ha"), (1, 2.0, "Ha") }));
                Assert.That((plan.TargetName, plan.Attempt, plan.TotalFrames, plan.FramesHeld), Is.EqualTo(("Polaris", 0, 2, 0)));

                Assert.That(await agent.BeginClaimedAsync(handle), Is.True);
                await WaitForState(siteId, s => Status(s, id) == "running", TimeSpan.FromSeconds(5));
                await handle.FramesAsync(2, 2);
                await agent.EndClaimedAsync(handle, ObservationStatus.Completed, "done");
                var done = await WaitForTask(siteId, id, TimeSpan.FromSeconds(10));
                Assert.That(done["status"]!.GetValue<string>(), Is.EqualTo("completed"));
                Assert.That(agent.Camera.Exposures, Is.Empty, "the host took the frames, not the agent");
                Assert.That(agent.FinishedTask(id)?.Status, Is.EqualTo(ObservationStatus.Completed));

                // a claimed task is still judged when it begins: a closed window is skipped, not run
                var now = agent.Now();
                var late = await Post("late", new { earliest = now - 7200, latest = now - 60 });
                var lateHandle = await agent.ClaimNextTaskAsync(TimeSpan.FromSeconds(5));
                Assert.That(lateHandle?.Task.Id, Is.EqualTo(late));
                Assert.That(await agent.BeginClaimedAsync(lateHandle!), Is.False);
                var skipped = await WaitForTask(siteId, late, TimeSpan.FromSeconds(10));
                Assert.That((skipped["status"]!.GetValue<string>(), skipped["message"]!.GetValue<string>()), Is.EqualTo(("skipped", "its window had closed")));
                Assert.That(agent.RunningTasks, Is.Empty);

                // nothing queued: the claim waits its time and comes back empty
                var sw = System.Diagnostics.Stopwatch.StartNew();
                Assert.That(await agent.ClaimNextTaskAsync(TimeSpan.FromMilliseconds(600)), Is.Null);
                Assert.That(sw.Elapsed, Is.GreaterThan(TimeSpan.FromMilliseconds(500)));

                // a host that has to give up (its sequence was stopped) reports the task cancelled, not failed
                var dropped = await Post("dropped");
                var droppedHandle = (await agent.ClaimNextTaskAsync(TimeSpan.FromSeconds(5)))!;
                Assert.That(await agent.BeginClaimedAsync(droppedHandle), Is.True);
                var (status, message) = agent.OutcomeOf(droppedHandle, new OperationCanceledException());
                Assert.That((status, message), Is.EqualTo((ObservationStatus.Cancelled, "cancelled by the host")));
                await agent.EndClaimedAsync(droppedHandle, status, message);
                Assert.That((await WaitForTask(siteId, dropped, TimeSpan.FromSeconds(10)))["status"]!.GetValue<string>(), Is.EqualTo("cancelled"));

                // handing back to the agent starts what waits
                var back = await Post("back to the agent");
                await WaitUntil(() => agent.QueuedTasks.Contains(back), TimeSpan.FromSeconds(5), "queued");
                agent.Runner = TaskRunner.Agent;
                var ran = await WaitForTask(siteId, back, TimeSpan.FromSeconds(30));
                Assert.That(ran["status"]!.GetValue<string>(), Is.EqualTo("completed"), ran.ToJsonString());
                Assert.That(agent.Camera.Exposures.Select(e => e.TaskId), Is.EqualTo(new[] { back, back }));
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

    private static async Task WaitUntil(Func<bool> ready, TimeSpan timeout, string what) {
        var deadline = DateTime.UtcNow + timeout;

        while (!ready() && DateTime.UtcNow < deadline) {
            await Task.Delay(50);
        }

        Assert.That(ready(), Is.True, $"not {what} within {timeout.TotalSeconds}s");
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

        Assert.That(ready(state), Is.True, $"state did not reach the expected shape within {timeout.TotalSeconds}s");
        return state;
    }

    private static async Task<JsonNode> WaitForTask(string siteId, string taskId, TimeSpan timeout) {
        var state = await WaitForState(siteId, s => Status(s, taskId) is "completed" or "failed" or "cancelled" or "skipped", timeout);
        return state["tasks"]!.AsArray().First(t => t!["task"]!["id"]!.GetValue<string>() == taskId)!;
    }
}
