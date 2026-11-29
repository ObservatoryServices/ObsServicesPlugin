using System.ComponentModel.Composition;
using System.Runtime.Serialization;
using System.Windows;
using Newtonsoft.Json;
using NINA.Astrometry;
using NINA.Astrometry.Interfaces;
using NINA.Core.Enum;
using NINA.Core.Model;
using NINA.Core.Model.Equipment;
using NINA.Core.Utility;
using NINA.Profile.Interfaces;
using NINA.Sequencer;
using NINA.Sequencer.Container;
using NINA.Sequencer.Interfaces;
using NINA.Sequencer.Trigger;
using NINA.Sequencer.Interfaces.Mediator;
using NINA.Sequencer.SequenceItem;
using NINA.Sequencer.SequenceItem.FilterWheel;
using NINA.Sequencer.SequenceItem.Guider;
using NINA.Sequencer.SequenceItem.Imaging;
using NINA.Sequencer.SequenceItem.Platesolving;
using NINA.Sequencer.SequenceItem.Telescope;
using NINA.Sequencer.Serialization;
using NINA.Sequencer.Trigger.Guider;
using NINA.Sequencer.Validations;
using ObsServices.Core.Agent;
using ObsServices.Core.Protocol;
using ObsServicesPlugin.Nina;

namespace ObsServicesPlugin.Sequencer;

/// <summary>
/// The Advanced Sequencer instruction that runs the observatory service's tasks with N.I.N.A.'s own instructions.
/// Place it in a loop: each run claims the next task the agent has queued (or waits <see cref="WaitSeconds"/> for one
/// and returns with nothing done), points its target at the task, and runs the task through a fixed set of children
/// it owns: the user's <see cref="BeforeTarget"/> steps, one Slew, then for every frame a Switch Filter and a Take
/// Exposure whose settings it sets from the task, then <see cref="AfterTarget"/>. Nothing is added to or removed
/// from the sequence while it runs; the instruction is the target container (<see cref="IDeepSkyObjectContainer"/>),
/// so Center, Slew, Take Exposure and the file pattern read the task's name, coordinates and rotation the way they
/// read any target's, and the enclosing containers' triggers (meridian flip, dither, autofocus) are run around every
/// step exactly as N.I.N.A.'s own sequential strategy runs them. Returning after one task lets the loop's conditions
/// end the night with the user's own shutdown steps.
/// <para>
/// A freshly dropped instruction seeds its slots with the usual steps (Center and Start Guiding before, Stop Guiding
/// after); edit them freely. <see cref="WhenIdle"/> runs when the wait ended with no task. A task that carries a
/// <c>nina.template</c> or <c>nina.target</c> program runs that program's steps after Before target instead of the
/// slew and exposures. The task's free parameters are available to <see cref="IfTaskParameter"/> containers while
/// it runs. Needs the plugin's "Tasks run by" set to the sequence.
/// </para>
/// </summary>
[ExportMetadata("Name", "Run next observation")]
[ExportMetadata("Description", "Takes the next task the observatory service queued for this site and runs it with N.I.N.A.'s own instructions (slew, filter, exposures), as the target container for your own steps in Before target and After target. Returns after one task, or after waiting a while for none, so the loop around it decides when the night ends.")]
[ExportMetadata("Icon", "ObservatorySVG")]
[ExportMetadata("Category", "Telescope Control")]
[Export(typeof(ISequenceItem))]
[Export(typeof(ISequenceContainer))]
[JsonObject(MemberSerialization.OptIn)]
public class RunNextObservation : SequentialContainer, IDeepSkyObjectContainer, IImmutableContainer, IValidatable {
    public const string BeforeTargetName = "Before target";
    public const string ObservationName = "Observation";
    public const string AfterTargetName = "After target";
    public const string WhenIdleName = "When idle";

    private static readonly object activeGate = new();
    private static TaskContext? active;

    private readonly IProfileService profiles;
    private readonly ISequenceMediator sequencer;
    private readonly INighttimeCalculator nighttime;
    private int waitSeconds = 60;
    private SequentialContainer beforeTarget;
    private SequentialContainer observation;
    private SequentialContainer afterTarget;
    private SequentialContainer whenIdle;
    private SlewScopeToRaDec? slew;
    private SwitchFilter? filterSwitch;
    private TakeExposure? exposure;
    private InputTarget target;
    private string observationStatus = string.Empty;

    [ImportingConstructor]
    public RunNextObservation(IProfileService profiles, ISequenceMediator sequencer, INighttimeCalculator nighttime) {
        this.profiles = profiles;
        this.sequencer = sequencer;
        this.nighttime = nighttime;
        target = NewTarget();
        beforeTarget = Slot(BeforeTargetName);
        observation = Slot(ObservationName, expanded: true);
        afterTarget = Slot(AfterTargetName);
        whenIdle = Slot(WhenIdleName);
        ShowSlots();
        _ = Task.Run(RefreshNighttime);
    }

    // ---- the task running now, for the conditions and containers that branch on it -------------------

    /// <summary>The task an instance of this instruction is running right now, or null; what <see cref="IfTaskParameter"/> reads.</summary>
    public static TaskContext? Active {
        get {
            lock (activeGate) {
                return active;
            }
        }
        private set {
            lock (activeGate) {
                active = value;
            }
        }
    }

    /// <summary>When a task last ended (UTC), or null since N.I.N.A. started; for <see cref="ServiceConnectedCondition"/>.</summary>
    public static DateTime? LastTaskAt { get; private set; }

    /// <summary>What <see cref="Active"/> exposes: the plan and the task's parameters by name.</summary>
    public sealed record TaskContext(TaskPlan Plan, IReadOnlyDictionary<string, string> Parameters);

    // ---- structure ------------------------------------------------------------------------------------

    private static SequentialContainer Slot(string name, bool expanded = false) => new() { Name = name, Icon = SlotIcon(), IsExpanded = expanded };

    /// <summary>N.I.N.A.'s own icon for a plain container, when the application resources are there (not in tests).</summary>
    private static System.Windows.Media.GeometryGroup? SlotIcon() {
        try {
            return Application.Current?.TryFindResource("SequentialSVG") as System.Windows.Media.GeometryGroup;
        } catch (Exception) {
            return null;
        }
    }

    private InputTarget NewTarget() {
        var settings = profiles.ActiveProfile.AstrometrySettings;
        return new InputTarget(Angle.ByDegree(settings.Latitude), Angle.ByDegree(settings.Longitude), settings.Horizon);
    }

    /// <summary>How long to wait for a task before returning empty-handed, so the loop's conditions get their look.</summary>
    [JsonProperty]
    public int WaitSeconds {
        get => waitSeconds;
        set {
            waitSeconds = Math.Clamp(value, 1, 3600);
            RaisePropertyChanged();
        }
    }

    /// <summary>Whether the slots were given their usual steps once. Saved, so an emptied slot stays empty.</summary>
    [JsonProperty]
    public bool Seeded { get; set; }

    /// <summary>The task's target while one runs (name, coordinates, rotation); what everything under this instruction points at.</summary>
    public InputTarget Target {
        get => target;
        set {
            target = value ?? NewTarget();
            RaisePropertyChanged();
        }
    }

    public NighttimeData NighttimeData { get; private set; } = null!;

    private void RefreshNighttime() {
        try {
            NighttimeData = nighttime.Calculate();
            RaisePropertyChanged(nameof(NighttimeData));
        } catch (Exception e) {
            Logger.Debug($"[ObsServices] nighttime data unavailable: {e.Message}");
        }
    }

    // The slots are saved once, as the container's own Items (the base class serialises those); on load they are
    // recognised again by name (by position for sequences saved before the Observation slot existed).

    /// <summary>The user's steps after the slew and before the exposures: centering, autofocus, start guiding. They run where they are, under this target.</summary>
    public SequentialContainer BeforeTarget => beforeTarget;

    /// <summary>The instruction's own Slew, Switch Filter and Take Exposure, set from each task; shown so their progress is visible, not meant to be edited.</summary>
    public SequentialContainer Observation => observation;

    /// <summary>The user's steps after the last exposure.</summary>
    public SequentialContainer AfterTarget => afterTarget;

    /// <summary>The user's steps when the wait ended with no task: park and warm after a long idle, or nothing.</summary>
    public SequentialContainer WhenIdle => whenIdle;

    /// <summary>Set after a run: what the last run did, for the sequencer UI.</summary>
    public string LastOutcome { get; private set; } = string.Empty;

    /// <summary>What the task is doing right now, for the sequencer UI.</summary>
    public string ObservationStatus {
        get => observationStatus;
        private set {
            observationStatus = value;
            RaisePropertyChanged();
        }
    }

    [OnDeserializing]
    public void OnDeserializing(StreamingContext context) {
        Items.Clear();
        Conditions.Clear();
        Triggers.Clear();
    }

    [OnDeserialized]
    public void OnDeserialized(StreamingContext context) {
        var saved = Items.OfType<SequentialContainer>().ToList();
        Items.Clear();
        SequentialContainer? ByName(string name) => saved.FirstOrDefault(s => s.Name == name);
        var legacy = saved.Where(s => s.Name != ObservationName).ToList();
        beforeTarget = ByName(BeforeTargetName) ?? (legacy.Count > 0 ? legacy[0] : Slot(BeforeTargetName));
        afterTarget = ByName(AfterTargetName) ?? (legacy.Count > 1 ? legacy[1] : Slot(AfterTargetName));
        whenIdle = ByName(WhenIdleName) ?? (legacy.Count > 2 ? legacy[2] : Slot(WhenIdleName));
        observation = Slot(ObservationName, expanded: true); // its items are ours and are rebuilt, never trusted from a file
        slew = null;
        filterSwitch = null;
        exposure = null;
        Seeded = true; // a loaded instruction is as its user left it
        ShowSlots();
    }

    /// <summary>The slots are the instruction's visible children, in a fixed order with fixed names.</summary>
    private void ShowSlots() {
        foreach (var (slot, name) in new[] { (beforeTarget, BeforeTargetName), (observation, ObservationName), (afterTarget, AfterTargetName), (whenIdle, WhenIdleName) }) {
            slot.Name = name;
            slot.Icon ??= SlotIcon();

            if (!Items.Contains(slot)) {
                Add(slot);
            }
        }

        EnsureObservationItems();
    }

    /// <summary>The Observation slot's own three steps, from N.I.N.A.'s factory once it exists (not during plugin composition).</summary>
    private bool EnsureObservationItems() {
        if (exposure != null) {
            return true;
        }

        if (!NinaSequencerHost.TryGetFactory(sequencer, out var factory, out _)) {
            return false;
        }

        try {
            foreach (var old in observation.GetItemsSnapshot().ToList()) {
                observation.Remove(old);
            }

            slew = factory!.GetItem<SlewScopeToRaDec>();
            filterSwitch = factory.GetItem<SwitchFilter>();
            exposure = factory.GetItem<TakeExposure>();
            exposure.ImageType = "LIGHT";
            observation.Add(slew);
            observation.Add(filterSwitch);
            observation.Add(exposure);
            return true;
        } catch (Exception e) {
            Logger.Warning($"[ObsServices] Run next observation: cannot build its steps yet: {e.Message}");
            exposure = null;
            return false;
        }
    }

    public override void AfterParentChanged() {
        base.AfterParentChanged();

        if (!Seeded && Parent != null) {
            EnsureSeeded();
        }

        EnsureObservationItems();
    }

    /// <summary>Give empty slots the usual steps once: Center and Start Guiding before the exposures, Stop Guiding after.</summary>
    public void EnsureSeeded() {
        if (Seeded) {
            return;
        }

        if (!NinaSequencerHost.TryGetFactory(sequencer, out var factory, out _)) {
            return;
        }

        try {
            if (beforeTarget.GetItemsSnapshot().Count == 0) {
                beforeTarget.Add(factory!.GetItem<Center>());
                beforeTarget.Add(factory.GetItem<StartGuiding>());
            }

            if (afterTarget.GetItemsSnapshot().Count == 0) {
                afterTarget.Add(factory!.GetItem<StopGuiding>());
            }

            Seeded = true;
        } catch (Exception e) {
            Logger.Warning($"[ObsServices] Run next observation: could not seed its slots: {e.Message}");
        }
    }

    public override object Clone() {
        var clone = new RunNextObservation(profiles, sequencer, nighttime) {
            Icon = Icon,
            Name = Name,
            Category = Category,
            Description = Description,
            WaitSeconds = WaitSeconds,
            Seeded = Seeded,
        };
        clone.Items.Clear();
        clone.beforeTarget = CloneSlot(beforeTarget, BeforeTargetName);
        clone.afterTarget = CloneSlot(afterTarget, AfterTargetName);
        clone.whenIdle = CloneSlot(whenIdle, WhenIdleName);
        clone.ShowSlots();
        return clone;
    }

    private static SequentialContainer CloneSlot(SequentialContainer slot, string name) {
        var copy = (SequentialContainer)slot.Clone();
        copy.Name = name;
        return copy;
    }

    public override TimeSpan GetEstimatedDuration() => TimeSpan.FromSeconds(WaitSeconds);

    // ---- validation --------------------------------------------------------------------------------

    public IList<string> Issues { get; private set; } = new List<string>();

    public bool Validate() {
        var issues = new List<string>();
        var plugin = Plugin.Current;
        var agent = plugin?.Agent;

        if (plugin == null) {
            issues.Add("the Telescope Control plugin is not loaded");
        } else if (agent == null) {
            issues.Add("the Telescope Control plugin is not connected to the service");
        } else if (agent.Runner != TaskRunner.External) {
            issues.Add("set \"Tasks run by the sequence\" in the Telescope Control plugin options, or the agent runs tasks itself");
        }

        if (!NinaSequencerHost.TryGetFactory(sequencer, out _, out var reason)) {
            issues.Add(reason ?? "the sequencer factory is not available");
        }

        Issues = issues;
        RaisePropertyChanged(nameof(Issues));
        return issues.Count == 0;
    }

    // ---- execution ---------------------------------------------------------------------------------

    public override async Task Execute(IProgress<ApplicationStatus> progress, CancellationToken token) {
        var plugin = Plugin.Current;
        var agent = plugin?.Agent;

        if (plugin == null || agent == null || agent.Runner != TaskRunner.External) {
            var why = plugin == null ? "the Telescope Control plugin is not loaded" : agent == null ? "the Telescope Control plugin is not connected" : "the plugin's \"Tasks run by the sequence\" is off";
            Logger.Warning($"[ObsServices] Run next observation: {why}; waiting {WaitSeconds}s");
            Report(progress, why);
            await Task.Delay(TimeSpan.FromSeconds(WaitSeconds), token);
            return;
        }

        agent.ExternalRunnerActive = true;

        try {
            Report(progress, "waiting for a task from the service");
            var handle = await agent.ClaimNextTaskAsync(TimeSpan.FromSeconds(WaitSeconds), token);

            if (handle == null) {
                await RunSlotAsync(whenIdle, progress, token);
                Outcome($"no task within {WaitSeconds}s");
                return;
            }

            if (!await agent.BeginClaimedAsync(handle)) {
                Outcome($"{handle.Task.Name}: skipped");
                return;
            }

            Exception? error = null;

            try {
                await RunTaskAsync(agent, plugin, handle, progress, token);
            } catch (Exception e) {
                error = e;
            } finally {
                LastTaskAt = DateTime.UtcNow;
            }

            var (status, message) = agent.OutcomeOf(handle, error);
            await agent.EndClaimedAsync(handle, status, message);
            Outcome($"{handle.Task.Name}: {status.AsString()} ({message})");
            Logger.Info($"[ObsServices] Run next observation: {LastOutcome}");

            if (error is OperationCanceledException && token.IsCancellationRequested) {
                throw error; // the sequence was stopped: let N.I.N.A. see it
            }
        } finally {
            agent.ExternalRunnerActive = false;
        }
    }

    private void Outcome(string text) {
        LastOutcome = text;
        RaisePropertyChanged(nameof(LastOutcome));
    }

    private async Task RunTaskAsync(NinaSiteAgent agent, Plugin plugin, TaskHandle handle, IProgress<ApplicationStatus> progress, CancellationToken token) {
        var plan = agent.PlanTask(handle);
        var program = handle.Task.Program;

        if (program == null && plan.NothingLeft) {
            await handle.EventAsync($"{plan.TaskName}: the service holds every frame already");
            await handle.FramesAsync(plan.TotalFrames, plan.TotalFrames);
            return;
        }

        if (!NinaSequencerHost.TryGetFactory(sequencer, out var factory, out var reason)) {
            throw new InvalidOperationException(reason ?? "the sequencer factory is not available");
        }

        if (!await OnUiThreadAsync(EnsureObservationItems)) {
            throw new InvalidOperationException("the instruction's own steps could not be built");
        }

        var coordinates = new Coordinates(Angle.ByDegree(plan.RaJ2000Deg), Angle.ByDegree(plan.DecJ2000Deg), Epoch.J2000);
        var filters = profiles.ActiveProfile.FilterWheelSettings.FilterWheelFilters?.ToList() ?? new();
        List<ISequenceItem> programItems = new();

        if (program != null) {
            programItems = await OnUiThreadAsync(() => LoadProgramItems(factory!, program));
        }

        // point everything under this instruction at the task: the children re-read their context the way they do
        // when a target's coordinates are edited
        await OnUiThreadAsync(() => {
            Target.TargetName = plan.TargetName;
            Target.InputCoordinates.Coordinates = coordinates;
            Target.PositionAngle = plan.RotationDeg ?? 0;
            slew!.Coordinates.Coordinates = coordinates;
            RefreshNighttime();
            base.AfterParentChanged();
            return 0;
        });

        Active = new TaskContext(plan, plan.Parameters);
        var dither = plan.DitherEvery is { } every ? OverrideDither(every) : null;

        // the task's cancel from the service stops the N.I.N.A. instructions too. N.I.N.A. cancels its own sequences
        // from the UI thread (the Stop button), and what its instructions register on the token (abort exposure, driver
        // calls) expects that, so the service's cancel is marshalled there rather than linked straight through
        using var ninaCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        using var relay = handle.Cancelled.Register(() => {
            var dispatcher = Application.Current?.Dispatcher;

            void Cancel() {
                try {
                    ninaCts.Cancel();
                } catch (Exception e) {
                    Logger.Error($"[ObsServices] cancelling the task's N.I.N.A. steps failed: {e.GetBaseException().Message}", e);
                }
            }

            if (dispatcher == null || dispatcher.CheckAccess()) {
                Cancel();
            } else {
                dispatcher.BeginInvoke(Cancel);
            }
        });
        var ct = ninaCts.Token;
        var steps = new Steps();

        try {
            await OnUiThreadAsync(() => { observation.ResetProgress(); return 0; });

            if (plan.NeedsSlew && programItems.Count == 0) {
                ObservationStatus = $"{plan.TargetName}: slewing";
                await RunItemAsync(slew!, steps, progress, ct);
            } else if (!plan.NeedsSlew) {
                await handle.ProgressAsync(0.0, $"already on {plan.TargetName}, not slewing");
            }

            if (plan.FramesHeld > 0) {
                await handle.EventAsync($"{plan.TaskName}: the service holds {plan.FramesHeld} of {plan.TotalFrames} frames; taking the rest");
            }

            ObservationStatus = $"{plan.TargetName}: before target";
            await RunSlotAsync(beforeTarget, progress, ct, steps);

            if (programItems.Count > 0) {
                // the program's own instructions take the frames: slots are numbered as the frames come
                plugin.Slots.MarkCounting(plan.TaskId, plan.FramesHeld, plan.Attempt);
                ObservationStatus = $"{plan.TargetName}: running {program!.Format} program";

                foreach (var item in programItems) {
                    await RunItemAsync(item, steps, progress, ct);
                }
            } else {
                await RunExposuresAsync(plugin, handle, plan, filters, progress, ct, steps);
            }

            ObservationStatus = $"{plan.TargetName}: after target";
            await RunSlotAsync(afterTarget, progress, ct, steps);
        } finally {
            Active = null;
            dither?.Invoke();
            ObservationStatus = string.Empty;

            foreach (var item in programItems) {
                item.AttachNewParent(null);
            }
        }

        if (handle.IsCancelled) {
            throw new OperationCanceledException(handle.Cancelled);
        }

        token.ThrowIfCancellationRequested();
    }

    private async Task RunExposuresAsync(Plugin plugin, TaskHandle handle, TaskPlan plan, List<FilterInfo> filters, IProgress<ApplicationStatus> progress, CancellationToken ct, Steps steps) {
        var taken = plan.FramesHeld;
        var totalSeconds = Math.Max(plan.Exposures.Sum(e => e.Seconds), double.Epsilon);
        var doneSeconds = 0.0;
        string? currentFilter = null;

        foreach (var slot in plan.Exposures) {
            if (slot.Filter != null && !string.Equals(slot.Filter, currentFilter, StringComparison.OrdinalIgnoreCase)) {
                var info = filters.FirstOrDefault(f => string.Equals(f.Name, slot.Filter, StringComparison.OrdinalIgnoreCase));

                if (info != null) {
                    filterSwitch!.Filter = info;
                    ObservationStatus = $"{plan.TargetName}: filter {info.Name}";
                    await RunItemAsync(filterSwitch, steps, progress, ct);
                    currentFilter = slot.Filter;
                } else {
                    await handle.EventAsync($"filter {slot.Filter} is not in the wheel; exposing through the current filter", Level.Warn);
                    currentFilter = null;
                }
            }

            var te = exposure!;
            te.ExposureTime = slot.Seconds;
            te.ExposureCount = slot.Index;
            te.Gain = slot.Gain ?? -1;
            te.Offset = slot.Offset ?? -1;

            if (slot.Binning is { } b && b > 0) {
                te.Binning = new BinningMode((short)b, (short)b);
            }

            plugin.Slots.Mark(plan.TaskId, slot.Index, plan.Attempt);
            (plugin.Devices.Camera as NinaCamera)?.ExpectExposure(slot.Seconds); // so the camera telemetry shows the length and countdown
            ObservationStatus = $"{plan.TargetName}: exposing {slot.Filter ?? "current filter"} {slot.Seconds:0.#}s ({slot.Index + 1}/{plan.TotalFrames})";
            await handle.ProgressAsync(doneSeconds / totalSeconds, $"exposing {slot.Filter ?? "current filter"} {slot.Seconds:0.#}s ({slot.Index + 1}/{plan.TotalFrames})");
            await RunItemAsync(te, steps, progress, ct);
            doneSeconds += slot.Seconds;
            taken++;
            await handle.FramesAsync(taken, plan.TotalFrames);
            await handle.ProgressAsync(doneSeconds / totalSeconds, $"{taken}/{plan.TotalFrames} exposures");
        }
    }

    /// <summary>A slot's items, run where they are (reset first so they run every time), each inside the enclosing triggers.</summary>
    private async Task RunSlotAsync(SequentialContainer slot, IProgress<ApplicationStatus> progress, CancellationToken ct, Steps? steps = null) {
        var items = slot.GetItemsSnapshot().Where(i => i.Status != SequenceEntityStatus.DISABLED).ToList();

        if (items.Count == 0) {
            return;
        }

        steps ??= new Steps();
        await OnUiThreadAsync(() => { slot.ResetProgress(); return 0; });

        foreach (var item in items) {
            await RunItemAsync(item, steps, progress, ct);
        }
    }

    /// <summary>Which step ran last, for the triggers' <c>previousItem</c>.</summary>
    private sealed class Steps {
        public ISequenceItem? Previous;
    }

    /// <summary>
    /// One step, the way N.I.N.A.'s sequential strategy runs one: the triggers of every container above it get their
    /// look before and after, so a meridian flip, dither or autofocus trigger on the loop fires between our exposures
    /// as it would between the user's own.
    /// </summary>
    private static async Task RunItemAsync(ISequenceItem item, Steps steps, IProgress<ApplicationStatus> progress, CancellationToken ct) {
        var previous = steps.Previous;
        steps.Previous = item;
        ct.ThrowIfCancellationRequested();
        await OnUiThreadAsync(() => { item.ResetProgress(); return 0; });

        for (var c = item.Parent; c != null; c = c.Parent) {
            if (c is ITriggerable t) {
                await t.RunTriggers(previous!, item, progress, ct);
            }
        }

        await item.Run(progress, ct);

        for (var c = item.Parent; c != null; c = c.Parent) {
            if (c is ITriggerable t) {
                await t.RunTriggersAfter(previous!, item, progress, ct);
            }
        }

        ct.ThrowIfCancellationRequested();

        if (item.Status == SequenceEntityStatus.FAILED) {
            throw new InvalidOperationException($"N.I.N.A. could not run {item.Name}");
        }
    }

    /// <summary>The task asked to dither every <paramref name="every"/> frames: the nearest Dither trigger above follows, and is restored by the returned action.</summary>
    private Action? OverrideDither(int every) {
        for (ISequenceContainer? c = this; c != null; c = c.Parent) {
            if (c is ITriggerable t && t.GetTriggersSnapshot().OfType<DitherAfterExposures>().FirstOrDefault() is { } dither) {
                var was = dither.AfterExposures;
                dither.AfterExposures = Math.Max(1, every);
                return () => dither.AfterExposures = was;
            }
        }

        return null;
    }

    /// <summary>The task's program, deserialised with N.I.N.A.'s own converter, as steps that run under this target; whole sequences cannot run inside a running sequence.</summary>
    private List<ISequenceItem> LoadProgramItems(ISequencerFactory factory, ProgramRef program) {
        if (string.IsNullOrWhiteSpace(program.Body)) {
            throw new InvalidOperationException($"program {program.Id} arrived without its body");
        }

        var format = NinaSequencerHost.FormatOf(program.Body);

        if (format == NinaSequencerHost.SequenceFormat) {
            throw new NotSupportedException("a whole-sequence program (nina.sequence) cannot run inside a running sequence; let the agent run tasks, or use a template");
        }

        var container = new SequenceJsonConverter(factory).Deserialize(program.Body) ?? throw new InvalidOperationException($"program {program.Id} did not deserialise into a sequence container");
        var unknown = NinaSequencerHost.UnknownItems(container);

        if (unknown.Count > 0) {
            Logger.Warning($"[ObsServices] program {program.Id}: {unknown.Count} item(s) this N.I.N.A. cannot run ({string.Join(", ", unknown.Distinct())}); they are skipped");
        }

        var items = container.GetItemsSnapshot().Where(i => i.Status != SequenceEntityStatus.DISABLED).ToList();

        foreach (var item in items) {
            container.Remove(item);
            item.AttachNewParent(observation); // under this target, beside our own steps, without joining the tree
        }

        return items;
    }

    private static void Report(IProgress<ApplicationStatus> progress, string status) => progress?.Report(new ApplicationStatus { Source = "Telescope Control", Status = status });

    private static Task<T> OnUiThreadAsync<T>(Func<T> action) {
        var dispatcher = Application.Current?.Dispatcher;

        if (dispatcher == null || dispatcher.CheckAccess()) {
            return Task.FromResult(action());
        }

        return dispatcher.InvokeAsync(action).Task;
    }
}
