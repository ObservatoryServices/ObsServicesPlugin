using System.Text;
using System.Text.Json;
using ObsServices.Core.Agent;
using ObsServices.Core.Protocol;

namespace ObsServices.Core.Logging;

/// <summary>
/// Where log lines wait for the service (protocol v8). Every line goes to a file first, one file per run of the
/// agent (<c>&lt;run&gt;.log</c>, newline-delimited <see cref="LogLine"/> JSON), so a crash loses nothing that
/// was flushed: the next run ships what the dead one left. The <see cref="LogShipper"/> reads batches out of
/// these files, filters them by what each source sends unasked (<see cref="SetLevel"/>) or was asked for
/// (<see cref="Boost"/>), and records how far each run got (<c>&lt;run&gt;.ack</c>); a run that is fully shipped
/// and no longer running is deleted. Lines under the floor are not sent and never come back, except around a
/// crash: a run that did not end cleanly (no <c>&lt;run&gt;.ended</c> marker) has its last <see cref="CrashDetail"/>
/// sent in full as a stream of its own, so the minutes before the death can be read at debug level.
/// Thread-safe; never logs (it is what the log goes into).
/// </summary>
public sealed class LogSpool : IDisposable {
    private const string LogExt = ".log";
    private const string AckExt = ".ack";
    private const string EndedExt = ".ended";
    private const string CrashSuffix = "-crash";

    private static readonly JsonSerializerOptions Json = ProtocolJson.Options;

    private readonly object gate = new();
    private readonly Func<double> clock;
    private readonly StringBuilder buffer = new();
    private readonly Dictionary<string, Cursor> cursors = new();
    private readonly Dictionary<string, LogLevel> levels = new();
    private readonly List<(string Source, LogLevel Level, double Until)> boosts = new();
    private readonly Timer flusher;
    private FileStream? file;
    private long seq;
    private long pendingBytes;
    private long written;
    private double lastPrune = double.NegativeInfinity;
    private bool disposed;

    public LogSpool(string directory, Func<double>? clock = null, string? run = null) {
        Directory = Path.GetFullPath(directory);
        System.IO.Directory.CreateDirectory(Directory);
        this.clock = clock ?? Timestamp.Now;
        Run = run ?? $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..4]}";
        file = new FileStream(Path.Combine(Directory, Run + LogExt), FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
        flusher = new Timer(_ => Flush(), null, FlushInterval, FlushInterval);
    }

    public string Directory { get; }

    /// <summary>This process's run: what the <c>seq</c>s of its lines count through.</summary>
    public string Run { get; }

    /// <summary>The floor of a source no <see cref="SetLevel"/> names.</summary>
    public LogLevel DefaultLevel { get; set; } = LogLevel.Info;

    /// <summary>Lines are written to disk at least this often (sooner for warnings and errors).</summary>
    public static readonly TimeSpan FlushInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>Runs older than this are deleted whether shipped or not.</summary>
    public TimeSpan Keep { get; set; } = TimeSpan.FromDays(14);

    /// <summary>The spool as a whole stays under this; the oldest runs go first (never the running one).</summary>
    public long MaxBytes { get; set; } = 200L << 20;

    /// <summary>How much of a crashed run is sent in full detail.</summary>
    public TimeSpan CrashDetail { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>The number of the last line written in this run.</summary>
    public long Written => Interlocked.Read(ref written);

    /// <summary>Bytes of this run written and not yet taken by a batch (what a shipper should look at).</summary>
    public long PendingBytes => Interlocked.Read(ref pendingBytes);

    /// <summary>Set when lines wait; the shipper waits on it and resets it.</summary>
    public AsyncSignal Pending { get; } = new();

    /// <summary>The service's own floor for now (its budget is spent), and until when.</summary>
    public LogLevel? ServiceFloor { get; private set; }

    public double ServiceFloorUntil { get; private set; }

    // ---- writing --------------------------------------------------------------------------------

    /// <summary>Append a line. Cheap and safe from any thread; nothing is sent from here.</summary>
    public void Write(LogLevel level, string source, string message, string? task = null, string? entity = null, IReadOnlyDictionary<string, object?>? fields = null) {
        if (message.Length > Logs.MaxMessage) {
            message = message[..Logs.MaxMessage] + " … [cut]";
        }

        var line = new LogLine {
            T = clock(),
            Level = level,
            Source = Logs.CleanSource(source),
            Msg = message,
            Task = string.IsNullOrEmpty(task) ? null : task,
            Entity = string.IsNullOrEmpty(entity) ? null : entity,
            Fields = fields == null || fields.Count == 0 ? null : new Dictionary<string, object?>(fields),
        };
        string json;

        lock (gate) {
            if (disposed) {
                return;
            }

            line.Seq = ++seq;
            json = JsonSerializer.Serialize(line, Json);
            buffer.Append(json).Append('\n');
            Interlocked.Exchange(ref written, line.Seq);
            Interlocked.Add(ref pendingBytes, json.Length + 1);

            if (level >= LogLevel.Warn || buffer.Length >= 64 * 1024) {
                FlushLocked();
            }
        }

        Pending.Set();
    }

    /// <summary>Write what is buffered to disk now.</summary>
    public void Flush() {
        lock (gate) {
            if (!disposed) {
                FlushLocked();
            }
        }
    }

    private void FlushLocked() {
        if (buffer.Length == 0 || file == null) {
            return;
        }

        var bytes = Encoding.UTF8.GetBytes(buffer.ToString());
        buffer.Clear();

        try {
            file.Write(bytes);
            file.Flush();
        } catch (IOException) {
            // a full disk loses lines; the spool must never take the host down with it
        }
    }

    /// <summary>Mark this run as ended cleanly, so the next one does not treat it as a crash.</summary>
    public void MarkEnded() {
        Flush();

        try {
            File.WriteAllText(Path.Combine(Directory, Run + EndedExt), clock().ToString(System.Globalization.CultureInfo.InvariantCulture));
        } catch (IOException) {
        }
    }

    // ---- levels ---------------------------------------------------------------------------------

    /// <summary>What <paramref name="sourcePrefix"/> (and everything under it) sends unasked.</summary>
    public void SetLevel(string sourcePrefix, LogLevel level) {
        lock (gate) {
            levels[Logs.CleanSource(sourcePrefix)] = level;
        }
    }

    /// <summary>What each source sends unasked, as declared; what <c>meta.levels</c> carries.</summary>
    public Dictionary<string, LogLevel> Levels {
        get {
            lock (gate) {
                return new Dictionary<string, LogLevel>(levels);
            }
        }
    }

    /// <summary>The service asked for <paramref name="sourcePrefix"/> down to <paramref name="level"/> until <paramref name="until"/> (its clock).</summary>
    public void Boost(string sourcePrefix, LogLevel level, double until) {
        var prefix = Logs.CleanSource(sourcePrefix);

        lock (gate) {
            boosts.RemoveAll(b => b.Source == prefix);
            boosts.Add((prefix, level, Math.Min(until, clock() + Logs.MaxBoostSeconds)));
        }
    }

    /// <summary>Verbosity asked for and still running.</summary>
    public IReadOnlyList<(string Source, LogLevel Level, double Until)> Boosts {
        get {
            var now = clock();

            lock (gate) {
                boosts.RemoveAll(b => b.Until <= now);
                return boosts.ToList();
            }
        }
    }

    /// <summary>The service's answer: nothing under <paramref name="floor"/> until <paramref name="until"/>.</summary>
    public void SetServiceFloor(LogLevel? floor, double? until) {
        lock (gate) {
            ServiceFloor = floor;
            ServiceFloorUntil = floor == null ? 0 : until ?? clock() + 3600;
        }
    }

    /// <summary>The lowest level <paramref name="source"/> sends right now: its declared level, lowered by a boost, raised by the service's floor.</summary>
    public LogLevel FloorFor(string source) {
        var now = clock();

        lock (gate) {
            return FloorLocked(source, now);
        }
    }

    private LogLevel FloorLocked(string source, double now) {
        var floor = DefaultLevel;
        var best = -1;

        foreach (var (prefix, level) in levels) {
            if (prefix.Length > best && Logs.Covers(prefix, source)) {
                (best, floor) = (prefix.Length, level);
            }
        }

        foreach (var (prefix, level, until) in boosts) {
            if (until > now && Logs.Covers(prefix, source) && level < floor) {
                floor = level;
            }
        }

        if (ServiceFloor is { } s && ServiceFloorUntil > now && s > floor) {
            floor = s;
        }

        return floor;
    }

    // ---- reading (for the shipper) ----------------------------------------------------------------

    /// <summary>
    /// The streams with lines to ship, oldest first and this run last: earlier runs, the detail streams of
    /// those that crashed, and this one. Also when old runs are dropped (<see cref="Keep"/>, <see cref="MaxBytes"/>):
    /// on the first call and hourly.
    /// </summary>
    public IReadOnlyList<string> Streams() {
        var now = clock();

        lock (gate) {
            if (now - lastPrune > 3600) {
                PruneLocked(now);
            }

            var runs = System.IO.Directory.EnumerateFiles(Directory, "*" + LogExt)
                .Select(Path.GetFileNameWithoutExtension)
                .Where(r => r != null && r != Run)
                .Select(r => r!)
                .OrderBy(r => r, StringComparer.Ordinal)
                .ToList();

            // a run that died: its last minutes in full, as a stream of its own
            foreach (var run in runs.Where(r => !r.EndsWith(CrashSuffix, StringComparison.Ordinal)).ToList()) {
                if (!File.Exists(Path.Combine(Directory, run + EndedExt)) && !File.Exists(Path.Combine(Directory, run + CrashSuffix + LogExt)) && !File.Exists(Path.Combine(Directory, run + CrashSuffix + AckExt))) {
                    WriteCrashDetail(run, now);

                    if (File.Exists(Path.Combine(Directory, run + CrashSuffix + LogExt))) {
                        runs.Add(run + CrashSuffix);
                    }
                }
            }

            runs.Add(Run);
            return runs;
        }
    }

    private void WriteCrashDetail(string run, double now) {
        var path = Path.Combine(Directory, run + LogExt);
        List<LogLine> lines;

        try {
            lines = ReadLines(path, 0, int.MaxValue, out _).Lines;
        } catch (IOException) {
            return;
        }

        if (lines.Count == 0) {
            MarkEndedFile(run);
            return;
        }

        var last = lines[^1].T;
        var from = last - CrashDetail.TotalSeconds;
        var detail = lines.Where(l => l.T >= from && l.Level < FloorLocked(l.Source, now)).ToList();

        if (detail.Count == 0) {
            MarkEndedFile(run);
            return;
        }

        var sb = new StringBuilder();
        var n = 0L;

        foreach (var l in detail) {
            l.Seq = ++n;
            sb.Append(JsonSerializer.Serialize(l, Json)).Append('\n');
        }

        try {
            File.WriteAllText(Path.Combine(Directory, run + CrashSuffix + LogExt), sb.ToString(), new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(Directory, run + CrashSuffix + EndedExt), string.Empty);
        } catch (IOException) {
        }
    }

    private void MarkEndedFile(string run) {
        try {
            File.WriteAllText(Path.Combine(Directory, run + EndedExt), string.Empty);
        } catch (IOException) {
        }
    }

    /// <summary>
    /// The next batch of <paramref name="stream"/>: lines after what was taken before, at or above their source's
    /// floor (a crash detail stream is sent whole), up to about <paramref name="maxRawBytes"/>. Null when nothing
    /// waits. A batch with no lines still advances the stream when taken (<see cref="Taken"/>): everything in it
    /// was under the floor.
    /// </summary>
    public LogBatch? Next(string stream, int maxRawBytes) {
        var now = clock();

        lock (gate) {
            if (stream == Run) {
                FlushLocked();
            }

            var cursor = CursorLocked(stream);
            var path = Path.Combine(Directory, stream + LogExt);
            Chunk chunk;

            try {
                chunk = ReadLines(path, cursor.Offset, maxRawBytes, out var more);
                chunk.More = more;
            } catch (FileNotFoundException) {
                return null;
            } catch (IOException) {
                return null;
            }

            if (chunk.Lines.Count == 0 && chunk.End == cursor.Offset) {
                return null;
            }

            var whole = stream.EndsWith(CrashSuffix, StringComparison.Ordinal);
            var kept = new List<LogLine>();
            var through = cursor.Seq;

            foreach (var l in chunk.Lines) {
                if (l.Seq <= cursor.Seq) {
                    continue;
                }

                through = Math.Max(through, l.Seq);

                if (whole ? !(ServiceFloor is { } s && ServiceFloorUntil > now && l.Level < s) : l.Level >= FloorLocked(l.Source, now)) {
                    kept.Add(l);
                }
            }

            return new LogBatch(stream, kept, through, chunk.End, chunk.More, new LogMeta { Run = stream, Levels = MetaLevelsLocked(now) });
        }
    }

    private Dictionary<string, LogLevel>? MetaLevelsLocked(double now) {
        var m = new Dictionary<string, LogLevel>(levels);

        foreach (var (prefix, level, until) in boosts) {
            if (until > now && (!m.TryGetValue(prefix, out var have) || level < have)) {
                m[prefix] = level;
            }
        }

        return m.Count == 0 ? null : m;
    }

    /// <summary>
    /// <paramref name="batch"/> was handled: sent and acknowledged, or empty. The stream moves on past it; a
    /// stream that is not this run and has nothing more is deleted.
    /// </summary>
    public void Taken(LogBatch batch) {
        lock (gate) {
            var cursor = CursorLocked(batch.Stream);
            cursor.Seq = Math.Max(cursor.Seq, batch.Through);
            cursor.Offset = Math.Max(cursor.Offset, batch.EndOffset);

            if (batch.Stream == Run) {
                var length = file?.Length ?? cursor.Offset;
                Interlocked.Exchange(ref pendingBytes, Math.Max(0, length - cursor.Offset) + Encoding.UTF8.GetByteCount(buffer.ToString()));
            }

            try {
                File.WriteAllText(Path.Combine(Directory, batch.Stream + AckExt), $"{cursor.Seq} {cursor.Offset}");
            } catch (IOException) {
            }

            if (batch.Stream != Run && !batch.More) {
                var path = Path.Combine(Directory, batch.Stream + LogExt);

                try {
                    if (!File.Exists(path) || new FileInfo(path).Length <= cursor.Offset) {
                        DeleteStream(batch.Stream);
                    }
                } catch (IOException) {
                }
            }
        }
    }

    private Cursor CursorLocked(string stream) {
        if (cursors.TryGetValue(stream, out var c)) {
            return c;
        }

        c = new Cursor();
        var ack = Path.Combine(Directory, stream + AckExt);

        try {
            if (File.Exists(ack)) {
                var parts = File.ReadAllText(ack).Split(' ', StringSplitOptions.RemoveEmptyEntries);

                if (parts.Length == 2 && long.TryParse(parts[0], out var s) && long.TryParse(parts[1], out var o)) {
                    (c.Seq, c.Offset) = (s, o);
                }
            }
        } catch (IOException) {
        } catch (FormatException) {
        }

        cursors[stream] = c;
        return c;
    }

    private static Chunk ReadLines(string path, long offset, int maxBytes, out bool more) {
        var chunk = new Chunk();
        more = false;
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

        if (offset >= fs.Length) {
            chunk.End = offset;
            return chunk;
        }

        fs.Seek(offset, SeekOrigin.Begin);
        // a little past the budget, so the line that crosses it is whole and counted as "more"
        var want = Math.Min(fs.Length - offset, (long)Math.Max(maxBytes, 64 * 1024) + 64 * 1024);
        var toRead = (int)Math.Min(want, int.MaxValue - 1024);
        var bytes = new byte[toRead];
        var read = 0;

        while (read < toRead) {
            var n = fs.Read(bytes, read, toRead - read);

            if (n == 0) {
                break;
            }

            read += n;
        }

        var pos = 0;
        var consumed = 0;
        long raw = 0;

        while (pos < read) {
            var nl = Array.IndexOf(bytes, (byte)'\n', pos, read - pos);

            if (nl < 0) {
                break; // a line still being written, or cut short by a crash: next time, or never
            }

            if (raw > 0 && raw + (nl + 1 - pos) > maxBytes) {
                more = true;
                break;
            }

            try {
                var l = JsonSerializer.Deserialize<LogLine>(bytes.AsSpan(pos, nl - pos), Json);

                if (l != null && l.Seq > 0) {
                    chunk.Lines.Add(l);
                }
            } catch (JsonException) {
                // half a line from a crash, or not ours
            }

            raw += nl + 1 - pos;
            pos = nl + 1;
            consumed = pos;
        }

        if (pos >= read && offset + read < fs.Length) {
            more = true;
        }

        chunk.End = offset + consumed;
        return chunk;
    }

    // ---- housekeeping -----------------------------------------------------------------------------

    private void PruneLocked(double now) {
        lastPrune = now;

        try {
            var runs = System.IO.Directory.EnumerateFiles(Directory, "*" + LogExt)
                .Select(p => new FileInfo(p))
                .Where(f => Path.GetFileNameWithoutExtension(f.Name) != Run)
                .OrderBy(f => f.LastWriteTimeUtc)
                .ToList();
            var total = runs.Sum(f => f.Length) + (file?.Length ?? 0);

            foreach (var f in runs) {
                var stream = Path.GetFileNameWithoutExtension(f.Name);

                if ((DateTime.UtcNow - f.LastWriteTimeUtc) > Keep || total > MaxBytes) {
                    total -= f.Length;
                    DeleteStream(stream);
                }
            }
        } catch (IOException) {
        } catch (UnauthorizedAccessException) {
        }
    }

    private void DeleteStream(string stream) {
        foreach (var ext in new[] { LogExt, AckExt, EndedExt }) {
            try {
                File.Delete(Path.Combine(Directory, stream + ext));
            } catch (IOException) {
            } catch (UnauthorizedAccessException) {
            }
        }

        cursors.Remove(stream);
    }

    public void Dispose() {
        lock (gate) {
            if (disposed) {
                return;
            }

            FlushLocked();
            disposed = true;
            flusher.Dispose();
            file?.Dispose();
            file = null;
        }
    }

    private sealed class Cursor {
        public long Seq;
        public long Offset;
    }

    private sealed class Chunk {
        public List<LogLine> Lines = new();
        public long End;
        public bool More;
    }
}

/// <summary>What <see cref="LogSpool.Next"/> hands out: the lines to send and where the stream stands after them.</summary>
public sealed class LogBatch {
    internal LogBatch(string stream, List<LogLine> lines, long through, long endOffset, bool more, LogMeta meta) {
        Stream = stream;
        Lines = lines;
        Through = through;
        EndOffset = endOffset;
        More = more;
        Meta = meta;
    }

    public string Stream { get; }

    public IReadOnlyList<LogLine> Lines { get; }

    /// <summary>The highest line number the batch covers, sent or not.</summary>
    public long Through { get; }

    internal long EndOffset { get; }

    /// <summary>More lines of this stream wait behind this batch.</summary>
    public bool More { get; }

    public LogMeta Meta { get; }

    /// <summary>The wire form: gzip of the meta line and the lines, newline-delimited.</summary>
    public byte[] Body() {
        using var ms = new MemoryStream();

        using (var gz = new System.IO.Compression.GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true)) {
            var head = Encoding.UTF8.GetBytes("{\"meta\":" + JsonSerializer.Serialize(Meta, ProtocolJson.Options) + "}\n");
            gz.Write(head);

            foreach (var l in Lines) {
                gz.Write(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(l, ProtocolJson.Options)));
                gz.WriteByte((byte)'\n');
            }
        }

        return ms.ToArray();
    }
}
