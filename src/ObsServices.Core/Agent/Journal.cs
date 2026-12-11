using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ObsServices.Core.Protocol;

namespace ObsServices.Core.Agent;

/// <summary>What the journal answers a command with instead of carrying it out.</summary>
public sealed record JournalAnswer(SetStatus Status, string? Message, Dictionary<string, Value>? Observed = null, ulong? Seen = null);

/// <summary>How a task ended, as the journal keeps it.</summary>
public sealed record TaskEnd(ObservationStatus Status, string? Message);

/// <summary>
/// <para>
/// <b>The agent's journal of the commands it was sent</b> (protocol v13). The service sends a command again until the
/// agent answers it, each copy with the same id and an <see cref="Envelope"/>. The journal answers a repeat with what
/// came of the first and never acts twice; a command for a thing a later command has set already is not carried out
/// after it; one begun before the agent stopped is begun again only if it is safe to repeat, and is otherwise said to
/// be <c>unknown</c>.
/// </para>
/// <para>
/// These are the rules of telescope_control's own journals (<c>observatory/journal.py</c>, ported line for line, and
/// <c>telescope_fleet::journal</c>); keep them in step. The file is the same format as the Python one.
/// </para>
/// <para>
/// With a path the journal is on disk, and <b>what a command was is written before it is carried out</b>: an agent
/// that restarts in the middle finds it begun. Without one it lives in memory.
/// </para>
/// <para>
/// <b>Tasks</b> are kept here too: the service hands a task over again until the agent says something of it, and
/// sends a cancel again until the agent says the task is over. What the journal keeps is how each task ended, so one
/// handed over or cancelled after it ended is told that and is never begun again, also after a restart. A cancel of
/// a task the agent never had is an end too (<c>cancelled</c>).
/// </para>
/// </summary>
public sealed class Journal {
    /// <summary>The furthest a lane's number may step at once.</summary>
    public const ulong Step = 1_000;

    /// <summary>A command is taken to be older than the journal unless it is younger by at least this much.</summary>
    public const double MarginMs = 2_000;

    /// <summary>Commands (and tasks) remembered.</summary>
    public const int DefaultKeeps = 10_000;

    private static readonly JsonSerializerOptions Json = ProtocolJson.Options;

    private readonly object gate = new();
    private readonly Func<double> clockMs;
    private readonly int keeps;
    // id -> (started | done | unknown, the recorded answer)
    private readonly Dictionary<string, (string State, JournalAnswer? Ack)> entries = new();
    private readonly LinkedList<string> order = new();
    private readonly Dictionary<string, LinkedListNode<string>> orderNodes = new();
    // lane -> (session, number) of the last setting carried out
    private readonly Dictionary<string, (ulong Session, ulong Seq)> seen = new();
    private readonly HashSet<string> running = new();
    // task id -> how it ended, or null while it is begun
    private readonly Dictionary<string, TaskEnd?> tasks = new();
    private readonly LinkedList<string> taskOrder = new();
    private readonly Dictionary<string, LinkedListNode<string>> taskNodes = new();
    private ulong session;
    private int lines;

    /// <param name="path">The file it is kept in; null keeps it in memory.</param>
    /// <param name="keeps">Commands, and tasks, remembered.</param>
    /// <param name="lost">It begins on a machine that ran before and lost its disk: for its first moments it does not begin what is not safe to repeat.</param>
    /// <param name="clockMs">Milliseconds on a clock that only runs forwards (tests replace it).</param>
    public Journal(string? path = null, int keeps = DefaultKeeps, bool lost = false, Func<double>? clockMs = null) {
        Path = path;
        this.keeps = Math.Max(1, keeps);
        this.clockMs = clockMs ?? (() => Stopwatch.GetTimestamp() * 1000.0 / Stopwatch.Frequency);
        Born = this.clockMs();
        Wiped = lost;

        if (path != null && File.Exists(path)) {
            Load();
            Wiped = false;
        }
    }

    /// <summary>The file, or null in memory.</summary>
    public string? Path { get; }

    /// <summary>When the journal began, on <c>clockMs</c>.</summary>
    public double Born { get; set; }

    /// <summary>It began without the disk a run before it had.</summary>
    public bool Wiped { get; private set; }

    /// <summary>
    /// Told when the file could not be written (a full disk, a lost permission). The journal never throws for it: it carries on
    /// in memory, and only a command that is not safe to repeat is refused while its beginning cannot be written.
    /// </summary>
    public Action<Exception>? Failed { get; set; }

    /// <summary>The newest session of the service it has heard of.</summary>
    public ulong Session {
        get { lock (gate) return session; }
    }

    // ---- the rules ----------------------------------------------------------------------------------

    /// <summary>
    /// Whether to carry a command out. Null: carry it out (that it was begun is already written). Otherwise the answer
    /// to send instead.
    /// </summary>
    public JournalAnswer? Take(string id, Envelope env) {
        lock (gate) {
            var now = clockMs();
            var safe = env.Class == CommandClass.SafeToRepeat;
            var safer = env.Safer;

            if (entries.TryGetValue(id, out var entry)) {
                if (entry.State == "done") {
                    return entry.Ack ?? new JournalAnswer(SetStatus.Done, "done");
                }

                if (entry.State == "unknown") {
                    return Said(SetStatus.Unknown);
                }

                if (running.Contains(id)) {
                    return InHand;
                }

                if (safe) {
                    running.Add(id);
                    return null;
                }

                entries[id] = ("unknown", null);
                TryWrite(new[] { Entry(id, "unknown", null) }, out _);
                return Said(SetStatus.Unknown);
            }

            // sent before to a session of this agent that is over, and not known here
            if (!safe && !safer && env.Earlier) {
                TryWrite(Came(id, "unknown"), out _);
                return Said(SetStatus.Unknown);
            }

            // asked for before this journal began: whether it was carried out then is not known
            if (!safe && !safer && Wiped && env.AgeMs + MarginMs >= now - Born) {
                TryWrite(Came(id, "unknown"), out _);
                return Said(SetStatus.Unknown);
            }

            (ulong Last, bool Later)? lane = null;

            if (env.Lane != null) {
                if (seen.TryGetValue(env.Lane, out var s) && s.Session == env.Session) {
                    lane = (s.Seq, false);
                } else if (seen.TryGetValue(env.Lane, out s) && s.Session > env.Session) {
                    lane = (s.Seq, true);
                } else {
                    lane = (0, false);
                }
            }

            if (!safer) {
                if (env.Session < session) {
                    return OldSession;
                }

                if (env.GoodForMs == 0) {
                    return Said(SetStatus.Expired);
                }

                if (lane is { } l) {
                    if (l.Later || env.Seq <= l.Last) {
                        return Said(SetStatus.Superseded);
                    }

                    if (env.Seq > l.Last + Step) {
                        return new JournalAnswer(SetStatus.Stale, "numbered further on than its lane can step", Seen: l.Last);
                    }
                }
            }

            var records = new List<JsonObject>();

            if (env.Session > session) {
                session = env.Session;
                records.Add(new JsonObject { ["session"] = session });
            }

            if (env.Lane != null && lane is { Later: false } fresh && fresh.Last < env.Seq && env.Seq <= fresh.Last + Step) {
                seen[env.Lane] = (env.Session, env.Seq);
                records.Add(new JsonObject { ["lane"] = env.Lane, ["session"] = env.Session, ["seq"] = env.Seq });
            }

            records.AddRange(Came(id, "started"));

            if (!TryWrite(records.ToArray(), out var failed) && !safe && !safer) {
                // carried out unwritten, it could be carried out again after a restart: refused, and a copy is told the same.
                // What is safe to repeat, or safer (stop, park, close), is carried out all the same: a full disk must never
                // keep the roof open
                var no = new JournalAnswer(SetStatus.Rejected, $"the agent's journal could not be written ({failed!.Message}); a command that is not safe to repeat is not carried out unwritten");
                entries[id] = ("done", no);
                return no;
            }

            running.Add(id);
            return null;
        }
    }

    /// <summary>It was carried out, and this was its last answer: what a repeat is told from now on.</summary>
    public void Done(string id, SetStatus status, string? message, Dictionary<string, Value>? observed = null) {
        lock (gate) {
            running.Remove(id);

            if (entries.ContainsKey(id)) {
                var ack = new JournalAnswer(status, message, observed);
                entries[id] = ("done", ack);
                TryWrite(new[] { Entry(id, "done", ack) }, out _);
            }
        }
    }

    /// <summary>It is no longer in hand and has no last word (cut short by the agent stopping): a repeat is begun again only if safe to repeat.</summary>
    public void Release(string id) {
        lock (gate) running.Remove(id);
    }

    /// <summary>The agent stopped: nothing is in hand any more.</summary>
    public void Stopped() {
        lock (gate) running.Clear();
    }

    /// <summary>Whether a command is in hand now (taken and not answered for the last time).</summary>
    public bool InHandNow(string id) {
        lock (gate) return running.Contains(id);
    }

    // ---- tasks ----------------------------------------------------------------------------------------

    /// <summary>
    /// Whether to begin a task that was handed over (one the agent does not hold now). Null: begin it (that it was
    /// begun is written first; one begun before a restart is begun again, which carries it on). Otherwise how it
    /// ended, to say again instead.
    /// </summary>
    public TaskEnd? TakeTask(string id) {
        lock (gate) {
            if (tasks.TryGetValue(id, out var end) && end != null) {
                return end;
            }

            if (!tasks.ContainsKey(id)) {
                TryWrite(TaskCame(id, null), out _);
            }

            return null;
        }
    }

    /// <summary>How a task ended, if the journal knows it did.</summary>
    public TaskEnd? EndedTask(string id) {
        lock (gate) return tasks.TryGetValue(id, out var end) ? end : null;
    }

    /// <summary>A task ended (or was cancelled before it was ever had): what a copy of its hand-over, or of its cancel, is told from now on. Written before the agent says it.</summary>
    public void TaskEnded(string id, ObservationStatus status, string? message) {
        lock (gate) TryWrite(TaskCame(id, new TaskEnd(status, message)), out _);
    }

    // ---- bookkeeping ------------------------------------------------------------------------------------

    private static readonly JournalAnswer InHand = new(SetStatus.Accepted, "in hand");

    private static readonly JournalAnswer OldSession = new(SetStatus.Stale, "sent in a session that is over");

    private static JournalAnswer Said(SetStatus status) => status switch {
        SetStatus.Superseded => new(status, "a later setting of the same thing came first"),
        SetStatus.Expired => new(status, "it arrived too late to mean anything"),
        SetStatus.Unknown => new(status, "it was taken before the agent stopped and may or may not have been carried out; it is not carried out again"),
        _ => new(status, null),
    };

    private JsonObject[] Came(string id, string state) {
        entries[id] = (state, null);

        if (orderNodes.TryGetValue(id, out var existing)) {
            order.Remove(existing);
        }

        orderNodes[id] = order.AddLast(id);
        var records = new List<JsonObject> { Entry(id, state, null) };

        while (order.Count > keeps) {
            // the oldest that is over; one still in hand is never forgotten
            var old = order.First;

            while (old != null && running.Contains(old.Value)) {
                old = old.Next;
            }

            if (old == null) {
                break;
            }

            order.Remove(old);
            orderNodes.Remove(old.Value);
            entries.Remove(old.Value);
            records.Add(new JsonObject { ["id"] = old.Value, ["state"] = "gone" });
        }

        return records.ToArray();
    }

    private JsonObject[] TaskCame(string id, TaskEnd? end) {
        if (!tasks.ContainsKey(id)) {
            taskNodes[id] = taskOrder.AddLast(id);
        }

        tasks[id] = end;
        var records = new List<JsonObject> { TaskRecord(id) };

        while (taskOrder.Count > keeps) {
            var old = taskOrder.First!;
            taskOrder.RemoveFirst();
            taskNodes.Remove(old.Value);
            tasks.Remove(old.Value);
            records.Add(new JsonObject { ["task"] = old.Value, ["state"] = "gone" });
        }

        return records.ToArray();
    }

    private static JsonObject Entry(string id, string state, JournalAnswer? ack) {
        var o = new JsonObject { ["id"] = id, ["state"] = state };

        if (ack != null) {
            var a = new JsonObject { ["status"] = JsonSerializer.SerializeToNode(ack.Status, Json) };

            if (ack.Message != null) {
                a["message"] = ack.Message;
            }

            if (ack.Observed != null) {
                a["observed"] = JsonSerializer.SerializeToNode(ack.Observed, Json);
            }

            o["ack"] = a;
        } else if (state != "gone") {
            o["ack"] = null;
        }

        return o;
    }

    private JsonObject TaskRecord(string id) {
        var end = tasks.TryGetValue(id, out var e) ? e : null;
        return end == null
            ? new JsonObject { ["task"] = id, ["state"] = "begun" }
            : new JsonObject { ["task"] = id, ["state"] = "ended", ["status"] = end.Status.AsString(), ["message"] = end.Message };
    }

    // ---- on disk ------------------------------------------------------------------------------------------

    private void Load() {
        foreach (var line in File.ReadAllLines(Path!, Encoding.UTF8)) {
            JsonObject? rec;

            try {
                rec = JsonNode.Parse(line) as JsonObject;
            } catch (JsonException) {
                break; // a line cut short by a stop: what follows it was never written
            }

            if (rec == null) {
                break;
            }

            try {
                if (rec["task"] is JsonValue tv && tv.TryGetValue<string>(out var tid)) {
                    var state = (string?)rec["state"];

                    if (state == "gone") {
                        tasks.Remove(tid);
                        continue;
                    }

                    if (!tasks.ContainsKey(tid)) {
                        taskNodes[tid] = taskOrder.AddLast(tid);
                    }

                    tasks[tid] = state == "ended" ? new TaskEnd(ObservationStatusExtensions.Parse((string?)rec["status"]) ?? ObservationStatus.Cancelled, (string?)rec["message"]) : null;
                } else if (rec["id"] is JsonValue iv && iv.TryGetValue<string>(out var id)) {
                    var state = (string?)rec["state"] ?? "started";

                    if (state == "gone") {
                        entries.Remove(id);
                        continue;
                    }

                    if (!entries.ContainsKey(id)) {
                        orderNodes[id] = order.AddLast(id);
                    }

                    entries[id] = (state, ReadAck(rec["ack"]));
                } else if (rec["lane"] is JsonValue lv && lv.TryGetValue<string>(out var laneName)) {
                    seen[laneName] = ((ulong)rec["session"]!, (ulong)rec["seq"]!);
                } else if (rec["session"] != null) {
                    session = Math.Max(session, (ulong)rec["session"]!);
                }
            } catch (Exception e) when (e is InvalidOperationException or FormatException or JsonException) {
                break;
            }
        }

        // drop what a "gone" record let go of from the orders
        foreach (var node in order.Where(i => !entries.ContainsKey(i)).ToList()) {
            order.Remove(orderNodes[node]);
            orderNodes.Remove(node);
        }

        foreach (var node in taskOrder.Where(t => !tasks.ContainsKey(t)).ToList()) {
            taskOrder.Remove(taskNodes[node]);
            taskNodes.Remove(node);
        }

        Rewrite();
    }

    private static JournalAnswer? ReadAck(JsonNode? node) {
        if (node is not JsonObject a) {
            return null;
        }

        var status = a["status"]?.Deserialize<SetStatus>(Json) ?? SetStatus.Done;
        var observed = a["observed"]?.Deserialize<Dictionary<string, Value>>(Json);
        return new JournalAnswer(status, (string?)a["message"], observed);
    }

    /// <summary>The file again, with only what is live in it.</summary>
    private void Rewrite() {
        var tmp = Path! + ".new";
        var all = new List<JsonObject> { new() { ["session"] = session } };
        all.AddRange(seen.Select(kv => new JsonObject { ["lane"] = kv.Key, ["session"] = kv.Value.Session, ["seq"] = kv.Value.Seq }));
        all.AddRange(order.Select(i => Entry(i, entries[i].State, entries[i].Ack)));
        all.AddRange(taskOrder.Select(TaskRecord));

        using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None)) {
            var bytes = Encoding.UTF8.GetBytes(string.Concat(all.Select(r => r.ToJsonString() + "\n")));
            f.Write(bytes);
            f.Flush(flushToDisk: true);
        }

        File.Move(tmp, Path!, overwrite: true);
        lines = all.Count;
    }

    /// <summary>Write, and say whether it was: a failure is told to <see cref="Failed"/> and does not throw.</summary>
    private bool TryWrite(JsonObject[] records, out Exception? failed) {
        try {
            Write(records);
            failed = null;
            return true;
        } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
            failed = e;
            Tell(e);
            return false;
        }
    }

    private void Tell(Exception e) {
        try {
            Failed?.Invoke(e);
        } catch (Exception) {
            // what is said must never stop the journal
        }
    }

    /// <summary>For tests: every write fails with this (a full disk).</summary>
    internal Exception? FailWritesForTest { get; set; }

    private void Write(params JsonObject[] records) {
        if (Path == null || records.Length == 0) {
            return;
        }

        if (FailWritesForTest is { } fail) {
            throw fail;
        }

        var dir = System.IO.Path.GetDirectoryName(Path);

        if (!string.IsNullOrEmpty(dir)) {
            Directory.CreateDirectory(dir);
        }

        using (var f = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.Read)) {
            var bytes = Encoding.UTF8.GetBytes(string.Concat(records.Select(r => r.ToJsonString() + "\n")));
            f.Write(bytes);
            f.Flush(flushToDisk: true);
        }

        lines += records.Length;

        if (lines > 4 * keeps + 1000) {
            try {
                Rewrite();
            } catch (Exception e) when (e is IOException or UnauthorizedAccessException) {
                // the records are written; the file is only longer than it need be (tried again at the next write)
                Tell(e);
            }
        }
    }
}
