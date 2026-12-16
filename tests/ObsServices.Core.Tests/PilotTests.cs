using System.Text.Json.Nodes;
using NUnit.Framework;
using ObsServices.Core.Devices;
using ObsServices.Core.Pilot;
using ObsServices.Core.Protocol;
using ObsServices.Core.Sky;

namespace ObsServices.Core.Tests;

/// <summary>OTA_pilot's pointing journal: every slew and frame kept, on disk, a file a night.</summary>
public class PilotTests {
    private string dir = string.Empty;

    [SetUp]
    public void SetUp() {
        dir = Path.Combine(Path.GetTempPath(), "obs-pointing-" + Guid.NewGuid().ToString("N"));
    }

    [TearDown]
    public void TearDown() {
        try {
            if (Directory.Exists(dir)) {
                Directory.Delete(dir, recursive: true);
            } else if (File.Exists(dir)) {
                File.Delete(dir);
            }
        } catch (IOException) {
        }
    }

    private static double Unix(string iso) => DateTimeOffset.Parse(iso, System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds() / 1000.0;

    /// <summary>A mount that refuses every slew with what it is given to throw.</summary>
    private sealed class RefusingMount : IMountDevice {
        private readonly Exception refusal;

        public RefusingMount(Exception refusal) => this.refusal = refusal;

        public EndpointInfo? Endpoint => null;

        public MountReading Read() => new(true, MountState.Tracking, 10, 20, 30, 20, 30, 45, 180, PierSide.West);

        public Task SlewAsync(double raJ2000Deg, double decJ2000Deg, CancellationToken cancellationToken) => Task.FromException(refusal);

        public Task SetTrackingAsync(bool enabled, CancellationToken cancellationToken) => Task.CompletedTask;

        public Task ParkAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task UnparkAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private static ImageCaptured Frame(double capturedAt, ImageKind kind = ImageKind.Light, JsonObject? header = null) => new() {
        Hash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
        Kind = kind,
        Camera = "cam",
        CapturedAt = capturedAt,
        ExposureS = 10,
        TaskId = "t1",
        FrameIndex = 0,
        Filter = "L",
        Header = header,
    };

    [Test]
    public async Task EverySlewIsKeptWithWhatWasAskedAndWhatTheMountSaid() {
        var journal = new PointingJournal(dir, TimeZoneInfo.Utc);
        var now = Unix("2026-12-15T05:00:00Z");
        var mount = new FollowerTests.SimMount(now);
        var pilot = new OtaPilot(journal, () => mount.Now);
        var before = mount.Read();

        var entry = await pilot.SlewAsync(mount, Aim.J2000(100, 20, SlewBy.Task) with { TaskId = "t1", Target = "a star" }, CancellationToken.None);

        Assert.That((entry.By, entry.TaskId, entry.Target, entry.Asked, entry.AskedFrame), Is.EqualTo((SlewBy.Task, "t1", "a star", new SkyPoint(100, 20), SkyFrame.J2000)));
        Assert.That(entry.StartedAt, Is.EqualTo(now));
        var distance = Astro.SeparationDeg(before.RightAscensionJ2000Deg!.Value, before.DeclinationJ2000Deg!.Value, 100, 20);
        Assert.That(entry.DistanceDeg, Is.EqualTo(distance).Within(1e-9));
        Assert.That(entry.At - now, Is.EqualTo(distance / mount.SlewDegPerSec + mount.SettleSeconds).Within(0.01), "settled when the mount said it had");
        Assert.That(entry.Before, Is.EqualTo(before));
        Assert.That(entry.After!.RightAscensionJ2000Deg, Is.EqualTo(100).Within(1e-4));
        Assert.That(entry.After.DeclinationJ2000Deg, Is.EqualTo(20).Within(1e-4));
        Assert.That(entry.Error, Is.Null);
        Assert.That(pilot.LastSlew, Is.SameAs(entry));

        // a line in the night's file, read back as it was
        Assert.That(File.Exists(Path.Combine(dir, "pointing-2026-12-14.jsonl")), Is.True, "05:00 UTC is the night of the 14th");
        var line = File.ReadAllLines(Path.Combine(dir, "pointing-2026-12-14.jsonl")).Single();
        Assert.That(line, Does.StartWith("{\"kind\":\"slew\""));
        Assert.That(line, Does.Contain("\"asked_frame\":\"j2000\"").And.Contain("\"state\":\"tracking\""));
        Assert.That(journal.Read(), Is.EqualTo(new PointingEntry[] { entry }));
    }

    [Test]
    public async Task ASlewThatFailsIsKeptAndStillFails() {
        var journal = new PointingJournal(dir, TimeZoneInfo.Utc);
        var pilot = new OtaPilot(journal);

        var refused = Assert.ThrowsAsync<InvalidOperationException>(() => pilot.SlewAsync(new RefusingMount(new InvalidOperationException("below the horizon")), Aim.J2000(1, 2, SlewBy.GoTo), CancellationToken.None));
        Assert.That(refused!.Message, Is.EqualTo("below the horizon"));
        Assert.ThrowsAsync<OperationCanceledException>(() => pilot.SlewAsync(new RefusingMount(new OperationCanceledException()), Aim.J2000(3, 4, SlewBy.GoTo), CancellationToken.None));

        var slews = journal.Read().Cast<SlewEntry>().ToList();
        Assert.That(slews.Select(s => s.Error), Is.EqualTo(new[] { "below the horizon", "cancelled" }));
        Assert.That(slews.Select(s => s.After?.PierSide), Is.EqualTo(new PierSide?[] { PierSide.West, PierSide.West }), "where it was left is said too");
    }

    [Test]
    public void ASlewTheHostMadeIsKeptAsTheHosts() {
        var journal = new PointingJournal(dir, TimeZoneInfo.Utc);
        var pilot = new OtaPilot(journal, () => Unix("2026-12-15T22:00:00Z"));

        var entry = pilot.HostSlewed(new RefusingMount(new Exception()), new HostSlew(31, 41, 30, 40));

        Assert.That((entry.By, entry.Asked, entry.From, entry.StartedAt, entry.Before), Is.EqualTo((SlewBy.Host, new SkyPoint(31, 41), new SkyPoint(30, 40), (double?)null, (MountReading?)null)));
        Assert.That(entry.DistanceDeg, Is.EqualTo(Astro.SeparationDeg(30, 40, 31, 41)).Within(1e-9));
        Assert.That(entry.After!.PierSide, Is.EqualTo(PierSide.West));
        Assert.That(journal.Read(), Is.EqualTo(new PointingEntry[] { entry }));
    }

    [Test]
    public async Task FramesAreKeptWithTheSlewThatHadSettledWhenTheShutterOpened() {
        var journal = new PointingJournal(dir, TimeZoneInfo.Utc);
        var now = Unix("2026-12-15T05:00:00Z");
        var mount = new FollowerTests.SimMount(now);
        var pilot = new OtaPilot(journal, () => mount.Now);

        var first = await pilot.SlewAsync(mount, Aim.J2000(100, 20, SlewBy.Task), CancellationToken.None);
        var openedAfterFirst = mount.Now + 3;
        mount.Now += 60;
        var second = await pilot.SlewAsync(mount, Aim.J2000(110, 25, SlewBy.Task), CancellationToken.None);

        // heard of only after the next slew: still the first's
        var header = new JsonObject { ["OBJECT"] = "a star", ["RA"] = 100.001, ["PIERSIDE"] = "East", ["GAIN"] = 100, ["FOCPOS"] = 1234 };
        var early = pilot.Frame(Frame(openedAfterFirst, header: header))!;
        Assert.That((early.SlewId, early.SinceSlewS), Is.EqualTo((first.Id, (double?)3.0)));
        var late = pilot.Frame(Frame(mount.Now + 1))!;
        Assert.That((late.SlewId, late.SinceSlewS), Is.EqualTo((second.Id, (double?)1.0)));

        // the cards that bear on pointing, not the rest
        Assert.That(early.Header!.Select(kv => kv.Key), Is.EquivalentTo(new[] { "OBJECT", "RA", "PIERSIDE", "FOCPOS" }));
        Assert.That(late.Header, Is.Null);

        // calibration frames point nowhere
        Assert.That(pilot.Frame(Frame(mount.Now + 2, ImageKind.Flat)), Is.Null);
        Assert.That(pilot.Frame(Frame(mount.Now + 2, ImageKind.Dark)), Is.Null);

        var frames = journal.Read().OfType<FrameEntry>().ToList();
        Assert.That(frames.Select(f => f.Hash), Is.EqualTo(new[] { early.Hash, late.Hash }));
        var kept = frames[0];
        Assert.That((kept.At, kept.ImageKind, kept.ExposureS, kept.TaskId, kept.FrameIndex, kept.Filter), Is.EqualTo((openedAfterFirst, ImageKind.Light, 10.0, "t1", (int?)0, "L")));
        Assert.That(kept.Header!["RA"]!.GetValue<double>(), Is.EqualTo(100.001));
        Assert.That(kept.Header["PIERSIDE"]!.GetValue<string>(), Is.EqualTo("East"), "header cards keep their own names");
    }

    [Test]
    public void ANightRunsFromNoonToNoonWhereverTheMachineIs() {
        var utc = new PointingJournal(dir, TimeZoneInfo.Utc);
        Assert.That(utc.NightOf(Unix("2026-12-15T23:00:00Z")), Is.EqualTo("2026-12-15"));
        Assert.That(utc.NightOf(Unix("2026-12-16T03:00:00Z")), Is.EqualTo("2026-12-15"));
        Assert.That(utc.NightOf(Unix("2026-12-16T12:00:00Z")), Is.EqualTo("2026-12-16"));

        var pacific = new PointingJournal(dir, TimeZoneInfo.CreateCustomTimeZone("test-8", TimeSpan.FromHours(-8), "test-8", "test-8"));
        Assert.That(pacific.NightOf(Unix("2026-12-16T06:00:00Z")), Is.EqualTo("2026-12-15"), "22:00 local");
        Assert.That(pacific.NightOf(Unix("2026-12-16T19:59:00Z")), Is.EqualTo("2026-12-15"), "11:59 local the next morning");
        Assert.That(pacific.NightOf(Unix("2026-12-16T20:00:00Z")), Is.EqualTo("2026-12-16"), "noon local");

        var pilot = new OtaPilot(pacific);
        pilot.Frame(Frame(Unix("2026-12-16T06:00:00Z")));
        pilot.Frame(Frame(Unix("2026-12-16T13:00:00Z")));
        pilot.Frame(Frame(Unix("2026-12-16T21:00:00Z")));
        Assert.That(Directory.GetFiles(dir).Select(Path.GetFileName), Is.EquivalentTo(new[] { "pointing-2026-12-15.jsonl", "pointing-2026-12-16.jsonl" }));
        Assert.That(File.ReadAllLines(Path.Combine(dir, "pointing-2026-12-15.jsonl")), Has.Length.EqualTo(2));
        Assert.That(pacific.Read().Select(e => e.At), Is.Ordered, "oldest night first");
    }

    [Test]
    public async Task AJournalThatCannotBeWrittenSaysSoOnceAndTheSlewsGoOn() {
        // where the directory should be, a file
        File.WriteAllText(dir, "in the way");
        var journal = new PointingJournal(dir, TimeZoneInfo.Utc);
        var said = new List<string>();
        journal.Failed += said.Add;
        var mount = new FollowerTests.SimMount(Unix("2026-12-15T05:00:00Z"));
        var pilot = new OtaPilot(journal, () => mount.Now);

        await pilot.SlewAsync(mount, Aim.J2000(100, 20, SlewBy.GoTo), CancellationToken.None);
        var second = await pilot.SlewAsync(mount, Aim.J2000(120, 20, SlewBy.GoTo), CancellationToken.None);
        pilot.Frame(Frame(mount.Now + 1));

        Assert.That(mount.Slews, Is.EqualTo(2));
        Assert.That(pilot.LastSlew, Is.SameAs(second), "remembered for frames all the same");
        Assert.That(said, Has.Count.EqualTo(1));
        Assert.That(said[0], Does.Contain(dir));
        Assert.That(journal.LastError, Is.Not.Null);

        // the way cleared: written again, and a later failure would be said again
        File.Delete(dir);
        await pilot.SlewAsync(mount, Aim.J2000(100, 20, SlewBy.GoTo), CancellationToken.None);
        Assert.That(journal.LastError, Is.Null);
        Assert.That(journal.Read().Count(), Is.EqualTo(1));
    }

    [Test]
    public void LinesThatAreNotEntriesArePassedOver() {
        Directory.CreateDirectory(dir);
        File.WriteAllLines(Path.Combine(dir, "pointing-2026-12-15.jsonl"), new[] {
            "{\"kind\":\"slew\",\"at\":1.5,\"id\":\"a\",\"by\":\"task\"}",
            "{\"kind\":\"slew\",\"at\":2.5,\"id\":\"b\",\"by\":\"host\",\"a_field_from_later\":[1,2]}",
            "{\"kind\":\"solve\",\"at\":3.5}",
            "{\"kind\":\"frame\",\"at\":4.5,\"hash\":",
            "",
            "not json",
            "{\"kind\":\"frame\",\"at\":5.5,\"hash\":\"h\",\"image_kind\":\"light\",\"exposure_s\":2}",
        });

        var read = new PointingJournal(dir).Read().ToList();
        Assert.That(read.Select(e => e.At), Is.EqualTo(new[] { 1.5, 2.5, 5.5 }));
        Assert.That(((SlewEntry)read[1]).By, Is.EqualTo(SlewBy.Host));
        Assert.That(((FrameEntry)read[2]).ImageKind, Is.EqualTo(ImageKind.Light));
    }
}
