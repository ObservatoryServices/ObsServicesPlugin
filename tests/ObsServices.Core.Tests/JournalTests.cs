using NUnit.Framework;
using ObsServices.Core.Agent;
using ObsServices.Core.Protocol;

namespace ObsServices.Core.Tests;

/// <summary>
/// Protocol v13: the agent's journal of the commands and tasks it is sent. The same cases as telescope_control's
/// <c>python/tests/test_journal.py</c>, whose rules the journal ports.
/// </summary>
public class JournalTests {
    private string dir = string.Empty;

    [SetUp]
    public void MakeDir() {
        dir = Path.Combine(Path.GetTempPath(), "journal-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
    }

    [TearDown]
    public void RemoveDir() {
        try {
            Directory.Delete(dir, true);
        } catch (IOException) {
        }
    }

    private static Envelope Env(string? lane = null, ulong seq = 0, ulong session = 7, CommandClass cls = CommandClass.SafeToRepeat, bool safer = false, ulong goodFor = 10_000, ulong age = 0, bool earlier = false) =>
        new() { Lane = lane, Seq = seq, Session = session, Class = cls, Safer = safer, GoodForMs = goodFor, AgeMs = age, Earlier = earlier };

    /// <summary>A journal that has been running a while (so the first moments' care is behind it).</summary>
    private static Journal Settled(Journal j) {
        j.Born -= 60_000;
        return j;
    }

    private const CommandClass NotSafe = CommandClass.NotSafeToRepeat;

    [Test]
    public void ACommandSentAgainIsAnsweredWithWhatCameOfIt() {
        var j = Settled(new Journal());
        Assert.That(j.Take("c1", Env("park", 1)), Is.Null);
        Assert.That(j.Take("c1", Env("park", 1))!.Status, Is.EqualTo(SetStatus.Accepted), "in hand");
        j.Done("c1", SetStatus.Done, "parked");
        var again = j.Take("c1", Env("park", 1))!;
        Assert.That((again.Status, again.Message), Is.EqualTo((SetStatus.Done, "parked")));

        // an open sent before a close that was carried out is not carried out after it
        Assert.That(j.Take("close", Env("enclosures", 2, safer: true)), Is.Null);
        Assert.That(j.Take("open", Env("enclosures", 1, cls: NotSafe))!.Status, Is.EqualTo(SetStatus.Superseded));

        // a copy from a session that is over is stale; a close never is
        Assert.That(j.Take("late", Env("park", 1, session: 6))!.Status, Is.EqualTo(SetStatus.Stale));
        Assert.That(j.Take("close6", Env("enclosures", 1, session: 6, safer: true)), Is.Null);

        // too late to mean anything
        Assert.That(j.Take("slow", Env("time_scale", 1, goodFor: 0))!.Status, Is.EqualTo(SetStatus.Expired));

        // numbered further on than a lane can step: stale, and says where the lane stands
        var far = j.Take("far", Env("park", 2 + Journal.Step))!;
        Assert.That((far.Status, far.Seen), Is.EqualTo((SetStatus.Stale, (ulong?)1)));
    }

    [Test]
    public void AnAgentThatRestartsDoesNotCarryOutWhatIsNotSafeToRepeatOnAGuess() {
        var path = Path.Combine(dir, "journal.jsonl");
        var j = Settled(new Journal(path));
        Assert.That(j.Take("open", Env("enclosures", 1, cls: NotSafe)), Is.Null);
        Assert.That(j.Take("close", Env("enclosures", 2, safer: true)), Is.Null);
        Assert.That(j.Take("exp", Env(null, 0, cls: NotSafe)), Is.Null);
        j.Done("exp", SetStatus.Done, "taken", new Dictionary<string, Value> { ["focus"] = 1200 });

        // the agent stops in the middle; read again from its disk
        var k = new Journal(path);
        Assert.That(k.Wiped, Is.False);
        Assert.That(k.Take("open", Env("enclosures", 1, cls: NotSafe))!.Status, Is.EqualTo(SetStatus.Unknown));
        Assert.That(k.Take("close", Env("enclosures", 2, safer: true)), Is.Null, "safe to repeat: carried out again");
        var exp = k.Take("exp", Env(null, 0, cls: NotSafe))!;
        Assert.That((exp.Status, exp.Message, exp.Observed!["focus"].AsDouble()), Is.EqualTo((SetStatus.Done, "taken", 1200.0)), "what it was answered with, observed values too");

        // the lane is where it was
        Assert.That(k.Take("older", Env("enclosures", 1, cls: NotSafe))!.Status, Is.AnyOf(SetStatus.Superseded, SetStatus.Unknown));
        Assert.That(k.Session, Is.EqualTo(7UL));
    }

    [Test]
    public void ACommandSentBeforeToAnAgentThatRestartedIsNotDoneOnAGuess() {
        var j = new Journal(); // an agent that restarted with nothing
        Assert.That(j.Take("o1", Env("enclosures", 1, cls: NotSafe, session: 8, earlier: true))!.Status, Is.EqualTo(SetStatus.Unknown));
        Assert.That(j.Take("o1", Env("enclosures", 1, cls: NotSafe, session: 8, earlier: true))!.Status, Is.EqualTo(SetStatus.Unknown));
        Assert.That(j.Take("c1", Env("enclosures", 2, safer: true, session: 8, earlier: true)), Is.Null);

        // a fresh one, the moment it is up
        Assert.That(j.Take("o2", Env("enclosures", 3, cls: NotSafe, session: 8)), Is.Null);
    }

    [Test]
    public void AJournalThatLostItsDiskIsCarefulForItsFirstMoments() {
        var j = new Journal(lost: true);
        Assert.That(j.Wiped, Is.True);

        // asked for a while ago: whether it happened before is not known
        Assert.That(j.Take("o1", Env(null, 0, cls: NotSafe, age: 5_000))!.Status, Is.EqualTo(SetStatus.Unknown));

        // what is safe to repeat, or makes things safer, is carried out
        Assert.That(j.Take("c1", Env("enclosures", 1, safer: true, age: 5_000)), Is.Null);
        Assert.That(j.Take("s1", Env("time_scale", 1, age: 5_000)), Is.Null);
    }

    [Test]
    public void TheFileIsKeptShort() {
        var path = Path.Combine(dir, "j.jsonl");
        var j = Settled(new Journal(path, keeps: 10));

        for (var i = 0; i < 200; i++) {
            Assert.That(j.Take($"c{i}", Env("t", (ulong)i + 1)), Is.Null);
            j.Done($"c{i}", SetStatus.Done, null);
        }

        var k = new Journal(path, keeps: 10);
        Assert.That(k.Take("c199", Env("t", 199))!.Status, Is.EqualTo(SetStatus.Done), "the newest is remembered");
        Assert.That(k.Take("c0", Env("t", 1))!.Status, Is.EqualTo(SetStatus.Superseded), "the oldest is forgotten, and its lane has moved on");
        Assert.That(File.ReadAllLines(path).Length, Is.LessThan(100));
    }

    [Test]
    public void AFileCutShortByAStopIsReadUpToTheCut() {
        var path = Path.Combine(dir, "j.jsonl");
        var j = Settled(new Journal(path));
        Assert.That(j.Take("a", Env("x", 1)), Is.Null);
        j.Done("a", SetStatus.Done, "ok");
        File.AppendAllText(path, "{\"id\":\"b\",\"sta");

        var k = new Journal(path);
        Assert.That(k.Take("a", Env("x", 1))!.Message, Is.EqualTo("ok"));
        Assert.That(k.Take("b", Env("x", 2)), Is.Null, "never written: a new command");
    }

    [Test]
    public void TheJournalKeepsHowEachTaskEnded() {
        var path = Path.Combine(dir, "journal.jsonl");
        var j = new Journal(path);
        Assert.That(j.TakeTask("t1"), Is.Null, "begun (written first)");
        Assert.That(j.TakeTask("t1"), Is.Null, "begun and not ended: carried on with");
        j.TaskEnded("t1", ObservationStatus.Completed, "done");
        Assert.That(j.TakeTask("t1"), Is.EqualTo(new TaskEnd(ObservationStatus.Completed, "done")));
        Assert.That(j.EndedTask("t1"), Is.EqualTo(new TaskEnd(ObservationStatus.Completed, "done")));

        // a cancel of a task never had is an end too
        j.TaskEnded("ghost", ObservationStatus.Cancelled, "cancelled");
        Assert.That(j.TakeTask("ghost")!.Status, Is.EqualTo(ObservationStatus.Cancelled));
        Assert.That(j.TakeTask("t2"), Is.Null);

        // read again from its disk after a restart: what ended is told, what was begun is begun again
        var k = new Journal(path);
        Assert.That(k.TakeTask("t1"), Is.EqualTo(new TaskEnd(ObservationStatus.Completed, "done")));
        Assert.That(k.TakeTask("ghost")!.Status, Is.EqualTo(ObservationStatus.Cancelled));
        Assert.That((k.TakeTask("t2"), k.EndedTask("t2")), Is.EqualTo(((TaskEnd?)null, (TaskEnd?)null)));

        // the file is kept short with tasks too
        var small = new Journal(Path.Combine(dir, "small.jsonl"), keeps: 10);

        for (var i = 0; i < 300; i++) {
            small.TakeTask($"t{i}");
            small.TaskEnded($"t{i}", ObservationStatus.Completed, null);
        }

        var again = new Journal(Path.Combine(dir, "small.jsonl"), keeps: 10);
        Assert.That(again.EndedTask("t299"), Is.EqualTo(new TaskEnd(ObservationStatus.Completed, null)));
        Assert.That(again.EndedTask("t0"), Is.Null);
        Assert.That(File.ReadAllLines(Path.Combine(dir, "small.jsonl")).Length, Is.LessThan(200));
    }

    // ---- the agent: a command sent twice is carried out once, every copy of a hand-over is answered ---------

    [Test]
    public void AJournalThatCannotBeWrittenStillCarriesOutWhatIsSafeAndRefusesOnlyWhatIsNot() {
        var j = Settled(new Journal(Path.Combine(dir, "j.jsonl")));
        var told = new List<Exception>();
        j.Failed = told.Add;
        j.FailWritesForTest = new IOException("No space left on device");

        // a full disk must never keep the roof open: a close (safer) and plain values (safe to repeat) are carried out
        Assert.That(j.Take("close", Env("enclosures", 1, cls: NotSafe, safer: true)), Is.Null);
        Assert.That(j.Take("focus", Env("e.focus", 1)), Is.Null);
        Assert.That(j.Take("focus", Env("e.focus", 1))!.Status, Is.EqualTo(SetStatus.Accepted), "a copy while in hand: in hand, not twice");
        j.Done("close", SetStatus.Done, "closed");
        Assert.That(j.Take("close", Env("enclosures", 1, cls: NotSafe, safer: true))!.Message, Is.EqualTo("closed"), "kept in memory");

        // an open, unwritten, could be carried out twice: refused, and a copy is told the same
        var open = j.Take("open", Env("enclosures", 2, cls: NotSafe))!;
        Assert.That(open.Status, Is.EqualTo(SetStatus.Rejected));
        Assert.That(open.Message, Does.Contain("No space left on device"));
        Assert.That(j.Take("open", Env("enclosures", 2, cls: NotSafe)), Is.EqualTo(open));
        Assert.That(j.TakeTask("t1"), Is.Null, "a task is begun all the same");
        j.TaskEnded("t1", ObservationStatus.Completed, "done");
        Assert.That(j.EndedTask("t1"), Is.EqualTo(new TaskEnd(ObservationStatus.Completed, "done")));
        Assert.That(told, Is.Not.Empty, "and it says so");

        // room again: what is not safe is carried out
        j.FailWritesForTest = null;
        Assert.That(j.Take("open2", Env("enclosures", 3, cls: NotSafe)), Is.Null);
    }

    /// <summary>An agent with no devices that counts what it carries out; its tasks finish when told to.</summary>
    private sealed class Worker : SiteAgent {
        public readonly List<string> Acted = new();
        public readonly List<string> Ran = new();
        public volatile bool Finish;

        public Worker(Journal? journal = null) : base("http://127.0.0.1:1", "site", "tca_none") {
            Journal = journal ?? Settled(new Journal());
            Ready.Set();
        }

        protected override Task<CommandReply> OnCommandAsync(Command command, CancellationToken cancellationToken) {
            lock (Acted) Acted.Add(command.Kind);
            return Task.FromResult(CommandReply.Done("done " + command.Kind));
        }

        protected override Task<SetReply> OnSetAsync(string requestId, string entity, IReadOnlyDictionary<string, Value> values, CancellationToken cancellationToken) {
            lock (Acted) Acted.Add("set " + entity);
            return Task.FromResult(SetReply.Done("set", values.ToDictionary(kv => kv.Key, kv => kv.Value)));
        }

        protected override async Task RunTaskAsync(TaskHandle handle) {
            lock (Ran) Ran.Add(handle.Task.Id);

            while (!Finish && !handle.IsCancelled) {
                await Task.Delay(10);
            }

            handle.Cancelled.ThrowIfCancellationRequested();
        }

        private readonly List<Up> sent = new();

        /// <summary>Everything the agent has said so far.</summary>
        public List<Up> Sent() {
            while (TakeOutbound() is { } next) {
                sent.Add(next);
            }

            return sent;
        }

        public List<Ack> Acks(string id) => Sent().OfType<Ack>().Where(a => a.CommandId == id).ToList();

        /// <summary>What it said of a task, in order: (status, message).</summary>
        public List<(string? Status, string? Message)> Said(string task) => Sent().OfType<StateMsg>()
            .Where(m => m.State.ContainsKey(task))
            .Select(m => (m.State[task].TryGetValue(Channels.TaskStatus, out var s) ? s.AsText() : null, m.State[task].TryGetValue(Channels.TaskMessage, out var t) ? t.AsText() : null))
            .ToList();

        public async Task Until(Func<bool> condition, string what) {
            for (var waited = 0; !condition(); waited++) {
                Assert.That(waited, Is.LessThan(300), what);
                await Task.Delay(10);
            }
        }
    }

    private static Command Cmd(string id, string kind, Envelope? env) => new() { Id = id, Kind = kind, Env = env };

    private static TaskAssign Handed(string id) => new() { Task = new ObservationTask { Id = id, Name = id, Target = new Target { Name = "M31", RaDeg = 10.68, DecDeg = 41.27 }, Sequence = { new Exposure { Filter = "L", Seconds = 1 } } } };

    [Test]
    public async Task AnAgentCarriesOutACommandSentTwiceOnceAndAnswersBoth() {
        var a = new Worker();
        var park = Cmd("c1", "park", Env("park", 1, safer: true));
        await a.InjectAsync(park);
        await a.Until(() => a.Acks("c1").Count == 1, "the first answer");
        await a.InjectAsync(park);
        Assert.That(a.Acted, Is.EqualTo(new[] { "park" }));
        Assert.That(a.Acks("c1").Select(x => (x.Status, x.Message)), Is.EqualTo(new[] { (SetStatus.Done, "done park"), (SetStatus.Done, "done park") }));

        // a set too, observed values and all
        var set = new Command { Id = "s1", Kind = CommandKinds.Set, Env = Env("e.focus", 1) };
        set.Args["entity"] = System.Text.Json.JsonSerializer.SerializeToElement("e");
        set.Args["values"] = System.Text.Json.JsonSerializer.SerializeToElement(new { focus = 3 });
        await a.InjectAsync(set);
        await a.Until(() => a.Acks("s1").Count == 1, "the set's answer");
        await a.InjectAsync(set);
        Assert.That(a.Acted, Is.EqualTo(new[] { "park", "set e" }));
        Assert.That(a.Acks("s1").Select(x => x.Observed?["focus"].AsDouble()), Is.EqualTo(new double?[] { 3, 3 }));

        // a command without an envelope is carried out each time, as before
        await a.InjectAsync(Cmd("c2", "stop", null));
        await a.Until(() => a.Acks("c2").Count == 1, "stop once");
        await a.InjectAsync(Cmd("c2", "stop", null));
        await a.Until(() => a.Acks("c2").Count == 2, "stop twice");
        Assert.That(a.Acted.Count(x => x == "stop"), Is.EqualTo(2));

        // an open sent before to a session that is over, unknown to this journal, is not carried out
        await a.InjectAsync(Cmd("o1", "open_roof", Env("enclosures", 1, cls: NotSafe, earlier: true)));
        Assert.That(a.Acks("o1").Single().Status, Is.EqualTo(SetStatus.Unknown));
        Assert.That(a.Acted, Does.Not.Contain("open_roof"));
    }

    [Test]
    public async Task AnAgentWhoseJournalCannotBeWrittenClosesButDoesNotOpen() {
        var j = Settled(new Journal(Path.Combine(dir, "j.jsonl")));
        j.FailWritesForTest = new IOException("No space left on device");
        var a = new Worker(j);
        await a.InjectAsync(Cmd("close", "close_roof", Env("enclosures", 1, safer: true)));
        await a.InjectAsync(Cmd("stop", "stop", Env(safer: true)));
        await a.InjectAsync(Cmd("open", "open_roof", Env("enclosures", 2, cls: NotSafe)));
        await a.Until(() => a.Acks("close").Count == 1 && a.Acks("stop").Count == 1, "close and stop are answered");
        Assert.That(a.Acks("close").Single().Status, Is.EqualTo(SetStatus.Done));
        Assert.That(a.Acks("stop").Single().Status, Is.EqualTo(SetStatus.Done));
        Assert.That(a.Acks("open").Single().Status, Is.EqualTo(SetStatus.Rejected));
        Assert.That(a.Acted, Is.EquivalentTo(new[] { "close_roof", "stop" }));
    }

    [Test]
    public async Task ATaskHandedOverAgainIsCarriedOutOnceAndEveryCopyIsAnswered() {
        var a = new Worker();
        await a.InjectAsync(Handed("t1"));
        Assert.That(a.Said("t1")[0].Status, Is.EqualTo("accepted"), "the first copy is answered at once");
        await a.Until(() => a.Ran.Count == 1, "the task begins");
        await a.InjectAsync(Handed("t1")); // a copy while it runs: answered with where it stands
        Assert.That(a.Ran, Is.EqualTo(new[] { "t1" }));
        Assert.That(a.Said("t1")[^1], Is.EqualTo(((string?)"running", (string?)null)));
        a.Finish = true;
        await a.Until(() => a.Said("t1")[^1].Status == "completed", "the task ends");
        Assert.That(a.Said("t1")[^1], Is.EqualTo(((string?)"completed", (string?)"done")));

        // handed over again after it ended (its last word may have been lost): told how it ended
        var n = a.Said("t1").Count;
        await a.InjectAsync(Handed("t1"));
        Assert.That(a.Ran, Is.EqualTo(new[] { "t1" }), "not run again");
        Assert.That(a.Said("t1").Skip(n), Is.EqualTo(new[] { ((string?)"completed", (string?)"done") }));

        // a cancel of a task that ended says how it ended
        await a.InjectAsync(new TaskCancel { TaskId = "t1" });
        Assert.That(a.Said("t1")[^1], Is.EqualTo(((string?)"completed", (string?)"done")));
    }

    [Test]
    public async Task ACopyOfAQueuedTaskIsAnsweredAcceptedAndItRunsOnce() {
        var a = new Worker();
        await a.InjectAsync(Handed("first"));
        await a.Until(() => a.Ran.Count == 1, "the first begins");
        await a.InjectAsync(Handed("second"));
        await a.InjectAsync(Handed("second"));
        Assert.That(a.Said("second").Select(s => s.Status), Is.EqualTo(new[] { "accepted" }), "an unsent answer is replaced by the newer one");
        a.Sent();
        await a.InjectAsync(Handed("second"));
        Assert.That(a.Said("second").Select(s => s.Status), Is.EqualTo(new[] { "accepted", "accepted" }));
        a.Finish = true;
        await a.Until(() => a.Said("second").LastOrDefault().Status == "completed", "both run");
        Assert.That(a.Ran, Is.EqualTo(new[] { "first", "second" }));
    }

    [Test]
    public async Task ACancelOfATaskNeverHadIsRememberedAndItsHandOverIsNotRun() {
        var a = new Worker();

        // the cancel overtook the hand-over (or the hand-over was lost and sent again after it)
        await a.InjectAsync(new TaskCancel { TaskId = "t2" });
        Assert.That(a.Said("t2"), Is.EqualTo(new[] { ((string?)"cancelled", (string?)"cancelled") }));
        await a.InjectAsync(Handed("t2"));
        await Task.Delay(50);
        Assert.That(a.Ran, Is.Empty, "a cancelled task is never begun");
        Assert.That(a.Said("t2"), Is.EqualTo(new[] { ((string?)"cancelled", (string?)"cancelled") }).Or.EqualTo(Enumerable.Repeat(((string?)"cancelled", (string?)"cancelled"), 2)));

        // a cancel of one it holds stops it, and that end is its answer; a copy after is told it
        await a.InjectAsync(Handed("t3"));
        await a.Until(() => a.Ran.Count == 1, "t3 begins");
        await a.InjectAsync(new TaskCancel { TaskId = "t3" });
        await a.InjectAsync(new TaskCancel { TaskId = "t3" }); // sent again while it stops
        await a.Until(() => a.Said("t3")[^1].Status == "cancelled", "t3 ends");
        await a.InjectAsync(Handed("t3"));
        Assert.That(a.Ran, Is.EqualTo(new[] { "t3" }));
        Assert.That(a.Said("t3")[^1], Is.EqualTo(((string?)"cancelled", (string?)"cancelled")));
    }

    [Test]
    public async Task AnAgentThatRestartsTellsHowATaskEndedAndCarriesOnOneItHadBegun() {
        var path = Path.Combine(dir, "journal.jsonl");
        var a = new Worker(new Journal(path)) { Finish = true };
        await a.InjectAsync(Handed("done"));
        await a.Until(() => a.Said("done").LastOrDefault().Status == "completed", "the first ends");

        var b = new Worker(new Journal(path));
        await b.InjectAsync(Handed("half"));
        await b.Until(() => b.Ran.Count == 1, "half begins");
        await b.InjectAsync(Handed("queued"));
        await b.StopForTestAsync(); // the agent stops in the middle: not an end of either task
        Assert.That(b.Said("queued")[^1], Is.EqualTo(((string?)"cancelled", (string?)"agent stopped")));

        // the agent comes back from its disk; the service, which missed the last words, hands them again
        var c = new Worker(new Journal(path)) { Finish = true };
        await c.InjectAsync(Handed("done"));
        await c.InjectAsync(Handed("half"));
        await c.InjectAsync(Handed("queued"));
        await c.Until(() => c.Said("queued").LastOrDefault().Status == "completed", "both carried on");
        Assert.That(c.Ran, Is.EqualTo(new[] { "half", "queued" }), "what ended is not run again; what was begun is carried on");
        Assert.That(c.Said("done"), Is.EqualTo(new[] { ((string?)"completed", (string?)"done") }));
    }

    [Test]
    public async Task ANotSafeCommandBegunBeforeARestartIsAnsweredUnknown() {
        var path = Path.Combine(dir, "journal.jsonl");
        var j = Settled(new Journal(path));
        Assert.That(j.Take("o1", Env("enclosures", 1, cls: NotSafe)), Is.Null); // taken, then the machine went down

        var a = new Worker(new Journal(path));
        await a.InjectAsync(Cmd("o1", "open_roof", Env("enclosures", 1, cls: NotSafe)));
        Assert.That(a.Acks("o1").Single().Status, Is.EqualTo(SetStatus.Unknown));
        Assert.That(a.Acted, Is.Empty);
    }
}
