using System.Text.Json;
using System.Text.Json.Serialization;
using ObsServices.Core.Protocol;

namespace ObsServices.Core.Imaging;

/// <summary>One frame the spool holds: where its bytes are and how far the service has got with it.</summary>
public sealed class SpoolEntry {
    public string Hash { get; set; } = string.Empty;

    public long Bytes { get; set; }

    /// <summary>Absolute path of the FITS file.</summary>
    public string Path { get; set; } = string.Empty;

    /// <summary>The spool wrote this file (a copy of the host's); it may delete it on release. A referenced file is never deleted.</summary>
    public bool Owned { get; set; }

    public double CapturedAt { get; set; }

    public double AnnouncedAt { get; set; }

    public ImageKind Kind { get; set; } = ImageKind.Other;

    public string Camera { get; set; } = string.Empty;

    public string? TaskId { get; set; }

    /// <summary>The service answered the last chunk with <c>received</c>.</summary>
    public bool Uploaded { get; set; }

    public double? UploadedAt { get; set; }

    public string? FileName { get; set; }
}

/// <summary>A frame was not spooled: the spool's disk is down to its floor (<see cref="FrameSpool.MinFreeBytes"/>).</summary>
public sealed class SpoolFullException : IOException {
    public SpoolFullException(string message) : base(message) {
    }
}

/// <summary>
/// The frames an agent holds for the service, on disk: a directory of FITS files and an index that survives
/// restarts, so the inventory sent after a reconnect is honest. Frames leave when the service releases them
/// (the file is deleted when the spool owns it and <see cref="DeleteOnRelease"/> is on), and only then: the service
/// releases a frame once it is held in both of its remote stores, which can take hours, and may ask for a frame it
/// was sent before (a store lost it), so an uploaded frame is kept like any other. Over <see cref="MaxBytes"/> the
/// spool says so and keeps everything. With its disk down to <see cref="MinFreeBytes"/> it takes no more frames
/// (<see cref="SpoolFullException"/>): the disk is left to the host's own files and to telemetry.
/// </summary>
public sealed class FrameSpool {
    private const string IndexName = "spool.json";

    private static readonly JsonSerializerOptions IndexJson = new() {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    private readonly object gate = new();
    private readonly Dictionary<string, SpoolEntry> entries = new();

    public FrameSpool(string directory) {
        Directory = System.IO.Path.GetFullPath(directory);
        System.IO.Directory.CreateDirectory(Directory);
        IndexPath = System.IO.Path.Combine(Directory, IndexName);
        Load();
    }

    public string Directory { get; }

    public string IndexPath { get; }

    /// <summary>
    /// What the spool's own files should stay under; null = no limit. Nothing is dropped over it (a frame leaves only on
    /// the service's release): <see cref="OverCap"/> says so, for a person to make room or wait for the service.
    /// </summary>
    public long? MaxBytes { get; set; }

    /// <summary>The spool's own files are over <see cref="MaxBytes"/>.</summary>
    public bool OverCap => MaxBytes is { } cap && OwnedBytes > cap;

    /// <summary>The free space kept on the spool's disk, by default: room for the host's own frames, telemetry and the system.</summary>
    public const long DefaultMinFreeBytes = 2L << 30;

    /// <summary>
    /// The free space a frame may not take the spool's disk under; 0 for none. A frame that would is not spooled (and so
    /// not shared): <see cref="Add"/> throws <see cref="SpoolFullException"/>.
    /// </summary>
    public long MinFreeBytes { get; set; } = DefaultMinFreeBytes;

    /// <summary>The spool's disk is under <see cref="MinFreeBytes"/>: new frames are not being spooled.</summary>
    public bool BelowFloor => MinFreeBytes > 0 && FreeBytes() is { } free && free < MinFreeBytes;

    /// <summary>For tests: the free bytes on the spool's disk (null: not known).</summary>
    internal Func<long?>? FreeBytesForTest { get; set; }

    /// <summary>Delete an owned file once the service holds the frame durably.</summary>
    public bool DeleteOnRelease { get; set; } = true;

    /// <summary>Raised after every change, for status displays.</summary>
    public event Action? Changed;

    public IReadOnlyList<SpoolEntry> Entries {
        get { lock (gate) return entries.Values.OrderBy(e => e.AnnouncedAt).ToList(); }
    }

    /// <summary>Announced, not yet received by the service.</summary>
    public IReadOnlyList<SpoolEntry> Pending {
        get { lock (gate) return entries.Values.Where(e => !e.Uploaded).OrderBy(e => e.AnnouncedAt).ToList(); }
    }

    public int Count {
        get { lock (gate) return entries.Count; }
    }

    public long QueuedBytes {
        get { lock (gate) return entries.Values.Where(e => !e.Uploaded).Sum(e => e.Bytes); }
    }

    public long OwnedBytes {
        get { lock (gate) return entries.Values.Where(e => e.Owned).Sum(e => e.Bytes); }
    }

    public SpoolEntry? Get(string hash) {
        lock (gate) return entries.TryGetValue(hash, out var e) ? e : null;
    }

    /// <summary>Keep a copy of <paramref name="fits"/> under the spool directory, named by its hash.</summary>
    public SpoolEntry Add(ImageCaptured described, byte[] fits) {
        var path = System.IO.Path.Combine(Directory, described.Hash + ".fits");

        lock (gate) {
            if (entries.TryGetValue(described.Hash, out var existing)) {
                return existing;
            }

            if (!File.Exists(path) || new FileInfo(path).Length != fits.LongLength) {
                if (MinFreeBytes > 0 && FreeBytes() is { } free && free - fits.LongLength < MinFreeBytes) {
                    throw new SpoolFullException($"the frame spool's disk has {Gb(free)} free, and a frame of {Gb(fits.LongLength)} would take it under the floor of {Gb(MinFreeBytes)}: frames are not spooled, nor shared, until room is made (frames already held leave as the service releases them)");
                }

                var tmp = path + ".part";
                File.WriteAllBytes(tmp, fits);
                File.Move(tmp, path, overwrite: true);
            }

            return Insert(described, path, owned: true);
        }
    }

    /// <summary>Reference a file the host keeps itself (a plain FITS it wrote anyway). Never deleted by the spool.</summary>
    public SpoolEntry AddReference(ImageCaptured described, string path) {
        lock (gate) {
            if (entries.TryGetValue(described.Hash, out var existing)) {
                return existing;
            }

            return Insert(described, System.IO.Path.GetFullPath(path), owned: false);
        }
    }

    private SpoolEntry Insert(ImageCaptured described, string path, bool owned) {
        try {
            // the announcement itself, so a frame the service never heard of (the message lost with the link or a
            // restart) can be announced again exactly as it was
            var tmp = AnnouncementPath(described.Hash) + ".tmp";
            File.WriteAllText(tmp, ProtocolJson.Encode(described));
            File.Move(tmp, AnnouncementPath(described.Hash), overwrite: true);
        } catch (IOException) {
            // the FITS header still allows a re-description
        }

        var entry = new SpoolEntry {
            Hash = described.Hash,
            Bytes = described.Bytes,
            Path = path,
            Owned = owned,
            CapturedAt = described.CapturedAt,
            AnnouncedAt = Timestamp.Now(),
            Kind = described.Kind,
            Camera = described.Camera,
            TaskId = described.TaskId,
            FileName = described.FileName,
        };
        entries[entry.Hash] = entry;
        Save();
        return entry;
    }

    public void MarkUploaded(string hash) {
        lock (gate) {
            if (entries.TryGetValue(hash, out var e) && !e.Uploaded) {
                e.Uploaded = true;
                e.UploadedAt = Timestamp.Now();
                Save();
            }
        }
    }

    /// <summary>
    /// The service asks for a frame it was sent before (a store lost it, and the spool still holds it): it is sent
    /// again. False when the spool does not hold it or it was not uploaded.
    /// </summary>
    public bool MarkWantedAgain(string hash) {
        lock (gate) {
            if (!entries.TryGetValue(hash, out var e) || !e.Uploaded) {
                return false;
            }

            e.Uploaded = false;
            e.UploadedAt = null;
            Save();
            return true;
        }
    }

    /// <summary>The service holds the frame: forget it, deleting the file when the spool owns it and may.</summary>
    public SpoolEntry? Release(string hash) {
        lock (gate) {
            if (!entries.Remove(hash, out var e)) {
                return null;
            }

            if (e.Owned && DeleteOnRelease) {
                TryDelete(e.Path);
            }

            TryDelete(AnnouncementPath(hash));
            Save();
            return e;
        }
    }

    private string AnnouncementPath(string hash) => System.IO.Path.Combine(Directory, hash + ".json");

    /// <summary>
    /// The announcement for a frame still held, as it was first sent, or rebuilt from the file and the index when the
    /// stored copy is missing (a spool from before announcements were kept). Null when the file is gone or unreadable.
    /// </summary>
    public ImageCaptured? Announcement(string hash) {
        SpoolEntry? entry;

        lock (gate) {
            entry = entries.TryGetValue(hash, out var e) ? e : null;
        }

        if (entry == null) {
            return null;
        }

        try {
            var stored = AnnouncementPath(hash);

            if (File.Exists(stored) && ProtocolJson.DecodeUp(File.ReadAllText(stored)) is ImageCaptured kept && kept.Hash == hash) {
                return kept;
            }
        } catch (Exception) {
            // fall through to the file
        }

        try {
            if (!File.Exists(entry.Path)) {
                return null;
            }

            var fits = File.ReadAllBytes(entry.Path);
            var header = Fits.ParseHeader(fits).Header;
            var info = new FrameInfo {
                Kind = entry.Kind,
                Camera = entry.Camera,
                TaskId = entry.TaskId,
                CapturedAt = entry.CapturedAt,
                FileName = entry.FileName,
                ExposureS = HeaderNumber(header, "EXPTIME") ?? HeaderNumber(header, "EXPOSURE") ?? 0,
                Filter = header["FILTER"]?.GetValue<string>(),
                Gain = HeaderNumber(header, "GAIN"),
                Offset = HeaderNumber(header, "OFFSET"),
                Binning = HeaderNumber(header, "XBINNING") is { } b && b >= 1 ? (int)b : null,
                TemperatureC = HeaderNumber(header, "CCD-TEMP"),
            };
            var described = FrameDescriber.Describe(fits, info);
            return described.Hash == hash ? described : null;
        } catch (Exception) {
            return null;
        }
    }

    private static double? HeaderNumber(System.Text.Json.Nodes.JsonObject header, string key) {
        try {
            return header[key] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue<double>(out var d) && double.IsFinite(d) ? d : null;
        } catch (Exception) {
            return null;
        }
    }

    private static string Gb(long bytes) => $"{bytes / 1073741824.0:0.##} GB";

    /// <summary>Free space on the spool's disk, or null when it cannot be read.</summary>
    public long? FreeBytes() {
        if (FreeBytesForTest != null) {
            return FreeBytesForTest();
        }

        try {
            return new DriveInfo(Directory).AvailableFreeSpace;
        } catch (Exception) {
            return null;
        }
    }

    /// <summary>The spooled bytes.</summary>
    public Stream Open(SpoolEntry entry) => new FileStream(entry.Path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16, FileOptions.Asynchronous | FileOptions.SequentialScan);

    private void Load() {
        if (!File.Exists(IndexPath)) {
            return;
        }

        List<SpoolEntry>? saved;

        try {
            saved = JsonSerializer.Deserialize<List<SpoolEntry>>(File.ReadAllText(IndexPath), IndexJson);
        } catch (Exception) {
            saved = null;
        }

        foreach (var e in saved ?? new List<SpoolEntry>()) {
            // a file that went missing while we were away is not ours to announce
            if (Images.IsHash(e.Hash) && File.Exists(e.Path)) {
                entries[e.Hash] = e;
            }
        }
    }

    private void Save() {
        var tmp = IndexPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(entries.Values.OrderBy(e => e.AnnouncedAt).ToList(), IndexJson));
        File.Move(tmp, IndexPath, overwrite: true);
        Changed?.Invoke();
    }

    private static void TryDelete(string path) {
        try {
            File.Delete(path);
        } catch (IOException) {
        } catch (UnauthorizedAccessException) {
        }
    }
}
