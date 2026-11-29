using System.ComponentModel.Composition;
using System.Runtime.Serialization;
using System.Windows;
using Newtonsoft.Json;
using NINA.Astrometry;
using NINA.Core.Enum;
using NINA.Core.Model;
using NINA.Core.Utility;
using NINA.Profile.Interfaces;
using NINA.Sequencer;
using NINA.Sequencer.Container;
using NINA.Sequencer.Interfaces;
using NINA.Sequencer.Interfaces.Mediator;
using NINA.Sequencer.SequenceItem;
using NINA.Sequencer.SequenceItem.FilterWheel;
using NINA.Sequencer.SequenceItem.Imaging;
using NINA.Sequencer.SequenceItem.Telescope;
using NINA.Sequencer.Serialization;
using NINA.Sequencer.Validations;
using ObsServices.Core.Agent;
using ObsServices.Core.Protocol;
using ObsServicesPlugin.Nina;

namespace ObsServicesPlugin.Sequencer;

/// <summary>
/// The Advanced Sequencer instruction that runs the observatory service's tasks with N.I.N.A.'s own instructions.
/// Place it in a loop: each run claims the next task the agent has queued (or waits <see cref="WaitSeconds"/> for one
/// and returns with nothing done), builds a target container with a slew, filter changes and one Take Exposure per
/// slot, runs it as a child of this instruction so the enclosing sequence's triggers (meridian flip, autofocus,
/// dither, centering) apply, and reports progress and the outcome on the task entity. Returning after one task lets
/// the loop's conditions (sun altitude, safety, time) end the night with the user's own shutdown steps.
/// <para>
/// Three slots take the user's own instructions: <see cref="BeforeTarget"/> runs after the slew and before the
/// exposures (centering, autofocus, guiding), <see cref="AfterTarget"/> after the last exposure, <see cref="WhenIdle"/>
/// when the wait ended with no task. A task that carries a <c>nina.template</c> program runs the template's items
/// after the Before target slot; a <c>nina.target</c> program is run as the task's own container.
/// </para>
/// Needs the plugin's "Tasks run by" set to the sequence; telemetry, the queue, frames and uploads stay with the agent.
/// </summary>
[ExportMetadata("Name", "Run next observation")]
[ExportMetadata("Description", "Takes the next task the observatory service queued for this site and runs it with N.I.N.A.'s own instructions (slew, filter, exposures). Returns after one task, or after waiting a while for none, so the loop around it decides when the night ends. Drop your own steps into Before target, After target and When idle.")]
[ExportMetadata("Icon", "ObservatorySVG")]
[ExportMetadata("Category", "Telescope Control")]
[Export(typeof(ISequenceItem))]
[Export(typeof(ISequenceContainer))]
[JsonObject(MemberSerialization.OptIn)]
public class RunNextObservation : SequentialContainer, IImmutableContainer, IValidatable {
    public const string BeforeTargetName = "Before target";
    public const string AfterTargetName = "After target";
    public const string WhenIdleName = "When idle";

    private readonly IProfileService profiles;
    private readonly ISequenceMediator sequencer;
    private int waitSeconds = 60;
    private SequentialContainer beforeTarget;
    private SequentialContainer afterTarget;
    private SequentialContainer whenIdle;

    [ImportingConstructor]
    public RunNextObservation(IProfileService profiles, ISequenceMediator sequencer) {
        this.profiles = profiles;
        this.sequencer = sequencer;
        beforeTarget = Slot(BeforeTargetName);
        afterTarget = Slot(AfterTargetName);
        whenIdle = Slot(WhenIdleName);
        ShowSlots();
    }

    private static SequentialContainer Slot(string name) => new() { Name = name, Icon = SlotIcon(), IsExpanded = false };

    /// <summary>N.I.N.A.'s own icon for a plain container, when the application resources are there (not in tests).</summary>
    private static System.Windows.Media.GeometryGroup? SlotIcon() {
        try {
            return Application.Current?.TryFindResource("SequentialSVG") as System.Windows.Media.GeometryGroup;
        } catch (Exception) {
            return null;
        }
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

    // The slots are saved once, as the container's own Items (the base class serialises those); on load they are
    // recognised again by position. Saving them a second time as properties produced two of each on every reload.

    /// <summary>The user's steps after the slew and before the exposures: centering, autofocus, start guiding. Run as copies inside the task's own container, so they see its target.</summary>
    public SequentialContainer BeforeTarget => beforeTarget;

    /// <summary>The user's steps after the last exposure.</summary>
    public SequentialContainer AfterTarget => afterTarget;

    /// <summary>The user's steps when the wait ended with no task: park and warm after a long idle, or nothing.</summary>
    public SequentialContainer WhenIdle => whenIdle;

    /// <summary>Set after a run: what the last run did, for the sequencer UI.</summary>
    public string LastOutcome { get; private set; } = string.Empty;

    [OnDeserializing]
    public void OnDeserializing(StreamingContext context) {
        Items.Clear();
        Conditions.Clear();
        Triggers.Clear();
    }

    [OnDeserialized]
    public void OnDeserialized(StreamingContext context) {
        // the saved Items are the three slots in order (anything else is a leftover and is dropped)
        var saved = Items.OfType<SequentialContainer>().Take(3).ToList();
        Items.Clear();
        beforeTarget = saved.Count > 0 ? saved[0] : Slot(BeforeTargetName);
        afterTarget = saved.Count > 1 ? saved[1] : Slot(AfterTargetName);
        whenIdle = saved.Count > 2 ? saved[2] : Slot(WhenIdleName);
        ShowSlots();
    }

    /// <summary>The slots are the instruction's visible children, in a fixed order with fixed names; the per-task container joins them while it runs.</summary>
    private void ShowSlots() {
        foreach (var (slot, name) in new[] { (beforeTarget, BeforeTargetName), (afterTarget, AfterTargetName), (whenIdle, WhenIdleName) }) {
            slot.Name = name;
            slot.Icon ??= SlotIcon();

            if (!Items.Contains(slot)) {
                Add(slot);
            }
        }
    }

    public override object Clone() {
        var clone = new RunNextObservation(profiles, sequencer) {
            Icon = Icon,
            Name = Name,
            Category = Category,
            Description = Description,
            WaitSeconds = WaitSeconds,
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
                await RunSlotInPlaceAsync(whenIdle, progress, token);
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

    /// <summary>A slot with no target context (When idle): run its own items where they are, reset first so it runs every time.</summary>
    private async Task RunSlotInPlaceAsync(SequentialContainer slot, IProgress<ApplicationStatus> progress, CancellationToken token) {
        if (slot.GetItemsSnapshot().Count == 0) {
            return;
        }

        await OnUiThreadAsync(() => { slot.ResetProgress(); return 0; });
        await slot.Run(progress, token);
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

        var settings = profiles.ActiveProfile.AstrometrySettings;
        var filters = profiles.ActiveProfile.FilterWheelSettings.FilterWheelFilters?.ToList() ?? new();
        ISequenceContainer? programContainer = null;

        if (program != null) {
            programContainer = await OnUiThreadAsync(() => LoadProgram(factory!, program));
        }

        var taken = plan.FramesHeld;
        var totalSeconds = Math.Max(plan.Exposures.Sum(e => e.Seconds), double.Epsilon);
        var doneSeconds = 0.0;
        string? currentFilter = null;

        // the target container: N.I.N.A.'s own (or the task's nina.target program), so Take Exposure and the user's
        // steps find the target and the enclosing triggers see one
        var dso = await OnUiThreadAsync(() => {
            IDeepSkyObjectContainer container;

            if (programContainer is IDeepSkyObjectContainer targetProgram) {
                container = targetProgram;
                container.Name = plan.TaskName;
            } else {
                container = factory!.GetContainer<DeepSkyObjectContainer>();
                container.Name = plan.TaskName;
            }

            container.Target ??= new InputTarget(Angle.ByDegree(settings.Latitude), Angle.ByDegree(settings.Longitude), settings.Horizon);
            container.Target.TargetName = plan.TargetName;
            container.Target.InputCoordinates.Coordinates = new Coordinates(Angle.ByDegree(plan.RaJ2000Deg), Angle.ByDegree(plan.DecJ2000Deg), Epoch.J2000);

            if (programContainer is IDeepSkyObjectContainer) {
                // the program's own instructions take the frames: slots are numbered as the frames come
                plugin.Slots.MarkCounting(plan.TaskId, plan.FramesHeld, plan.Attempt);
                var own = container.GetItemsSnapshot().ToList();

                foreach (var item in own) {
                    container.Remove(item);
                }

                CopyInto(container, beforeTarget);

                foreach (var item in own) {
                    container.Add(item);
                }

                CopyInto(container, afterTarget);
                return container;
            }

            if (plan.NeedsSlew) {
                container.Add(factory!.GetItem<SlewScopeToRaDec>()); // inherits the container's coordinates
            } else {
                container.Add(new SlotMarker("already on target", _ => handle.ProgressAsync(0.0, $"already on {plan.TargetName}, not slewing")));
            }

            if (plan.FramesHeld > 0) {
                container.Add(new SlotMarker("frames held", _ => handle.EventAsync($"{plan.TaskName}: the service holds {plan.FramesHeld} of {plan.TotalFrames} frames; taking the rest")));
            }

            CopyInto(container, beforeTarget);

            if (programContainer != null) {
                // a nina.template: the organisation's steps, after the user's own
                foreach (var item in programContainer.GetItemsSnapshot().ToList()) {
                    programContainer.Remove(item);
                    container.Add(item);
                }
            }

            foreach (var exposure in plan.Exposures) {
                if (exposure.Filter != null && !string.Equals(exposure.Filter, currentFilter, StringComparison.OrdinalIgnoreCase)) {
                    var info = filters.FirstOrDefault(f => string.Equals(f.Name, exposure.Filter, StringComparison.OrdinalIgnoreCase));

                    if (info != null) {
                        var sw = factory!.GetItem<SwitchFilter>();
                        sw.Filter = info;
                        container.Add(sw);
                        currentFilter = exposure.Filter;
                    } else {
                        var missing = exposure.Filter;
                        container.Add(new SlotMarker("filter missing", _ => handle.EventAsync($"filter {missing} is not in the wheel; exposing through the current filter", Level.Warn)));
                        currentFilter = null;
                    }
                }

                var slot = exposure;
                container.Add(new SlotMarker($"slot {slot.Index}", _ => {
                    plugin.Slots.Mark(plan.TaskId, slot.Index, plan.Attempt);
                    (plugin.Devices.Camera as NinaCamera)?.ExpectExposure(slot.Seconds); // so the camera telemetry shows the length and countdown
                    return handle.ProgressAsync(doneSeconds / totalSeconds, $"exposing {slot.Filter ?? "current filter"} {slot.Seconds:0.#}s ({slot.Index + 1}/{plan.TotalFrames})");
                }));
                var te = factory!.GetItem<TakeExposure>();
                te.ExposureTime = slot.Seconds;
                te.ImageType = "LIGHT";
                te.ExposureCount = slot.Index;
                container.Add(te);
                container.Add(new SlotMarker($"slot {slot.Index} done", async _ => {
                    doneSeconds += slot.Seconds;
                    taken++;
                    await handle.FramesAsync(taken, plan.TotalFrames);
                    await handle.ProgressAsync(doneSeconds / totalSeconds, $"{taken}/{plan.TotalFrames} exposures");
                }));
            }

            CopyInto(container, afterTarget);
            return container;
        });

        await OnUiThreadAsync(() => {
            Add(dso);
            return 0;
        });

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

        try {
            await dso.Run(progress, ninaCts.Token);
        } finally {
            await OnUiThreadAsync(() => { Remove(dso); return 0; });
        }

        if (handle.IsCancelled) {
            throw new OperationCanceledException(handle.Cancelled);
        }

        token.ThrowIfCancellationRequested();

        var failed = dso.GetItemsSnapshot().FirstOrDefault(i => i.Status == SequenceEntityStatus.FAILED) ?? (dso.Status == SequenceEntityStatus.FAILED ? dso : null);

        if (failed != null) {
            throw new InvalidOperationException($"N.I.N.A. could not run {failed.Name}");
        }
    }

    /// <summary>The task's program, deserialised with N.I.N.A.'s own converter; whole sequences cannot run inside a running sequence.</summary>
    private static ISequenceContainer LoadProgram(ISequencerFactory factory, ProgramRef program) {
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

        return container;
    }

    /// <summary>Copies of a slot's items into the task's container, so they run with its target and show their progress there while the user's own stay as written.</summary>
    private static void CopyInto(ISequenceContainer container, SequentialContainer slot) {
        foreach (var item in slot.GetItemsSnapshot()) {
            if (item.Status == SequenceEntityStatus.DISABLED) {
                continue;
            }

            container.Add((ISequenceItem)item.Clone());
        }
    }

    private static void Report(IProgress<ApplicationStatus> progress, string status) => progress?.Report(new ApplicationStatus { Source = "Telescope Control", Status = status });

    private static Task<T> OnUiThreadAsync<T>(Func<T> action) {
        var dispatcher = Application.Current?.Dispatcher;

        if (dispatcher == null || dispatcher.CheckAccess()) {
            return Task.FromResult(action());
        }

        return dispatcher.InvokeAsync(action).Task;
    }

    /// <summary>A step of our own between N.I.N.A.'s instructions: marks the slot the next exposure fills, or reports progress. Never saved with a sequence (the parent clears its items on load).</summary>
    private sealed class SlotMarker : SequenceItem {
        private readonly Func<CancellationToken, Task> action;

        public SlotMarker(string name, Func<CancellationToken, Task> action) {
            this.action = action;
            Name = name;
        }

        public override object Clone() => new SlotMarker(Name, action);

        public override Task Execute(IProgress<ApplicationStatus> progress, CancellationToken token) => action(token);

        public override TimeSpan GetEstimatedDuration() => TimeSpan.Zero;
    }
}
