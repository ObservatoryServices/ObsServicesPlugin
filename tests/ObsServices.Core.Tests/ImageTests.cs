using System.Net.Http.Json;
using System.Text.Json.Nodes;
using NUnit.Framework;
using ObsServices.Core;
using ObsServices.Core.Agent;
using ObsServices.Core.Imaging;
using ObsServices.Core.Protocol;
using ObsServices.Core.Tests.Fakes;

namespace ObsServices.Core.Tests;

/// <summary>
/// Frames end to end against the live service (protocol v6): a task's exposures are announced, granted,
/// uploaded in chunks, verified by the service, released, and dropped from the spool; the record, preview
/// and bytes read back through the API; the <c>uploader</c> component reports the spool; a frame left in
/// the spool is picked up by the next agent through the inventory.
/// </summary>
[NonParallelizable]
public class ImageTests {
    private const double Lat = 37.8044;
    private const double Lon = -122.2712;
    private string spoolDir = string.Empty;

    [SetUp]
    public void SetUp() {
        ServerFixture.RequireServer();
        spoolDir = Path.Combine(Path.GetTempPath(), "obsservices-spool-" + Guid.NewGuid().ToString("N"));
    }

    [TearDown]
    public void TearDown() {
        foreach (var d in new[] { spoolDir, spoolDir + "-pointing" }) {
            if (Directory.Exists(d)) {
                Directory.Delete(d, recursive: true);
            }
        }
    }

    /// <summary>The observatory assembly (or another from the library) plus an <c>uploader</c> instance.</summary>
    private static async Task<string> CreateSiteWithUploader(string prefix, string assemblyFile = "observatory.json") {
        var library = Path.Combine(TelescopeServer.Locate().Library!, "assemblies", assemblyFile);
        var assembly = JsonNode.Parse(await File.ReadAllTextAsync(library))!.AsObject();
        assembly["instances"]!["spool"] = new JsonObject { ["component"] = "uploader" };
        var siteId = prefix + Guid.NewGuid().ToString("N")[..8];
        await ServerFixture.PostAsync("/api/sites", new JsonObject {
            ["id"] = siteId,
            ["name"] = "image site",
            ["assembly"] = assembly,
            ["location"] = new JsonObject { ["lat_deg"] = Lat, ["lon_deg"] = Lon },
        });
        return siteId;
    }

    /// <summary>
    /// v9: the agent declares the camera's modes, the service holds requests to them, a task asking 2×2 and a part
    /// is read out that way, and the frame it produces fills its slot (a frame binned otherwise would be refused).
    /// </summary>
    [Test]
    public async Task ABinnedPartOfTheSensorIsDeclaredAskedAndFilled() {
        // an assembly whose imaging train ends on a camera: the instrument carries the modes the camera declares
        var siteId = await CreateSiteWithUploader("csbin-", "edgehd_imaging.json");

        try {
            var manifest = await ServerFixture.GetAsync($"/api/sites/{siteId}/entities");
            var mount = manifest["instruments"]![0]!["id"]!.GetValue<string>();
            var token = (await ServerFixture.PostAsync($"/api/sites/{siteId}/agent-tokens", new { label = "bin" }))["token"]!.GetValue<string>();
            var agent = TestAgent.Create(ServerFixture.BaseUrl!, siteId, token, Lat, Lon, spoolDir: spoolDir);
            agent.StateInterval = TimeSpan.FromMilliseconds(200);
            agent.Camera.Width = 96;
            agent.Camera.Height = 64;
            agent.Camera.BinningModes = new() { (1, 1), (2, 2), (2, 1) };
            using var runCts = new CancellationTokenSource();
            var runner = agent.RunAsync(runCts.Token);

            try {
                await agent.Ready.WaitAsync(TimeSpan.FromSeconds(10));
                await agent.BindAsync();
                var cam = agent.CameraEntity!;

                // the declaration reached the instrument: the square modes, and that a part may be asked
                var site = await WaitFor(async () => {
                    var s = await ServerFixture.GetAsync($"/api/sites/{siteId}");
                    return s["instruments"]?[0]?["binnings"]?.AsArray().Count == 2 ? s : null;
                }, TimeSpan.FromSeconds(10), "the camera's modes on the instrument");
                Assert.That(site["instruments"]![0]!["binnings"]!.AsArray().Select(b => b!.GetValue<int>()), Is.EqualTo(new[] { 1, 2 }), "the camera's own square modes, not the library's four");
                Assert.That(site["instruments"]![0]!["roi"]!.GetValue<bool>(), Is.True);
                Assert.That(agent.Binding.CameraEntity, Is.EqualTo(cam), "the camera is the train's own entity");

                // a mode the camera lacks is refused at the door
                var refused = await ServerFixture.Admin.PostAsJsonAsync($"/api/sites/{siteId}/tasks", new { name = "no", instrument = mount, target = new { name = "Vega", ra_deg = 279.23, dec_deg = 38.78 }, sequence = new[] { new { filter = "L", seconds = 5, binning = 4 } } });
                Assert.That((int)refused.StatusCode, Is.EqualTo(400), await refused.Content.ReadAsStringAsync());
                Assert.That(await refused.Content.ReadAsStringAsync(), Does.Contain("4×4"));

                // a task at 2×2 on a part of the sensor
                var record = await ServerFixture.PostAsync($"/api/sites/{siteId}/tasks", new {
                    name = "Vega binned",
                    instrument = mount,
                    target = new { name = "Vega", ra_deg = 279.23, dec_deg = 38.78 },
                    sequence = new[] { new { filter = "L", seconds = 5, count = 1, binning = 2, roi = new { x = 8, y = 8, width = 48, height = 32 } } },
                });
                var taskId = record["task"]!["id"]!.GetValue<string>();
                var done = await WaitForTask(siteId, taskId, TimeSpan.FromSeconds(30));
                Assert.That(done["status"]!.GetValue<string>(), Is.EqualTo("completed"), done.ToJsonString());
                var exposure = agent.Camera.Exposures.Single();
                Assert.That((exposure.Binning, exposure.Roi), Is.EqualTo(((int?)2, (Roi?)new Roi(8, 8, 48, 32))), "the camera was asked what the task asked");

                var images = await WaitFor(async () => {
                    var list = (await ServerFixture.GetAsync($"/api/sites/{siteId}/images")).AsArray();
                    return list.Count == 1 && list.All(r => Received(r!)) ? list : null;
                }, TimeSpan.FromSeconds(20), "the frame received by the service");
                var frame = images[0]!;
                Assert.That((frame["width"]!.GetValue<int>(), frame["height"]!.GetValue<int>()), Is.EqualTo((24, 16)), "the part, binned");
                Assert.That(frame["binning"]!.GetValue<int>(), Is.EqualTo(2));
                Assert.That(frame["task_id"]!.GetValue<string>(), Is.EqualTo(taskId), "the frame fills its slot: the binning it says matches what was asked");

                // the camera's channels say what it is set to
                var state = await WaitForState(siteId, s => s["latest"]![Channels.Channel(cam, Channels.CameraBinning)]?.GetValue<string>() == "2x2", TimeSpan.FromSeconds(5));
                Assert.That(state["latest"]![Channels.Channel(cam, Channels.CameraRoi)]!.GetValue<string>(), Is.EqualTo("8,8,48,32"));
            } finally {
                runCts.Cancel();
                try { await runner; } catch (OperationCanceledException) { }
            }
        } finally {
            await ServerFixture.DeleteAsync($"/api/sites/{siteId}");
        }
    }

    /// <summary>The cooler is set from the service beside whatever the camera is doing: a running task is not in the way and is not touched.</summary>
    [Test]
    public async Task ACoolerIsSetBesideARunningTask() {
        var siteId = await CreateSiteWithUploader("cscool-", "edgehd_imaging.json");

        try {
            var manifest = await ServerFixture.GetAsync($"/api/sites/{siteId}/entities");
            var mount = manifest["instruments"]![0]!["id"]!.GetValue<string>();
            var token = (await ServerFixture.PostAsync($"/api/sites/{siteId}/agent-tokens", new { label = "cool" }))["token"]!.GetValue<string>();
            var agent = TestAgent.Create(ServerFixture.BaseUrl!, siteId, token, Lat, Lon, spoolDir: spoolDir);
            agent.StateInterval = TimeSpan.FromMilliseconds(200);
            using var runCts = new CancellationTokenSource();
            var runner = agent.RunAsync(runCts.Token);

            async Task<JsonNode> Set(object values) {
                var set = await ServerFixture.PostAsync($"/api/sites/{siteId}/set", new { entity = agent.CameraEntity, values });
                return await WaitFor(async () => {
                    var r = await ServerFixture.GetAsync($"/api/sites/{siteId}/set/{set["id"]!.GetValue<string>()}");
                    return r["status"]!.GetValue<string>() is "pending" or "accepted" ? null : r;
                }, TimeSpan.FromSeconds(10), "the set's end");
            }

            try {
                await agent.Ready.WaitAsync(TimeSpan.FromSeconds(10));
                await agent.BindAsync();
                var cam = agent.CameraEntity!;

                // the cooler is reported, and the declaration says it can be set
                var state = await WaitForState(siteId, s => s["latest"]![Channels.Channel(cam, Channels.CameraCooler)]?.GetValue<string>() == "on", TimeSpan.FromSeconds(5));
                Assert.That(state["latest"]![Channels.Channel(cam, Channels.CameraCoolerSetpointC)]!.GetValue<double>(), Is.EqualTo(-10.0));
                var entity = (await ServerFixture.GetAsync($"/api/sites/{siteId}/entities"))["entities"]!.AsArray().First(e => e!["id"]!.GetValue<string>() == cam)!;
                Assert.That(entity["properties"]!.AsArray().Where(p => p!["writable"]?.GetValue<bool>() == true).Select(p => p!["name"]!.GetValue<string>()), Is.EquivalentTo(new[] { Channels.CameraCooler, Channels.CameraCoolerSetpointC }));

                // a long task is running on the instrument; aimed at the meridian near the zenith, whatever the time of day, so the
                // slew from where the mount starts (hour angle 0, declination 0) is ten seconds at the fake's 4°/s
                agent.Clock.TimeScale = 1.0;
                var record = await ServerFixture.PostAsync($"/api/sites/{siteId}/tasks", new {
                    name = "Meridian long",
                    instrument = mount,
                    target = new { name = "Meridian", ra_deg = Math.Round(ObsServices.Core.Astro.LstDeg(Timestamp.Now(), Lon), 3), dec_deg = Lat },
                    sequence = new[] { new { filter = "L", seconds = 600, count = 1 } },
                });
                var taskId = record["task"]!["id"]!.GetValue<string>();
                await WaitForState(siteId, s => s["tasks"]!.AsArray().Any(t => t!["task"]!["id"]!.GetValue<string>() == taskId && t["status"]!.GetValue<string>() == "running") && agent.Camera.Read().Activity == ObsServices.Core.Devices.CameraActivity.Exposing, TimeSpan.FromSeconds(20));

                // the cooler is set all the same: not busy, and the task goes on
                var held = await Set(new { cooler_setpoint_c = -20.0 });
                Assert.That(held["status"]!.GetValue<string>(), Is.EqualTo("done"), held.ToJsonString());
                Assert.That(held["observed"]![Channels.CameraCoolerSetpointC]!.GetValue<double>(), Is.EqualTo(-20.0));
                var warming = await Set(new { cooler = "warming" });
                Assert.That((warming["status"]!.GetValue<string>(), warming["observed"]![Channels.CameraCooler]!.GetValue<string>()), Is.EqualTo(("done", "warming")), warming.ToJsonString());
                state = await WaitForState(siteId, s => s["latest"]![Channels.Channel(cam, Channels.CameraCooler)]?.GetValue<string>() == "warming", TimeSpan.FromSeconds(5));
                Assert.That(state["latest"]![Channels.Channel(cam, Channels.CameraCoolerSetpointC)]!.GetValue<double>(), Is.EqualTo(-20.0));
                Assert.That(state["tasks"]!.AsArray().Single(t => t!["task"]!["id"]!.GetValue<string>() == taskId)!["status"]!.GetValue<string>(), Is.EqualTo("running"), "the task was not cancelled for it");
                Assert.That(agent.Camera.Read().Activity, Is.EqualTo(ObsServices.Core.Devices.CameraActivity.Exposing));

                // the warm-up ends: off, by itself
                agent.Camera.FinishWarming();
                await WaitForState(siteId, s => s["latest"]![Channels.Channel(cam, Channels.CameraCooler)]?.GetValue<string>() == "off", TimeSpan.FromSeconds(5));

                // a setpoint outside what the sensor is safe in never reaches the agent
                agent.Camera.CoolerCalls.Clear();
                var hot = await ServerFixture.Admin.PostAsJsonAsync($"/api/sites/{siteId}/set", new { entity = cam, values = new { cooler_setpoint_c = -80.0 } });
                var hotText = await hot.Content.ReadAsStringAsync();
                Assert.That(!hot.IsSuccessStatusCode || JsonNode.Parse(hotText)!["status"]!.GetValue<string>() == "rejected", Is.True, hotText);
                Assert.That(agent.Camera.CoolerCalls, Is.Empty);

                // what the sensor measures is not set
                var measured = await ServerFixture.Admin.PostAsJsonAsync($"/api/sites/{siteId}/set", new { entity = cam, values = new { temperature_c = -20.0 } });
                var measuredText = await measured.Content.ReadAsStringAsync();
                Assert.That(!measured.IsSuccessStatusCode || JsonNode.Parse(measuredText)!["status"]!.GetValue<string>() is "rejected" or "unsupported", Is.True, measuredText);

                await ServerFixture.DeleteAsync($"/api/sites/{siteId}/tasks/{taskId}");
            } finally {
                runCts.Cancel();
                try { await runner; } catch (OperationCanceledException) { }
            }
        } finally {
            await ServerFixture.DeleteAsync($"/api/sites/{siteId}");
        }
    }

    private static bool Received(JsonNode record) =>
        record["copies"]!.AsArray().Any(c => c!["state"]!.GetValue<string>() is "received" or "archived" or "vaulted");

    [Test]
    public async Task FramesAreAnnouncedUploadedVerifiedAndReleased() {
        var siteId = await CreateSiteWithUploader("csimg-");

        try {
            var manifest = await ServerFixture.GetAsync($"/api/sites/{siteId}/entities");
            var mount = manifest["instruments"]![0]!["id"]!.GetValue<string>();
            var uploader = manifest["entities"]!.AsArray().First(e => e!["component"]?.GetValue<string>() == Channels.UploaderComponent)!["id"]!.GetValue<string>();
            var token = (await ServerFixture.PostAsync($"/api/sites/{siteId}/agent-tokens", new { label = "img" }))["token"]!.GetValue<string>();

            var agent = TestAgent.Create(ServerFixture.BaseUrl!, siteId, token, Lat, Lon, spoolDir: spoolDir);
            agent.StateInterval = TimeSpan.FromMilliseconds(200);
            agent.Camera.Width = 96;
            agent.Camera.Height = 64;
            // beside the spool, not in it
            var pointing = new ObsServices.Core.Pilot.PointingJournal(spoolDir + "-pointing");
            agent.Pilot = new ObsServices.Core.Pilot.OtaPilot(pointing);
            using var runCts = new CancellationTokenSource();
            var runner = agent.RunAsync(runCts.Token);

            try {
                await agent.Ready.WaitAsync(TimeSpan.FromSeconds(10));
                await agent.BindAsync();
                Assert.That(agent.CameraEntity, Is.Not.Null, "a camera entity to announce from, bound or declared");

                // two exposures through a task: the camera reads out, the hook announces, the service grants, the agent uploads
                var record = await ServerFixture.PostAsync($"/api/sites/{siteId}/tasks", new {
                    name = "Vega",
                    instrument = mount,
                    target = new { name = "Vega", ra_deg = 279.23, dec_deg = 38.78 },
                    sequence = new[] { new { filter = "L", seconds = 5, count = 1 }, new { filter = "Ha", seconds = 5, count = 1 } },
                });
                var taskId = record["task"]!["id"]!.GetValue<string>();
                var done = await WaitForTask(siteId, taskId, TimeSpan.FromSeconds(30));
                Assert.That(done["status"]!.GetValue<string>(), Is.EqualTo("completed"), done.ToJsonString());
                Assert.That(agent.Camera.Frames, Has.Count.EqualTo(2));

                var images = await WaitFor(async () => {
                    var list = (await ServerFixture.GetAsync($"/api/sites/{siteId}/images")).AsArray();
                    return list.Count == 2 && list.All(r => Received(r!)) ? list : null;
                }, TimeSpan.FromSeconds(20), "both frames received by the service");

                foreach (var (hash, fits, info) in agent.Camera.Frames) {
                    var summary = images.First(r => r!["hash"]!.GetValue<string>() == hash)!;
                    Assert.That(summary["kind"]!.GetValue<string>(), Is.EqualTo("light"));
                    Assert.That(summary["camera"]!.GetValue<string>(), Is.EqualTo(agent.CameraEntity));
                    Assert.That(summary["instrument"]!.GetValue<string>(), Is.EqualTo(mount));
                    Assert.That(summary["task_id"]!.GetValue<string>(), Is.EqualTo(taskId));
                    Assert.That(summary["exposure_s"]!.GetValue<double>(), Is.EqualTo(5));
                    Assert.That(summary["filter"]!.GetValue<string>(), Is.EqualTo(info.Filter));
                    Assert.That((summary["width"]!.GetValue<int>(), summary["height"]!.GetValue<int>(), summary["bitpix"]!.GetValue<int>()), Is.EqualTo((96, 64, 16)));
                    Assert.That(summary["bytes"]!.GetValue<long>(), Is.EqualTo(fits.Length));
                    Assert.That(summary["stats"]!["median"]!.GetValue<double>(), Is.GreaterThan(400).And.LessThan(600), "the synthetic pedestal");
                    Assert.That(summary["file_name"]!.GetValue<string>(), Is.EqualTo(info.FileName));
                    Assert.That(summary["header"], Is.Null, "the listing leaves the header out");

                    // the full record, the preview and the bytes
                    var full = await ServerFixture.GetAsync($"/api/sites/{siteId}/images/{hash}");
                    Assert.That(full["header"]!["OBJECT"]!.GetValue<string>(), Is.EqualTo("Vega"));
                    Assert.That(full["header"]!["FILTER"]!.GetValue<string>(), Is.EqualTo(info.Filter));
                    Assert.That(full["file_sha256"]!.GetValue<string>(), Is.EqualTo(Fits.Hex(System.Security.Cryptography.SHA256.HashData(fits))));

                    var preview = await ServerFixture.Admin.GetAsync($"/api/sites/{siteId}/images/{hash}/preview.png");
                    Assert.That(preview.IsSuccessStatusCode, Is.True, "a preview was announced");
                    var png = await preview.Content.ReadAsByteArrayAsync();
                    Assert.That(Png.Size(png), Is.EqualTo((96, 64)), "a small frame previews at full size");

                    var data = await ServerFixture.Admin.GetAsync($"/api/sites/{siteId}/images/{hash}/data.fits");
                    Assert.That(data.IsSuccessStatusCode, Is.True);
                    Assert.That(await data.Content.ReadAsByteArrayAsync(), Is.EqualTo(fits), "the service holds the bytes the camera produced");
                }

                // the wheel's filter rode along as the wheel entity → name map when the instrument has a wheel
                if (agent.Binding.FilterWheelEntity is { } wheel) {
                    var ha = images.First(r => r!["filter"]!.GetValue<string>() == "Ha")!;
                    Assert.That(ha["filters"]![wheel]!.GetValue<string>(), Is.EqualTo("Ha"));
                }

                // the release emptied the spool and the hook saw it
                await WaitUntil(() => agent.Spool!.Count == 0, TimeSpan.FromSeconds(10), "released frames leave the spool");
                Assert.That(agent.Released, Is.EquivalentTo(agent.Camera.Frames.Select(f => f.Hash)));
                Assert.That(Directory.GetFiles(spoolDir, "*.fits"), Is.Empty, "owned copies are deleted on release");

                // the uploader component reports the spool
                var state = await WaitForState(siteId, s => s["latest"]![Channels.Channel(uploader, Channels.UploaderQueuedFrames)]?.GetValue<double>() == 0, TimeSpan.FromSeconds(5));
                Assert.That(state["latest"]![Channels.Channel(uploader, Channels.UploaderQueuedBytes)]!.GetValue<double>(), Is.Zero);
                Assert.That(state["latest"]![Channels.Channel(uploader, Channels.UploaderRateBps)]!.GetValue<double>(), Is.GreaterThan(0), "bytes moved in the last minute");
                Assert.That(state["latest"]![Channels.Channel(uploader, Channels.UploaderFreeBytes)]!.GetValue<double>(), Is.GreaterThan(0));

                // a frame announced outside any task, through the direct API, with the hash the service computes
                var pixels = FakeCamera.Synthesize(64, 48, 99);
                var loose = Fits.Write(pixels, 64, 48, new[] { new FitsCard("IMAGETYP", "FLAT") });
                var looseHash = await agent.AnnounceFrameAsync(loose, new FrameInfo { Kind = ImageKind.Flat, CapturedAt = Timestamp.Now(), ExposureS = 0.5, Filter = "L" });
                Assert.That(looseHash, Is.EqualTo(Fits.HashOfUInt16(pixels)));
                var looseRecord = await WaitFor(async () => {
                    var r = await ServerFixture.Admin.GetAsync($"/api/sites/{siteId}/images/{looseHash}");
                    return r.IsSuccessStatusCode && Received(JsonNode.Parse(await r.Content.ReadAsStringAsync())!) ? JsonNode.Parse("{}") : null;
                }, TimeSpan.FromSeconds(15), "the loose frame is received too");
                Assert.That(looseRecord, Is.Not.Null);
                var flats = (await ServerFixture.GetAsync($"/api/sites/{siteId}/images?kind=flat")).AsArray();
                Assert.That(flats.Select(r => r!["hash"]!.GetValue<string>()), Is.EqualTo(new[] { looseHash }));
                Assert.That(flats[0]!["task_id"], Is.Null, "no task was running");

                // the pointing journal: the task's slew, and its two frames after it; the flat points nowhere
                var kept = pointing.Read().ToList();
                var slew = kept.OfType<ObsServices.Core.Pilot.SlewEntry>().Single();
                Assert.That((slew.By, slew.TaskId, slew.Target, slew.Asked), Is.EqualTo((ObsServices.Core.Pilot.SlewBy.Task, taskId, "Vega", new ObsServices.Core.Pilot.SkyPoint(279.23, 38.78))));
                Assert.That(slew.Error, Is.Null);
                var keptFrames = kept.OfType<ObsServices.Core.Pilot.FrameEntry>().ToList();
                Assert.That(keptFrames.Select(f => f.Hash), Is.EquivalentTo(agent.Camera.Frames.Select(f => f.Hash)));
                Assert.That(keptFrames.All(f => f.SlewId == slew.Id && f.TaskId == taskId && f.SinceSlewS >= 0), Is.True);
                Assert.That(keptFrames.Select(f => f.Header!["OBJECT"]!.GetValue<string>()), Is.All.EqualTo("Vega"));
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
    public async Task AFrameLeftInTheSpoolIsFetchedThroughTheInventoryOfTheNextAgent() {
        var siteId = await CreateSiteWithUploader("csinv-");

        try {
            var token = (await ServerFixture.PostAsync($"/api/sites/{siteId}/agent-tokens", new { label = "inv" }))["token"]!.GetValue<string>();

            // the first agent announces but never uploads (as if it lost power right after the announce)
            var first = TestAgent.Create(ServerFixture.BaseUrl!, siteId, token, Lat, Lon, spoolDir: spoolDir);
            first.IgnoreGrants = true;
            var pixels = FakeCamera.Synthesize(64, 48, 7);
            var fits = Fits.Write(pixels, 64, 48);
            string hash;

            using (var cts = new CancellationTokenSource()) {
                var run = first.RunAsync(cts.Token);
                await first.Ready.WaitAsync(TimeSpan.FromSeconds(10));
                await first.BindAsync();
                hash = await first.AnnounceFrameAsync(fits, new FrameInfo { Kind = ImageKind.Light, CapturedAt = Timestamp.Now(), ExposureS = 1 });
                await WaitFor(async () => (await ServerFixture.Admin.GetAsync($"/api/sites/{siteId}/images/{hash}")).IsSuccessStatusCode ? JsonNode.Parse("{}") : null, TimeSpan.FromSeconds(10), "announced");
                await Task.Delay(500);
                first.Stop();
                cts.Cancel();

                try {
                    await run.WaitAsync(TimeSpan.FromSeconds(10));
                } catch (Exception) {
                }
            }

            Assert.That(new FrameSpool(spoolDir).Pending.Select(e => e.Hash), Is.EqualTo(new[] { hash }), "the frame is still in the spool on disk");
            Assert.That(Received(await ServerFixture.GetAsync($"/api/sites/{siteId}/images/{hash}")), Is.False, "and the service does not have it");

            // two more frames the service never heard of: their announcements were lost with the link (or sat in the
            // outbox when N.I.N.A. restarted). One keeps its stored announcement, the other is from a spool written
            // before announcements were kept and must be rebuilt from the file
            var offline = new FrameSpool(spoolDir);
            var lostFits = Fits.Write(FakeCamera.Synthesize(64, 48, 8), 64, 48, new[] { new FitsCard("EXPTIME", 2.5), new FitsCard("FILTER", "Ha"), new FitsCard("GAIN", 100) });
            var lost = FrameDescriber.Describe(lostFits, new FrameInfo { Kind = ImageKind.Light, Camera = first.CameraEntity, Instrument = first.Binding.MountEntity, CapturedAt = Timestamp.Now() - 3600, ExposureS = 2.5, Filter = "Ha", Gain = 100 });
            offline.Add(lost, lostFits);
            var oldFits = Fits.Write(FakeCamera.Synthesize(64, 48, 9), 64, 48, new[] { new FitsCard("EXPTIME", 4.0), new FitsCard("FILTER", "L") });
            var old = FrameDescriber.Describe(oldFits, new FrameInfo { Kind = ImageKind.Flat, Camera = first.CameraEntity, CapturedAt = Timestamp.Now() - 7200, ExposureS = 4 });
            offline.Add(old, oldFits);
            File.Delete(Path.Combine(spoolDir, old.Hash + ".json"));
            Assert.That(offline.Announcement(old.Hash)?.Hash, Is.EqualTo(old.Hash), "rebuilt from the file");
            Assert.That(offline.Announcement(old.Hash)?.ExposureS, Is.EqualTo(4.0), "with the exposure from the header");
            Assert.That((await ServerFixture.Admin.GetAsync($"/api/sites/{siteId}/images/{lost.Hash}")).IsSuccessStatusCode, Is.False, "the service never saw it");

            // the next agent over the same directory lists it after welcome; the service grants it again
            var second = TestAgent.Create(ServerFixture.BaseUrl!, siteId, token, Lat, Lon, spoolDir: spoolDir);
            // one frame per resync, fed as soon as the lanes are free: all three must still go without waiting for the periodic sweep
            second.SpoolResyncBatch = 1;
            second.SpoolResyncMinSpacing = TimeSpan.FromMilliseconds(500);
            second.StateInterval = TimeSpan.FromMilliseconds(200);
            using var runCts = new CancellationTokenSource();
            var runner = second.RunAsync(runCts.Token);

            try {
                await second.Ready.WaitAsync(TimeSpan.FromSeconds(10));
                await second.BindAsync();
                await WaitFor(async () => Received(await ServerFixture.GetAsync($"/api/sites/{siteId}/images/{hash}")) ? JsonNode.Parse("{}") : null, TimeSpan.FromSeconds(40), "fetched through the inventory");
                await WaitFor(async () => await ReceivedYet(siteId, lost.Hash) ? JsonNode.Parse("{}") : null, TimeSpan.FromSeconds(40), "the lost announcement was made again and the frame fetched");
                await WaitFor(async () => await ReceivedYet(siteId, old.Hash) ? JsonNode.Parse("{}") : null, TimeSpan.FromSeconds(40), "the rebuilt announcement too");
                await WaitUntil(() => second.Spool!.Count == 0, TimeSpan.FromSeconds(10), "and released");
                var data = await ServerFixture.Admin.GetAsync($"/api/sites/{siteId}/images/{hash}/data.fits");
                Assert.That(await data.Content.ReadAsByteArrayAsync(), Is.EqualTo(fits));
                var oldRecord = await ServerFixture.GetAsync($"/api/sites/{siteId}/images/{old.Hash}");
                Assert.That(oldRecord["kind"]!.GetValue<string>(), Is.EqualTo("flat"));
                Assert.That(oldRecord["exposure_s"]!.GetValue<double>(), Is.EqualTo(4.0));
                var events = (await ServerFixture.GetAsync($"/api/sites/{siteId}/state"))["events"]!.AsArray().Select(e => e!["message"]!.GetValue<string>()).ToList();
                Assert.That(events.Any(m => m.Contains("never saw announced")), Is.True, "the inventory alone could not have fetched them: " + string.Join(" | ", events));
            } finally {
                second.Stop();
                runCts.Cancel();

                try {
                    await runner.WaitAsync(TimeSpan.FromSeconds(10));
                } catch (Exception) {
                }

                TestContext.Out.WriteLine(string.Join("\n", second.Logged));
            }
        } finally {
            await ServerFixture.DeleteAsync($"/api/sites/{siteId}");
        }
    }

    /// <summary>Whether the service has received a frame; false while it has not even heard of it (404).</summary>
    private static async Task<bool> ReceivedYet(string siteId, string hash) {
        var r = await ServerFixture.Admin.GetAsync($"/api/sites/{siteId}/images/{hash}");
        return r.IsSuccessStatusCode && Received(JsonNode.Parse(await r.Content.ReadAsStringAsync())!);
    }

    private static async Task<T> WaitFor<T>(Func<Task<T?>> probe, TimeSpan timeout, string what) where T : class {
        var deadline = DateTime.UtcNow + timeout;

        while (true) {
            var result = await probe();

            if (result != null) {
                return result;
            }

            if (DateTime.UtcNow > deadline) {
                Assert.Fail($"not {what} within {timeout.TotalSeconds}s");
            }

            await Task.Delay(200);
        }
    }

    private static async Task WaitUntil(Func<bool> condition, TimeSpan timeout, string what) {
        var deadline = DateTime.UtcNow + timeout;

        while (!condition()) {
            if (DateTime.UtcNow > deadline) {
                Assert.Fail($"not {what} within {timeout.TotalSeconds}s");
            }

            await Task.Delay(100);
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
        var state = await WaitForState(siteId, s => s["tasks"]!.AsArray().Any(t => t!["task"]!["id"]!.GetValue<string>() == taskId && t["status"]!.GetValue<string>() is "completed" or "failed" or "cancelled" or "skipped"), timeout);
        return state["tasks"]!.AsArray().First(t => t!["task"]!["id"]!.GetValue<string>() == taskId)!;
    }
}
