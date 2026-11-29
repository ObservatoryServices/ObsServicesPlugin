using System.IO.Compression;
using System.Text;
using System.Text.Json;
using NUnit.Framework;
using ObsServices.Core.Logging;
using ObsServices.Core.Protocol;

namespace ObsServices.Core.Tests;

/// <summary>The log spool on its own: files, floors, cursors and what a crash leaves.</summary>
public class LogSpoolTests {
    private string dir = string.Empty;
    private double now = 1_800_000_000;

    [SetUp]
    public void SetUp() {
        dir = Path.Combine(Path.GetTempPath(), "obs-logspool-" + Guid.NewGuid().ToString("N")[..8]);
    }

    [TearDown]
    public void TearDown() {
        try {
            Directory.Delete(dir, true);
        } catch (IOException) {
        }
    }

    private static (LogMeta Meta, List<LogLine> Lines) Unpack(byte[] body) {
        using var gz = new GZipStream(new MemoryStream(body), CompressionMode.Decompress);
        using var reader = new StreamReader(gz, Encoding.UTF8);
        var text = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var head = JsonDocument.Parse(text[0]).RootElement.GetProperty("meta");
        var meta = head.Deserialize<LogMeta>(ProtocolJson.Options)!;
        return (meta, text.Skip(1).Select(l => JsonSerializer.Deserialize<LogLine>(l, ProtocolJson.Options)!).ToList());
    }

    [Test]
    public void LinesAreNumberedFilteredByFloorAndTakenInOrder() {
        using var spool = new LogSpool(dir, () => now, "run-a");
        spool.SetLevel("nina", LogLevel.Info);
        spool.SetLevel("plugin", LogLevel.Debug);
        spool.Write(LogLevel.Debug, "nina.camera", "chatter");
        spool.Write(LogLevel.Info, "nina.camera", "exposing", task: "t1");
        spool.Write(LogLevel.Debug, "plugin.socket", "sent 3", fields: new Dictionary<string, object?> { ["bytes"] = 3 });
        spool.Write(LogLevel.Trace, "plugin.socket", "too fine");
        Assert.That(spool.Written, Is.EqualTo(4));
        Assert.That(spool.Streams(), Is.EqualTo(new[] { "run-a" }));

        var batch = spool.Next("run-a", 1 << 20)!;
        Assert.That(batch.Lines.Select(l => (l.Seq, l.Source, l.Msg)), Is.EqualTo(new[] { (2L, "nina.camera", "exposing"), (3L, "plugin.socket", "sent 3") }));
        Assert.That(batch.Through, Is.EqualTo(4), "the trace line under the floor is passed over too");
        Assert.That(batch.More, Is.False);
        var (meta, lines) = Unpack(batch.Body());
        Assert.That(meta.Run, Is.EqualTo("run-a"));
        Assert.That(meta.Levels, Is.EqualTo(new Dictionary<string, LogLevel> { ["nina"] = LogLevel.Info, ["plugin"] = LogLevel.Debug }));
        Assert.That((lines[0].Task, lines[0].T, lines[1].Fields!["bytes"]!.ToString()), Is.EqualTo(("t1", now, "3")));

        spool.Taken(batch);
        Assert.That(spool.Next("run-a", 1 << 20), Is.Null, "nothing waits");
        Assert.That(spool.PendingBytes, Is.EqualTo(0));
        spool.Write(LogLevel.Warn, "nina", "later");
        Assert.That(spool.Next("run-a", 1 << 20)!.Lines.Single().Seq, Is.EqualTo(5));
    }

    [Test]
    public void ABoostLowersTheFloorUntilItEndsAndTheServiceFloorRaisesIt() {
        using var spool = new LogSpool(dir, () => now, "run-b");
        spool.SetLevel("nina", LogLevel.Info);
        Assert.That(spool.FloorFor("nina.camera"), Is.EqualTo(LogLevel.Info));
        Assert.That(spool.FloorFor("other"), Is.EqualTo(LogLevel.Info), "the default");

        spool.Boost("nina", LogLevel.Trace, now + 60);
        Assert.That(spool.FloorFor("nina.camera"), Is.EqualTo(LogLevel.Trace));
        Assert.That(spool.FloorFor("plugin"), Is.EqualTo(LogLevel.Info), "a boost covers its prefix only");
        spool.Write(LogLevel.Debug, "nina.camera", "detail");
        var batch = spool.Next("run-b", 1 << 20)!;
        Assert.That(batch.Lines.Single().Msg, Is.EqualTo("detail"));
        Assert.That(batch.Meta.Levels!["nina"], Is.EqualTo(LogLevel.Trace), "what the source sends now");
        spool.Taken(batch);

        now += 61;
        Assert.That(spool.FloorFor("nina.camera"), Is.EqualTo(LogLevel.Info), "the boost ended");
        spool.Boost("nina", LogLevel.Trace, now + 10 * Logs.MaxBoostSeconds);
        now += Logs.MaxBoostSeconds + 1;
        Assert.That(spool.FloorFor("nina.camera"), Is.EqualTo(LogLevel.Info), "an hour at most, whatever was asked");

        spool.SetServiceFloor(LogLevel.Warn, now + 100);
        spool.Write(LogLevel.Info, "nina", "budget spent");
        spool.Write(LogLevel.Error, "nina", "still heard");
        Assert.That(spool.Next("run-b", 1 << 20)!.Lines.Select(l => l.Msg), Is.EqualTo(new[] { "still heard" }));
        now += 101;
        spool.Write(LogLevel.Info, "nina", "lifted");
        Assert.That(spool.Next("run-b", 1 << 20)!.Lines.Select(l => l.Msg), Is.EqualTo(new[] { "budget spent", "still heard", "lifted" }), "the batch was not taken: it is offered again, at the floor of now");
    }

    [Test]
    public void BatchesAreBoundedAndTheRestFollows() {
        using var spool = new LogSpool(dir, () => now, "run-c");

        for (var i = 0; i < 100; i++) {
            spool.Write(LogLevel.Info, "nina", new string('x', 1000));
        }

        var first = spool.Next("run-c", 20_000)!;
        Assert.That(first.Lines.Count, Is.InRange(10, 20));
        Assert.That(first.More, Is.True);
        spool.Taken(first);
        var total = first.Lines.Count;

        while (true) {
            var b = spool.Next("run-c", 20_000);

            if (b == null) {
                break;
            }

            Assert.That(b.Lines[0].Seq, Is.EqualTo(total + 1), "no line twice, none skipped");
            total += b.Lines.Count;
            spool.Taken(b);
        }

        Assert.That(total, Is.EqualTo(100));
    }

    [Test]
    public void TheNextRunShipsWhatTheLastOneLeftAndTheDetailOfACrash() {
        // a run that ended cleanly, half shipped
        using (var clean = new LogSpool(dir, () => now, "run-1")) {
            clean.SetLevel("nina", LogLevel.Info);
            clean.Write(LogLevel.Info, "nina", "shipped");
            clean.Taken(clean.Next("run-1", 1 << 20)!);
            clean.Write(LogLevel.Info, "nina", "left behind");
            clean.MarkEnded();
        }

        // a run that died: debug lines before the end, one far earlier
        now += 100;
        using (var crashed = new LogSpool(dir, () => now, "run-2")) {
            crashed.SetLevel("nina", LogLevel.Info);
            crashed.Write(LogLevel.Debug, "nina", "long before");
            now += 3600;
            crashed.Write(LogLevel.Debug, "nina.camera", "just before");
            crashed.Write(LogLevel.Info, "nina", "last words");
            crashed.Taken(crashed.Next("run-2", 1 << 20)!);
            crashed.Write(LogLevel.Debug, "nina", "unflushed-but-flushed");
            // no MarkEnded: the process died
        }

        now += 10;
        using var next = new LogSpool(dir, () => now, "run-3");
        next.SetLevel("nina", LogLevel.Info);
        next.Write(LogLevel.Info, "nina", "fresh");
        Assert.That(next.Streams(), Is.EqualTo(new[] { "run-1", "run-2", "run-2-crash", "run-3" }), "oldest first, the crash detail beside its run, this run last");

        var b1 = next.Next("run-1", 1 << 20)!;
        Assert.That(b1.Lines.Select(l => l.Msg), Is.EqualTo(new[] { "left behind" }), "the cursor survived the restart");
        next.Taken(b1);
        Assert.That(File.Exists(Path.Combine(dir, "run-1.log")), Is.False, "fully shipped and over: gone");

        var b2 = next.Next("run-2", 1 << 20)!;
        Assert.That(b2.Lines, Is.Empty, "its last line was under the floor");
        next.Taken(b2);
        Assert.That(File.Exists(Path.Combine(dir, "run-2.log")), Is.False);

        var crash = next.Next("run-2-crash", 1 << 20)!;
        Assert.That(crash.Lines.Select(l => (l.Seq, l.Source, l.Msg)), Is.EqualTo(new[] { (1L, "nina.camera", "just before"), (2L, "nina", "unflushed-but-flushed") }), "the last quarter hour under the floor, renumbered as a stream of its own");
        Assert.That(crash.Meta.Run, Is.EqualTo("run-2-crash"));
        next.Taken(crash);
        Assert.That(File.Exists(Path.Combine(dir, "run-2-crash.log")), Is.False);

        Assert.That(next.Next("run-3", 1 << 20)!.Lines.Single().Msg, Is.EqualTo("fresh"));
        Assert.That(next.Streams(), Is.EqualTo(new[] { "run-3" }));
    }

    [Test]
    public void TheCrashDetailOfALongRunIsReadWhole() {
        using (var crashed = new LogSpool(dir, () => now, "run-long")) {
            crashed.SetLevel("nina", LogLevel.Info);

            for (var i = 0; i < 2000; i++) {
                crashed.Write(LogLevel.Debug, "nina", new string('d', 200)); // ~500 KB, well past one read buffer
            }

            crashed.Write(LogLevel.Debug, "nina", "the very last");
        }

        using var next = new LogSpool(dir, () => now + 1, "run-after");
        next.SetLevel("nina", LogLevel.Info);
        Assert.That(next.Streams(), Does.Contain("run-long-crash"));
        var total = 0;
        string? last = null;

        while (next.Next("run-long-crash", 1 << 20) is { } b) {
            total += b.Lines.Count;
            last = b.Lines.LastOrDefault()?.Msg ?? last;
            next.Taken(b);
        }

        Assert.That((total, last), Is.EqualTo((2001, "the very last")));
    }

    [Test]
    public void OldRunsAreDroppedByAgeAndBySize() {
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "run-old.log"), "{\"t\":1,\"seq\":1,\"source\":\"x\",\"msg\":\"m\"}\n");
        File.SetLastWriteTimeUtc(Path.Combine(dir, "run-old.log"), DateTime.UtcNow.AddDays(-30));
        File.WriteAllText(Path.Combine(dir, "run-big.log"), new string('x', 5000));
        File.WriteAllText(Path.Combine(dir, "run-small.log"), "{\"t\":1,\"seq\":1,\"source\":\"x\",\"msg\":\"m\"}\n");
        File.SetLastWriteTimeUtc(Path.Combine(dir, "run-small.log"), DateTime.UtcNow.AddMinutes(-1));
        File.SetLastWriteTimeUtc(Path.Combine(dir, "run-big.log"), DateTime.UtcNow.AddMinutes(-2));
        using var spool = new LogSpool(dir, () => now, "run-now") { Keep = TimeSpan.FromDays(14), MaxBytes = 1000 };
        Assert.That(spool.Streams(), Is.EqualTo(new[] { "run-small", "run-now" }));
        Assert.That(File.Exists(Path.Combine(dir, "run-old.log")), Is.False, "pruned on the first look: too old");
        Assert.That(File.Exists(Path.Combine(dir, "run-big.log")), Is.False, "pruned on the first look: over the cap, oldest first");
        Assert.That(File.Exists(Path.Combine(dir, "run-small.log")), Is.True);
    }
}
