using System.Globalization;
using System.Security.Cryptography;

namespace ObsServices.Core.Telemetry;

/// <summary>A sealed file waiting in the spool: a block, a segment, or one the service refused.</summary>
public sealed record SpoolFile(SpoolKind Kind, long FromUs, long ToUs, string Sha, string Path, long Size) {
    public string Name => System.IO.Path.GetFileName(Path);
}

public enum SpoolKind {
    Block,
    Segment,
    Refused,
}

/// <summary>
/// <b>The sealed files on disk</b>, their limit and what goes when it is reached (a port of
/// <c>observatory.telemetry.TelemetrySpool</c>). Files are <c>blocks/</c>, <c>segments/</c> and <c>refused/</c> under
/// <see cref="Directory"/>, each <c>&lt;from_us&gt;-&lt;to_us&gt;-&lt;sha256&gt;.parquet</c>; the journals of hours being written
/// are in <c>hours/</c> and count against the limit. <b>The spool never takes the room frames need</b>
/// (<see cref="MinFreeBytes"/> left free on its disk). When a block does not fit, what goes first is segments, then blocks the
/// service has received (it holds a copy), then refused ones, then <b>the oldest blocks not yet sent: those hours are lost,
/// and each is said</b>. A segment never pushes out anything but older segments. Thread-safe.
/// </summary>
public sealed class TelemetrySpool {
    public const long MiB = 1 << 20;

    /// <summary>The spool's size, by default: nights of a busy site (1 kB a second is 86 MB a day).</summary>
    public const long DefaultMaxBytes = 512 * MiB;

    /// <summary>Free space left on the spool's disk, by default, for the frames.</summary>
    public const long DefaultMinFreeBytes = 256 * MiB;

    private readonly object gate = new();
    private readonly Action<string, string> say;

    public TelemetrySpool(string directory, long maxBytes = DefaultMaxBytes, long minFreeBytes = DefaultMinFreeBytes, Action<string, string>? say = null) {
        Directory = System.IO.Path.GetFullPath(directory);
        MaxBytes = maxBytes;
        MinFreeBytes = minFreeBytes;
        this.say = say ?? ((_, _) => { });

        foreach (var d in new[] { "blocks", "segments", "refused", "hours" }) {
            System.IO.Directory.CreateDirectory(System.IO.Path.Combine(Directory, d));
        }

        foreach (var d in new[] { "blocks", "segments", "refused" }) {
            foreach (var p in System.IO.Directory.EnumerateFiles(System.IO.Path.Combine(Directory, d), ".*.tmp")) {
                try {
                    File.Delete(p); // a write cut short by a crash
                } catch (IOException) {
                } catch (UnauthorizedAccessException) {
                }
            }
        }
    }

    public string Directory { get; }

    public long MaxBytes { get; set; }

    public long MinFreeBytes { get; set; }

    /// <summary>For tests: the free bytes on the spool's disk (null: not known).</summary>
    internal Func<long?>? FreeBytesForTest { get; set; }

    /// <summary>Blocks the service has said it holds (received, not yet stored), by SHA-256.</summary>
    public HashSet<string> Received { get; } = new();

    /// <summary>The stretches of the blocks lost to a full spool, oldest first: gaps in the record.</summary>
    public List<(long From, long To)> Lost { get; } = new();

    private static string Dir(SpoolKind kind) => kind switch {
        SpoolKind.Block => "blocks",
        SpoolKind.Segment => "segments",
        _ => "refused",
    };

    private List<SpoolFile> List(SpoolKind kind) {
        var list = new List<SpoolFile>();

        foreach (var p in System.IO.Directory.EnumerateFiles(System.IO.Path.Combine(Directory, Dir(kind)), "*.parquet")) {
            var parts = System.IO.Path.GetFileNameWithoutExtension(p).Split('-');

            if (kind == SpoolKind.Refused && parts.Length == 4) {
                parts = parts[1..];
            }

            if (parts.Length != 3 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var a) || !long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var b)) {
                continue;
            }

            try {
                list.Add(new SpoolFile(kind, a, b, parts[2], p, new FileInfo(p).Length));
            } catch (IOException) {
            }
        }

        return list;
    }

    /// <summary>The blocks and segments waiting to be sent, oldest first.</summary>
    public List<SpoolFile> Files() {
        lock (gate) {
            return List(SpoolKind.Block).Concat(List(SpoolKind.Segment))
                .OrderBy(f => f.FromUs).ThenBy(f => f.Kind != SpoolKind.Block).ThenBy(f => f.Sha, StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>Files the service refused, put aside for a person to look at.</summary>
    public List<SpoolFile> Refused() {
        lock (gate) {
            return List(SpoolKind.Refused).OrderBy(f => f.FromUs).ThenBy(f => f.Sha, StringComparer.Ordinal).ToList();
        }
    }

    /// <summary>Bytes the spool holds: sealed files, refused ones and the journals of hours being written.</summary>
    public long Size() {
        long total = 0;

        foreach (var d in new[] { "blocks", "segments", "refused", "hours" }) {
            try {
                foreach (var f in new DirectoryInfo(System.IO.Path.Combine(Directory, d)).EnumerateFiles()) {
                    try {
                        total += f.Length;
                    } catch (IOException) {
                    }
                }
            } catch (IOException) {
            } catch (UnauthorizedAccessException) {
            }
        }

        return total;
    }

    /// <summary>How many bytes must go before <paramref name="need"/> more fit.</summary>
    private long Excess(long need) {
        var over = Size() + need - MaxBytes;

        if (MinFreeBytes > 0 && (FreeBytesForTest != null ? FreeBytesForTest() : FreeBytes(Directory)) is { } free) {
            over = Math.Max(over, MinFreeBytes - (free - need));
        }

        return over;
    }

    /// <summary>The free bytes on the disk a directory is on, or null when it cannot be told.</summary>
    public static long? FreeBytes(string directory) {
        try {
            var full = System.IO.Path.GetFullPath(directory);

            if (OperatingSystem.IsWindows()) {
                return new DriveInfo(System.IO.Path.GetPathRoot(full)!).AvailableFreeSpace;
            }

            // the mount the directory is on: the longest mount point it lies under
            var best = DriveInfo.GetDrives()
                .Where(d => full == d.RootDirectory.FullName.TrimEnd('/') || full.StartsWith(d.RootDirectory.FullName.TrimEnd('/') + "/", StringComparison.Ordinal) || d.RootDirectory.FullName == "/")
                .OrderByDescending(d => d.RootDirectory.FullName.Length)
                .FirstOrDefault();
            return best?.AvailableFreeSpace;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) {
            return null;
        }
    }

    /// <summary>What may go to make room for a file of <paramref name="kind"/>, in the order it goes.</summary>
    private List<SpoolFile> Victims(SpoolKind kind) {
        var segments = List(SpoolKind.Segment).OrderBy(f => f.FromUs).ToList();

        if (kind != SpoolKind.Block) {
            return segments;
        }

        var blocks = List(SpoolKind.Block).OrderBy(f => f.FromUs).ToList();
        return segments
            .Concat(blocks.Where(f => Received.Contains(f.Sha)))
            .Concat(List(SpoolKind.Refused).OrderBy(f => f.FromUs))
            .Concat(blocks.Where(f => !Received.Contains(f.Sha)))
            .ToList();
    }

    private void Drop(SpoolFile f, string why) {
        try {
            File.Delete(f.Path);
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            return;
        }

        if (f.Kind == SpoolKind.Segment) {
            return;
        }

        if (f.Kind == SpoolKind.Block && Received.Remove(f.Sha)) {
            Said("warn", $"telemetry spool {why}: the block of {When(f.FromUs)} was dropped before the service said it is stored; the service holds a copy");
        } else {
            Lost.Add((f.FromUs, f.ToUs));
            Said("error", $"telemetry spool {why}: the block of {When(f.FromUs)} to {When(f.ToUs)} had not been sent and is lost: a gap in the record");
        }
    }

    private void Said(string level, string message) {
        try {
            say(level, message);
        } catch (Exception) {
            // what is said must never stop the record being written
        }
    }

    /// <summary>
    /// Keep a sealed file, making room by the rules; null when it could not be kept (a block that is then lost, and said; a
    /// segment, which only older segments make room for). An <see cref="IOException"/> means the disk refused the write.
    /// </summary>
    public SpoolFile? Put(SpoolKind kind, long fromUs, long toUs, byte[] data) {
        var sha = Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();
        var path = System.IO.Path.Combine(Directory, Dir(kind), $"{fromUs:D20}-{toUs:D20}-{sha}.parquet");

        lock (gate) {
            if (File.Exists(path)) {
                return new SpoolFile(kind, fromUs, toUs, sha, path, new FileInfo(path).Length);
            }

            var over = Excess(data.Length);

            if (over > 0) {
                var why = Size() + data.Length > MaxBytes ? "full" : "leaving the disk to the frames";
                var take = new List<SpoolFile>();
                long freed = 0;

                foreach (var v in Victims(kind)) {
                    if (freed >= over) {
                        break;
                    }

                    take.Add(v);
                    freed += v.Size;
                }

                if (freed < over) {
                    // dropping what may go would not make room: nothing is dropped for nothing
                    if (kind == SpoolKind.Block) {
                        Lost.Add((fromUs, toUs));
                        Said("error", $"telemetry spool {why} ({MaxBytes} bytes, {MinFreeBytes} kept free): the block of {When(fromUs)} to {When(toUs)} could not be kept and is lost: a gap in the record");
                    }

                    return null;
                }

                foreach (var v in take) {
                    Drop(v, why);
                }
            }

            var tmp = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(path)!, $".{System.IO.Path.GetFileName(path)}.tmp");

            using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)) {
                f.Write(data);
                f.Flush(flushToDisk: kind == SpoolKind.Block);
            }

            File.Move(tmp, path, overwrite: true);
            return new SpoolFile(kind, fromUs, toUs, sha, path, data.Length);
        }
    }

    /// <summary>Note what the service said of a block: it holds a copy (received), or it no longer does.</summary>
    public void MarkReceived(string sha, bool received) {
        lock (gate) {
            if (received) {
                Received.Add(sha);
            } else {
                Received.Remove(sha);
            }
        }
    }

    public void Remove(SpoolFile f) {
        lock (gate) {
            Received.Remove(f.Sha);

            try {
                File.Delete(f.Path);
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            }
        }
    }

    /// <summary>Put a file the service refused aside (<c>refused/</c>): not sent again, not destroyed.</summary>
    public string Refuse(SpoolFile f) {
        lock (gate) {
            var dest = System.IO.Path.Combine(Directory, "refused", $"{Dir(f.Kind)}-{f.Name}");

            try {
                File.Move(f.Path, dest, overwrite: true);
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            }

            Received.Remove(f.Sha);
            return dest;
        }
    }

    /// <summary>An hour's block is written: its segments go, sent or not.</summary>
    public int DropSegments(long lo, long hi) {
        var n = 0;

        lock (gate) {
            foreach (var f in List(SpoolKind.Segment)) {
                if (lo <= f.FromUs && f.FromUs < hi) {
                    try {
                        File.Delete(f.Path);
                        n++;
                    } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                    }
                }
            }
        }

        return n;
    }

    internal static string When(long tUs) =>
        DateTimeOffset.FromUnixTimeMilliseconds(tUs / 1000).UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " UTC";
}
