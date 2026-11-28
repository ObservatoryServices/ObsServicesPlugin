namespace ObsServicesPlugin.Sequencer;

/// <summary>
/// Which task slot the exposure N.I.N.A. is taking right now belongs to. The sequencer instruction marks a slot just
/// before it starts each exposure; N.I.N.A.'s save pipeline is asynchronous, so the frame hook asks later, with the
/// exposure's start time, and gets the mark made most recently before that start. Only used for frames N.I.N.A.'s
/// own instructions took; a frame the plugin exposed itself carries its slot in the metadata already.
/// </summary>
public sealed class SlotRegistry {
    private readonly object gate = new();
    private readonly List<Entry> marks = new();

    private sealed class Entry {
        public double At;
        public string TaskId = string.Empty;
        public int Index;
        public int Attempt;
        /// <summary>A task-level mark (a program's own exposures): each frame it claims gets the next index.</summary>
        public bool Counting;
    }

    /// <summary>Marks older than this are forgotten; no exposure runs that long.</summary>
    public TimeSpan Memory { get; init; } = TimeSpan.FromHours(2);

    /// <summary>How far after a mark an exposure may start and still be the marked one: the time N.I.N.A. takes between our mark and the shutter.</summary>
    public TimeSpan Slack { get; init; } = TimeSpan.FromSeconds(2);

    public void Mark(string taskId, int index, int attempt, double? atUnixSeconds = null) => Add(taskId, index, attempt, false, atUnixSeconds);

    /// <summary>
    /// A task whose exposures N.I.N.A. takes without our per-slot marks (a program's own instructions): every frame
    /// starting after this mark is the task's, numbered in the order the frames are resolved, from <paramref name="firstIndex"/>.
    /// </summary>
    public void MarkCounting(string taskId, int firstIndex, int attempt, double? atUnixSeconds = null) => Add(taskId, firstIndex, attempt, true, atUnixSeconds);

    private void Add(string taskId, int index, int attempt, bool counting, double? atUnixSeconds) {
        var at = atUnixSeconds ?? ObsServices.Core.Protocol.Timestamp.Now();

        lock (gate) {
            marks.RemoveAll(m => at - m.At > Memory.TotalSeconds);
            marks.Add(new Entry { At = at, TaskId = taskId, Index = index, Attempt = attempt, Counting = counting });
        }
    }

    /// <summary>The slot marked most recently at or before the exposure's start (a little slack for clocks), or null.</summary>
    public (string TaskId, int Index, int Attempt)? Resolve(double exposureStartUnixSeconds) {
        lock (gate) {
            for (var i = marks.Count - 1; i >= 0; i--) {
                var m = marks[i];

                if (m.At <= exposureStartUnixSeconds + Slack.TotalSeconds) {
                    if (exposureStartUnixSeconds - m.At > Memory.TotalSeconds) {
                        return null;
                    }

                    var slot = (m.TaskId, m.Index, m.Attempt);

                    if (m.Counting) {
                        m.Index++;
                    }

                    return slot;
                }
            }

            return null;
        }
    }

    public void Clear() {
        lock (gate) marks.Clear();
    }
}
