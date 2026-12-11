using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using ObsServices.Core.Protocol;

namespace ObsServices.Core.Telemetry;

/// <summary>
/// <b>Telemetry's record for one site, as the site computer writes it</b> (item 10 of section 7 of the service's
/// <c>docs/concepts/distributed-architecture.md</c>; a port of <c>observatory.telemetry.Telemetry</c>, which is the reference).
/// <para>
/// Telemetry is kept for ever, to train models on, and <b>the site computer is the record's only writer</b>: every value the agent
/// reports, at the moment it reports it, and every sample recorded beside at a higher rate (<see cref="Record"/>), nothing thinned.
/// The record is an <b>hourly block</b> for each hour (UTC hours since 1970); besides it, a <b>segment</b> of the hour so far is
/// sealed every five minutes, a copy for freshness. Both are one Parquet file each (<see cref="BlockFormat"/>), and every one opens
/// with each channel's value carried in at its start, but only a value measured since recording last began: <b>nothing is carried
/// across a gap</b>, and the stretches really recorded are in the file (<c>telemetry.covers</c>).
/// </para>
/// <para>
/// <b>On disk first</b>: the hour being written is a journal (<c>hours/&lt;from_us&gt;.ndjson</c>, one line per report, flushed every
/// beat), so a process that dies loses nothing written and the hour is sealed from it at the next start; sealed files wait in
/// <see cref="TelemetrySpool"/> until the service has them. They are sent by their content, <c>PUT
/// /agent/{site}/telemetry/{blocks|segments}/{sha256}</c> with the agent token, and the answer (and a <c>HEAD</c>) says
/// <c>x-telemetry-state</c>. <b>A block is kept until the service says it is <c>stored</c></b>; <b>a segment is kept until its hour's
/// block is written</b> (protocol v14): the service has it once it is <c>received</c>, but a node that takes the agent over does not, so
/// after every connection (<see cref="Moved"/>) the hour's segments are offered again, by <c>HEAD</c>, and sent to a node that does not
/// have them. What fails is tried again further apart for as long as it takes; a request that makes no progress for
/// <see cref="StallTimeout"/> is given up and sent again; a 422 is a fault, said loudly and put aside in <c>refused/</c>, never sent again.
/// </para>
/// Thread-safe: <see cref="Record"/> and <see cref="RecordState"/> may be called from anywhere.
/// </summary>
public sealed class TelemetryRecord : IDisposable {
    /// <summary>The record's block: an hour.</summary>
    public const double BlockS = 3600;

    /// <summary>A segment of the hour so far is sealed this often.</summary>
    public const double SegmentS = 300;

    /// <summary>The service's limit on a segment's stretch (<c>telemetry.rs</c>: <c>SEGMENT_MOST_S</c>).</summary>
    public const double SegmentMostS = 15 * 60;

    /// <summary>The header a <c>HEAD</c> and a <c>PUT</c> say a file's standing in: <c>wanted</c> | <c>received</c> | <c>stored</c>.</summary>
    public const string StateHeader = "x-telemetry-state";

    /// <summary>How long after a stretch ends samples stamped inside it are still taken before it is sealed.</summary>
    public const double GraceSDefault = 2;

    /// <summary>How often the journal says the agent is still recording (where a run that died is taken to end).</summary>
    public const double MarkSDefault = 10;

    /// <summary>A sample stamped further ahead of the clock than this is not taken.</summary>
    public const double FutureS = 60;

    /// <summary>A beat that comes this long after the last one means the host slept: a gap, not a recording.</summary>
    public const double GapSDefault = 60;

    /// <summary>A channel's name and its site, as the service keys them, are at most this many bytes.</summary>
    public const int NameMost = 512;

    public const double RetryBaseS = 1, RetryCapS = 300;

    /// <summary>A block the service has received is asked about again from this, doubling to the cap.</summary>
    public const double PollBaseS = 5, PollCapS = 600;

    /// <summary>A token or address the service refuses is tried again after this.</summary>
    public const double RefusedWaitS = 60;

    /// <summary>Files sent in one beat, at most.</summary>
    public const int AtOnce = 16;

    private const long Us = 1_000_000;

    private readonly object gate = new();
    private readonly long blockUs;
    private readonly long segUs;
    private readonly string hoursDir;
    private readonly Func<double> clock;
    private readonly HttpClient http;
    private readonly Dictionary<long, Hour> hours = new();
    private readonly Dictionary<string, Try> tries = new();
    private readonly HashSet<string> saidOnce = new();
    private readonly Queue<(SpoolKind Kind, string Sha, string State)> sent = new();
    private List<(SpoolKind Kind, TelemetryBlock Block, Hour? Hour)> retry = new();
    private long? runBegin;
    private bool opened;
    private long sealedUpto = long.MinValue / 2;
    private double? lastTick;
    private double lastMark = double.NegativeInfinity;
    private int failures;
    private double linkNotBefore;
    private CancellationTokenSource? beat;
    private Task? beating;
    private int users;
    private readonly SemaphoreSlim shipping = new(1, 1);
    // the address the agent is connected at now, taken up by the next send (Moved)
    private string? moving;

    public TelemetryRecord(string baseUrl, string siteId, string token, string spoolDirectory, double blockS = BlockS, double segmentS = SegmentS,
        long maxBytes = TelemetrySpool.DefaultMaxBytes, long minFreeBytes = TelemetrySpool.DefaultMinFreeBytes, Func<double>? clock = null, HttpMessageHandler? handler = null) {
        BaseUrl = baseUrl.TrimEnd('/');
        SiteId = siteId;
        Token = token;
        blockUs = (long)Math.Round(blockS * Us);
        segUs = (long)Math.Round(Math.Min(segmentS, blockS) * Us);

        if (blockUs <= 0 || segUs <= 0 || blockUs > BlockS * Us || segUs > SegmentMostS * Us) {
            throw new ArgumentException($"a block is at most {BlockS} s and a segment at most {SegmentMostS} s");
        }

        this.clock = clock ?? Timestamp.Now;
        Spool = new TelemetrySpool(spoolDirectory, maxBytes, minFreeBytes, Said);
        hoursDir = Path.Combine(Spool.Directory, "hours");
        http = handler == null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        // (a request is given up when it makes no progress for StallTimeout, not after a total)
        http.Timeout = Timeout.InfiniteTimeSpan;
    }

    /// <summary>Where files are sent: the node the agent is connected to (v14; <see cref="Moved"/>).</summary>
    public string BaseUrl { get; private set; }

    /// <summary>A request that makes no progress for this long is given up, and sent again (v14: 20 s).</summary>
    public TimeSpan StallTimeout { get; set; } = TimeSpan.FromSeconds(20);

    public string SiteId { get; }

    /// <summary>The agent token files are sent with (it may be changed: a new one minted for the site).</summary>
    public string Token { get; set; }

    public TelemetrySpool Spool { get; }

    public double GraceS { get; set; } = GraceSDefault;

    public double MarkS { get; set; } = MarkSDefault;

    /// <summary>A beat this long after the last means the host slept (null: never taken for a gap; tests).</summary>
    public double? GapS { get; set; } = GapSDefault;

    /// <summary>How often the beat seals and sends.</summary>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>Told what a person must hear (<c>info</c> | <c>warn</c> | <c>error</c>): a block lost to a full spool, a file the service refused.</summary>
    public Action<string, string>? Say { get; set; }

    /// <summary>The retries' jitter, 0 to 1.</summary>
    public Func<double> Rng { get; set; } = Random.Shared.NextDouble;

    public TelemetryStats Stats { get; } = new();

    /// <summary>The stretches of blocks lost to a full spool (gaps in the record), oldest first.</summary>
    public IReadOnlyList<(long From, long To)> Lost => Spool.Lost;

    /// <summary>What the service answered, newest last: (kind, sha256, state).</summary>
    public IReadOnlyList<(SpoolKind Kind, string Sha, string State)> Sent {
        get {
            lock (sent) return sent.ToList();
        }
    }

    /// <summary>For tests: each block and segment as it is sealed, before it is written.</summary>
    internal Action<SpoolKind, TelemetryBlock>? SealedForTest { get; set; }

    // ---- what a person must hear ---------------------------------------------------------------------

    private void Said(string level, string message) {
        try {
            Say?.Invoke(level, message);
        } catch (Exception) {
            // what is said must never stop the record being written
        }
    }

    private void SayOnce(string key, string level, string message) {
        if (saidOnce.Add(key)) {
            Said(level, message);
        }
    }

    // ---- recording ------------------------------------------------------------------------------------

    private static long ToUs(double t) => (long)Math.Round(t * Us);

    private long HourOf(long tUs) => tUs - (((tUs % blockUs) + blockUs) % blockUs);

    private void Write(Hour h, Action<Utf8JsonWriter> item) {
        try {
            h.File ??= new StreamWriter(new FileStream(h.Path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false));
            var buffer = new MemoryStream();

            using (var w = new Utf8JsonWriter(buffer)) {
                w.WriteStartArray();
                item(w);
                w.WriteEndArray();
            }

            h.File.Write(Encoding.UTF8.GetString(buffer.ToArray()));
            h.File.Write('\n');
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException) {
            Stats.JournalErrors++;
            SayOnce("journal", "error", $"telemetry journal {h.Path} cannot be written ({e.Message}): what is recorded now is held in memory only");
        }
    }

    private static void WriteValue(Utf8JsonWriter w, Value v) {
        switch (v.Kind) {
            case ValueKind.Number:
                w.WriteNumberValue(v.AsDouble()!.Value);
                break;
            case ValueKind.Bool:
                w.WriteBooleanValue(v.AsBool()!.Value);
                break;
            default:
                w.WriteStringValue(v.AsText());
                break;
        }
    }

    private static void WriteValues(Utf8JsonWriter w, IEnumerable<KeyValuePair<string, Value>> values) {
        w.WriteStartObject();

        foreach (var (name, v) in values) {
            w.WritePropertyName(name);
            WriteValue(w, v);
        }

        w.WriteEndObject();
    }

    private static Value? ReadValue(JsonElement e) => e.ValueKind switch {
        JsonValueKind.Number => Value.Number(e.GetDouble()),
        JsonValueKind.True => Value.Bool(true),
        JsonValueKind.False => Value.Bool(false),
        JsonValueKind.String => Value.Text(e.GetString()!),
        _ => default(Value?), // never a bare null: Value converts from string, and null would become text
    };

    private Hour OpenHour(long start) {
        var h = new Hour(start, start + blockUs, Path.Combine(hoursDir, $"{start:D20}.ndjson"));
        hours[start] = h;

        if (runBegin is { } begun) {
            var live = Math.Max(begun, start);
            h.Live = live;
            Write(h, w => {
                w.WriteStringValue("b");
                w.WriteNumberValue(live);
            });
            h.Last = Math.Max(h.Last, live);
        }

        return h;
    }

    private Hour HourAt(long start) => hours.TryGetValue(start, out var h) ? h : OpenHour(start);

    /// <summary>An hour's journal read back; a run it shows begun and never ended ends where the journal last shows the agent recording, and that is written down.</summary>
    private Hour? Load(string path) {
        if (!long.TryParse(Path.GetFileNameWithoutExtension(path), NumberStyles.None, CultureInfo.InvariantCulture, out var start)) {
            return null;
        }

        var h = new Hour(start, start + blockUs, path);
        long? began = null;
        string text;

        try {
            using var f = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var r = new StreamReader(f, new UTF8Encoding(false));
            text = r.ReadToEnd();
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            Said("error", $"telemetry journal {path} cannot be read ({e.Message}); left where it is");
            return null;
        }

        var lines = text.Split('\n');

        // the last piece has no newline after it: empty, or a line a crash cut short
        for (var i = 0; i < lines.Length - 1; i++) {
            try {
                using var doc = JsonDocument.Parse(lines[i]);
                var item = doc.RootElement;
                var op = item[0].GetString();

                switch (op) {
                    case "s": {
                        var t = item[1].GetInt64();

                        foreach (var p in item[2].EnumerateObject()) {
                            if (ReadValue(p.Value) is { } v) {
                                if (!h.Series.TryGetValue(p.Name, out var s)) {
                                    h.Series[p.Name] = s = new Series();
                                }

                                s.Add(t, v);
                            }
                        }

                        h.Last = Math.Max(h.Last, t + 1);
                        break;
                    }
                    case "b":
                        began = item[1].GetInt64();
                        h.Last = Math.Max(h.Last, began.Value);
                        break;
                    case "e": {
                        var e = item[1].GetInt64();

                        if (began is { } b && e > b) {
                            h.Runs.Add((b, e));
                        }

                        began = null;
                        h.Last = Math.Max(h.Last, e);
                        break;
                    }
                    case "u":
                        h.Last = Math.Max(h.Last, item[1].GetInt64());
                        break;
                    case "g":
                        h.Seg = Math.Max(h.Seg, item[1].GetInt64());
                        h.Last = Math.Max(h.Last, h.Seg);
                        break;
                    case "k":
                        foreach (var p in item[1].EnumerateObject()) {
                            if (ReadValue(p.Value) is { } v) {
                                h.Carried[p.Name] = v;
                            }
                        }

                        break;
                }
            } catch (Exception e) when (e is JsonException or InvalidOperationException or IndexOutOfRangeException or FormatException or KeyNotFoundException) {
                // a line that cannot be read is passed over
            }
        }

        if (began is { } open) {
            var end = Math.Max(open, Math.Min(h.Last, h.End));

            if (end > open) {
                h.Runs.Add((open, end));
            }

            Write(h, w => {
                w.WriteStringValue("e");
                w.WriteNumberValue(end);
            });
        }

        return h;
    }

    /// <summary>Begin recording: what an earlier run left is taken up (an hour that is over is sealed from its journal, the hour in progress goes on), and a run begins now.</summary>
    public void Open(double? now = null) {
        var snaps = new List<(SpoolKind, TelemetryBlock, Hour?)>();

        lock (gate) {
            if (runBegin != null) {
                return;
            }

            var t = now ?? clock();
            var nowUs = ToUs(t);
            opened = true;

            foreach (var path in Directory.EnumerateFiles(hoursDir, "*.ndjson").OrderBy(p => p, StringComparer.Ordinal)) {
                if (long.TryParse(Path.GetFileNameWithoutExtension(path), NumberStyles.None, CultureInfo.InvariantCulture, out var s) && hours.ContainsKey(s)) {
                    continue;
                }

                if (Load(path) is not { } h) {
                    continue;
                }

                if (h.End <= nowUs) {
                    snaps.Add(Seal(h));
                } else {
                    hours[h.Start] = h;
                }
            }

            sealedUpto = Math.Max(sealedUpto, HourOf(nowUs));
            runBegin = nowUs;

            if (hours.TryGetValue(HourOf(nowUs), out var current)) {
                current.Live = nowUs;
                Write(current, w => {
                    w.WriteStringValue("b");
                    w.WriteNumberValue(nowUs);
                });
            } else {
                OpenHour(HourOf(nowUs));
            }

            lastTick = t;
            lastMark = t;
            Flush();
        }

        Out(snaps);
    }

    /// <summary>
    /// Record one sample of <paramref name="channel"/> (<c>&lt;entity&gt;.&lt;property&gt;</c>) at <paramref name="t"/> (unix seconds on
    /// the site's clock; null: now). Returns whether it was taken (false: a number that is not finite, a name the service cannot
    /// key, stamped too far ahead, or late for an hour already sealed). It goes into the record only, never over the socket.
    /// </summary>
    public bool Record(string channel, double? t, Value value) =>
        Take(t ?? clock(), new[] { new KeyValuePair<string, Value>(channel, value) }) == 1;

    /// <summary>Record what a state message says, <c>{entity: {property: value}}</c>, at <paramref name="t"/>. Returns how many values were taken.</summary>
    public int RecordState(double t, IReadOnlyDictionary<string, Dictionary<string, Value>> state) =>
        Take(t, state.SelectMany(e => e.Value.Select(p => new KeyValuePair<string, Value>(Channels.Channel(e.Key, p.Key), p.Value))));

    /// <summary>A channel the service can key (<c>telemetry_channels/&lt;site&gt;/&lt;name&gt;</c>): not empty, no control characters, short enough.</summary>
    private bool NameOk(string name) =>
        !string.IsNullOrEmpty(name)
        && Encoding.UTF8.GetByteCount(name) + Encoding.UTF8.GetByteCount(SiteId) + 1 <= NameMost
        && !name.Any(char.IsControl);

    private int Take(double t, IEnumerable<KeyValuePair<string, Value>> values) {
        var kept = new Dictionary<string, Value>(StringComparer.Ordinal);
        var bad = 0;

        foreach (var (name, v) in values) {
            if ((v.Kind == ValueKind.Number && !double.IsFinite(v.AsDouble()!.Value)) || (v.Kind == ValueKind.Text && v.AsText() == null) || !NameOk(name)) {
                bad++;
                continue;
            }

            kept[name] = v;
        }

        if (!double.IsFinite(t) || Math.Abs(t) > 1e12) {
            bad += kept.Count;
            kept.Clear();
        }

        if (kept.Count > 0 && !opened) {
            Open(); // recording begins with the first sample
        }

        lock (gate) {
            Stats.Refused += bad;

            if (kept.Count == 0) {
                return 0;
            }

            if (runBegin == null) {
                Stats.Refused += kept.Count;
                return 0;
            }

            var tUs = ToUs(t);

            if (tUs > ToUs(clock()) + (long)(FutureS * Us)) {
                Stats.Refused += kept.Count;
                return 0;
            }

            var start = HourOf(tUs);

            if (start < sealedUpto) {
                Stats.Late += kept.Count;
                return 0;
            }

            var h = HourAt(start);
            Write(h, w => {
                w.WriteStringValue("s");
                w.WriteNumberValue(tUs);
                WriteValues(w, kept);
            });

            foreach (var (name, v) in kept) {
                if (!h.Series.TryGetValue(name, out var s)) {
                    h.Series[name] = s = new Series();
                }

                s.Add(tUs, v);
            }

            h.Last = Math.Max(h.Last, tUs + 1);
            return kept.Count;
        }
    }

    // ---- sealing ------------------------------------------------------------------------------------

    /// <summary>
    /// Each channel's value at moment <paramref name="a"/>: its latest within the stretch recording at <paramref name="a"/> (with the
    /// values carried in when that stretch began at the hour's start). Nothing when no stretch was recording at <paramref name="a"/>: a
    /// value is never carried across a gap.
    /// </summary>
    private static Dictionary<string, Value> CarriedAt(Hour h, long a) {
        long? begin = null;

        foreach (var (b, e) in h.Runs) {
            if (b <= a && a < e) {
                begin = b;
            }
        }

        if (h.Live is { } live && live <= a) {
            begin = live;
        }

        if (begin is not { } since) {
            return new Dictionary<string, Value>();
        }

        var o = since == h.Start ? new Dictionary<string, Value>(h.Carried, StringComparer.Ordinal) : new Dictionary<string, Value>(StringComparer.Ordinal);

        foreach (var (name, s) in h.Series) {
            if (s.Latest(a, since) is { } v) {
                o[name] = v;
            }
        }

        return o;
    }

    /// <summary>
    /// The stretch [a, b) of an hour as a block of its channels' columns, never a row a sample (a busy hour is hundreds of thousands
    /// of them). <paramref name="handOver"/>: the hour is over and nothing will change it, so its own series are handed over as
    /// they are; otherwise what is in the stretch is copied (the hour goes on being written while the block is).
    /// </summary>
    private TelemetryBlock Snapshot(Hour h, long a, long b, bool handOver = false) {
        var block = new TelemetryBlock(SiteId, a, b);
        var spans = new List<(long, long)>(h.Runs);

        if (h.Live is { } live) {
            spans.Add((live, b));
        }

        block.Covers.AddRange(Merge(spans, a, b));
        var carried = CarriedAt(h, a);

        foreach (var (name, s) in h.Series) {
            Value? c = carried.Remove(name, out var v) ? v : default(Value?);
            var (from, to) = s.Range(a, b);

            if (handOver) {
                block.AddChannel(new ChannelColumns(name, c, s.Times, s.Values, from, to));
            } else {
                var (t, x) = s.Copy(from, to);
                block.AddChannel(new ChannelColumns(name, c, t, x, 0, t.Length));
            }
        }

        foreach (var (name, v) in carried) {
            block.AddChannel(new ChannelColumns(name, v, Array.Empty<long>(), Array.Empty<Value>(), 0, 0));
        }

        return block;
    }

    /// <summary>Stretches clipped to [lo, hi), joined where they meet, in order.</summary>
    internal static List<(long From, long To)> Merge(IEnumerable<(long From, long To)> spans, long lo, long hi) {
        var o = new List<(long From, long To)>();

        foreach (var (b, e) in spans.Select(s => (Math.Max(s.From, lo), Math.Min(s.To, hi))).OrderBy(s => s.Item1).ThenBy(s => s.Item2)) {
            if (e <= b) {
                continue;
            }

            if (o.Count > 0 && b <= o[^1].To) {
                o[^1] = (o[^1].From, Math.Max(o[^1].To, e));
            } else {
                o.Add((b, e));
            }
        }

        return o;
    }

    private void EndLive(Hour h, long e) {
        if (h.Live is not { } live) {
            return;
        }

        e = Math.Max(live, Math.Min(e, h.End));

        if (e > live) {
            h.Runs.Add((live, e));
        }

        Write(h, w => {
            w.WriteStringValue("e");
            w.WriteNumberValue(e);
        });
        h.Live = null;
        h.Last = Math.Max(h.Last, e);
    }

    /// <summary>Segments of <paramref name="h"/> from where they were written up to <paramref name="upto"/>, one for each window of the segment length that was recorded in (so none is ever longer than a window).</summary>
    private void Segments(Hour h, long upto, List<(SpoolKind, TelemetryBlock, Hour?)> snaps) {
        var x = h.Seg;

        while (x < upto) {
            var nb = h.Start + ((x - h.Start) / segUs + 1) * segUs;
            var y = Math.Min(Math.Min(nb, upto), h.End);
            var seg = Snapshot(h, x, y);

            if (seg.Covers.Count > 0) {
                snaps.Add((SpoolKind.Segment, seg, null));
            }

            x = y;
        }

        if (upto > h.Seg) {
            h.Seg = upto;
            Write(h, w => {
                w.WriteStringValue("g");
                w.WriteNumberValue(upto);
            });
        }
    }

    /// <summary>An hour is over: its recording ends at its end (and, still going, the next hour opens with every value carried in), and its block is taken.</summary>
    private (SpoolKind, TelemetryBlock, Hour?) Seal(Hour h) {
        if (h.Live != null) {
            if (runBegin is { } begun && begun < h.End) {
                var carried = CarriedAt(h, h.End);
                var next = HourAt(h.End);

                if (carried.Count > 0 && next.Live == next.Start) {
                    next.Carried = new Dictionary<string, Value>(carried, StringComparer.Ordinal);
                    Write(next, w => {
                        w.WriteStringValue("k");
                        WriteValues(w, carried);
                    });
                }
            }

            EndLive(h, h.End);
        }

        // the hour is over: no sample goes into it again (one late for it is refused), so its series are the block's
        var block = Snapshot(h, h.Start, h.End, handOver: true);
        h.Close();
        hours.Remove(h.Start);
        sealedUpto = Math.Max(sealedUpto, h.End);
        return (SpoolKind.Block, block, h);
    }

    private void Flush() {
        foreach (var h in hours.Values) {
            try {
                h.File?.Flush();
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ObjectDisposedException) {
                Stats.JournalErrors++;
                SayOnce("journal", "error", $"telemetry journal {h.Path} cannot be written ({e.Message})");
            }
        }
    }

    /// <summary>The beat: segments and hours that are due are sealed into the spool, and the journal says the agent is still recording. Returns how many files were written.</summary>
    public int Tick(double? now = null) {
        var snaps = new List<(SpoolKind, TelemetryBlock, Hour?)>();

        lock (gate) {
            if (runBegin == null) {
                return Out(snaps);
            }

            var t = now ?? clock();
            var nowUs = ToUs(t);
            var graceUs = (long)Math.Round(GraceS * Us);

            if (GapS is { } gap && lastTick is { } last && t - last > gap) {
                // the host slept (or the beat stood still): the recording ended where it was last seen
                var seen = ToUs(last) + 1;

                foreach (var h in hours.Values.ToList()) {
                    EndLive(h, seen);
                }

                runBegin = nowUs;

                if (hours.TryGetValue(HourOf(nowUs), out var cur)) {
                    cur.Live = nowUs;
                    Write(cur, w => {
                        w.WriteStringValue("b");
                        w.WriteNumberValue(nowUs);
                    });
                } else {
                    OpenHour(HourOf(nowUs));
                }

                Said("warn", $"telemetry: nothing was recorded for {t - last:0} s (the host slept or stood still): a gap in the record");
            }

            lastTick = t;
            var current = HourAt(HourOf(nowUs));

            if (t - lastMark >= MarkS) {
                Write(current, w => {
                    w.WriteStringValue("u");
                    w.WriteNumberValue(nowUs);
                });
                current.Last = Math.Max(current.Last, nowUs);
                lastMark = t;
            }

            foreach (var h in hours.Values.OrderBy(h => h.Start).ToList()) {
                if (h.End + graceUs <= nowUs) {
                    snaps.Add(Seal(h));
                }
            }

            foreach (var h in hours.Values.OrderBy(h => h.Start).ToList()) {
                if (h.Start >= nowUs - graceUs) {
                    continue;
                }

                var k = (nowUs - graceUs - h.Start) / segUs;
                k = Math.Min(k, (h.End - h.Start - 1) / segUs); // the window that ends the hour is the block's
                var upto = h.Start + k * segUs;

                if (upto > h.Seg) {
                    Segments(h, upto, snaps);
                }
            }

            Flush();
        }

        return Out(snaps);
    }

    /// <summary>Recording stops: an hour that is over is sealed, the hour in progress goes as a segment of the hour so far and its journal stays for the next run to take up.</summary>
    private List<(SpoolKind, TelemetryBlock, Hour?)> EndRun(double? now = null) {
        var snaps = new List<(SpoolKind, TelemetryBlock, Hour?)>();

        lock (gate) {
            if (runBegin == null) {
                return snaps;
            }

            var nowUs = ToUs(now ?? clock());
            var end = nowUs + 1;

            foreach (var h in hours.Values.OrderBy(h => h.Start).ToList()) {
                if (h.End <= nowUs) {
                    snaps.Add(Seal(h));
                }
            }

            foreach (var h in hours.Values.OrderBy(h => h.Start).ToList()) {
                if (h.Live != null && h.Start <= nowUs) {
                    EndLive(h, end);
                    Segments(h, Math.Min(end, h.End), snaps);
                } else {
                    EndLive(h, h.Start);
                }

                h.Close();
            }

            runBegin = null;
        }

        return snaps;
    }

    /// <summary>Sealed snapshots written into the spool (outside the lock: a file takes a moment).</summary>
    private int Out(List<(SpoolKind Kind, TelemetryBlock Block, Hour? Hour)> snaps) {
        List<(SpoolKind Kind, TelemetryBlock Block, Hour? Hour)> todo;

        lock (gate) {
            todo = retry.Concat(snaps).ToList();
            retry = new();
        }

        var written = 0;

        foreach (var (kind, block, hour) in todo) {
            SealedForTest?.Invoke(kind, block);
            byte[] data;

            try {
                data = BlockFormat.Write(block);
            } catch (ArgumentException e) {
                Said("error", $"telemetry: the {Word(kind)} of {TelemetrySpool.When(block.FromUs)} cannot be written ({e.Message}); dropped");
                continue;
            }

            SpoolFile? kept;

            try {
                if (kind == SpoolKind.Block) {
                    Spool.DropSegments(block.FromUs, block.ToUs);
                }

                kept = Spool.Put(kind, block.FromUs, block.ToUs, data);
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                if (kind == SpoolKind.Block) {
                    lock (gate) retry.Add((kind, block, hour));
                    SayOnce($"write-{block.FromUs}", "error", $"telemetry: the block of {TelemetrySpool.When(block.FromUs)} cannot be written to the spool ({e.Message}); tried again");
                }

                continue;
            }

            if (kept != null) {
                written++;

                if (kind == SpoolKind.Block) {
                    Stats.Blocks++;
                } else {
                    Stats.Segments++;
                }
            }

            if (kind == SpoolKind.Block && hour != null) {
                try {
                    File.Delete(hour.Path);
                } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                }
            }
        }

        return written;
    }

    private static string Word(SpoolKind kind) => kind == SpoolKind.Block ? "block" : "segment";

    // ---- sending --------------------------------------------------------------------------------------

    private string Url(SpoolFile f) => $"{BaseUrl}/agent/{Uri.EscapeDataString(SiteId)}/telemetry/{(f.Kind == SpoolKind.Block ? "blocks" : "segments")}/{f.Sha}";

    private static double Backoff(int attempt, double baseS, double capS, double rng) =>
        Math.Min(capS, baseS * Math.Pow(2, Math.Clamp(attempt, 0, 30))) * (0.5 + 0.5 * rng);

    private void LinkFailed(double now, double baseS = RetryBaseS) {
        linkNotBefore = now + Backoff(failures, baseS, RetryCapS, Rng());
        failures++;
    }

    private void Note(SpoolKind kind, string sha, string state) {
        lock (sent) {
            if (sent.Count >= 1000) {
                sent.Dequeue();
            }

            sent.Enqueue((kind, sha, state));
        }
    }

    /// <summary>
    /// Send what is due, oldest first: a file the service has not answered for by <c>PUT</c>, a block it said it received by
    /// <c>HEAD</c> (further apart each time) until it says stored, a segment it has by <c>HEAD</c> once after the agent moved
    /// (<see cref="Moved"/>). Returns how many requests the service answered (0: nothing was due, or the link is down).
    /// </summary>
    public async Task<int> ShipAsync(double? now = null, int? most = null, CancellationToken ct = default) {
        // one sender at a time: the beat, a close, a test
        await shipping.WaitAsync(ct).ConfigureAwait(false);

        try {
            return await ShipNowAsync(now, most, ct).ConfigureAwait(false);
        } finally {
            shipping.Release();
        }
    }

    /// <summary>
    /// The agent is connected again, to another node or the same one (protocol v14): from the next send everything goes to
    /// <paramref name="baseUrl"/>, at once, and what that node may not have is offered to it again (the hour's segments, by <c>HEAD</c>;
    /// the blocks it has not said are stored).
    /// </summary>
    public void Moved(string baseUrl) {
        lock (gate) {
            moving = baseUrl.TrimEnd('/');
        }
    }

    /// <summary>Take up a move (<see cref="Moved"/>), under <see cref="shipping"/>.</summary>
    private void TakeMove(double now) {
        string? to;

        lock (gate) {
            to = moving;
            moving = null;
        }

        if (to == null) {
            return;
        }

        BaseUrl = to;
        linkNotBefore = 0;
        failures = 0;
        var here = Spool.Files().Select(f => f.Name).ToHashSet();

        foreach (var (name, st) in tries.ToList()) {
            if (!here.Contains(name)) {
                tries.Remove(name);
            } else if (st.State is "held" or "received") {
                st.NotBefore = now;
            }
        }
    }

    private async Task<int> ShipNowAsync(double? now, int? most, CancellationToken ct) {
        var t = now ?? clock();
        TakeMove(t);

        if (t < linkNotBefore) {
            return 0;
        }

        var answered = 0;

        foreach (var f in Spool.Files()) {
            if (most is { } m && answered >= m) {
                break;
            }

            if (!tries.TryGetValue(f.Name, out var st)) {
                tries[f.Name] = st = new Try();
            }

            if (st.NotBefore > t) {
                continue;
            }

            var asking = st.State is "received" or "held";
            HttpResponseMessage r;

            try {
                using var request = new HttpRequestMessage(asking ? HttpMethod.Head : HttpMethod.Put, Url(f));
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token);

                if (!asking) {
                    byte[] body;

                    try {
                        body = await File.ReadAllBytesAsync(f.Path, ct).ConfigureAwait(false);
                    } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                        tries.Remove(f.Name);
                        continue;
                    }

                    request.Content = new ByteArrayContent(body);
                    request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/vnd.apache.parquet");
                }

                r = await Stall.SendAsync(http, request, StallTimeout, ct).ConfigureAwait(false);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                throw;
            } catch (Exception e) when (e is HttpRequestException or OperationCanceledException or IOException) {
                LinkFailed(t);
                break; // the link is down: not file after file
            }

            using (r) {
                answered++;
                var state = r.Headers.TryGetValues(StateHeader, out var said) ? said.FirstOrDefault() : null;

                if (r.StatusCode == HttpStatusCode.OK && state is "received" or "stored") {
                    failures = 0;

                    if (!asking || state == "stored") {
                        Note(f.Kind, f.Sha, state);
                    }

                    if (f.Kind == SpoolKind.Segment) {
                        // kept until its hour's block is written (which takes its place), and asked about only after a move (v14)
                        st.State = "held";
                        st.NotBefore = double.PositiveInfinity;
                    } else if (state == "stored") {
                        Spool.Remove(f);
                        tries.Remove(f.Name);
                        Stats.Stored++;
                    } else {
                        Spool.MarkReceived(f.Sha, true);
                        st.State = "received";
                        st.NotBefore = t + Backoff(st.Polls, PollBaseS, PollCapS, Rng());
                        st.Polls++;
                    }

                    continue;
                }

                if (asking && r.StatusCode == HttpStatusCode.NotFound) {
                    // the service no longer has it: sent again
                    Spool.MarkReceived(f.Sha, false);
                    st.State = null;
                    st.Polls = 0;
                    st.NotBefore = t;
                    continue;
                }

                if (!asking && (r.StatusCode == HttpStatusCode.RequestEntityTooLarge || (int)r.StatusCode == 422)) {
                    var word = await ErrorOf(r, ct).ConfigureAwait(false);
                    var dest = Spool.Refuse(f);
                    tries.Remove(f.Name);
                    Stats.Rejected++;
                    Said("error", $"telemetry: the service refused the {Word(f.Kind)} of {TelemetrySpool.When(f.FromUs)} to {TelemetrySpool.When(f.ToUs)} (HTTP {(int)r.StatusCode}: {word}); it is not sent again and is kept at {dest}");
                    continue;
                }

                if ((int)r.StatusCode >= 500 || r.StatusCode == HttpStatusCode.TooManyRequests) {
                    LinkFailed(t);
                    break;
                }

                // the token, the site or the address is refused: the same for every file
                SayOnce($"http-{(int)r.StatusCode}", "warn", $"telemetry: the service answers HTTP {(int)r.StatusCode} ({await ErrorOf(r, ct).ConfigureAwait(false)}); tried again every minute or so");
                LinkFailed(t, RefusedWaitS);
                break;
            }
        }

        return answered;
    }

    private static async Task<string> ErrorOf(HttpResponseMessage r, CancellationToken ct) {
        string text;

        try {
            text = await r.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        } catch (Exception e) when (e is HttpRequestException or IOException or OperationCanceledException) {
            return $"HTTP {(int)r.StatusCode}";
        }

        try {
            using var doc = JsonDocument.Parse(text);

            if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("error", out var e) && e.ValueKind == JsonValueKind.String) {
                return e.GetString()!;
            }
        } catch (JsonException) {
        }

        return text.Length == 0 ? $"HTTP {(int)r.StatusCode}" : text[..Math.Min(200, text.Length)];
    }

    // ---- the beat -------------------------------------------------------------------------------------

    /// <summary>
    /// Begin recording (<see cref="Open"/>) and the beat that seals and sends every <see cref="Interval"/>. Starts are counted, and only
    /// the last <see cref="CloseAsync"/> ends the run: one record may serve an agent that is still closing and the one after it, which is
    /// how a host keeps one record per directory (two would write one hour's journal at once).
    /// </summary>
    public void Start() {
        lock (gate) {
            users++;
        }

        Open();

        lock (gate) {
            if (beating is { IsCompleted: false }) {
                return;
            }

            beat = new CancellationTokenSource();
            var ct = beat.Token;
            beating = Task.Run(() => BeatAsync(ct));
        }
    }

    private async Task BeatAsync(CancellationToken ct) {
        while (!ct.IsCancellationRequested) {
            try {
                await Task.Delay(Interval, ct).ConfigureAwait(false);
            } catch (OperationCanceledException) {
                return;
            }

            try {
                Tick();
                await ShipAsync(most: AtOnce, ct: ct).ConfigureAwait(false);
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                return;
            } catch (Exception e) {
                // the beat must outlive anything a file can do
                SayOnce($"beat-{e.GetType().Name}", "warn", $"telemetry beat: {e.GetType().Name}: {e.Message}");
            }
        }
    }

    /// <summary>
    /// Stop recording: the hour so far is sealed as a segment (its journal stays for the next run), and what the spool holds is sent
    /// within <paramref name="timeout"/> (zero: nothing is sent). What is left stays in the spool for the next run. True when nothing
    /// was left that the service does not have (segments it has stay until their hour's block). While another <see cref="Start"/> is
    /// still open this only counts it off.
    /// </summary>
    public async Task<bool> CloseAsync(TimeSpan timeout) {
        Task? b;

        lock (gate) {
            if (users > 1) {
                // another agent still records through this one: its close ends the run
                users--;
                return false;
            }

            users = 0;
            beat?.Cancel();
            b = beating;
        }

        if (b != null) {
            try {
                await b.ConfigureAwait(false);
            } catch (OperationCanceledException) {
            }
        }

        Out(EndRun());

        if (timeout > TimeSpan.Zero) {
            using var limit = new CancellationTokenSource(timeout);
            linkNotBefore = 0;

            await shipping.WaitAsync().ConfigureAwait(false);

            try {
                foreach (var st in tries.Values.Where(st => st.State != "held")) {
                    st.NotBefore = 0;
                }
            } finally {
                shipping.Release();
            }

            try {
                while (!limit.IsCancellationRequested && await ShipAsync(ct: limit.Token).ConfigureAwait(false) > 0) {
                }
            } catch (OperationCanceledException) {
            }
        }

        return Spool.Files().All(f => f.Kind == SpoolKind.Segment && tries.TryGetValue(f.Name, out var st) && st.State == "held");
    }

    public void Dispose() {
        lock (gate) {
            beat?.Cancel();

            foreach (var h in hours.Values) {
                h.Close();
            }
        }

        http.Dispose();
        shipping.Dispose();
    }

    // ---- the hour being written -------------------------------------------------------------------

    /// <summary>One channel's samples in an hour, in time order (a moment held once: the last stands).</summary>
    private sealed class Series {
        private readonly List<long> t = new();
        private readonly List<Value> v = new();

        public void Add(long at, Value value) {
            if (t.Count == 0 || t[^1] < at) {
                t.Add(at);
                v.Add(value);
                return;
            }

            var i = t.BinarySearch(at);

            if (i >= 0) {
                v[i] = value;
            } else {
                t.Insert(~i, at);
                v.Insert(~i, value);
            }
        }

        private int LowerBound(long at) {
            var i = t.BinarySearch(at);

            if (i < 0) {
                return ~i;
            }

            while (i > 0 && t[i - 1] == at) {
                i--;
            }

            return i;
        }

        /// <summary>The latest value at since ≤ t &lt; before.</summary>
        public Value? Latest(long before, long since) {
            var i = LowerBound(before) - 1;
            return i >= 0 && t[i] >= since ? v[i] : default(Value?);
        }

        /// <summary>The samples at a ≤ t &lt; b: indexes [from, to).</summary>
        public (int From, int To) Range(long a, long b) {
            var from = LowerBound(a);
            return (from, Math.Max(from, LowerBound(b)));
        }

        public IReadOnlyList<long> Times => t;

        public IReadOnlyList<Value> Values => v;

        /// <summary>A copy of the samples [from, to).</summary>
        public (long[] T, Value[] V) Copy(int from, int to) {
            var n = Math.Max(0, to - from);
            var tt = new long[n];
            var vv = new Value[n];
            t.CopyTo(from, tt, 0, n);
            v.CopyTo(from, vv, 0, n);
            return (tt, vv);
        }
    }

    /// <summary>An hour being written: its journal, what it holds, the stretches it was recorded in.</summary>
    private sealed class Hour {
        public Hour(long start, long end, string path) {
            Start = start;
            End = end;
            Path = path;
            Seg = start;
            Last = start;
        }

        public long Start { get; }

        public long End { get; }

        public string Path { get; }

        public StreamWriter? File { get; set; }

        /// <summary>Each channel's value carried in at the start (only when recording ran across it).</summary>
        public Dictionary<string, Value> Carried { get; set; } = new(StringComparer.Ordinal);

        public Dictionary<string, Series> Series { get; } = new(StringComparer.Ordinal);

        /// <summary>Stretches recorded and over.</summary>
        public List<(long From, long To)> Runs { get; } = new();

        /// <summary>Where this process's recording began in the hour (null: it is not recording in it).</summary>
        public long? Live { get; set; }

        /// <summary>Segments have been written up to here.</summary>
        public long Seg { get; set; }

        /// <summary>The last moment the journal shows the agent recording.</summary>
        public long Last { get; set; }

        public void Close() {
            try {
                File?.Dispose();
            } catch (Exception e) when (e is IOException or ObjectDisposedException) {
            }

            File = null;
        }
    }

    private sealed class Try {
        /// <summary>What the service last said of the file (<c>received</c>; <c>held</c> for a segment it has, kept until its hour's block), null when it has not answered.</summary>
        public string? State { get; set; }

        public int Polls { get; set; }

        public double NotBefore { get; set; }
    }
}

/// <summary>Counters of a <see cref="TelemetryRecord"/>.</summary>
public sealed class TelemetryStats {
    /// <summary>Blocks and segments written into the spool.</summary>
    public long Blocks { get; internal set; }

    public long Segments { get; internal set; }

    /// <summary>Blocks the service said are stored.</summary>
    public long Stored { get; internal set; }

    /// <summary>Samples stamped for an hour already sealed.</summary>
    public long Late { get; internal set; }

    /// <summary>Samples not taken: not a measurement, a name the service cannot key, stamped too far ahead.</summary>
    public long Refused { get; internal set; }

    /// <summary>Files the service refused (put aside).</summary>
    public long Rejected { get; internal set; }

    public long JournalErrors { get; internal set; }
}
