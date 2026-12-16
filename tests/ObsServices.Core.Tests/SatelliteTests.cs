using System.Text.Json.Nodes;
using NUnit.Framework;
using ObsServices.Core.Agent;
using ObsServices.Core.Devices;
using ObsServices.Core.Protocol;
using ObsServices.Core.Sky;
using ObsServices.Core.Tests.Fakes;

namespace ObsServices.Core.Tests;

/// <summary>Where a satellite is from the site: the place the plugin computes, alone and against the service's.</summary>
public class SatellitePathTests {
    internal const double Lat = 37.8044;
    internal const double Lon = -122.2712;
    internal const double Elevation = 120.0;

    [Test]
    public void AGeostationarySatelliteHangsOverTheSiteWhileTheStarsTurnPastIt() {
        var t0 = Timestamp.Now();
        var (l1, l2) = Satellites.Geostationary(90001, t0 - 3600, Lon + 5);
        var path = new SatellitePath(Tle.Parse(l1, l2), new SiteLocation(Lat, Lon, Elevation));
        var a = path.At(t0);
        var b = path.At(t0 + 3600);

        // over the ground it barely moves in an hour; against the stars it keeps pace with them
        Assert.That(Astro.SeparationDeg(a.AzDeg, a.AltDeg, b.AzDeg, b.AltDeg), Is.LessThan(0.05), "still over the site");
        Assert.That(Astro.Wrap180(b.RaDateDeg - a.RaDateDeg), Is.EqualTo(360.98564736629 / 24).Within(0.05), "an hour of sidereal time");
        Assert.That(a.AltDeg, Is.GreaterThan(30).And.LessThan(60));
        Assert.That(a.AzDeg, Is.GreaterThan(170).And.LessThan(200), "a little east of south, from five degrees west of it");

        // parallax: from 37.8° N the belt is about six degrees south of the equator, not on it
        const double r = 42164.0;
        const double earth = 6371.0;
        var phi = Lat * Math.PI / 180;
        var dl = 5.0 * Math.PI / 180;
        var rho = new[] { r * Math.Cos(dl) - earth * Math.Cos(phi), r * Math.Sin(dl), -earth * Math.Sin(phi) };
        var range = Math.Sqrt(rho.Sum(x => x * x));
        Assert.That(a.DecDateDeg, Is.EqualTo(Math.Asin(rho[2] / range) * 180 / Math.PI).Within(0.15), "the topocentric declination");
        Assert.That(a.RangeKm, Is.EqualTo(range).Within(100));
        Assert.That(a.Sunlit, Is.Not.Null);
    }

    [Test]
    public void J2000AndDateAreOneRotationApartAndRoundTrip() {
        var t = Timestamp.Now();
        var (ra, dec) = Frames.ToDate(t, 37.95, 89.26);
        var (ra2, dec2) = Frames.ToJ2000(t, ra, dec);
        Assert.That(Astro.SeparationDeg(ra2, dec2, 37.95, 89.26) * 3600, Is.LessThan(1e-6), "round trip");
        // 27 years of precession at 20″ a year toward the vernal equinox's colure: Δδ = 20.04″ cos α t, Δα cos δ ≈ 20.04″ sin α sin δ t
        var years = (t - Frames.J2000Unix) / (365.25 * 86400);
        var expected = 20.04 * years / 3600 * Math.Sqrt(Math.Pow(Math.Cos(37.95 * Math.PI / 180), 2) + Math.Pow(Math.Sin(37.95 * Math.PI / 180) * Math.Sin(89.26 * Math.PI / 180), 2));
        Assert.That(Astro.SeparationDeg(ra, dec, 37.95, 89.26), Is.EqualTo(expected).Within(0.01), "Polaris since J2000");
        // at J2000 itself only nutation is left: under 20″
        var (r0, d0) = Frames.ToDate(Frames.J2000Unix, 10, 20);
        Assert.That(Astro.SeparationDeg(r0, d0, 10, 20) * 3600, Is.LessThan(20));
        // the equation of the equinoxes: up to 1.1 s of time, about 16″
        Assert.That(Math.Abs(Frames.EquationOfEquinoxesDeg(t)) * 3600, Is.LessThan(17.5));
    }

    [Test]
    public void ALowOrbitCrossesTheSkyInMinutes() {
        var t0 = Timestamp.Now();
        var (l1, l2) = Satellites.Overhead(90003, t0, Lat, Lon);
        var path = new SatellitePath(Tle.Parse(l1, l2), new SiteLocation(Lat, Lon, Elevation));
        var p = path.At(t0);
        Assert.That(p.AltDeg, Is.GreaterThan(80), "made to pass overhead");
        Assert.That(p.RangeKm, Is.LessThan(500));
        var (raRate, decRate) = path.Motion(t0);
        var speed = Math.Sqrt(Math.Pow(raRate * Math.Cos(p.DecDateDeg * Math.PI / 180), 2) + decRate * decRate);
        Assert.That(speed, Is.GreaterThan(0.5), "a degree a second or so overhead");
        Assert.That(path.At(t0 + 900).AltDeg, Is.LessThan(0), "set a quarter of an hour later");
    }
}

/// <summary>The plugin's places against the service's own table for the same lines, second by second.</summary>
[NonParallelizable]
public class SatelliteServiceTests {
    [SetUp]
    public void RequireServer() => ServerFixture.RequireServer();

    [Test]
    public async Task ThePluginPlacesASatelliteWhereTheServiceDoes() {
        var siteId = "sat-" + Guid.NewGuid().ToString("N")[..8];
        await ServerFixture.PostAsync("/api/sites", new {
            id = siteId,
            name = "Satellite site",
            from_assembly = "observatory",
            location = new { lat_deg = SatellitePathTests.Lat, lon_deg = SatellitePathTests.Lon, elevation_m = SatellitePathTests.Elevation },
        });

        try {
            var token = (await ServerFixture.PostAsync($"/api/sites/{siteId}/agent-tokens", new { label = "satellites" }))["token"]!.GetValue<string>();
            var agent = TestAgent.Create(ServerFixture.BaseUrl!, siteId, token, SatellitePathTests.Lat, SatellitePathTests.Lon);
            // asks for tables, not lines, so the service's own places come down the wire: a mount whose tracking cannot be
            // turned off does not follow satellites itself
            agent.Mount.Drives = new[] { MountDrive.Sidereal };
            agent.Capabilities.Add(Body.Capability("ephemeris"));
            Assert.That(agent.CapabilitiesNow(), Does.Not.Contain("target:tle"));
            var taken = new List<ObservationTask>();
            agent.TakeTask = handle => {
                lock (taken) taken.Add(handle.Task);
                return Task.CompletedTask;
            };
            using var runCts = new CancellationTokenSource();
            var runner = agent.RunAsync(runCts.Token);

            try {
                await agent.Connected.WaitAsync(TimeSpan.FromSeconds(10));
                await agent.BindAsync();
                var site = new SiteLocation(SatellitePathTests.Lat, SatellitePathTests.Lon, SatellitePathTests.Elevation);
                var now = Timestamp.Now();

                foreach (var (norad, name, lines) in new[] {
                             (90011L, "geostationary", Satellites.Geostationary(90011, now - 3600, SatellitePathTests.Lon + 5)),
                             (90012L, "low orbit", Satellites.Overhead(90012, now + 60, SatellitePathTests.Lat, SatellitePathTests.Lon)),
                         }) {
                    var record = await ServerFixture.PostAsync($"/api/sites/{siteId}/tasks", new {
                        name,
                        instrument = agent.Binding.InstrumentId,
                        target = new { name, ra_deg = 0.0, dec_deg = 0.0, body = new { kind = "tle", norad_id = norad, line1 = lines.Line1, line2 = lines.Line2 } },
                        sequence = new[] { new { filter = "L", seconds = 1, count = 1 } },
                        constraints = new { earliest = now, latest = now + 600, min_altitude_deg = 0.0 },
                    });
                    var taskId = record["task"]!["id"]!.GetValue<string>();
                    var done = await WaitForTask(siteId, taskId, TimeSpan.FromSeconds(30));
                    Assert.That(done["status"]!.GetValue<string>(), Is.EqualTo("completed"), done.ToJsonString());

                    ObservationTask task;
                    lock (taken) task = taken.Single(t => t.Id == taskId);
                    Assert.That(task.Target.Body!.Kind, Is.EqualTo("ephemeris"));
                    var points = task.Target.Body.Points!;
                    Assert.That(points, Has.Count.GreaterThan(500), "a point a second over the window");

                    var path = new SatellitePath(Tle.Parse(lines.Line1, lines.Line2), site);
                    double worstAsService = 0, worstGap = 0;

                    foreach (var p in points) {
                        var mine = path.At(p.T);
                        // the service takes TEME's right ascension (mean equinox) for the true one; done its way, the two agree
                        var (ra, dec) = Frames.ToJ2000(p.T, mine.RaDateDeg - Frames.EquationOfEquinoxesDeg(p.T), mine.DecDateDeg);
                        worstAsService = Math.Max(worstAsService, Astro.SeparationDeg(ra, dec, p.RaDeg, p.DecDeg) * 3600);
                        // done right, they differ by the equation of the equinoxes along the equator
                        var gap = Astro.SeparationDeg(mine.RaJ2000Deg, mine.DecJ2000Deg, p.RaDeg, p.DecDeg) * 3600;
                        var expectedGap = Math.Abs(Frames.EquationOfEquinoxesDeg(p.T)) * 3600 * Math.Cos(mine.DecDateDeg * Math.PI / 180);
                        worstGap = Math.Max(worstGap, Math.Abs(gap - expectedGap));
                    }

                    TestContext.Out.WriteLine($"{name}: {points.Count} points; computed the service's way, worst {worstAsService:0.000}″; the true equinox's gap within {worstGap:0.000}″ of expected");
                    Assert.That(worstAsService, Is.LessThan(0.5), $"{name}: the plugin's place and the service's, the service's way");
                    Assert.That(worstGap, Is.LessThan(0.5), $"{name}: the plugin's place is the service's turned by the equation of the equinoxes");
                }
            } finally {
                runCts.Cancel();
                await runner.WaitAsync(TimeSpan.FromSeconds(10)).ContinueWith(_ => { });
            }
        } finally {
            await ServerFixture.DeleteAsync($"/api/sites/{siteId}");
        }
    }

    [Test]
    public async Task AGeostationaryTaskIsFollowedWithTrackingStoppedAndItsFramesSayWhereItWas() {
        var siteId = "sat-" + Guid.NewGuid().ToString("N")[..8];
        var spoolDir = Path.Combine(Path.GetTempPath(), "obsservices-spool-" + Guid.NewGuid().ToString("N"));
        await ServerFixture.PostAsync("/api/sites", new {
            id = siteId,
            name = "Satellite site",
            from_assembly = "observatory",
            location = new { lat_deg = SatellitePathTests.Lat, lon_deg = SatellitePathTests.Lon, elevation_m = SatellitePathTests.Elevation },
        });

        try {
            var token = (await ServerFixture.PostAsync($"/api/sites/{siteId}/agent-tokens", new { label = "satellites" }))["token"]!.GetValue<string>();
            var agent = TestAgent.Create(ServerFixture.BaseUrl!, siteId, token, SatellitePathTests.Lat, SatellitePathTests.Lon, spoolDir: spoolDir);
            Assert.That(agent.CapabilitiesNow(), Does.Contain("target:tle"), "the agent follows satellites itself");
            using var runCts = new CancellationTokenSource();
            var runner = agent.RunAsync(runCts.Token);

            try {
                await agent.Connected.WaitAsync(TimeSpan.FromSeconds(10));
                await agent.BindAsync();
                var now = Timestamp.Now();
                var lines = Satellites.Geostationary(90021, now - 3600, SatellitePathTests.Lon + 5);
                var record = await ServerFixture.PostAsync($"/api/sites/{siteId}/tasks", new {
                    name = "geostationary",
                    instrument = agent.Binding.InstrumentId,
                    target = new { name = "geostationary", ra_deg = 0.0, dec_deg = 0.0, body = new { kind = "tle", norad_id = 90021, line1 = lines.Line1, line2 = lines.Line2 } },
                    sequence = new[] { new { filter = "L", seconds = 10, count = 3 } },
                    constraints = new { earliest = now, latest = now + 600, min_altitude_deg = 10.0 },
                });
                var taskId = record["task"]!["id"]!.GetValue<string>();
                var done = await WaitForTask(siteId, taskId, TimeSpan.FromSeconds(30));
                Assert.That(done["status"]!.GetValue<string>(), Is.EqualTo("completed"), done.ToJsonString());

                // the mount: slewed in coordinates of date, then left with its tracking off, on the satellite
                var path = new SatellitePath(Tle.Parse(lines.Line1, lines.Line2), agent.Mount.Location!);
                var reading = agent.Mount.Read();
                var there = path.At(Timestamp.Now());
                Assert.That(reading.State, Is.EqualTo(MountState.Stopped), string.Join(", ", agent.Mount.Calls));
                Assert.That(agent.Mount.Calls, Has.Some.StartsWith("slew of date"), "slewed of date, not J2000");
                Assert.That(agent.Mount.Calls, Has.None.StartsWith("slew 0 0"), "never to the reference position");
                Assert.That(Astro.SeparationDeg(reading.RightAscensionDeg!.Value, reading.DeclinationDeg!.Value, there.RaDateDeg, there.DecDateDeg) * 3600, Is.LessThan(60), "on it, within the tolerance");

                // each frame: the satellite's place at mid-exposure, and how it was followed
                Assert.That(agent.Camera.Exposures, Has.Count.EqualTo(3));

                foreach (var exposure in agent.Camera.Exposures) {
                    var cards = exposure.Cards!.ToDictionary(c => c.Key, c => c.Value);
                    var at = DateTimeOffset.Parse((string)cards["TGTTIME"]!, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeUniversal).ToUnixTimeMilliseconds() / 1000.0;
                    var place = path.At(at);
                    Assert.That(Astro.SeparationDeg(exposure.RaJ2000Deg, exposure.DecJ2000Deg, place.RaJ2000Deg, place.DecJ2000Deg) * 3600, Is.LessThan(0.1), "the frame's coordinates are the satellite's then");
                    Assert.That(at, Is.EqualTo(Timestamp.Now()).Within(120));
                    Assert.That((cards["NORADID"], cards["MNTDRIVE"]), Is.EqualTo(((object)90021L, (object)"stopped")));
                    Assert.That((double)cards["SMEAR"]!, Is.LessThan(1), "a station-kept satellite against a stopped mount");
                }

                // the cards reach the service in the frame's header
                var images = await WaitForImages(siteId, 3, TimeSpan.FromSeconds(20));
                var header = (await ServerFixture.GetAsync($"/api/sites/{siteId}/images/{images[0]!["hash"]!.GetValue<string>()}"))["header"]!;
                Assert.That((header["NORADID"]!.GetValue<long>(), header["MNTDRIVE"]!.GetValue<string>()), Is.EqualTo((90021L, "stopped")), header.ToJsonString());
                Assert.That(header["TLEEPOCH"]!.GetValue<string>(), Does.StartWith(DateTimeOffset.FromUnixTimeSeconds((long)(now - 3600)).UtcDateTime.ToString("yyyy-MM-dd")));
            } finally {
                runCts.Cancel();
                await runner.WaitAsync(TimeSpan.FromSeconds(10)).ContinueWith(_ => { });
            }
        } finally {
            await ServerFixture.DeleteAsync($"/api/sites/{siteId}");

            if (Directory.Exists(spoolDir)) {
                Directory.Delete(spoolDir, recursive: true);
            }
        }
    }

    [Test]
    public async Task AMountThatCannotStopHoldsASatelliteWithRatesAndIsLeftTrackingTheStars() {
        var siteId = "sat-" + Guid.NewGuid().ToString("N")[..8];
        var spoolDir = Path.Combine(Path.GetTempPath(), "obsservices-spool-" + Guid.NewGuid().ToString("N"));
        await ServerFixture.PostAsync("/api/sites", new {
            id = siteId,
            name = "Satellite site",
            from_assembly = "observatory",
            location = new { lat_deg = SatellitePathTests.Lat, lon_deg = SatellitePathTests.Lon, elevation_m = SatellitePathTests.Elevation },
        });

        try {
            var token = (await ServerFixture.PostAsync($"/api/sites/{siteId}/agent-tokens", new { label = "satellites" }))["token"]!.GetValue<string>();
            var agent = TestAgent.Create(ServerFixture.BaseUrl!, siteId, token, SatellitePathTests.Lat, SatellitePathTests.Lon, spoolDir: spoolDir);
            // tracking that cannot be turned off, a driver that takes rates
            agent.Mount.Drives = new[] { MountDrive.Sidereal };
            agent.Mount.CanSetRates = true;
            Assert.That(agent.FollowWays(), Is.EqualTo(new[] { Channels.FollowRates }));
            Assert.That(agent.CapabilitiesNow(), Does.Contain("target:tle"));
            using var runCts = new CancellationTokenSource();
            var runner = agent.RunAsync(runCts.Token);

            try {
                await agent.Connected.WaitAsync(TimeSpan.FromSeconds(10));
                await agent.BindAsync();
                var now = Timestamp.Now();
                var lines = Satellites.Geostationary(90041, now - 3600, SatellitePathTests.Lon + 5);
                var record = await ServerFixture.PostAsync($"/api/sites/{siteId}/tasks", new {
                    name = "geostationary by rates",
                    instrument = agent.Binding.InstrumentId,
                    target = new { name = "geostationary by rates", ra_deg = 0.0, dec_deg = 0.0, body = new { kind = "tle", norad_id = 90041, line1 = lines.Line1, line2 = lines.Line2 } },
                    sequence = new[] { new { filter = "L", seconds = 10, count = 3 } },
                    constraints = new { earliest = now, latest = now + 600, min_altitude_deg = 10.0 },
                });
                var taskId = record["task"]!["id"]!.GetValue<string>();
                var done = await WaitForTask(siteId, taskId, TimeSpan.FromSeconds(30));
                Assert.That(done["status"]!.GetValue<string>(), Is.EqualTo("completed"), done.ToJsonString());

                // each frame: held by rates, about the sidereal rate in right ascension against the stars
                Assert.That(agent.Camera.Exposures, Has.Count.EqualTo(3));

                foreach (var exposure in agent.Camera.Exposures) {
                    var cards = exposure.Cards!.ToDictionary(c => c.Key, c => c.Value);
                    Assert.That(cards["MNTDRIVE"], Is.EqualTo("rates"));
                    Assert.That((double)cards["RATERA"]!, Is.EqualTo(15.04).Within(0.2));
                    Assert.That((double)cards["SMEAR"]!, Is.LessThan(1));
                }

                Assert.That(agent.Mount.Calls.Count(c => c.StartsWith("rates 15.")), Is.GreaterThanOrEqualTo(3), string.Join(", ", agent.Mount.Calls));

                // and after: the rates cleared, the mount tracking the stars where it stands
                Assert.That(agent.Mount.Calls.Last(c => c.StartsWith("rates")), Is.EqualTo("rates 0 0"));
                Assert.That(agent.Mount.Rates, Is.EqualTo((0.0, 0.0)));
                Assert.That(agent.Mount.Read().State, Is.EqualTo(MountState.Tracking));

                var events = (await ServerFixture.GetAsync($"/api/sites/{siteId}/state"))["events"]!.AsArray().Select(e => e!["message"]!.GetValue<string>()).ToList();
                Assert.That(events, Has.Some.Contains("with rates set for the target (RA +15.0"), string.Join(" | ", events));
            } finally {
                runCts.Cancel();
                await runner.WaitAsync(TimeSpan.FromSeconds(10)).ContinueWith(_ => { });
            }
        } finally {
            await ServerFixture.DeleteAsync($"/api/sites/{siteId}");

            if (Directory.Exists(spoolDir)) {
                Directory.Delete(spoolDir, recursive: true);
            }
        }
    }

    [Test]
    public async Task ASatelliteThatNeverRisesFailsWithTheReason() {
        var siteId = "sat-" + Guid.NewGuid().ToString("N")[..8];
        await ServerFixture.PostAsync("/api/sites", new {
            id = siteId,
            name = "Satellite site",
            from_assembly = "observatory",
            location = new { lat_deg = SatellitePathTests.Lat, lon_deg = SatellitePathTests.Lon, elevation_m = SatellitePathTests.Elevation },
        });

        try {
            var token = (await ServerFixture.PostAsync($"/api/sites/{siteId}/agent-tokens", new { label = "satellites" }))["token"]!.GetValue<string>();
            var agent = TestAgent.Create(ServerFixture.BaseUrl!, siteId, token, SatellitePathTests.Lat, SatellitePathTests.Lon);
            using var runCts = new CancellationTokenSource();
            var runner = agent.RunAsync(runCts.Token);

            try {
                await agent.Connected.WaitAsync(TimeSpan.FromSeconds(10));
                await agent.BindAsync();
                var now = Timestamp.Now();
                // over the far side of the Earth: below this site's horizon all day
                var lines = Satellites.Geostationary(90022, now - 3600, SatellitePathTests.Lon + 180);
                var record = await ServerFixture.PostAsync($"/api/sites/{siteId}/tasks", new {
                    name = "far side",
                    instrument = agent.Binding.InstrumentId,
                    target = new { name = "far side", ra_deg = 0.0, dec_deg = 0.0, body = new { kind = "tle", norad_id = 90022, line1 = lines.Line1, line2 = lines.Line2 } },
                    sequence = new[] { new { filter = "L", seconds = 10, count = 1 } },
                    constraints = new { earliest = now, latest = now + 600, min_altitude_deg = 0.0 },
                });
                var taskId = record["task"]!["id"]!.GetValue<string>();
                var done = await WaitForTask(siteId, taskId, TimeSpan.FromSeconds(30));
                TestContext.Out.WriteLine(done.ToJsonString());
                Assert.That(done["status"]!.GetValue<string>(), Is.Not.EqualTo("completed"));
                Assert.That(agent.Camera.Exposures, Is.Empty);
                Assert.That(agent.Mount.Calls, Has.None.StartsWith("slew"), "nothing moved");
            } finally {
                runCts.Cancel();
                await runner.WaitAsync(TimeSpan.FromSeconds(10)).ContinueWith(_ => { });
            }
        } finally {
            await ServerFixture.DeleteAsync($"/api/sites/{siteId}");
        }
    }

    [Test]
    public async Task AMountSaysWhatItCanDoAndIsHandedSatellitesOnceItCanFollowOne() {
        var siteId = "sat-" + Guid.NewGuid().ToString("N")[..8];
        await ServerFixture.PostAsync("/api/sites", new {
            id = siteId,
            name = "Satellite site",
            from_assembly = "observatory",
            location = new { lat_deg = SatellitePathTests.Lat, lon_deg = SatellitePathTests.Lon, elevation_m = SatellitePathTests.Elevation },
        });

        try {
            var token = (await ServerFixture.PostAsync($"/api/sites/{siteId}/agent-tokens", new { label = "satellites" }))["token"]!.GetValue<string>();
            var agent = TestAgent.Create(ServerFixture.BaseUrl!, siteId, token, SatellitePathTests.Lat, SatellitePathTests.Lon);
            agent.StateInterval = TimeSpan.FromMilliseconds(200);
            agent.Mount.Connected = false;
            agent.Mount.Drives = new[] { MountDrive.Sidereal, MountDrive.Lunar, MountDrive.Stopped };
            var taken = new List<ObservationTask>();
            agent.TakeTask = handle => {
                lock (taken) taken.Add(handle.Task);
                return Task.CompletedTask;
            };
            Assert.That(agent.CapabilitiesNow(), Does.Not.Contain("target:tle"), "a mount not connected follows nothing");
            using var runCts = new CancellationTokenSource();
            var runner = agent.RunAsync(runCts.Token);

            try {
                await agent.Connected.WaitAsync(TimeSpan.FromSeconds(10));
                await agent.BindAsync();
                var mount = agent.Binding.MountEntity!;
                var now = Timestamp.Now();
                var geo = Satellites.Geostationary(90031, now - 3600, SatellitePathTests.Lon + 5);
                var geoTask = await PostSatelliteAsync(siteId, agent, 90031, "geostationary", geo, now, now + 600);
                await Task.Delay(1500);

                lock (taken) {
                    Assert.That(taken, Is.Empty, "held back while the agent says it cannot follow a satellite");
                }

                var before = await EntityAsync(siteId, mount);
                Assert.That((Values(before, Channels.MountDrives), Values(before, Channels.MountFollow)), Is.EqualTo((Array.Empty<string>(), Array.Empty<string>())), "nothing said of a mount not connected");

                // the mount connects: a hello again says target:tle, and the service hands the satellite over
                agent.Mount.Connected = true;
                await UntilAsync(() => {
                    lock (taken) return Task.FromResult(taken.Any(t => t.Id == geoTask));
                }, "the satellite handed over once the mount could follow it");

                // what it can do, declared on the mount's entity, which is the instrument's
                JsonNode declared = null!;
                await UntilAsync(async () => Values(declared = await EntityAsync(siteId, mount), Channels.MountFollow).Length > 0, "the mount's ways to follow declared");
                Assert.That(Values(declared, Channels.MountDrives), Is.EqualTo(new[] { "sidereal", "lunar", "stopped" }));
                Assert.That(Values(declared, Channels.MountFollow), Is.EqualTo(new[] { "repoint" }));
                Assert.That(Values(declared, Channels.MountMode), Does.Contain(Channels.MountModeStopped));

                // and reported: it can only point again; nothing measured yet, so no slewing speed or settling time
                JsonNode latest = null!;
                await UntilAsync(async () => (latest = (await ServerFixture.GetAsync($"/api/sites/{siteId}/state"))["latest"]!)[Channels.Channel(mount, Channels.MountFollowMaxRate)] != null, "the follow limit reported");
                Assert.That(latest[Channels.Channel(mount, Channels.MountFollowMaxRate)]!.GetValue<double>(), Is.EqualTo(0.0));
                Assert.That((latest[Channels.Channel(mount, Channels.MountSlewRate)], latest[Channels.Channel(mount, Channels.MountSettle)]), Is.EqualTo(((JsonNode?)null, (JsonNode?)null)));

                // a pass that crosses the sky is queued all the same, with a warning that it will trail
                var leo = Satellites.Overhead(90032, now + 1500, SatellitePathTests.Lat, SatellitePathTests.Lon);
                await PostSatelliteAsync(siteId, agent, 90032, "low orbit", leo, now + 1200, now + 1800);
                var events = (await ServerFixture.GetAsync($"/api/sites/{siteId}/state"))["events"]!.AsArray().Select(e => e!["message"]!.GetValue<string>()).ToList();
                TestContext.Out.WriteLine(string.Join("\n", events));
                Assert.That(events, Has.Some.Contains("`low orbit`").And.Contains("can only point again"));
                Assert.That(events, Has.None.Contains("`geostationary` crosses"));

                // a driver that takes rates: they are a way to follow too
                agent.Mount.CanSetRates = true;
                await UntilAsync(async () => Values(declared = await EntityAsync(siteId, mount), Channels.MountFollow).Contains(Channels.FollowRates), "rates declared as a way to follow");
                Assert.That(Values(declared, Channels.MountDrives), Is.EqualTo(new[] { "sidereal", "lunar", "stopped", "rates" }));
                Assert.That(Values(declared, Channels.MountFollow), Is.EqualTo(new[] { "repoint", "rates" }));

                // a mount whose tracking cannot be turned off: not stopped among its modes, and it follows by rates alone
                agent.Mount.Drives = new[] { MountDrive.Sidereal };
                await UntilAsync(async () => !Values(declared = await EntityAsync(siteId, mount), Channels.MountMode).Contains(Channels.MountModeStopped), "the mount's modes said again");
                Assert.That(Values(declared, Channels.MountDrives), Is.EqualTo(new[] { "sidereal", "rates" }));
                Assert.That(Values(declared, Channels.MountFollow), Is.EqualTo(new[] { "rates" }));
                Assert.That(agent.CapabilitiesNow(), Does.Contain("target:tle"));
                var target = new Target { Name = "geostationary", Body = new Body { Kind = "tle", NoradId = 90031, Line1 = geo.Line1, Line2 = geo.Line2 } };
                Assert.That(agent.SatellitePathOf(target, out _), Is.Not.Null);

                // nor rates: no way to follow (the declaration says no follow; the service's entity view keeps what a
                // session once said until its next hello)
                agent.Mount.CanSetRates = false;
                Assert.That(agent.FollowWays(), Is.Empty);
                Assert.That(agent.CapabilitiesNow(), Does.Not.Contain("target:tle"));
                Assert.That(agent.SatellitePathOf(target, out var why), Is.Null);
                Assert.That(why, Does.Contain("cannot be turned off and it takes no rates"));
            } finally {
                runCts.Cancel();
                await runner.WaitAsync(TimeSpan.FromSeconds(10)).ContinueWith(_ => { });
            }
        } finally {
            await ServerFixture.DeleteAsync($"/api/sites/{siteId}");
        }
    }

    private static async Task<string> PostSatelliteAsync(string siteId, TestAgent agent, long norad, string name, (string Line1, string Line2) lines, double earliest, double latest) {
        var record = await ServerFixture.PostAsync($"/api/sites/{siteId}/tasks", new {
            name,
            instrument = agent.Binding.InstrumentId,
            target = new { name, ra_deg = 0.0, dec_deg = 0.0, body = new { kind = "tle", norad_id = norad, line1 = lines.Line1, line2 = lines.Line2 } },
            sequence = new[] { new { filter = "L", seconds = 1, count = 1 } },
            constraints = new { earliest, latest, min_altitude_deg = 0.0 },
        });
        return record["task"]!["id"]!.GetValue<string>();
    }

    private static async Task<JsonNode> EntityAsync(string siteId, string id) =>
        (await ServerFixture.GetAsync($"/api/sites/{siteId}/entities"))["entities"]!.AsArray().First(e => e!["id"]!.GetValue<string>() == id)!;

    /// <summary>The values a property of an entity may have, as the service has them (none when it lists none).</summary>
    private static string[] Values(JsonNode entity, string property) =>
        entity["properties"]!.AsArray().FirstOrDefault(p => p!["name"]!.GetValue<string>() == property)?["values"]?.AsArray().Select(v => v!.GetValue<string>()).ToArray() ?? Array.Empty<string>();

    private static async Task UntilAsync(Func<Task<bool>> done, string what) {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);

        while (!await done()) {
            if (DateTime.UtcNow > deadline) {
                Assert.Fail($"not within 10 s: {what}");
            }

            await Task.Delay(150);
        }
    }

    private static async Task<JsonArray> WaitForImages(string siteId, int count, TimeSpan timeout) {
        var deadline = DateTime.UtcNow + timeout;

        while (true) {
            var list = (await ServerFixture.GetAsync($"/api/sites/{siteId}/images")).AsArray();

            if (list.Count >= count) {
                return list;
            }

            if (DateTime.UtcNow > deadline) {
                Assert.Fail($"{count} frames did not reach the service within {timeout.TotalSeconds}s: {list.ToJsonString()}");
            }

            await Task.Delay(150);
        }
    }

    private static async Task<JsonNode> WaitForTask(string siteId, string taskId, TimeSpan timeout) {
        var deadline = DateTime.UtcNow + timeout;

        while (true) {
            var state = await ServerFixture.GetAsync($"/api/sites/{siteId}/state");
            var t = state["tasks"]!.AsArray().FirstOrDefault(t => t!["task"]!["id"]!.GetValue<string>() == taskId);

            if (t != null && t["status"]!.GetValue<string>() is "completed" or "failed" or "cancelled" or "skipped") {
                return t;
            }

            if (DateTime.UtcNow > deadline) {
                Assert.Fail($"task {taskId} did not finish within {timeout.TotalSeconds}s: {t?.ToJsonString() ?? state.ToJsonString()}");
            }

            await Task.Delay(150);
        }
    }
}
