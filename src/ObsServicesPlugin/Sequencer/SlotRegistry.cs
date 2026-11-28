namespace ObsServicesPlugin.Sequencer;

/// <summary>
/// Which task slot the exposure N.I.N.A. is taking right now belongs to. The sequencer instruction marks a slot just
/// before it starts each exposure; N.I.N.A.'s save pipeline is asynchronous, so the frame hook asks later, with the
/// exposure's start time, and gets the mark made most recently before that start. Only used for frames N.I.N.A.'s
/// own instructions took; a frame the plugin exposed itself carries its slot in the metadata already.
/// </summary>
public sealed class SlotRegistry {
    private readonly object gate = new();
    private readonly List<(double At, string TaskId, int Index, int Attempt)> marks = new();

    /// <summary>Marks older than this are forgotten; no exposure runs that long.</summary>
    public TimeSpan Memory { get; init; } = TimeSpan.FromHours(2);

    /// <summary>How far after a mark an exposure may start and still be the marked one: the time N.I.N.A. takes between our mark and the shutter.</summary>
    public TimeSpan Slack { get; init; } = TimeSpan.FromSeconds(2);

    public void Mark(string taskId, int index, int attempt, double? atUnixSeconds = null) {
        var at = atUnixSeconds ?? ObsServices.Core.Protocol.Timestamp.Now();

        lock (gate) {
            marks.RemoveAll(m => at - m.At > Memory.TotalSeconds);
            marks.Add((at, taskId, index, attempt));
        }
    }

    /// <summary>The slot marked most recently at or before the exposure's start (a little slack for clocks), or null.</summary>
    public (string TaskId, int Index, int Attempt)? Resolve(double exposureStartUnixSeconds) {
        lock (gate) {
            for (var i = marks.Count - 1; i >= 0; i--) {
                var m = marks[i];

                if (m.At <= exposureStartUnixSeconds + Slack.TotalSeconds) {
                    return exposureStartUnixSeconds - m.At <= Memory.TotalSeconds ? (m.TaskId, m.Index, m.Attempt) : null;
                }
            }

            return null;
        }
    }

    public void Clear() {
        lock (gate) marks.Clear();
    }
}
