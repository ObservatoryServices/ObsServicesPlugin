using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using ObsServices.Core.Protocol;
using ZstdSharp;

namespace ObsServices.Core.Telemetry;

/// <summary>One sample: a channel's name, when (µs since 1970, UTC), its value, and whether it was carried in at the start of its block rather than measured.</summary>
public readonly record struct TelemetryRow(string Channel, long TUs, Value Value, bool Carried = false);

/// <summary>
/// One channel of a block as columns, the way a record holds it: the value carried in at the block's start (if any), then the
/// samples <c>T[From..To)</c>, <c>V[From..To)</c>, in time order, one a moment. The lists are read, never changed.
/// </summary>
internal readonly record struct ChannelColumns(string Name, Value? Carried, IReadOnlyList<long> T, IReadOnlyList<Value> V, int From, int To) {
    public int Count => (Carried != null ? 1 : 0) + Math.Max(0, To - From);
}

/// <summary>
/// One site's stretch of time: from (inclusive) to (exclusive) µs, the stretches within it that were recorded, and its rows. A segment
/// is the same thing, shorter. A record hands over an hour as its channels' own columns (<see cref="AddChannel"/>), never as a row a
/// sample: a busy hour is hundreds of thousands of samples. <see cref="Rows"/> unfolds them, for a reader that wants rows.
/// </summary>
public sealed class TelemetryBlock {
    private List<TelemetryRow>? rows;
    private List<ChannelColumns>? channels;

    public TelemetryBlock(string site, long fromUs, long toUs) {
        Site = site;
        FromUs = fromUs;
        ToUs = toUs;
    }

    public string Site { get; }

    public long FromUs { get; }

    public long ToUs { get; }

    public List<(long From, long To)> Covers { get; } = new();

    /// <summary>The block's rows, in any order. Asked for, a block of columns becomes one of rows (the same block, the same bytes).</summary>
    public List<TelemetryRow> Rows => rows ??= Unfold();

    /// <summary>A channel as its columns; a block that is rows already takes it as rows.</summary>
    internal void AddChannel(ChannelColumns channel) {
        if (rows != null) {
            Unfold(channel, rows);
        } else {
            (channels ??= new()).Add(channel);
        }
    }

    /// <summary>The block as columns, or null when it is rows.</summary>
    internal IReadOnlyList<ChannelColumns>? Channels => rows == null ? channels ?? new List<ChannelColumns>() : null;

    private List<TelemetryRow> Unfold() {
        var o = new List<TelemetryRow>();

        foreach (var c in channels ?? new List<ChannelColumns>()) {
            Unfold(c, o);
        }

        channels = null;
        return o;
    }

    private void Unfold(ChannelColumns c, List<TelemetryRow> o) {
        if (c.Carried is { } carried) {
            o.Add(new TelemetryRow(c.Name, FromUs, carried, true));
        }

        for (var i = c.From; i < c.To; i++) {
            o.Add(new TelemetryRow(c.Name, c.T[i], c.V[i]));
        }
    }
}

/// <summary>
/// <b>Telemetry's record as the file the service reads</b> (the Rust crate <c>telescope-telemetry</c>, format "1"; its module doc is
/// the reference, and <c>observatory.telemetry.write_block</c> writes the same thing with pyarrow). One Parquet file:
/// <code>
/// message telemetry {
///   REQUIRED INT32 channel (INTEGER(32,false));   -- an id local to the file, its name in the metadata
///   REQUIRED INT64 t_us;                          -- µs since 1970, UTC
///   REQUIRED INT32 kind (INTEGER(8,false));       -- 0 a number, 1 a bool (num 0 or 1), 2 text
///   OPTIONAL DOUBLE num;
///   OPTIONAL BYTE_ARRAY txt (UTF8);
///   REQUIRED BOOLEAN carried;                     -- carried in at the start, not measured
/// }
/// </code>
/// rows sorted by channel, then time, a carried value before one measured at the same moment; one row group, one data page a
/// column, zstd at level 9, <c>t_us</c> delta-encoded, no statistics. The key-value metadata says the format, the site, the
/// stretch, the stretches really recorded (<c>telemetry.covers</c>) and the channels' names. <b>The same block always gives the
/// same bytes</b>: it is named by its SHA-256.
/// <para>
/// The writer is our own (a few hundred lines for one fixed schema) rather than a Parquet library: the one dependency is the zstd
/// compressor, which the service's reader requires (it reads nothing else).
/// </para>
/// </summary>
public static class BlockFormat {
    /// <summary>The format's version, in each file's metadata (<c>telescope_telemetry::FORMAT</c>).</summary>
    public const string Format = "1";

    /// <summary>zstd's level (<c>telescope_telemetry::ZSTD_LEVEL</c>).</summary>
    public const int ZstdLevel = 9;

    private static readonly byte[] Magic = "PAR1"u8.ToArray();

    /// <summary>
    /// A block as its file. Rows may come in any order; the same channel, moment and kind twice: the last stands. A row outside
    /// the stretch, a carried row anywhere but at its start, a number that is not finite or a channel with no name is an
    /// <see cref="ArgumentException"/>. A block of columns (as a record seals it) is written from its columns, a channel at a
    /// time, as the same bytes its rows would be.
    /// </summary>
    public static byte[] Write(TelemetryBlock block) => block.Channels is { } channels ? WriteColumns(block, channels) : WriteRows(block);

    private static byte[] WriteRows(TelemetryBlock block) {
        var names = block.Rows.Select(r => r.Channel).Distinct().OrderBy(n => n, StringComparer.Ordinal).ToList();

        foreach (var n in names) {
            if (string.IsNullOrEmpty(n)) {
                throw new ArgumentException("a channel needs a name");
            }
        }

        var ids = new Dictionary<string, int>(StringComparer.Ordinal);

        for (var i = 0; i < names.Count; i++) {
            ids[names[i]] = i + 1;
        }

        // (channel, t, measured) → value; a carried value sorts before one measured at the same moment
        var keyed = new SortedDictionary<(int Channel, long T, bool Measured), Value>();

        foreach (var r in block.Rows) {
            if (r.TUs < block.FromUs || r.TUs >= block.ToUs) {
                throw new ArgumentException($"a row at {r.TUs} µs is outside the block, {block.FromUs} to {block.ToUs}");
            }

            if (r.Carried && r.TUs != block.FromUs) {
                throw new ArgumentException($"a carried value stands at the block's start, not at {r.TUs} µs");
            }

            if (r.Value.Kind == ValueKind.Number && !double.IsFinite(r.Value.AsDouble()!.Value)) {
                throw new ArgumentException($"{r.Channel}: {r.Value} is not a measurement");
            }

            keyed[(ids[r.Channel], r.TUs, !r.Carried)] = r.Value;
        }

        var rows = keyed.Select(kv => (kv.Key.Channel, kv.Key.T, kv.Value, Carried: !kv.Key.Measured)).ToList();
        return Assemble(block, names, rows.Count, () => rows);
    }

    private static byte[] WriteColumns(TelemetryBlock block, IReadOnlyList<ChannelColumns> channels) {
        var kept = channels.Where(c => c.Count > 0).OrderBy(c => c.Name, StringComparer.Ordinal).ToList();
        var count = 0;

        for (var k = 0; k < kept.Count; k++) {
            var c = kept[k];

            if (string.IsNullOrEmpty(c.Name)) {
                throw new ArgumentException("a channel needs a name");
            }

            if (k > 0 && kept[k - 1].Name == c.Name) {
                throw new ArgumentException($"{c.Name}: the channel twice in one block");
            }

            if (c.Carried is { Kind: ValueKind.Number } carried && !double.IsFinite(carried.AsDouble()!.Value)) {
                throw new ArgumentException($"{c.Name}: {carried} is not a measurement");
            }

            var last = long.MinValue;

            for (var i = c.From; i < c.To; i++) {
                var t = c.T[i];

                if (t < block.FromUs || t >= block.ToUs) {
                    throw new ArgumentException($"a row at {t} µs is outside the block, {block.FromUs} to {block.ToUs}");
                }

                if (i > c.From && t <= last) {
                    throw new ArgumentException($"{c.Name}: samples out of time order at {t} µs");
                }

                if (c.V[i] is { Kind: ValueKind.Number } v && !double.IsFinite(v.AsDouble()!.Value)) {
                    throw new ArgumentException($"{c.Name}: {v} is not a measurement");
                }

                last = t;
            }

            count += c.Count;
        }

        // the rows in the order they sort into (by channel, then time, a carried value first), made as they are read: never held
        IEnumerable<(int Channel, long T, Value Value, bool Carried)> Rows() {
            for (var k = 0; k < kept.Count; k++) {
                var c = kept[k];

                if (c.Carried is { } carried) {
                    yield return (k + 1, block.FromUs, carried, true);
                }

                for (var i = c.From; i < c.To; i++) {
                    yield return (k + 1, c.T[i], c.V[i], false);
                }
            }
        }

        return Assemble(block, kept.Select(c => c.Name).ToList(), count, Rows);
    }

    /// <summary>The file, from its rows in order (<paramref name="rows"/> is read once a column, never kept): a column is made, packed and let go before the next.</summary>
    private static byte[] Assemble(TelemetryBlock block, IReadOnlyList<string> names, int count, Func<IEnumerable<(int Channel, long T, Value Value, bool Carried)>> rows) {
        var makers = new List<Func<Column>> {
            () => Column.Int32("channel", rows().Select(r => r.Channel), converted: 13, bitWidth: 32, count),
            () => {
                var times = new long[count];
                var i = 0;

                foreach (var r in rows()) {
                    times[i++] = r.T;
                }

                return Column.TimesDelta("t_us", times);
            },
            () => Column.Int32("kind", rows().Select(r => (int)Kind(r.Value)), converted: 11, bitWidth: 8, count),
            () => Column.Doubles("num", () => rows().Select(r => r.Value.Kind == ValueKind.Text ? (double?)null : r.Value.AsDouble()!.Value), count),
            () => Column.Texts("txt", () => rows().Select(r => r.Value.AsText())),
            () => Column.Bools("carried", rows().Select(r => r.Carried)),
        };

        var meta = new List<(string, string)> {
            ("telemetry.format", Format),
            ("telemetry.site", block.Site),
            ("telemetry.from_us", block.FromUs.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ("telemetry.to_us", block.ToUs.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            ("telemetry.covers", CoversJson(block.Covers)),
            ("telemetry.channels", ChannelsJson(names)),
        };

        var file = new MemoryStream();
        file.Write(Magic);
        var columns = new List<Column>();
        var chunks = new List<(Column Column, long Offset, long Uncompressed, long Compressed)>();
        using var zstd = count > 0 ? new Compressor(ZstdLevel) : null;
        var packing = Array.Empty<byte>(); // one buffer for every page packed

        foreach (var make in makers) {
            var c = make();
            columns.Add(c);

            if (zstd == null) {
                continue;
            }

            var page = c.Page;
            var bound = Compressor.GetCompressBound(page.Length);

            if (packing.Length < bound) {
                packing = new byte[bound];
            }

            var packedLength = zstd.Wrap(page, packing);
            var header = new Thrift();
            header.Struct(() => {
                header.I32(1, 0); // DATA_PAGE
                header.I32(2, page.Length);
                header.I32(3, packedLength);
                header.Field(5, Thrift.TStruct);
                header.Struct(() => {
                    header.I32(1, count);
                    header.I32(2, c.Encoding);
                    header.I32(3, 3); // RLE
                    header.I32(4, 3); // RLE
                });
            });
            var head = header.ToArray();
            var offset = file.Position;
            file.Write(head);
            file.Write(packing, 0, packedLength);
            chunks.Add((c, offset, head.Length + page.Length, head.Length + packedLength));
            c.Drop(); // in the file now
        }

        var footer = new Thrift();
        footer.Struct(() => {
            footer.I32(1, 2);
            footer.Field(2, Thrift.TList);
            footer.List(Thrift.TStruct, columns.Count + 1);
            footer.Struct(() => {
                footer.String(4, "telemetry");
                footer.I32(5, columns.Count);
            });

            foreach (var c in columns) {
                footer.Struct(() => c.Schema(footer));
            }

            footer.I64(3, count);
            footer.Field(4, Thrift.TList);
            footer.List(Thrift.TStruct, chunks.Count == 0 ? 0 : 1);

            if (chunks.Count > 0) {
                footer.Struct(() => {
                    footer.Field(1, Thrift.TList);
                    footer.List(Thrift.TStruct, chunks.Count);

                    foreach (var (c, offset, uncompressed, compressed) in chunks) {
                        footer.Struct(() => {
                            footer.I64(2, offset);
                            footer.Field(3, Thrift.TStruct);
                            footer.Struct(() => {
                                footer.I32(1, c.Type);
                                footer.Field(2, Thrift.TList);
                                var encodings = c.Optional ? new[] { c.Encoding, 3 } : new[] { c.Encoding };
                                footer.List(Thrift.TI32, encodings.Length);

                                foreach (var e in encodings) {
                                    footer.RawI32(e);
                                }

                                footer.Field(3, Thrift.TList);
                                footer.List(Thrift.TBinary, 1);
                                footer.RawString(c.Name);
                                footer.I32(4, 6); // ZSTD
                                footer.I64(5, count);
                                footer.I64(6, uncompressed);
                                footer.I64(7, compressed);
                                footer.I64(9, offset);
                            });
                        });
                    }

                    footer.I64(2, chunks.Sum(c => c.Uncompressed));
                    footer.I64(3, count);
                    footer.I64(5, chunks[0].Offset);
                    footer.I64(6, chunks.Sum(c => c.Compressed));
                    footer.I16(7, 0);
                });
            }

            footer.Field(5, Thrift.TList);
            footer.List(Thrift.TStruct, meta.Count);

            foreach (var (k, v) in meta) {
                footer.Struct(() => {
                    footer.String(1, k);
                    footer.String(2, v);
                });
            }

            footer.String(6, $"ObsServices telemetry format {Format}");
        });

        var tail = footer.ToArray();
        file.Write(tail);
        Span<byte> length = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(length, tail.Length);
        file.Write(length);
        file.Write(Magic);
        return file.ToArray();
    }

    private static byte Kind(Value v) => v.Kind switch {
        ValueKind.Number => 0,
        ValueKind.Bool => 1,
        _ => 2,
    };

    private static string CoversJson(IEnumerable<(long From, long To)> covers) {
        using var buffer = new MemoryStream();

        using (var w = new Utf8JsonWriter(buffer)) {
            w.WriteStartArray();

            foreach (var (a, b) in covers) {
                w.WriteStartArray();
                w.WriteNumberValue(a);
                w.WriteNumberValue(b);
                w.WriteEndArray();
            }

            w.WriteEndArray();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    private static string ChannelsJson(IReadOnlyList<string> names) {
        using var buffer = new MemoryStream();

        // names as they are (not \u-escaped): the service reads JSON, and the file is the same whoever escapes less
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping })) {
            w.WriteStartObject();

            for (var i = 0; i < names.Count; i++) {
                w.WriteString((i + 1).ToString(System.Globalization.CultureInfo.InvariantCulture), names[i]);
            }

            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>One column: its schema and its one data page, unpacked (definition levels, if any, then values).</summary>
    private sealed class Column {
        public string Name { get; private init; } = string.Empty;

        /// <summary>Parquet's physical type: BOOLEAN 0, INT32 1, INT64 2, DOUBLE 5, BYTE_ARRAY 6.</summary>
        public int Type { get; private init; }

        public bool Optional { get; private init; }

        /// <summary>The values' encoding: PLAIN 0, DELTA_BINARY_PACKED 5.</summary>
        public int Encoding { get; private init; }

        /// <summary>ConvertedType (UTF8 0, UINT_8 11, UINT_32 13), or -1.</summary>
        private int converted = -1;

        /// <summary>The logical type: an unsigned integer of this many bits, 0 for none; -1 for a string.</summary>
        private int logical;

        public byte[] Page { get; private set; } = Array.Empty<byte>();

        /// <summary>What a page holds: its own buffer when that is exactly full, else a copy.</summary>
        private static byte[] Bytes(MemoryStream page) => page.Length == page.Capacity ? page.GetBuffer() : page.ToArray();

        /// <summary>Let go of the page once it is in the file.</summary>
        public void Drop() => Page = Array.Empty<byte>();

        public void Schema(Thrift t) {
            t.I32(1, Type);
            t.I32(3, Optional ? 1 : 0);
            t.String(4, Name);

            if (converted >= 0) {
                t.I32(6, converted);
            }

            if (logical != 0) {
                t.Field(10, Thrift.TStruct);
                t.Struct(() => {
                    if (logical < 0) {
                        t.Field(1, Thrift.TStruct); // STRING
                        t.Struct(() => { });
                    } else {
                        t.Field(10, Thrift.TStruct); // INTEGER
                        t.Struct(() => {
                            t.Byte(1, (byte)logical);
                            t.Bool(2, false);
                        });
                    }
                });
            }
        }

        /// <param name="count">How many values (the page is made that size at once).</param>
        public static Column Int32(string name, IEnumerable<int> values, int converted, int bitWidth, int count) {
            var page = new MemoryStream(Math.Max(0, count) * 4);
            Span<byte> b = stackalloc byte[4];

            foreach (var v in values) {
                BinaryPrimitives.WriteInt32LittleEndian(b, v);
                page.Write(b);
            }

            return new Column { Name = name, Type = 1, Encoding = 0, converted = converted, logical = bitWidth, Page = Bytes(page) };
        }

        public static Column TimesDelta(string name, long[] values) =>
            new() { Name = name, Type = 2, Encoding = 5, Page = DeltaBinaryPacked(values) };

        /// <param name="values">Read twice: the definition levels, then the values.</param>
        public static Column Doubles(string name, Func<IEnumerable<double?>> values, int count) {
            var page = new MemoryStream(Math.Max(0, count) * 8 + 64);
            Levels(page, values().Select(v => v.HasValue));
            Span<byte> b = stackalloc byte[8];

            foreach (var v in values()) {
                if (v is { } x) {
                    BinaryPrimitives.WriteDoubleLittleEndian(b, x);
                    page.Write(b);
                }
            }

            return new Column { Name = name, Type = 5, Optional = true, Encoding = 0, Page = Bytes(page) };
        }

        /// <param name="values">Read twice: the definition levels, then the values.</param>
        public static Column Texts(string name, Func<IEnumerable<string?>> values) {
            var page = new MemoryStream();
            Levels(page, values().Select(v => v != null));
            Span<byte> b = stackalloc byte[4];

            foreach (var v in values()) {
                if (v != null) {
                    var bytes = System.Text.Encoding.UTF8.GetBytes(v);
                    BinaryPrimitives.WriteInt32LittleEndian(b, bytes.Length);
                    page.Write(b);
                    page.Write(bytes);
                }
            }

            return new Column { Name = name, Type = 6, Optional = true, Encoding = 0, converted = 0, logical = -1, Page = page.ToArray() };
        }

        public static Column Bools(string name, IEnumerable<bool> values) {
            // eight to a byte, the first in the least significant bit
            var page = new MemoryStream();
            byte current = 0;
            var bit = 0;

            foreach (var v in values) {
                if (v) {
                    current |= (byte)(1 << bit);
                }

                if (++bit == 8) {
                    page.WriteByte(current);
                    current = 0;
                    bit = 0;
                }
            }

            if (bit > 0) {
                page.WriteByte(current);
            }

            return new Column { Name = name, Type = 0, Encoding = 0, Page = page.ToArray() };
        }

        /// <summary>Definition levels of an optional column (0 absent, 1 present) as RLE runs, behind their length: a data page v1's way.</summary>
        private static void Levels(MemoryStream page, IEnumerable<bool> present) {
            var runs = new MemoryStream();
            bool? value = null;
            long run = 0;

            foreach (var p in present) {
                if (value == p) {
                    run++;
                    continue;
                }

                if (value is { } done) {
                    Uleb(runs, (ulong)run << 1);
                    runs.WriteByte(done ? (byte)1 : (byte)0);
                }

                value = p;
                run = 1;
            }

            if (value is { } end) {
                Uleb(runs, (ulong)run << 1);
                runs.WriteByte(end ? (byte)1 : (byte)0);
            }

            Span<byte> b = stackalloc byte[4];
            BinaryPrimitives.WriteInt32LittleEndian(b, (int)runs.Length);
            page.Write(b);
            runs.Position = 0;
            runs.CopyTo(page);
        }
    }

    /// <summary>
    /// Parquet's DELTA_BINARY_PACKED: blocks of 128 deltas in four miniblocks of 32, each delta less the block's least, bit-packed
    /// at the miniblock's width (least significant bit first). Arithmetic wraps, as the reader's does.
    /// </summary>
    internal static byte[] DeltaBinaryPacked(long[] values) {
        const int blockSize = 128, miniblocks = 4, perMini = blockSize / miniblocks;
        var o = new MemoryStream();
        Uleb(o, blockSize);
        Uleb(o, miniblocks);
        Uleb(o, (ulong)values.Length);
        Uleb(o, ZigZag(values.Length > 0 ? values[0] : 0));
        var deltas = new long[Math.Max(0, values.Length - 1)];

        for (var i = 1; i < values.Length; i++) {
            deltas[i - 1] = unchecked(values[i] - values[i - 1]);
        }

        for (var start = 0; start < deltas.Length; start += blockSize) {
            var n = Math.Min(blockSize, deltas.Length - start);
            var min = long.MaxValue;

            for (var i = 0; i < n; i++) {
                min = Math.Min(min, deltas[start + i]);
            }

            Uleb(o, ZigZag(min));
            var widths = new byte[miniblocks];
            var used = (n + perMini - 1) / perMini;

            for (var m = 0; m < used; m++) {
                ulong max = 0;

                for (var i = m * perMini; i < Math.Min(n, (m + 1) * perMini); i++) {
                    max = Math.Max(max, unchecked((ulong)(deltas[start + i] - min)));
                }

                widths[m] = (byte)(64 - System.Numerics.BitOperations.LeadingZeroCount(max));
            }

            o.Write(widths);

            for (var m = 0; m < used; m++) {
                var width = widths[m];
                var packed = new byte[perMini * width / 8];
                var bit = 0;

                for (var i = 0; i < perMini; i++) {
                    var k = m * perMini + i;
                    var v = k < n ? unchecked((ulong)(deltas[start + k] - min)) : 0UL;

                    for (var w = 0; w < width; w++, bit++) {
                        if (((v >> w) & 1) != 0) {
                            packed[bit >> 3] |= (byte)(1 << (bit & 7));
                        }
                    }
                }

                o.Write(packed);
            }
        }

        return o.ToArray();
    }

    private static ulong ZigZag(long v) => unchecked((ulong)((v << 1) ^ (v >> 63)));

    private static void Uleb(Stream s, ulong v) {
        while (v >= 0x80) {
            s.WriteByte((byte)(v | 0x80));
            v >>= 7;
        }

        s.WriteByte((byte)v);
    }

    /// <summary>Thrift's compact protocol, as far as a Parquet footer and page header need it.</summary>
    private sealed class Thrift {
        public const byte TTrue = 1, TFalse = 2, TByte = 3, TI16 = 4, TI32 = 5, TI64 = 6, TBinary = 8, TList = 9, TStruct = 12;

        private readonly MemoryStream o = new();
        private readonly Stack<short> last = new();
        private short current;

        public byte[] ToArray() => o.ToArray();

        public void Struct(Action body) {
            last.Push(current);
            current = 0;
            body();
            o.WriteByte(0); // stop
            current = last.Pop();
        }

        public void Field(short id, byte type) {
            var delta = id - current;

            if (delta is > 0 and <= 15) {
                o.WriteByte((byte)((delta << 4) | type));
            } else {
                o.WriteByte(type);
                Uleb(o, ZigZag(id));
            }

            current = id;
        }

        public void I32(short id, int v) {
            Field(id, TI32);
            RawI32(v);
        }

        public void I16(short id, short v) {
            Field(id, TI16);
            Uleb(o, ZigZag(v));
        }

        public void I64(short id, long v) {
            Field(id, TI64);
            Uleb(o, ZigZag(v));
        }

        public void Byte(short id, byte v) {
            Field(id, TByte);
            o.WriteByte(v);
        }

        public void Bool(short id, bool v) => Field(id, v ? TTrue : TFalse);

        public void String(short id, string v) {
            Field(id, TBinary);
            RawString(v);
        }

        public void RawI32(int v) => Uleb(o, ZigZag(v));

        public void RawString(string v) {
            var bytes = System.Text.Encoding.UTF8.GetBytes(v);
            Uleb(o, (ulong)bytes.Length);
            o.Write(bytes);
        }

        public void List(byte elementType, int size) {
            if (size < 15) {
                o.WriteByte((byte)((size << 4) | elementType));
            } else {
                o.WriteByte((byte)(0xF0 | elementType));
                Uleb(o, (ulong)size);
            }
        }
    }
}
