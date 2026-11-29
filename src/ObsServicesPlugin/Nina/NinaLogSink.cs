using System.IO;
using ObsServices.Core.Logging;
using ObsServices.Core.Protocol;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace ObsServicesPlugin.Nina;

/// <summary>
/// Copies what N.I.N.A. logs into the <see cref="LogSpool"/>. Installed by wrapping N.I.N.A.'s logger: every
/// event still goes to N.I.N.A.'s own sinks unchanged, at the level the user set, and a copy goes to the spool
/// at debug level whatever that setting is, so the minutes before a crash can be read in detail and a request
/// from the service for more is answered without touching the user's log. Trace is captured only while asked
/// for (<see cref="Refresh"/>), as N.I.N.A. writes a great deal of it. The plugin's own lines, tagged
/// <c>[ObsServices]</c>, are filed under <c>plugin.*</c>; N.I.N.A.'s under <c>nina.*</c> by the area of the
/// source file that wrote them.
/// </summary>
public sealed class NinaLogSink : ILogEventSink, IDisposable {
    private const string Tag = "[ObsServices] ";

    private readonly Serilog.ILogger inner;
    private readonly LogSpool spool;
    private readonly Func<string?> currentTask;
    private readonly Func<bool> shipNina;
    private readonly LoggingLevelSwitch capture = new(LogEventLevel.Debug);
    private Serilog.ILogger? outer;
    private Timer? refresh;
    private bool disposed;

    private NinaLogSink(Serilog.ILogger inner, LogSpool spool, Func<string?> currentTask, Func<bool> shipNina) {
        this.inner = inner;
        this.spool = spool;
        this.currentTask = currentTask;
        this.shipNina = shipNina;
    }

    /// <summary>Wrap N.I.N.A.'s logger. <paramref name="currentTask"/> names the task a line written now is about, if any.</summary>
    public static NinaLogSink Install(LogSpool spool, Func<string?> currentTask, Func<bool> shipNina) {
        var sink = new NinaLogSink(Log.Logger, spool, currentTask, shipNina);
        sink.outer = new LoggerConfiguration().MinimumLevel.ControlledBy(sink.capture).WriteTo.Sink(sink).CreateLogger();
        Log.Logger = sink.outer;
        sink.Refresh();
        return sink;
    }

    public void Emit(LogEvent logEvent) {
        inner.Write(logEvent);

        try {
            Copy(logEvent);
        } catch {
            // the spool must never take the log down with it
        }
    }

    private void Copy(LogEvent e) {
        var message = Text(e, "message") ?? e.RenderMessage();
        var file = Text(e, "source") ?? string.Empty;
        string source;
        Dictionary<string, object?>? fields = null;

        if (message.StartsWith(Tag, StringComparison.Ordinal)) {
            message = message[Tag.Length..];
            source = PluginSource(message);
        } else {
            if (!shipNina()) {
                return;
            }

            source = NinaSource(file);

            if (file.Length > 0) {
                fields = new Dictionary<string, object?> { ["at"] = $"{Path.GetFileNameWithoutExtension(file)}.{Text(e, "member")}" };
            }
        }

        if (e.Exception != null) {
            message = $"{message}: {e.Exception.GetType().Name}: {e.Exception.Message}";
        }

        var level = e.Level switch {
            LogEventLevel.Verbose => LogLevel.Trace,
            LogEventLevel.Debug => LogLevel.Debug,
            LogEventLevel.Information => LogLevel.Info,
            LogEventLevel.Warning => LogLevel.Warn,
            _ => LogLevel.Error,
        };
        spool.Write(level, source, message, currentTask(), fields: fields);
    }

    private static string? Text(LogEvent e, string property) =>
        e.Properties.TryGetValue(property, out var v) && v is ScalarValue { Value: string s } ? s : null;

    /// <summary>The area of the plugin a tagged line comes from, read off how the line starts.</summary>
    public static string PluginSource(string message) {
        var m = message.ToLowerInvariant();

        if (m.StartsWith("agent socket") || m.StartsWith("reconnect")) {
            return "plugin.socket";
        }

        if (m.StartsWith("logs")) {
            return "plugin.logs";
        }

        if (m.StartsWith("upload") || m.StartsWith("frame") || m.StartsWith("spool") || m.StartsWith("announced") || m.StartsWith("image") || m.StartsWith("inventory") || m.StartsWith("grant")) {
            return "plugin.frames";
        }

        if (m.StartsWith("task") || m.StartsWith("assigned") || m.StartsWith("plan") || m.StartsWith("claim") || m.StartsWith("already on") || m.StartsWith("slew") || m.StartsWith("exposure") || m.StartsWith("roof") || m.StartsWith("command")) {
            return "plugin.tasks";
        }

        if (m.StartsWith("update") || m.StartsWith("staged") || m.StartsWith("stale") || m.StartsWith("moved stale") || m.StartsWith("restarting") || m.StartsWith("plugin ")) {
            return "plugin.update";
        }

        if (m.StartsWith("sequence") || m.StartsWith("program") || m.StartsWith("run next") || m.StartsWith("could not")) {
            return "plugin.sequencer";
        }

        return "plugin";
    }

    /// <summary>The area of N.I.N.A. a line comes from, read off the file that wrote it.</summary>
    public static string NinaSource(string file) {
        var f = Path.GetFileNameWithoutExtension(file).ToLowerInvariant();

        if (f.Length == 0) {
            return "nina";
        }

        foreach (var (needle, area) in Areas) {
            if (f.Contains(needle, StringComparison.Ordinal)) {
                return "nina." + area;
            }
        }

        return "nina";
    }

    private static readonly (string Needle, string Area)[] Areas = {
        ("sequence", "sequencer"), ("sequencer", "sequencer"), ("container", "sequencer"), ("trigger", "sequencer"), ("condition", "sequencer"), ("instruction", "sequencer"),
        ("camera", "camera"), ("imaging", "camera"), ("exposure", "camera"), ("imagesave", "camera"), ("imagedata", "camera"), ("imagehistory", "camera"),
        ("telescope", "mount"), ("mount", "mount"), ("slew", "mount"), ("meridian", "mount"),
        ("filterwheel", "filterwheel"), ("filter", "filterwheel"),
        ("focuser", "focuser"), ("autofocus", "focuser"), ("rotator", "focuser"),
        ("dome", "dome"), ("roof", "dome"), ("safety", "dome"), ("weather", "dome"), ("switch", "dome"), ("flatdevice", "dome"),
        ("guider", "guider"), ("phd", "guider"), ("dither", "guider"),
        ("platesolv", "platesolve"), ("astrometry", "platesolve"), ("astap", "platesolve"),
        ("ascom", "ascom"), ("alpaca", "ascom"),
        ("plugin", "plugins"), ("application", "app"), ("profile", "app"), ("options", "app"),
    };

    /// <summary>
    /// What N.I.N.A. is captured at follows what the spool sends for <c>nina</c>: trace while a request for it
    /// runs, debug otherwise. Call after a request arrives; the sink re-checks on its own when the request ends.
    /// </summary>
    public void Refresh() {
        var trace = spool.FloorFor("nina") <= LogLevel.Trace;
        capture.MinimumLevel = trace ? LogEventLevel.Verbose : LogEventLevel.Debug;
        var ends = spool.Boosts.Where(b => Logs.Covers(b.Source, "nina") || Logs.Covers("nina", b.Source)).Select(b => b.Until).DefaultIfEmpty(double.NaN).Min();

        if (!double.IsNaN(ends)) {
            var wait = TimeSpan.FromSeconds(Math.Max(1, ends - Timestamp.Now() + 1));
            refresh?.Dispose();
            refresh = new Timer(_ => Refresh(), null, wait, Timeout.InfiniteTimeSpan);
        }
    }

    /// <summary>
    /// Hand the logger back when the plugin goes away, or, when Serilog disposes us because N.I.N.A. is closing its
    /// log, take N.I.N.A.'s own logger down with us so its file is flushed.
    /// </summary>
    public void Dispose() {
        if (disposed) {
            return;
        }

        disposed = true;
        refresh?.Dispose();

        if (ReferenceEquals(Log.Logger, outer)) {
            Log.Logger = inner;
        } else {
            (inner as IDisposable)?.Dispose();
        }
    }
}
