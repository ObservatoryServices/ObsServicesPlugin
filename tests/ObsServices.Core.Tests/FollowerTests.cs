using NUnit.Framework;
using ObsServices.Core.Agent;
using ObsServices.Core.Devices;
using ObsServices.Core.Pilot;
using ObsServices.Core.Sky;
using ObsServices.Core.Tests.Fakes;

namespace ObsServices.Core.Tests;

/// <summary>
/// The follower on a simulated mount whose clock is the test's: a slew costs travel and settling and leaves the
/// mount tracking the stars; a stopped mount's right ascension runs at the sidereal rate.
/// </summary>
public class FollowerTests {
    private const double Lat = 37.8044;
    private const double Lon = -122.2712;
    private static readonly SiteLocation Site = new(Lat, Lon, 120);

    /// <summary>A mount in a model of the sky, on a clock the test moves.</summary>
    internal sealed class SimMount : IMountDevice {
        private double raAt;
        private double decAt;
        private double since;

        public SimMount(double now) {
            Now = now;
            since = now;
            raAt = Astro.LstDeg(now, Lon);
            decAt = 0;
        }

        public double Now { get; set; }

        public double SlewDegPerSec { get; set; } = 3.0;

        public double SettleSeconds { get; set; } = 4.0;

        public MountDrive Drive { get; private set; } = MountDrive.Sidereal;

        public List<MountDrive> Offers { get; set; } = new() { MountDrive.Sidereal, MountDrive.Stopped };

        public int Slews { get; private set; }

        public EndpointInfo? Endpoint => null;

        public SiteLocation? Location => Site;

        public IReadOnlyList<MountDrive> Drives => Offers;

        /// <summary>Its driver takes rates.</summary>
        public bool CanSetRates { get; set; }

        /// <summary>The rates last set, degrees per second; zero when none.</summary>
        public (double Ra, double Dec) Rates { get; private set; }

        /// <summary>How the mount really moves under rates, against what it is set: 1 keeps to them, -1 goes the wrong way, 0 ignores them.</summary>
        public double RatesKept { get; set; } = 1.0;

        /// <summary>Rates faster than this across the sky (degrees per second) are refused, as a driver might.</summary>
        public double RefusesRatesAbove { get; set; } = double.PositiveInfinity;

        public List<(double Ra, double Dec)> RatesSet { get; } = new();

        public int Refusals { get; private set; }

        public (double Ra, double Dec) Pointing {
            get {
                var (raRate, decRate) = Drive == MountDrive.Rates ? (Rates.Ra * RatesKept, Rates.Dec * RatesKept) : (MountDrives.RaRateDegPerSec(Drive), 0.0);
                return (Astro.Wrap360(raAt + raRate * (Now - since)), decAt + decRate * (Now - since));
            }
        }

        public Task SetRatesAsync(double raDegPerSec, double decDegPerSec, CancellationToken cancellationToken) {
            if (!CanSetRates || Follower.OnSky((raDegPerSec, decDegPerSec), decAt) > RefusesRatesAbove) {
                Refusals++;
                throw new InvalidOperationException("the driver refuses these rates");
            }

            (raAt, decAt) = Pointing;
            since = Now;
            Rates = (raDegPerSec, decDegPerSec);
            RatesSet.Add(Rates);
            Drive = raDegPerSec == 0 && decDegPerSec == 0 ? MountDrive.Sidereal : MountDrive.Rates;
            Now += 0.2;
            return Task.CompletedTask;
        }

        public MountReading Read() {
            var (ra, dec) = Pointing;
            var (raJ, decJ) = Frames.ToJ2000(Now, ra, dec);
            return new MountReading(true, Drive == MountDrive.Stopped ? MountState.Stopped : MountState.Tracking, Astro.LstDeg(Now, Lon), ra, dec, raJ, decJ, null, null);
        }

        public Task SlewOfDateAsync(double raDeg, double decDeg, CancellationToken cancellationToken) {
            var (ra, dec) = Pointing;
            Now += Astro.SeparationDeg(ra, dec, raDeg, decDeg) / SlewDegPerSec + SettleSeconds;
            raAt = raDeg;
            decAt = decDeg;
            since = Now;
            Drive = MountDrive.Sidereal;
            Rates = default;
            Slews++;
            return Task.CompletedTask;
        }

        public Task SlewAsync(double raJ2000Deg, double decJ2000Deg, CancellationToken cancellationToken) {
            var (ra, dec) = Frames.ToDate(Now, raJ2000Deg, decJ2000Deg);
            return SlewOfDateAsync(ra, dec, cancellationToken);
        }

        public Task SetDriveAsync(MountDrive drive, CancellationToken cancellationToken) {
            if (!Offers.Contains(drive)) {
                throw new NotSupportedException(drive.ToString());
            }

            (raAt, decAt) = Pointing;
            since = Now;
            Drive = drive;
            Rates = default;
            Now += 0.2;
            return Task.CompletedTask;
        }

        public Task SetTrackingAsync(bool enabled, CancellationToken cancellationToken) => SetDriveAsync(enabled ? MountDrive.Sidereal : MountDrive.Stopped, cancellationToken);

        public Task ParkAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task UnparkAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    /// <summary>A star: fixed in J2000.</summary>
    private sealed class Star : ISkyPath {
        public string Describe => "a star";

        public SkyPlace At(double unixSeconds) {
            var (ra, dec) = Frames.ToDate(unixSeconds, 100, 20);
            return new SkyPlace(unixSeconds, ra, dec, 100, 20, 45, 180);
        }
    }

    /// <summary>Over a longitude a little east of the site; an inclined one crossing the equator now, when it drifts fastest.</summary>
    private static SatellitePath Geo(double now, double inclinationDeg = 0.02, double longitudeDeg = Lon + 5) {
        // a quarter of a sidereal day before now it was furthest south
        var (l1, l2) = Satellites.Geostationary(90100, now - 6 * 3600, longitudeDeg, inclinationDeg, latitudeArgumentDeg: -90);
        return new SatellitePath(Tle.Parse(l1, l2), Site);
    }

    /// <summary>Frames back to back, each after the follower readies it; the clock moves through the exposure and a readout.</summary>
    private static async Task<List<FollowedFrame>> TakeAsync(Follower follower, SimMount mount, int count, double seconds) {
        var frames = new List<FollowedFrame>();

        for (var i = 0; i < count; i++) {
            var frame = await follower.ReadyAsync(seconds, CancellationToken.None);
            // where the mount really was at mid-exposure, against where the target really was
            mount.Now += follower.LeadSeconds + seconds / 2;
            var (ra, dec) = mount.Pointing;
            var target = follower.Path.At(mount.Now);
            frames.Add(frame with { OffArcsec = Astro.SeparationDeg(ra, dec, target.RaDateDeg, target.DecDateDeg) * 3600 });
            mount.Now += seconds / 2 + 2.0;
        }

        return frames;
    }

    [Test]
    public async Task AGeostationarySatelliteIsFollowedWithTrackingStoppedAndRarelyRepointed() {
        var now = Timestamp();
        var mount = new SimMount(now);
        var follower = new Follower(mount, Geo(now), 60, () => mount.Now);

        var frames = await TakeAsync(follower, mount, 40, 30);

        Assert.That(follower.Drive, Is.EqualTo(MountDrive.Stopped), "a geostationary satellite moves least with the mount stopped");
        Assert.That(mount.Drive, Is.EqualTo(MountDrive.Stopped));
        Assert.That(frames.Select(f => f.OffArcsec), Has.All.LessThan(60), "every frame within the tolerance at mid-exposure");
        Assert.That(frames.Select(f => f.SmearArcsec), Has.All.LessThan(2), "a station-kept satellite barely drifts in 30 s");
        Assert.That(frames.Skip(1).Count(f => f.Repointed), Is.LessThanOrEqualTo(1), "acquired once; twenty minutes of drift stays inside an arcminute");
        TestContext.Out.WriteLine($"slews {mount.Slews}; learned {follower.Costs}");
    }

    [Test]
    public async Task AnInclinedOneDriftsAndIsRepointedBeforeItWouldLeaveTheTolerance() {
        var now = Timestamp();
        var mount = new SimMount(now);
        var path = Geo(now, inclinationDeg: 5);
        var follower = new Follower(mount, path, 60, () => mount.Now);
        var drift = Follower.DriftArcsecPerSec(path, MountDrive.Stopped, now);
        Assert.That(drift, Is.GreaterThan(1.0).And.LessThan(1.6), "five degrees of a sidereal day at the equator: 1.3″ a second");

        var frames = await TakeAsync(follower, mount, 30, 20);

        Assert.That(follower.Drive, Is.EqualTo(MountDrive.Stopped));
        Assert.That(frames.Select(f => f.OffArcsec), Has.All.LessThan(60));
        Assert.That(frames.Count(f => f.Repointed), Is.GreaterThan(3), "re-pointed as it drifts");
        Assert.That(frames.Last().SmearArcsec, Is.EqualTo(Follower.DriftArcsecPerSec(path, MountDrive.Stopped, frames.Last().Middle.UnixSeconds) * 20).Within(0.01));
    }

    [Test]
    public async Task AStarIsFollowedAtTheSiderealRate() {
        var now = Timestamp();
        var mount = new SimMount(now);
        var follower = new Follower(mount, new Star(), 60, () => mount.Now);

        var frames = await TakeAsync(follower, mount, 10, 60);

        Assert.That(follower.Drive, Is.EqualTo(MountDrive.Sidereal));
        Assert.That(mount.Slews, Is.EqualTo(1), "one slew, then the stars hold still");
        Assert.That(frames.Select(f => f.OffArcsec), Has.All.LessThan(1));
        Assert.That(frames.Select(f => f.SmearArcsec), Has.All.LessThan(0.01));
    }

    [Test]
    public async Task AMountThatCannotStopTracksAndRepointsEveryFrameAndSaysHowMuchItSmears() {
        var now = Timestamp();
        var mount = new SimMount(now) { Offers = new() { MountDrive.Sidereal } };
        var follower = new Follower(mount, Geo(now), 60, () => mount.Now);

        var frames = await TakeAsync(follower, mount, 5, 5);

        Assert.That(follower.Drive, Is.EqualTo(MountDrive.Sidereal), "the only drive it has");
        Assert.That(frames.Select(f => f.OffArcsec), Has.All.LessThan(60), "aimed so the middle of each frame is on it");
        Assert.That(frames.Select(f => f.SmearArcsec), Has.All.EqualTo(75).Within(2), "15″ a second against the stars, five seconds");
        Assert.That(frames.All(f => f.Repointed), Is.True, "the satellite runs off a tracking mount in seconds");
    }

    [Test]
    public async Task ItLearnsWhatRepointingCostsAndAimsAheadByIt() {
        var now = Timestamp();
        // a slow mount with long settling: the first aim misses by the time it guessed wrong
        var mount = new SimMount(now) { SlewDegPerSec = 1.0, SettleSeconds = 12.0 };
        var follower = new Follower(mount, Geo(now, inclinationDeg: 2), 30, () => mount.Now);

        var first = await follower.ReadyAsync(10, CancellationToken.None);
        Assert.That(first.OffArcsec, Is.LessThan(30));
        Assert.That(mount.Slews, Is.InRange(2, 4), "acquired in a few tries");
        Assert.That(follower.Costs.SettleSeconds, Is.EqualTo(12.0).Within(0.5), "settling learned from the short correction");

        // later re-points land first time
        mount.Now += 600;
        var slews = mount.Slews;
        var later = await follower.ReadyAsync(10, CancellationToken.None);
        Assert.That(later.Repointed, Is.True);
        Assert.That(mount.Slews - slews, Is.EqualTo(1), "one re-point, aimed ahead by what it learned");
    }

    [Test]
    public async Task WhatTheMountWasLearnedToCostCarriesToTheNextTargetAndOnlyMeasuredCostsAreSaid() {
        var now = Timestamp();
        var mount = new SimMount(now) { SlewDegPerSec = 1.0, SettleSeconds = 12.0 };
        var costs = new SlewCosts();
        Assert.That((costs.MeasuredSettleSeconds, costs.MeasuredSlewDegPerSec), Is.EqualTo(((double?)null, (double?)null)), "first guesses are not measurements");

        var first = new Follower(mount, Geo(now, inclinationDeg: 2), 30, () => mount.Now, costs);
        await first.ReadyAsync(10, CancellationToken.None);
        Assert.That(costs.MeasuredSlewDegPerSec, Is.Not.Null, "the long acquiring slew measured the speed");
        Assert.That(costs.MeasuredSettleSeconds, Is.EqualTo(12.0).Within(0.5), "the short correction measured the settling");

        // another satellite, far from the first: the new follower aims by what this mount was learned to cost
        mount.Now += 600;
        var slews = mount.Slews;
        var second = new Follower(mount, Geo(mount.Now, longitudeDeg: Lon - 30, inclinationDeg: 2), 30, () => mount.Now, costs);
        Assert.That(second.Costs, Is.SameAs(costs));
        var frame = await second.ReadyAsync(10, CancellationToken.None);
        Assert.That(frame.OffArcsec, Is.LessThan(30));
        Assert.That(mount.Slews - slews, Is.LessThanOrEqualTo(2), $"acquired without relearning ({costs})");
    }

    [Test]
    public async Task AFollowersSlewsGoThroughThePilotAndAreKeptAsItsOwn() {
        var now = Timestamp();
        var mount = new SimMount(now);
        var dir = Path.Combine(Path.GetTempPath(), "obs-pointing-" + Guid.NewGuid().ToString("N"));

        try {
            var journal = new PointingJournal(dir, TimeZoneInfo.Utc);
            var pilot = new OtaPilot(journal, () => mount.Now);
            var path = Geo(now);
            var follower = new Follower(mount, path, 60, () => mount.Now, pilot: pilot) { TaskId = "sat-task" };
            Assert.That(follower.Pilot, Is.SameAs(pilot));

            await TakeAsync(follower, mount, 3, 10);

            var slews = journal.Read().Cast<SlewEntry>().ToList();
            Assert.That(slews, Has.Count.EqualTo(mount.Slews).And.Count.GreaterThan(0));
            Assert.That(slews.Select(s => (s.By, s.AskedFrame, s.ThenDrive, s.TaskId, s.Target)).Distinct(), Is.EqualTo(new[] { (SlewBy.Follow, SkyFrame.OfDate, (MountDrive?)MountDrive.Stopped, "sat-task", path.Describe) }));
            Assert.That(slews.All(s => s.After != null && s.StartedAt < s.At), Is.True);
        } finally {
            if (Directory.Exists(dir)) {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    [Test]
    public async Task AnInclinedGeostationarySatelliteIsHeldStillWithRatesSetAgainEveryFrame() {
        var now = Timestamp();
        var path = Geo(now, inclinationDeg: 5);

        // stopped, it drifts across a long frame
        var stoppedMount = new SimMount(now);
        var stopped = await TakeAsync(new Follower(stoppedMount, path, 60, () => stoppedMount.Now), stoppedMount, 3, 30);
        Assert.That(stopped.Select(f => f.Drive), Is.All.EqualTo(MountDrive.Stopped));
        Assert.That(stopped.Select(f => f.SmearArcsec), Is.All.GreaterThan(20), "about 1.3″/s over 30 s");

        // set rates, it stands still
        var mount = new SimMount(now) { CanSetRates = true };
        var follower = new Follower(mount, path, 60, () => mount.Now);
        var frames = await TakeAsync(follower, mount, 3, 30);
        Assert.That(frames.Select(f => f.Drive), Is.All.EqualTo(MountDrive.Rates));
        Assert.That(frames.Select(f => f.SmearArcsec), Is.All.LessThan(0.5), "only how its motion bends over the frame is left");
        Assert.That(frames.Select(f => f.OffArcsec), Is.All.LessThan(60), "on it at mid-exposure, within the tolerance");
        Assert.That(mount.RatesSet, Has.Count.GreaterThanOrEqualTo(3), "set again for every frame");

        // against the stars, a geostationary satellite runs at about the sidereal rate in right ascension
        var rates = frames[0].Rates!.Value;
        var motion = follower.MeanMotion(frames[0].Middle.UnixSeconds - 15, 30);
        Assert.That(rates.RaDegPerSec * 3600, Is.EqualTo(motion.RaDegPerSec * 3600).Within(0.01).And.EqualTo(15.04).Within(0.5));
        Assert.That(follower.Costs.RatesFailure, Is.Null);

        var cards = frames[0].Cards.ToDictionary(c => c.Key, c => c.Value);
        Assert.That(cards["MNTDRIVE"], Is.EqualTo("rates"));
        Assert.That((double)cards["RATERA"]!, Is.EqualTo(rates.RaDegPerSec * 3600).Within(1e-3));
        Assert.That(cards.ContainsKey("RATEDEC"), Is.True);

        // done: the mount tracks the stars from where it stands, rather than wandering off along the satellite
        await follower.ReleaseAsync(CancellationToken.None);
        Assert.That((follower.Drive, mount.Drive, mount.Rates), Is.EqualTo((MountDrive.Sidereal, MountDrive.Sidereal, (0.0, 0.0))));
        Assert.That(mount.RatesSet[^1], Is.EqualTo((0.0, 0.0)));
    }

    [Test]
    public async Task RatesAreSetOnlyWhenTheMountsOwnDrivesWouldSmear() {
        var now = Timestamp();

        // kept on station: stopped holds it to a hundredth of an arcsecond a second, and needs no setting again
        var mount = new SimMount(now) { CanSetRates = true };
        var frames = await TakeAsync(new Follower(mount, Geo(now), 60, () => mount.Now), mount, 2, 30);
        Assert.That(frames.Select(f => f.Drive), Is.All.EqualTo(MountDrive.Stopped));
        Assert.That(mount.RatesSet, Is.Empty);

        // a mount that cannot stop holds it with rates instead
        var tracksOnly = new SimMount(now) { CanSetRates = true, Offers = new() { MountDrive.Sidereal } };
        var held = await TakeAsync(new Follower(tracksOnly, Geo(now), 60, () => tracksOnly.Now), tracksOnly, 2, 30);
        Assert.That(held.Select(f => f.Drive), Is.All.EqualTo(MountDrive.Rates));
        Assert.That(held.Select(f => f.SmearArcsec), Is.All.LessThan(0.5));
    }

    [Test]
    public async Task RatesTheDriverRefusesAreNotSetAgainAndTheSatelliteIsFollowedByPointingAgain() {
        var now = Timestamp();
        var mount = new SimMount(now) { CanSetRates = true, RefusesRatesAbove = 0 };
        var follower = new Follower(mount, Geo(now, inclinationDeg: 5), 60, () => mount.Now);

        var frames = await TakeAsync(follower, mount, 3, 30);
        Assert.That(frames.Select(f => f.Drive), Is.All.EqualTo(MountDrive.Stopped));
        Assert.That(frames.Select(f => f.OffArcsec), Is.All.LessThan(60));
        Assert.That(mount.Refusals, Is.EqualTo(1), "asked once");
        Assert.That(follower.Costs.RatesFailure, Does.Match(@"refused rates of RA \+14\.9\d*″/s, Dec \+1\.\d+″/s"));
        Assert.That(follower.Costs.RatesLimitDegPerSec, Is.GreaterThan(0));

        // what the mount was found to do carries to the next satellite
        var next = new Follower(mount, Geo(mount.Now, longitudeDeg: Lon - 10, inclinationDeg: 5), 60, () => mount.Now, follower.Costs);
        await TakeAsync(next, mount, 1, 30);
        Assert.That(mount.Refusals, Is.EqualTo(1));
    }

    [Test]
    public async Task AMountThatDoesNotKeepToItsRatesIsCaughtAndSaidWhatItDid() {
        var now = Timestamp();
        // a driver that takes the sign the wrong way
        var mount = new SimMount(now) { CanSetRates = true, RatesKept = -1 };
        var follower = new Follower(mount, Geo(now, inclinationDeg: 5), 60, () => mount.Now);

        var frames = await TakeAsync(follower, mount, 3, 30);
        Assert.That(frames[0].Drive, Is.EqualTo(MountDrive.Rates), "it takes them, and the first frame is lost");
        Assert.That(frames[0].OffArcsec, Is.GreaterThan(60));
        Assert.That(follower.Costs.RatesFailure, Does.Contain("did not keep to the rates").And.Match(@"asked RA \+14\.9\d*″/s, Dec \+1\.\d+″/s, it moved RA -14\.9\d*″/s, Dec -1\.\d+″/s"));
        Assert.That(frames.Skip(1).Select(f => (f.Drive, f.OffArcsec < 60)), Is.All.EqualTo((MountDrive.Stopped, true)), "then pointed again and stopped");
    }

    [Test]
    public async Task AMountIsJudgedAcrossFramesShorterThanItTakesToJudgeIt() {
        var now = Timestamp();
        // frames four seconds apart, rates set again before each: judged over several, from where it first stood
        var mount = new SimMount(now) { CanSetRates = true, RatesKept = -1 };
        var follower = new Follower(mount, Geo(now, inclinationDeg: 5), 60, () => mount.Now);

        var frames = await TakeAsync(follower, mount, 6, 1);
        Assert.That(follower.Costs.RatesFailure, Does.Contain("did not keep to the rates"));
        Assert.That(frames[^1].Drive, Is.EqualTo(MountDrive.Stopped));

        // one that keeps to them is never doubted
        var good = new SimMount(now) { CanSetRates = true };
        var trusted = new Follower(good, Geo(now, inclinationDeg: 5), 60, () => good.Now);
        var held = await TakeAsync(trusted, good, 12, 1);
        Assert.That(trusted.Costs.RatesFailure, Is.Null);
        Assert.That(held.Select(f => f.Drive), Is.All.EqualTo(MountDrive.Rates));
    }

    [Test]
    public void ASatelliteBelowTheHorizonRisesWhenItRises() {
        var now = Timestamp();
        var (l1, l2) = Satellites.Overhead(90101, now + 1200, Lat, Lon);
        var path = new SatellitePath(Tle.Parse(l1, l2), Site);
        var follower = new Follower(new SimMount(now), path, 60, () => now);
        Assert.That(path.At(now).AltDeg, Is.LessThan(0), "twenty minutes before it passes overhead it is below the horizon");
        var rises = follower.RisesAt(now, now + 1800, 10);
        Assert.That(rises, Is.Not.Null);
        Assert.That(path.At(rises!.Value).AltDeg, Is.EqualTo(10).Within(0.5));
        Assert.That(rises.Value, Is.GreaterThan(now + 1200 - 600).And.LessThan(now + 1200));
        Assert.That(follower.RisesAt(now, now + 300, 10), Is.Null, "not in the next five minutes");
    }

    private static double Timestamp() => Protocol.Timestamp.Now();
}
