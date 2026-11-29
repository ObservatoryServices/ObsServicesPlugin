using System.Text.Json.Serialization;

namespace ObsServices.Core.Protocol;

/// <summary>
/// Log lines an agent ships to the service (protocol v8). They do not travel on the agent socket: bulk on
/// that socket is how an agent stops being read. An agent that lists <see cref="Capability"/> in
/// <c>hello</c> spools lines locally and posts batches to <c>POST /agent/{site}/logs</c> with its agent
/// token: newline-delimited JSON (gzip allowed), the first line a <see cref="LogMeta"/> wrapped as
/// <c>{"meta": …}</c>, every other line a <see cref="LogLine"/>. The answer is a <see cref="LogAck"/>; the
/// agent drops from its spool what is acknowledged and sends the rest again.
/// </summary>
public static class Logs {
    public const string Capability = "logs";

    /// <summary>A message longer than this is cut by the service (and says so).</summary>
    public const int MaxMessage = 8 * 1024;

    /// <summary><c>fields</c> larger than this as JSON are dropped from the line.</summary>
    public const int MaxFields = 2 * 1024;

    /// <summary>A source name: <c>[a-z0-9._-]</c>, this long at most.</summary>
    public const int MaxSource = 64;

    /// <summary>One batch, as sent (after gzip) and as read (before it).</summary>
    public const int MaxBatch = 4 << 20;

    public const int MaxBatchRaw = 32 << 20;

    /// <summary>The longest a raised verbosity may be asked to last.</summary>
    public const double MaxBoostSeconds = 3600;

    /// <summary>A source name as the service stores it: lower case <c>[a-z0-9._-]</c>, anything else <c>-</c>.</summary>
    public static string CleanSource(string raw) {
        var chars = raw.Trim().Take(MaxSource).Select(char.ToLowerInvariant).Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '-').ToArray();
        return chars.Length == 0 ? "unknown" : new string(chars);
    }

    /// <summary>Whether <paramref name="source"/> is <paramref name="prefix"/> or lies under it (<c>plugin</c> covers <c>plugin.camera</c>).</summary>
    public static bool Covers(string prefix, string source) =>
        source == prefix || (source.Length > prefix.Length && source.StartsWith(prefix, StringComparison.Ordinal) && source[prefix.Length] == '.');
}

/// <summary>Ordered: a floor of <see cref="Info"/> lets info, warn and error through.</summary>
public enum LogLevel {
    Trace,
    Debug,
    Info,
    Warn,
    Error,
}

/// <summary>
/// One line. <see cref="Seq"/> counts up through one run of the agent (<see cref="LogMeta.Run"/>): it orders
/// lines written in the same instant, lets a batch sent twice be stored once, and shows a gap. <see cref="Task"/>
/// and <see cref="Entity"/> are what the agent knows first-hand; it never names a request.
/// </summary>
public sealed class LogLine {
    public double T { get; set; }

    public long Seq { get; set; }

    public LogLevel Level { get; set; } = LogLevel.Info;

    /// <summary>Who wrote it, dotted: <c>plugin.uploader</c>, <c>nina.sequence</c>.</summary>
    public string Source { get; set; } = string.Empty;

    public string Msg { get; set; } = string.Empty;

    public string? Task { get; set; }

    public string? Entity { get; set; }

    /// <summary>A few values worth filtering on.</summary>
    public Dictionary<string, object?>? Fields { get; set; }
}

/// <summary>The head of a batch: which run the <c>seq</c>s count through, and the lowest level each source sends unasked.</summary>
public sealed class LogMeta {
    public string Run { get; set; } = string.Empty;

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public Dictionary<string, LogLevel>? Levels { get; set; }
}

/// <summary>
/// The answer to a batch. <see cref="Ack"/> is the highest <c>seq</c> of this run the service holds: the agent may
/// forget everything up to it. <see cref="Floor"/>, when present, asks for nothing under that level for now (the
/// site's budget for the day is spent) and <see cref="FloorUntil"/> says when that ends; <see cref="RetryAfterS"/>
/// asks the agent to wait.
/// </summary>
public sealed class LogAck {
    public string Run { get; set; } = string.Empty;

    public long Ack { get; set; }

    public int Stored { get; set; }

    public LogLevel? Floor { get; set; }

    public double? FloorUntil { get; set; }

    public double? RetryAfterS { get; set; }
}

/// <summary>
/// Send <see cref="Source"/>'s lines down to <see cref="Level"/> until <see cref="Until"/>, then go back to what it
/// sends unasked (v8; only to an agent that lists <see cref="Logs.Capability"/>). <see cref="Source"/> may be a
/// prefix: <c>plugin</c> covers <c>plugin.camera</c>.
/// </summary>
public sealed class LogLevelRequest : Down {
    public string Source { get; set; } = string.Empty;

    public LogLevel Level { get; set; }

    public double Until { get; set; }
}
