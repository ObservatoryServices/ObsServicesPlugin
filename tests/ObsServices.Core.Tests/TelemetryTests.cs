using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using NUnit.Framework;
using ObsServices.Core.Agent;
using ObsServices.Core.Protocol;
using ObsServices.Core.Telemetry;

namespace ObsServices.Core.Tests;

/// <summary>
/// Telemetry's record as the plugin writes it: the format, hours and segments, carried values and covers, the spool and the
/// service. A port of <c>python/tests/test_telemetry.py</c> in telescope_control; the format is held by the service itself (it
/// reads every block these tests send it) and, where the variable is set, by pyarrow (<c>TELEMETRY_BLOCK_OUT</c>).
/// </summary>
public class TelemetryTests {
    /// <summary>An hour's start, on the hour (seconds).</summary>
    private const long H = 1_796_871_600;

    private const long Us = 1_000_000;

    private string dir = null!;

    [SetUp]
    public void MakeDir() {
        dir = Path.Combine(Path.GetTempPath(), "obs-telemetry-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
    }

    [TearDown]
    public void RemoveDir() {
        try {
            Directory.Delete(dir, recursive: true);
        } catch (IOException) {
        }
    }

    // ---- the format -------------------------------------------------------------------------------------

    private static TelemetryBlock SampleBlock() {
        var f = H * Us;
        var b = new TelemetryBlock("site_x", f, f + 3600 * Us);
        b.Covers.Add((f, f + 1800 * Us));
        b.Covers.Add((f + 1860 * Us, f + 3600 * Us));
        b.Rows.Add(new TelemetryRow("cam.state", f, "idle", true));
        b.Rows.Add(new TelemetryRow("mount.ra_deg", f, 83.5, true));

        for (var i = 0; i < 3600; i++) {
            b.Rows.Add(new TelemetryRow("mount.ra_deg", f + i * Us + 7, 83.5 + i * 0.004_178));
        }

        b.Rows.Add(new TelemetryRow("cam.state", f + 600 * Us, "exposing"));
        b.Rows.Add(new TelemetryRow("dome.slewing", f + 30 * Us, true));
        b.Rows.Add(new TelemetryRow("m1.température", f + 5 * Us, -3));
        return b;
    }

    private static TelemetryBlock Copy(TelemetryBlock b, IEnumerable<TelemetryRow> rows) {
        var c = new TelemetryBlock(b.Site, b.FromUs, b.ToUs);
        c.Covers.AddRange(b.Covers);
        c.Rows.AddRange(rows);
        return c;
    }

    [Test]
    public void ABlockIsOneParquetFileAndTheSameBlockIsAlwaysTheSameBytes() {
        var b = SampleBlock();
        var data = BlockFormat.Write(b);
        Assert.That(data[..4], Is.EqualTo("PAR1"u8.ToArray()));
        Assert.That(data[^4..], Is.EqualTo("PAR1"u8.ToArray()));
        Assert.That(BlockFormat.Write(b), Is.EqualTo(data), "the same block, the same bytes: it is named by its content");
        Assert.That(BlockFormat.Write(Copy(b, Enumerable.Reverse(b.Rows))), Is.EqualTo(data), "whatever order the rows came in");

        // the same channel, moment and kind twice: the last stands
        var twice = Copy(b, b.Rows.Prepend(new TelemetryRow("cam.state", b.FromUs + 600 * Us, "an earlier word")));
        Assert.That(BlockFormat.Write(twice), Is.EqualTo(data));

        // a value that repeats costs next to nothing
        var steady = Copy(b, b.Rows.Concat(Enumerable.Range(0, 3600).Select(i => new TelemetryRow("site.temp_c", b.FromUs + i * Us + 3, 11.5))));
        Assert.That(BlockFormat.Write(steady).Length - data.Length, Is.LessThan(3600 / 4));

        // for a reader of another make: `TELEMETRY_BLOCK_OUT=<path>` keeps the file to be read with pyarrow
        if (Environment.GetEnvironmentVariable("TELEMETRY_BLOCK_OUT") is { Length: > 0 } path) {
            File.WriteAllBytes(path, data);
            var empty = new TelemetryBlock("site_x", b.FromUs, b.ToUs);
            empty.Covers.Add((b.FromUs, b.FromUs + 5 * Us));
            File.WriteAllBytes(path + ".empty", BlockFormat.Write(empty));
        }
    }

    [Test]
    public void WhatIsNotABlockIsRefused() {
        var f = H * Us;
        var ok = new TelemetryBlock("site_x", f, f + 3600 * Us);
        ok.Covers.Add((f, f + 3600 * Us));
        ok.Rows.Add(new TelemetryRow("a.b", f + 1, 1.0));
        BlockFormat.Write(ok);

        foreach (var bad in new[] {
                     new TelemetryRow("a.b", f + 3600 * Us, 1.0), // past the block
                     new TelemetryRow("a.b", f + 5, 1.0, true), // a carried value anywhere but the start
                     new TelemetryRow("a.b", f + 5, double.NaN), // not a measurement
                     new TelemetryRow("a.b", f + 5, double.PositiveInfinity),
                     new TelemetryRow("", f + 5, 1.0), // a channel with no name
                 }) {
            Assert.Throws<ArgumentException>(() => BlockFormat.Write(Copy(ok, new[] { bad })), bad.ToString());
        }
    }

    [Test]
    public void ABlockOfColumnsIsTheSameBytesAsItsRows() {
        // as the service's Python agent tests it: random stretches of floats, integers, bools, text and mixtures, carried values, a
        // sample at the first moment, channels with nothing in the stretch
        var rng = new Random(20261211);
        var names = new[] { "m1.ra_deg", "m1.mode", "dome.slewing", "Z.upper", "a.b", "m1.température", "wx.rain" };

        for (var trial = 0; trial < 60; trial++) {
            var f = H * Us;
            var cols = new TelemetryBlock("site_x", f, f + 3600 * Us);
            var rows = new TelemetryBlock("site_x", f, f + 3600 * Us);
            cols.Covers.Add((f + rng.Next(0, 100) * Us, f + 3600 * Us));
            rows.Covers.AddRange(cols.Covers);

            foreach (var name in names.Where(_ => rng.Next(3) > 0)) {
                var kind = rng.Next(5);

                Value Make() => (kind == 4 ? rng.Next(4) : kind) switch {
                    0 => rng.NextDouble() * 360 - 180,
                    1 => rng.Next(-5, 5),
                    2 => rng.Next(2) == 0,
                    _ => rng.Next(3) == 0 ? "" : "w" + rng.Next(4),
                };

                Value? carried = rng.Next(3) == 0 ? Make() : default(Value?);
                var times = new SortedSet<long>();
                var n = rng.Next(4) == 0 ? 0 : rng.Next(1, 300);

                while (times.Count < n) {
                    times.Add(f + rng.NextInt64(0, 3600 * Us));
                }

                if (rng.Next(4) == 0) {
                    times.Add(f); // measured at the first moment, beside a carried value
                }

                var t = times.ToArray();
                var v = t.Select(_ => Make()).ToArray();
                var from = rng.Next(3) == 0 && t.Length > 2 ? 1 : 0; // a window onto longer lists, as a record hands its series over
                cols.AddChannel(new ChannelColumns(name, carried, t, v, from, t.Length));

                if (carried is { } cv) {
                    rows.Rows.Add(new TelemetryRow(name, f, cv, true));
                }

                for (var i = from; i < t.Length; i++) {
                    rows.Rows.Add(new TelemetryRow(name, t[i], v[i]));
                }
            }

            var shuffled = rows.Rows.OrderBy(_ => rng.Next()).ToList();
            rows.Rows.Clear();
            rows.Rows.AddRange(shuffled);
            var data = BlockFormat.Write(cols);
            Assert.That(data, Is.EqualTo(BlockFormat.Write(rows)), $"trial {trial}");
            Assert.That(cols.Rows, Has.Count.EqualTo(rows.Rows.Count), "unfolded");
            Assert.That(BlockFormat.Write(cols), Is.EqualTo(data), "and once rows, the same bytes");
        }

        // what is not a block is refused as columns too
        var g = H * Us;

        foreach (var bad in new[] {
                     new ChannelColumns("a.b", null, new[] { g + 3600 * Us }, new Value[] { 1.0 }, 0, 1), // past the block
                     new ChannelColumns("a.b", null, new[] { g + 5 }, new Value[] { double.NaN }, 0, 1),
                     new ChannelColumns("a.b", double.PositiveInfinity, Array.Empty<long>(), Array.Empty<Value>(), 0, 0),
                     new ChannelColumns("", 1.0, Array.Empty<long>(), Array.Empty<Value>(), 0, 0),
                     new ChannelColumns("a.b", null, new[] { g + 9, g + 5 }, new Value[] { 1.0, 2.0 }, 0, 2), // out of order
                 }) {
            var b = new TelemetryBlock("site_x", g, g + 3600 * Us);
            b.AddChannel(bad);
            Assert.Throws<ArgumentException>(() => BlockFormat.Write(b), bad.ToString());
        }
    }

    [Test]
    public void ABusyHourIsSealedFromItsColumns() {
        // 20 channels at 10 Hz for an hour: 720,000 samples, the hour that took the Python agent's seal to 220 MB as rows
        var c = new Clock(H);
        var path = Path.Combine(dir, "tlm");
        TelemetryBlock? sealedHour = null;
        using var tel = new TelemetryRecord("http://obs.test", "site_x", "tca_test", path, minFreeBytes: 0, clock: () => c.T, handler: new FakeService()) {
            GapS = null,
            Rng = () => 1.0,
        };
        tel.SealedForTest = (kind, b) => sealedHour = kind == SpoolKind.Block ? b : sealedHour;
        tel.Open();
        var props = new Dictionary<string, Value>();
        var state = new Dictionary<string, Dictionary<string, Value>> { ["m"] = props };

        for (var k = 0; k < 36_000; k++) {
            for (var i = 0; i < 20; i++) {
                props[$"v{i:00}"] = i == 0 ? (Value)(k % 2 == 0) : i == 1 ? (Value)(k % 600 < 300 ? "tracking" : "slewing") : (Value)(Math.Sin(k / 100.0 + i) * 90);
            }

            c.T = H + k / 10.0;
            tel.RecordState(c.T, state);
        }

        c.T = H + 3600 + TelemetryRecord.GraceSDefault + 1;
        GC.Collect();
        var before = GC.GetAllocatedBytesForCurrentThread();
        Assert.That(tel.Tick(), Is.EqualTo(1), "the hour's block");
        var columns = GC.GetAllocatedBytesForCurrentThread() - before;
        var file = tel.Spool.Files().Single(f => f.Kind == SpoolKind.Block);

        // the same hour as rows, as it was written before
        before = GC.GetAllocatedBytesForCurrentThread();
        Assert.That(sealedHour!.Rows, Has.Count.EqualTo(720_000));
        var asRows = BlockFormat.Write(sealedHour);
        var rowsTook = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.That(Sha(asRows), Is.EqualTo(file.Sha), "the same file byte for byte");
        TestContext.Out.WriteLine($"a 720,000-sample hour: sealed from columns {columns / 1e6:0.#} MB allocated, as rows {rowsTook / 1e6:0.#} MB; the block is {file.Size / 1e6:0.##} MB");
        Assert.That(columns, Is.LessThan(48_000_000), "a column at a time, nothing a sample (42 MB when written)");
        Assert.That(columns * 4, Is.LessThan(rowsTook));
    }

    [Test]
    public void TimesAreDeltaPackedAsParquetSays() {
        var rng = new Random(7);
        var cases = new List<long[]> {
            Array.Empty<long>(),
            new[] { 42L },
            new[] { 5L, 5L },
            Enumerable.Range(0, 129).Select(i => H * Us + i * Us).ToArray(), // one past a block
            Enumerable.Range(0, 300).Select(i => H * Us + (long)i * i * 1000 - (i % 7) * 13).ToArray(),
            Enumerable.Range(0, 513).Select(_ => rng.NextInt64(long.MinValue / 4, long.MaxValue / 4)).ToArray(), // wide deltas
            new[] { long.MaxValue, long.MinValue, 0, -1, 1 }, // wrapping
        };

        foreach (var values in cases) {
            Assert.That(UnpackDelta(BlockFormat.DeltaBinaryPacked(values)), Is.EqualTo(values), $"{values.Length} values");
        }
    }

    /// <summary>DELTA_BINARY_PACKED read back, as the format's description says (a reader of our own, for the edges; the service's reader is the proof).</summary>
    private static long[] UnpackDelta(byte[] data) {
        var p = 0;

        ulong Uleb() {
            ulong v = 0;

            for (var shift = 0; ; shift += 7) {
                var b = data[p++];
                v |= (ulong)(b & 0x7F) << shift;

                if (b < 0x80) {
                    return v;
                }
            }
        }

        long Zz() {
            var u = Uleb();
            return (long)(u >> 1) ^ -(long)(u & 1);
        }

        var blockSize = (int)Uleb();
        var minis = (int)Uleb();
        var count = (int)Uleb();
        var first = Zz();
        var o = new List<long>();

        if (count == 0) {
            return o.ToArray();
        }

        o.Add(first);
        var perMini = blockSize / minis;

        while (o.Count < count) {
            var min = Zz();
            var widths = data[p..(p + minis)];
            p += minis;

            for (var m = 0; m < minis && o.Count < count; m++) {
                var bit = 0;
                var start = p;

                for (var i = 0; i < perMini; i++) {
                    ulong v = 0;

                    for (var w = 0; w < widths[m]; w++, bit++) {
                        v |= (ulong)((data[start + (bit >> 3)] >> (bit & 7)) & 1) << w;
                    }

                    if (o.Count < count) {
                        o.Add(unchecked(o[^1] + min + (long)v));
                    }
                }

                p = start + perMini * widths[m] / 8;
            }
        }

        return o.ToArray();
    }

    // ---- recording: hours, segments, carried values, covers ---------------------------------------

    private sealed class Clock {
        public double T;

        public Clock(double t) => T = t;
    }

    /// <summary>The blocks and segments sealed so far, by the name their file has (so the spool's files can be read back without a Parquet reader).</summary>
    private readonly Dictionary<string, TelemetryBlock> sealedBlocks = new();

    private TelemetryRecord Tel(string path, Clock c, FakeService? svc = null, long minFreeBytes = 0, Action<string, string>? say = null, double blockS = TelemetryRecord.BlockS, double segmentS = TelemetryRecord.SegmentS) {
        var tel = new TelemetryRecord("http://obs.test", "site_x", "tca_test", path, blockS, segmentS, minFreeBytes: minFreeBytes, clock: () => c.T, handler: svc ?? new FakeService()) {
            GapS = null,
            Rng = () => 1.0,
            Say = say,
        };
        tel.SealedForTest = (_, b) => {
            try {
                sealedBlocks[Sha(BlockFormat.Write(b))] = b;
            } catch (ArgumentException) {
            }
        };
        return tel;
    }

    private static string Sha(byte[] data) => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    /// <summary>Fake time goes by, the record's beat ticking as it would.</summary>
    private static void RunTo(TelemetryRecord tel, Clock c, double until, double step = 5, Action<double>? each = null) {
        while (c.T < until) {
            c.T = Math.Min(until, c.T + step);
            each?.Invoke(c.T);
            tel.Tick();
        }
    }

    /// <summary>The blocks (or segments) waiting in the spool, read back, oldest first.</summary>
    private List<TelemetryBlock> Files(TelemetryRecord tel, SpoolKind kind) =>
        tel.Spool.Files().Where(f => f.Kind == kind).Select(f => sealedBlocks[f.Sha]).ToList();

    private static List<(long T, Value V)> Rows(TelemetryBlock b, string channel, bool carried = false) =>
        b.Rows.Where(r => r.Channel == channel && r.Carried == carried).OrderBy(r => r.TUs).Select(r => (r.TUs, r.Value)).ToList();

    private static Dictionary<string, Dictionary<string, Value>> State(params (string Entity, string Prop, Value V)[] values) {
        var s = new Dictionary<string, Dictionary<string, Value>>();

        foreach (var (e, p, v) in values) {
            if (!s.TryGetValue(e, out var props)) {
                s[e] = props = new Dictionary<string, Value>();
            }

            props[p] = v;
        }

        return s;
    }

    [Test]
    public async Task AnHourIsABlockAndEveryFewMinutesASegment() {
        var c = new Clock(H + 600); // ten minutes into the hour
        using var tel = Tel(Path.Combine(dir, "tlm"), c);
        tel.Open();
        var seen = new List<double>();

        void Report(double now) {
            // the state, every five seconds; a fast channel at 10 Hz recorded beside it
            var x = Math.Round(now - H, 1);
            tel.RecordState(now, State(("m1", "ra_deg", 80.0 + x / 1000), ("m1", "mode", "tracking"), ("dome", "slewing", x % 60 < 30)));

            for (var i = 0; i < 50; i++) {
                tel.Record("m1.axis", now - 5 + i / 10.0, x + i);
            }

            seen.Add(now);
        }

        RunTo(tel, c, H + 56 * 60, each: Report);
        var segments = Files(tel, SpoolKind.Segment);
        // boundaries every five minutes from the hour: the first after recording began, none at the hour's end
        Assert.That(segments.Select(s => (s.FromUs, s.ToUs)), Is.EqualTo(Enumerable.Range(0, 9).Select(k => ((H + (10 + 5 * k) * 60) * Us, (H + (15 + 5 * k) * 60) * Us))));
        var (first, second) = (segments[0], segments[1]);
        Assert.That(first.Covers, Is.EqualTo(new[] { (first.FromUs, first.ToUs) }));
        Assert.That(first.Rows.Where(r => r.Carried), Is.Empty, "recording began at its start: nothing known to carry");
        var carried = second.Rows.Where(r => r.Carried).ToDictionary(r => r.Channel, r => r.Value);
        Assert.That(carried.Keys, Is.EquivalentTo(new[] { "m1.ra_deg", "m1.mode", "dome.slewing", "m1.axis" }), "each channel's value carried in at the segment's start");
        Assert.That(second.Rows.Where(r => r.Carried).All(r => r.TUs == second.FromUs));
        Assert.That(carried["m1.mode"].AsText(), Is.EqualTo("tracking"));
        Assert.That(carried["m1.axis"].AsDouble(), Is.EqualTo(Rows(first, "m1.axis").Max(r => r.V.AsDouble())));
        Assert.That(first.Rows.All(r => first.FromUs <= r.TUs && r.TUs < first.ToUs));

        // the hour ends: one block, of the whole hour, covering what was recorded; its segments go
        RunTo(tel, c, H + 3600 + 5, each: Report);
        var blocks = Files(tel, SpoolKind.Block);
        Assert.That(blocks, Has.Count.EqualTo(1));
        Assert.That(Files(tel, SpoolKind.Segment), Is.Empty, "the block of the hour is everything its segments were");
        var b = blocks[0];
        Assert.That((b.FromUs, b.ToUs), Is.EqualTo((H * Us, (H + 3600) * Us)));
        Assert.That(b.Covers, Is.EqualTo(new[] { ((H + 600) * Us, (H + 3600) * Us) }), "what was recorded; before it is a gap");
        Assert.That(b.Rows.Where(r => r.Carried), Is.Empty, "recording began in the hour: nothing carried in");
        var expected = seen.Where(n => n <= H + 3600).Sum(n => Enumerable.Range(0, 50).Count(i => n - 5 + i / 10.0 < H + 3600));
        Assert.That(Rows(b, "m1.axis"), Has.Count.EqualTo(expected), "every sample at its full rate");
        Assert.That(Rows(b, "m1.ra_deg"), Has.Count.EqualTo(seen.Count(n => n < H + 3600)));

        // the next hour opens with every channel's value carried in at its start
        RunTo(tel, c, H + 7200 + 5, each: Report);
        var next = Files(tel, SpoolKind.Block)[^1];
        Assert.That((next.FromUs, next.Covers.Single()), Is.EqualTo(((H + 3600) * Us, ((H + 3600) * Us, (H + 7200) * Us))));
        var into = next.Rows.Where(r => r.Carried).ToDictionary(r => r.Channel, r => (r.TUs, r.Value));
        Assert.That(into.Keys, Is.EquivalentTo(new[] { "m1.ra_deg", "m1.mode", "dome.slewing", "m1.axis" }));
        Assert.That(into["m1.ra_deg"], Is.EqualTo(((H + 3600) * Us, Rows(b, "m1.ra_deg")[^1].V)), "the hour's last value, at the next hour's start");
        await tel.CloseAsync(TimeSpan.Zero);
    }

    [Test]
    public async Task AStopIsAGapAndNothingMeasuredBeforeItIsCarriedPastIt() {
        var c = new Clock(H + 60);
        var path = Path.Combine(dir, "tlm");
        using var tel = Tel(path, c);
        tel.Open();
        RunTo(tel, c, H + 20 * 60, each: now => tel.RecordState(now, State(("m1", "ra_deg", 1.0), ("m1", "mode", "tracking"))));
        c.T = H + 20 * 60 + 3;
        await tel.CloseAsync(TimeSpan.Zero);
        // the hour so far is sent as a segment when the agent stops
        var last = Files(tel, SpoolKind.Segment)[^1];
        Assert.That((last.FromUs, last.ToUs), Is.EqualTo(((H + 20 * 60) * Us, (H + 20 * 60 + 3) * Us + 1)));

        // twenty minutes later it runs again (a new process, the same spool): only the mode is reported
        c.T = H + 40 * 60;
        using var again = Tel(path, c);
        again.Open();
        RunTo(again, c, H + 3600 + 5, each: now => again.RecordState(now, State(("m1", "mode", "stopped"))));
        var b = Files(again, SpoolKind.Block)[0];
        Assert.That(b.Covers, Is.EqualTo(new[] { ((H + 60) * Us, (H + 20 * 60 + 3) * Us + 1), ((H + 40 * 60) * Us, (H + 3600) * Us) }), "the stop is a gap");
        Assert.That(Rows(b, "m1.ra_deg"), Is.Not.Empty, "both runs are in the hour's one block");
        Assert.That(Rows(b, "m1.mode")[^1].V.AsText(), Is.EqualTo("stopped"));
        RunTo(again, c, H + 7200 + 5, each: now => again.RecordState(now, State(("m1", "mode", "stopped"))));
        var next = Files(again, SpoolKind.Block)[^1];
        Assert.That(next.Rows.Where(r => r.Carried).Select(r => r.Channel), Is.EquivalentTo(new[] { "m1.mode" }), "a value measured before the gap is not carried across it");
        await again.CloseAsync(TimeSpan.Zero);
    }

    [Test]
    public async Task ACrashLosesNothingWrittenAndTheHourIsSealedTheSameWayTwice() {
        var c = new Clock(H + 100);
        var path = Path.Combine(dir, "tlm");
        var tel = Tel(path, c);
        tel.Open();
        RunTo(tel, c, H + 900, each: now => tel.RecordState(now, State(("m1", "ra_deg", now - H))));
        tel.Dispose(); // no close: the process died; what each beat wrote is on disk
        var copy = Path.Combine(dir, "copy");
        CopyDir(path, copy);

        // it comes back after the hour is over: the hour is sealed from what was written
        c.T = H + 3 * 3600;
        using var back = Tel(path, c);
        back.Open();
        back.Tick();
        var blocks = Files(back, SpoolKind.Block);
        Assert.That(blocks, Has.Count.EqualTo(1));
        var b = blocks[0];
        Assert.That(Rows(b, "m1.ra_deg"), Has.Count.EqualTo(Enumerable.Range(0, 1000).Count(i => 105 + 5 * i <= 900)), "every sample the beats wrote");
        var (lo, hi) = b.Covers.Single();
        Assert.That(lo, Is.EqualTo((H + 100) * Us));
        Assert.That(hi, Is.GreaterThan((H + 895) * Us).And.LessThanOrEqualTo((H + 900) * Us + 1), "covered up to what was last written; after it, a gap");

        // sealed again from the same journal (a crash after the block was written, before the journal was let go of), it is the
        // same file: one name, so it is never two blocks of one hour
        using var again = Tel(copy, c);
        again.Open();
        again.Tick();
        Assert.That(again.Spool.Files().Where(f => f.Kind == SpoolKind.Block).Select(f => f.Name), Is.EqualTo(back.Spool.Files().Where(f => f.Kind == SpoolKind.Block).Select(f => f.Name)));
        await back.CloseAsync(TimeSpan.Zero);
        await again.CloseAsync(TimeSpan.Zero);
    }

    private static void CopyDir(string from, string to) {
        Directory.CreateDirectory(to);

        foreach (var d in Directory.EnumerateDirectories(from, "*", SearchOption.AllDirectories)) {
            Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, d)));
        }

        foreach (var f in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories)) {
            File.Copy(f, Path.Combine(to, Path.GetRelativePath(from, f)));
        }
    }

    [Test]
    public async Task WhatIsNotASampleIsNotRecorded() {
        var c = new Clock(H + 10);
        using var tel = Tel(Path.Combine(dir, "tlm"), c);
        tel.Open();
        Assert.That(tel.Record("m1.ra_deg", c.T, 1.0) && tel.Record("m1.flag", c.T, false) && tel.Record("m1.word", c.T, "on") && tel.Record("m1.n", c.T, 3));

        foreach (var bad in new[] { double.NaN, double.PositiveInfinity, double.NegativeInfinity }) {
            Assert.That(tel.Record("m1.bad", c.T, bad), Is.False, bad.ToString());
        }

        foreach (var name in new[] { "", "a\nb", new string('x', 600) }) {
            Assert.That(tel.Record(name, c.T, 1.0), Is.False, name);
        }

        Assert.That(tel.Record("m1.ra_deg", c.T + 3600, 2.0), Is.False, "far ahead of the clock: not taken");
        Assert.That(tel.RecordState(c.T, State(("m1", "ra_deg", 2.0), ("m1", "bad", double.NaN))), Is.EqualTo(1));
        RunTo(tel, c, H + 3600 + 5);
        Assert.That(tel.Record("m1.ra_deg", H + 30, 9.0), Is.False, "its hour is sealed: a late sample is not taken");
        Assert.That(tel.Stats.Late, Is.EqualTo(1));
        Assert.That(tel.Stats.Refused, Is.GreaterThanOrEqualTo(7));
        var b = Files(tel, SpoolKind.Block)[0];
        Assert.That(b.Rows.Select(r => r.Channel).Distinct(), Is.EquivalentTo(new[] { "m1.ra_deg", "m1.flag", "m1.word", "m1.n" }));
        await tel.CloseAsync(TimeSpan.Zero);
    }

    // ---- the spool and the service ------------------------------------------------------------------

    /// <summary>
    /// <c>PUT|HEAD /agent/{site}/telemetry/{blocks|segments}/{sha256}</c> as the service answers it: the body's hash must be its name;
    /// a block is <c>received</c>, then <c>stored</c> after <see cref="StoreAfter"/> <c>HEAD</c>s (<c>stored</c> at once when 0); a
    /// segment is <c>received</c>.
    /// </summary>
    private sealed class FakeService : HttpMessageHandler {
        public readonly List<(HttpMethod Method, string Kind, string Sha)> Requests = new();
        public readonly Dictionary<(string Kind, string Sha), byte[]> Stored = new();
        public readonly Dictionary<string, int> Heads = new();
        public readonly Dictionary<string, string> Refuse = new();

        /// <summary>Statuses (or exceptions) to answer with first.</summary>
        public readonly List<object> Fail = new();

        public int StoreAfter { get; init; }

        /// <summary>Take the request and answer nothing, ever (a node frozen with it on its way).</summary>
        public bool Hang { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct) {
            var parts = req.RequestUri!.AbsolutePath.Split('/');
            var (kind, sha) = (parts[4], parts[5]);

            lock (Requests) Requests.Add((req.Method, kind, sha));

            if (Hang) {
                await Task.Delay(Timeout.Infinite, ct);
            }

            if (Fail.Count > 0) {
                var f = Fail[0];
                Fail.RemoveAt(0);

                if (f is Exception e) {
                    throw e;
                }

                return new HttpResponseMessage((HttpStatusCode)f) { Content = JsonContent.Create(new { error = "no" }) };
            }

            Assert.That(req.Headers.Authorization?.ToString(), Is.EqualTo("Bearer tca_test"));
            Assert.That(parts[1..4], Is.EqualTo(new[] { "agent", "site_x", "telemetry" }));
            Assert.That(kind, Is.AnyOf("blocks", "segments"));

            if (req.Method == HttpMethod.Head) {
                if (!Stored.ContainsKey((kind, sha))) {
                    return Said(HttpStatusCode.NotFound, "wanted");
                }

                Heads[sha] = Heads.GetValueOrDefault(sha) + 1;
                return Said(HttpStatusCode.OK, State(kind, sha));
            }

            Assert.That(req.Method, Is.EqualTo(HttpMethod.Put));

            if (Refuse.TryGetValue(sha, out var word)) {
                return new HttpResponseMessage((HttpStatusCode)422) { Content = JsonContent.Create(new { error = word }) };
            }

            var body = await req.Content!.ReadAsByteArrayAsync(ct);

            if (Sha(body) != sha) {
                return new HttpResponseMessage((HttpStatusCode)422) { Content = JsonContent.Create(new { error = "sha256_mismatch" }) };
            }

            Stored[(kind, sha)] = body;
            return Said(HttpStatusCode.OK, State(kind, sha));
        }

        private static HttpResponseMessage Said(HttpStatusCode status, string state) {
            var r = new HttpResponseMessage(status);
            r.Headers.Add(TelemetryRecord.StateHeader, state);
            return r;
        }

        private string State(string kind, string sha) => kind == "segments" ? "received" : Heads.GetValueOrDefault(sha) >= StoreAfter ? "stored" : "received";

        public List<string> Puts(string kind = "") {
            lock (Requests) return Requests.Where(r => r.Method == HttpMethod.Put && (kind == "" || r.Kind == kind)).Select(r => r.Sha).ToList();
        }
    }

    private static void AnHour(TelemetryRecord tel, Clock c, long h) =>
        RunTo(tel, c, h + 3600 + 5, step: 60, each: now => tel.RecordState(now, State(("m1", "ra_deg", now - h), ("m1", "pad", now.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture)))));

    [Test]
    public async Task ABlockIsKeptUntilTheServiceSaysItIsStoredAndASegmentUntilItsBlock() {
        var svc = new FakeService { StoreAfter = 2 };
        var c = new Clock(H + 30);
        using var tel = Tel(Path.Combine(dir, "tlm"), c, svc);
        tel.Open();
        RunTo(tel, c, H + 11 * 60, step: 60, each: now => tel.RecordState(now, State(("m1", "ra_deg", now - H))));
        Assert.That(await tel.ShipAsync(), Is.GreaterThanOrEqualTo(1));
        var sent = svc.Puts("segments");
        Assert.That(sent, Is.Not.Empty);
        Assert.That(tel.Spool.Files().Select(f => f.Kind), Is.EqualTo(Enumerable.Repeat(SpoolKind.Segment, sent.Count)), "a segment the service has is kept (v14)");
        var before = svc.Requests.Count;
        c.T += 600;
        await tel.ShipAsync();
        Assert.That(svc.Requests, Has.Count.EqualTo(before), "and not asked about again while the agent stays where it is");
        RunTo(tel, c, H + 3600 + 5, step: 60, each: now => tel.RecordState(now, State(("m1", "ra_deg", now - H))));
        Assert.That(tel.Spool.Files().Select(f => f.Kind), Is.EqualTo(new[] { SpoolKind.Block }), "the hour's block takes its segments' place");
        var block = tel.Spool.Files().First(f => f.Kind == SpoolKind.Block);
        await tel.ShipAsync();
        Assert.That(svc.Puts("blocks"), Is.EqualTo(new[] { block.Sha }), "sent once");
        Assert.That(File.Exists(block.Path), "received is not stored: the site keeps it");

        // asked again further apart, by HEAD, never by sending it again; let go of once stored
        for (var i = 0; i < 20 && File.Exists(block.Path); i++) {
            c.T += 60;
            await tel.ShipAsync();
        }

        Assert.That(File.Exists(block.Path), Is.False);
        Assert.That(svc.Puts("blocks"), Is.EqualTo(new[] { block.Sha }));
        Assert.That(svc.Heads[block.Sha], Is.EqualTo(2));
        Assert.That(tel.Stats.Stored, Is.EqualTo(1));
        Assert.That(tel.Sent.Select(s => (s.Kind, s.State)), Does.Contain((SpoolKind.Block, "stored")));
        await tel.CloseAsync(TimeSpan.Zero);
    }

    /// <summary>Sends each request to the fake service of its host, as two nodes would answer it.</summary>
    private sealed class Router : HttpMessageHandler {
        private readonly Dictionary<string, HttpMessageInvoker> services;

        public Router(Dictionary<string, FakeService> services) => this.services = services.ToDictionary(kv => kv.Key, kv => new HttpMessageInvoker(kv.Value, disposeHandler: false));

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req, CancellationToken ct) => services[req.RequestUri!.Host].SendAsync(req, ct);
    }

    [Test]
    public async Task AfterAMoveTheHoursSegmentsAreOfferedAgainAndSentWhereTheyAreMissing() {
        // Protocol v14: the agent connected to another node (or the same one again). What it sends goes there from the next beat, at
        // once, and the hour so far is offered to it: asked about by HEAD, sent where the node does not have it
        var (old, @new) = (new FakeService(), new FakeService());
        var c = new Clock(H + 30);
        using var tel = new TelemetryRecord("http://old.test", "site_x", "tca_test", Path.Combine(dir, "tlm"), minFreeBytes: 0, clock: () => c.T,
            handler: new Router(new() { ["old.test"] = old, ["new.test"] = @new })) { GapS = null, Rng = () => 1.0 };
        tel.Open();
        RunTo(tel, c, H + 16 * 60, step: 60, each: now => tel.RecordState(now, State(("m1", "ra_deg", now - H))));
        await tel.ShipAsync();
        var segs = old.Puts("segments");
        Assert.That(segs, Has.Count.GreaterThanOrEqualTo(2));
        Assert.That(@new.Requests, Is.Empty);
        // the old node went away with them; one of them reached the new node some other way
        @new.Stored[("segments", segs[0])] = Array.Empty<byte>();
        tel.Moved("http://new.test/");
        Assert.That(tel.BaseUrl, Is.EqualTo("http://old.test"), "taken up by the next send");
        await tel.ShipAsync();
        Assert.That(tel.BaseUrl, Is.EqualTo("http://new.test"));
        Assert.That(@new.Requests.Count(r => r.Kind == "segments" && r.Method == HttpMethod.Head), Is.EqualTo(segs.Count), "every segment of the hour is asked about");
        await tel.ShipAsync(); // (the next beat)
        Assert.That(@new.Puts("segments"), Is.EqualTo(segs.Skip(1)), "and those the node does not have are sent");
        Assert.That(old.Requests, Has.Count.EqualTo(segs.Count), "nothing more goes to the node it left");
        await tel.CloseAsync(TimeSpan.Zero);
    }

    [Test]
    public async Task ARequestThatMakesNoProgressIsGivenUpAndSentAgainWhereTheAgentIsNow() {
        // a node frozen with the request on its way: its socket open, nothing moving. Given up after the stall, not after a total
        var (old, @new) = (new FakeService { Hang = true }, new FakeService());
        var c = new Clock(H + 30);
        using var tel = new TelemetryRecord("http://old.test", "site_x", "tca_test", Path.Combine(dir, "tlm"), minFreeBytes: 0, clock: () => c.T,
            handler: new Router(new() { ["old.test"] = old, ["new.test"] = @new })) { GapS = null, Rng = () => 1.0, StallTimeout = TimeSpan.FromMilliseconds(300) };
        tel.Open();
        RunTo(tel, c, H + 6 * 60, step: 60, each: now => tel.RecordState(now, State(("m1", "ra_deg", now - H))));
        var took = System.Diagnostics.Stopwatch.StartNew();
        Assert.That(await tel.ShipAsync(), Is.Zero, "nothing answered");
        Assert.That(took.Elapsed, Is.LessThan(TimeSpan.FromSeconds(5)));
        tel.Moved("http://new.test");
        Assert.That(await tel.ShipAsync(), Is.EqualTo(1), "sent again at once, where the agent is now");
        Assert.That(@new.Puts("segments"), Has.Count.EqualTo(1));
        await tel.CloseAsync(TimeSpan.Zero);
    }

    [Test]
    public async Task ABlockTheServiceNoLongerHasIsSentAgain() {
        var svc = new FakeService { StoreAfter = 5 };
        var c = new Clock(H + 30);
        using var tel = Tel(Path.Combine(dir, "tlm"), c, svc);
        tel.Open();
        AnHour(tel, c, H);
        await tel.ShipAsync();
        var sha = svc.Puts("blocks")[0];
        svc.Stored.Clear(); // the service lost it: a HEAD says it is wanted

        for (var i = 0; i < 10 && svc.Puts("blocks").Count < 2; i++) {
            c.T += 120;
            await tel.ShipAsync();
        }

        Assert.That(svc.Puts("blocks"), Is.EqualTo(new[] { sha, sha }));
        await tel.CloseAsync(TimeSpan.Zero);
    }

    [Test]
    public async Task ItKeepsTryingFurtherApartAndARefusalIsSaidLoudly() {
        var svc = new FakeService();
        var c = new Clock(H + 30);
        var said = new List<(string Level, string Message)>();
        using var tel = Tel(Path.Combine(dir, "tlm"), c, svc, say: (l, m) => said.Add((l, m)));
        tel.Open();
        AnHour(tel, c, H);
        AnHour(tel, c, H + 3600);
        var files = tel.Spool.Files().Where(f => f.Kind == SpoolKind.Block).ToList();
        var (first, second) = (files[0], files[1]);
        // the service will refuse the second; the link is down for the first four tries
        svc.Refuse[second.Sha] = "not_a_block: something";
        svc.Fail.AddRange(new object[] { new HttpRequestException("down"), HttpStatusCode.ServiceUnavailable, HttpStatusCode.InternalServerError, new TaskCanceledException("slow") });
        var tries = new List<double>();

        for (var i = 0; i < 200 && File.Exists(first.Path); i++) {
            var n = svc.Requests.Count;
            await tel.ShipAsync();

            if (svc.Requests.Count > n) {
                tries.Add(c.T);
            }

            c.T += 0.5;
        }

        // tried again at 1, 2, 4, 8 s (the jitter at its top), never given up
        Assert.That(tries.Zip(tries.Skip(1), (a, b) => Math.Round(b - a, 1)), Is.EqualTo(new[] { 1.0, 2.0, 4.0, 8.0 }));
        Assert.That(svc.Puts().Count(s => s == first.Sha), Is.EqualTo(5));
        Assert.That(svc.Puts().Count(s => s == second.Sha), Is.EqualTo(1), "a link that is down is not tried file after file");

        // the refused one: said loudly, put aside, never sent again
        for (var i = 0; i < 5; i++) {
            await tel.ShipAsync();
            c.T += 30;
        }

        Assert.That(svc.Puts().Count(s => s == second.Sha), Is.EqualTo(1), "a 422 is not tried again");
        Assert.That(File.Exists(second.Path), Is.False);
        Assert.That(Directory.EnumerateFiles(Path.Combine(dir, "tlm", "refused")).Any(p => p.EndsWith($"{second.Sha}.parquet")), "kept aside for a person, not destroyed");
        Assert.That(said.Any(s => s.Level == "error" && s.Message.Contains("not_a_block")), string.Join("\n", said));
        await tel.CloseAsync(TimeSpan.Zero);
    }

    [Test]
    public async Task AFullSpoolLosesTheOldestBlockNotSentAndSaysSo() {
        var svc = new FakeService { StoreAfter = 99 };
        svc.Fail.AddRange(Enumerable.Repeat<object>(new HttpRequestException("down"), 10_000));
        var c = new Clock(H + 30);
        var said = new List<(string Level, string Message)>();
        using var tel = Tel(Path.Combine(dir, "tlm"), c, svc, say: (l, m) => said.Add((l, m)));
        tel.Open();
        AnHour(tel, c, H);
        var size = tel.Spool.Files().First(f => f.Kind == SpoolKind.Block).Size;
        tel.Spool.MaxBytes = (long)(size * 3.5) + 8 * 1024; // room for about three blocks beside the hour being written

        for (var h = 1; h < 6; h++) {
            AnHour(tel, c, H + h * 3600);
        }

        var kept = tel.Spool.Files().Where(f => f.Kind == SpoolKind.Block).Select(f => f.FromUs / Us).OrderBy(x => x).ToList();
        Assert.That(kept, Has.Count.LessThan(6));
        Assert.That(kept, Is.EqualTo(Enumerable.Range(0, 6).Select(h => H + h * 3600).TakeLast(kept.Count)), "the newest are kept");
        Assert.That(tel.Lost.Select(l => l.From / Us), Is.EqualTo(Enumerable.Range(0, 6 - kept.Count).Select(h => H + h * 3600)), "the oldest, not yet sent, are lost");
        Assert.That(said.Count(s => s.Level == "error" && s.Message.Contains("gap")), Is.EqualTo(6 - kept.Count), "and each is said: a gap in the record");

        // a block the service has received goes before one it has never had
        svc.Fail.Clear();
        await tel.ShipAsync(most: 1);
        var received = tel.Spool.Files().First(f => f.Kind == SpoolKind.Block);
        Assert.That(svc.Puts(), Does.Contain(received.Sha));
        var lostBefore = tel.Lost.Count;
        AnHour(tel, c, H + 6 * 3600);
        Assert.That(File.Exists(received.Path), Is.False, "dropped first: the service holds a copy");
        Assert.That(tel.Lost, Has.Count.EqualTo(lostBefore), "and that is no gap");
        await tel.CloseAsync(TimeSpan.Zero);
    }

    [Test]
    public async Task TelemetryNeverTakesTheRoomFramesNeed() {
        var svc = new FakeService();
        svc.Fail.AddRange(Enumerable.Repeat<object>(new HttpRequestException("down"), 10_000));
        var c = new Clock(H + 30);
        using var tel = Tel(Path.Combine(dir, "tlm"), c, svc, minFreeBytes: 10L << 30);
        tel.Spool.FreeBytesForTest = () => (10L << 30) + 10;
        tel.Open();
        AnHour(tel, c, H);
        Assert.That(tel.Spool.Files().Where(f => f.Kind == SpoolKind.Block), Is.Empty);
        Assert.That(tel.Lost, Has.Count.EqualTo(1), "the disk is wanted for frames: the block is lost, and said");
        await tel.CloseAsync(TimeSpan.Zero);
    }

    [Test]
    public void TheFreeSpaceOfTheSpoolsDiskIsKnown() {
        Assert.That(TelemetrySpool.FreeBytes(dir), Is.GreaterThan(0));
    }

    // ---- the agent ----------------------------------------------------------------------------------

    /// <summary>An agent with no devices; what it would send is taken off its outbox.</summary>
    private sealed class Quiet : SiteAgent {
        public Quiet() : base("http://127.0.0.1:1", "site_x", "tca_test") {
        }

        protected override Task RunTaskAsync(TaskHandle handle) => Task.CompletedTask;

        public List<Up> Sent() {
            var o = new List<Up>();

            while (TakeOutbound() is { } next) {
                o.Add(next);
            }

            return o;
        }
    }

    [Test]
    public async Task AnAgentRecordsEveryValueItReportsButNothingItSaysOfATask() {
        var c = new Clock(H + 30);
        var agent = new Quiet();
        using var tel = Tel(Path.Combine(dir, "tlm"), c);
        agent.Record = tel;
        await agent.InjectAsync(new Welcome { SiteId = "site_x", Agent = "me", ServerTime = c.T, Manifest = new Manifest { Bindings = { new BindingInfo { Entity = "ent-wheel", Agent = "me", Endpoint = "wheel-1" } } } });
        var state = new StateMsg(c.T).Set("ent-mount", "ra_deg", 10.5).Set("ent-mount", "mode", "tracking").Set("wheel-1", "filter", "R");
        await agent.PublishAsync(state);
        await agent.PublishAsync(StateMsg.TaskUpdate("task-1", ObservationStatus.Running, 0.5, "exposing", c.T));
        Assert.That(agent.RecordSample("ent-mount.axis_a", 10.51, c.T + 0.05), "a sample at a higher rate, for the record");
        var sent = agent.Sent();
        Assert.That(sent.OfType<StateMsg>().Any(m => m.Flat().Any(kv => kv.Key.Contains("axis_a"))), Is.False, "never over the socket");
        Assert.That(sent.OfType<StateMsg>().Count(), Is.EqualTo(2));
        RunTo(tel, c, H + 3600 + 5);
        var b = Files(tel, SpoolKind.Block)[0];
        Assert.That(b.Rows.Select(r => r.Channel).Distinct(), Is.EquivalentTo(new[] { "ent-mount.ra_deg", "ent-mount.mode", "ent-wheel.filter", "ent-mount.axis_a" }),
            "a bound endpoint's value is its part's, as the service records it; a task's status is the service's to record");
        Assert.That(Rows(b, "ent-mount.ra_deg"), Is.EqualTo(new[] { ((H + 30) * Us, (Value)10.5) }));
        await tel.CloseAsync(TimeSpan.Zero);
    }

    // ---- against the server -------------------------------------------------------------------------

    [Test]
    public async Task TheServiceTakesTheBlocksAndSegmentsThisWrites() {
        ServerFixture.RequireServer();
        var siteId = "cstlm-" + Guid.NewGuid().ToString("N")[..8];
        await ServerFixture.PostAsync("/api/sites", new { id = siteId, name = "recorded in C#", from_assembly = "observatory", location = new { lat_deg = 37.8, lon_deg = -122.27 } });

        try {
            var token = (await ServerFixture.PostAsync($"/api/sites/{siteId}/agent-tokens", new { label = "telemetry" }))["token"]!.GetValue<string>();
            var c = new Clock(H + 30); // a past hour, on the site's clock
            using var tel = new TelemetryRecord(ServerFixture.BaseUrl!, siteId, token, Path.Combine(dir, "tlm"), minFreeBytes: 0, clock: () => c.T) { GapS = null };
            tel.Open();

            void Report(double now) {
                tel.ShipAsync().GetAwaiter().GetResult(); // what the last beat sealed
                tel.RecordState(now, State(("m1", "ra_deg", 83.5 + (now - H) / 240), ("m1", "mode", "tracking"), ("m1", "parked", false), ("site", "température_c", -2)));

                for (var i = 0; i < 10; i++) {
                    tel.Record("m1.axis", now - 1 + i / 10.0, i);
                }
            }

            RunTo(tel, c, H + 3600 + 5, step: 10, each: Report);

            // the hour's segments and its block, each sent and answered
            while (await tel.ShipAsync() > 0) {
            }

            Assert.That(tel.Spool.Files(), Is.Empty, string.Join(", ", tel.Spool.Files().Select(f => $"{f.Kind} {f.FromUs}")));
            Assert.That(tel.Spool.Refused(), Is.Empty, "the service read every file");
            var kinds = tel.Sent.Select(s => (s.Kind, s.State)).ToList();
            Assert.That(kinds, Does.Contain((SpoolKind.Block, "stored")), "no raw stores on the test server: a block is stored once received");
            Assert.That(kinds.Count(k => k.Kind == SpoolKind.Segment), Is.EqualTo(11), "every five minutes of the hour but the last, which the block is");
            var sha = tel.Sent.First(s => s.Kind == SpoolKind.Block).Sha;

            using (var http = new HttpClient()) {
                using var head = new HttpRequestMessage(HttpMethod.Head, $"{ServerFixture.BaseUrl}/agent/{siteId}/telemetry/blocks/{sha}");
                head.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                using var r = await http.SendAsync(head);
                Assert.That((r.StatusCode, r.Headers.GetValues(TelemetryRecord.StateHeader).Single()), Is.EqualTo((HttpStatusCode.OK, "stored")));
            }

            // five minutes recorded with nothing reported in them: a segment of no rows (no row group at all) is read as one
            var quiet = (H + 7200) * Us;
            var none = new TelemetryBlock(siteId, quiet, quiet + 300 * Us);
            none.Covers.Add((quiet, quiet + 300 * Us));
            tel.Spool.Put(SpoolKind.Segment, quiet, quiet + 300 * Us, BlockFormat.Write(none));

            while (await tel.ShipAsync() > 0) {
            }

            // received, and kept until its hour's block (v14)
            Assert.That(tel.Spool.Files().Select(f => f.Kind), Is.EqualTo(new[] { SpoolKind.Segment }));
            Assert.That(tel.Spool.Refused(), Is.Empty, "a segment with nothing in it is read, not refused");
            Assert.That(tel.Sent[^1].Kind, Is.EqualTo(SpoolKind.Segment));

            // a block of another site, sent to this site's address, is refused (422): said, put aside
            var said = new List<(string Level, string Message)>();
            using var confused = new TelemetryRecord(ServerFixture.BaseUrl!, siteId, token, Path.Combine(dir, "confused"), minFreeBytes: 0, clock: () => c.T) { GapS = null, Say = (l, m) => said.Add((l, m)) };
            var f = (H + 3600) * Us;
            var other = new TelemetryBlock("site_other", f, f + 3600 * Us);
            other.Covers.Add((f, f + 3600 * Us));
            other.Rows.Add(new TelemetryRow("m1.ra_deg", f + 5, 1.0));
            confused.Spool.Put(SpoolKind.Block, f, f + 3600 * Us, BlockFormat.Write(other));

            while (await confused.ShipAsync() > 0) {
            }

            Assert.That(said.Any(s => s.Level == "error" && s.Message.Contains("another_site")), string.Join("\n", said));
            Assert.That(confused.Spool.Files(), Is.Empty);
            Assert.That(confused.Spool.Refused(), Has.Count.EqualTo(1));
        } finally {
            await ServerFixture.DeleteAsync($"/api/sites/{siteId}");
        }
    }

    [Test]
    public async Task WithTheRecordAsTheSeriesStoreWhatAnAgentRecordedComesBackSampleForSample() {
        var (bin, library, problem) = TelescopeServer.Locate();

        if (problem != null) {
            Assert.Ignore(problem);
        }

        using var server = new TelescopeServer(bin!, library!, persistent: false) { SeriesStore = "blocks" };
        await server.StartAsync();
        using var admin = await server.AdminClientAsync();
        var siteId = "csblk-" + Guid.NewGuid().ToString("N")[..8];
        await ServerFixture.PostAsync(admin, "/api/sites", new { id = siteId, name = "read from its record", from_assembly = "observatory", location = new { lat_deg = 37.8, lon_deg = -122.27 } });
        var token = (await ServerFixture.PostAsync(admin, $"/api/sites/{siteId}/agent-tokens", new { label = "nina" }))["token"]!.GetValue<string>();
        var agent = TestAgent.Create(server.BaseUrl, siteId, token, 37.8, -122.27, new ObservatoryAgentOptions { TelemetryOnly = true });
        // blocks of four seconds and segments of two, so the test need not wait an hour
        agent.Record = new TelemetryRecord(server.BaseUrl, siteId, token, Path.Combine(dir, "tlm"), blockS: 4, segmentS: 2, minFreeBytes: 0);
        agent.StateInterval = TimeSpan.FromMilliseconds(500);
        using var runCts = new CancellationTokenSource();
        var runner = agent.RunAsync(runCts.Token);
        var number = Channels.Channel(Channels.SiteEntityId(siteId), "test_rate_hz");
        var flag = Channels.Channel(Channels.SiteEntityId(siteId), "test_flag");
        var word = Channels.Channel(Channels.SiteEntityId(siteId), "test_word");
        var recorded = new List<(double T, double V)>();

        try {
            await agent.Ready.WaitAsync(TimeSpan.FromSeconds(10));
            var t0 = Timestamp.Now();

            while (Timestamp.Now() < t0 + 9) {
                var t = Timestamp.Now();
                var v = Math.Round((t - t0) * 20);

                if (agent.RecordSample(number, v, t)) {
                    recorded.Add((t, v));
                }

                agent.RecordSample(flag, v % 2 == 0, t);
                agent.RecordSample(word, $"step {v}", t);
                await Task.Delay(50);
            }
        } finally {
            await agent.StopAsync(TimeSpan.FromSeconds(1));
            runCts.Cancel();
            await runner.WaitAsync(TimeSpan.FromSeconds(30));
        }

        // every block sent; the segments of the stretch not yet a block stay until it is one (v14)
        Assert.That(agent.Record.Spool.Files().Where(f => f.Kind != SpoolKind.Segment), Is.Empty, string.Join(", ", agent.Record.Spool.Files().Select(f => $"{f.Kind} {f.FromUs}")));
        Assert.That(agent.Record.Spool.Refused(), Is.Empty, "the service read every file");
        Assert.That(agent.Record.Sent.Any(s => s.Kind == SpoolKind.Block));
        var from = (recorded[0].T - 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var to = (Timestamp.Now() + 1).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var hist = (await ServerFixture.GetAsync(admin, $"/api/sites/{siteId}/series?channels={Uri.EscapeDataString($"{number},{flag},{word}")}&from={from}&to={to}")).AsArray();
        JsonArray Samples(string ch) => hist.First(h => h!["channel"]!.GetValue<string>() == ch)!["samples"]!.AsArray();
        var got = Samples(number).Select(s => (s!["t"]!.GetValue<double>(), s["value"]!.GetValue<double>())).ToList();
        Assert.That(got, Has.Count.EqualTo(recorded.Count), $"every sample, at its full rate: {got.Count} of {recorded.Count}");
        Assert.That(got.Zip(recorded).All(p => Math.Abs(p.First.Item1 - p.Second.T) < 1e-5 && p.First.Item2 == p.Second.V));
        Assert.That(Samples(flag).Select(s => s!["value"]!.GetValue<bool>()), Is.EqualTo(recorded.Select(r => r.V % 2 == 0)), "a bool comes back a bool");
        Assert.That(Samples(word).Select(s => s!["value"]!.GetValue<string>()), Is.EqualTo(recorded.Select(r => $"step {r.V}")), "text comes back text");
    }
}
