using System.ComponentModel.Composition;
using System.Runtime.Serialization;
using System.Windows;
using Newtonsoft.Json;
using NINA.Astrometry;
using NINA.Core.Enum;
using NINA.Core.Model;
using NINA.Core.Utility;
using NINA.Profile.Interfaces;
using NINA.Sequencer.Container;
using NINA.Sequencer.Interfaces;
using NINA.Sequencer.Interfaces.Mediator;
using NINA.Sequencer.SequenceItem;
using NINA.Sequencer.SequenceItem.FilterWheel;
using NINA.Sequencer.SequenceItem.Imaging;
using NINA.Sequencer.SequenceItem.Telescope;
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
/// the loop's conditions (sun altitude, safety, time) end the night with the user's own shutdown steps. Needs the
/// plugin's "Tasks run by" set to the sequence; telemetry, the queue, frames and uploads stay with the agent.
/// </summary>
[ExportMetadata("Name", "Run next observation")]
[ExportMetadata("Description", "Takes the next task the observatory service queued for this site and runs it with N.I.N.A.'s own instructions (slew, filter, exposures). Returns after one task, or after waiting a while for none, so the loop around it decides when the night ends.")]
[ExportMetadata("Icon", "ObservatorySVG")]
[ExportMetadata("Category", "Telescope Control")]
[Export(typeof(ISequenceItem))]
[Export(typeof(ISequenceContainer))]
[JsonObject(MemberSerialization.OptIn)]
public class RunNextObservation : SequentialContainer, IImmutableContainer, IValidatable {
    private readonly IProfileService profiles;
    private readonly ISequenceMediator sequencer;
    private int waitSeconds = 60;

    [ImportingConstructor]
    public RunNextObservation(IProfileService profiles, ISequenceMediator sequencer) {
        this.profiles = profiles;
        this.sequencer = sequencer;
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

    /// <summary>Set after a run: what the last run did, for the sequencer UI.</summary>
    public string LastOutcome { get; private set; } = string.Empty;

    [OnDeserializing]
    public void OnDeserializing(StreamingContext context) {
        Items.Clear();
        Conditions.Clear();
        Triggers.Clear();
    }

    public override object Clone() => new RunNextObservation(profiles, sequencer) {
        Icon = Icon,
        Name = Name,
        Category = Category,
        Description = Description,
        WaitSeconds = WaitSeconds,
    };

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
            issues.Add("set \"Tasks run by\" to the sequence in the Telescope Control plugin options, or the agent runs tasks itself");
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
            var why = plugin == null ? "the Telescope Control plugin is not loaded" : agent == null ? "the Telescope Control plugin is not connected" : "the plugin's \"Tasks run by\" is not set to the sequence";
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
                LastOutcome = $"no task within {WaitSeconds}s";
                RaisePropertyChanged(nameof(LastOutcome));
                return;
            }

            if (!await agent.BeginClaimedAsync(handle)) {
                LastOutcome = $"{handle.Task.Name}: skipped";
                RaisePropertyChanged(nameof(LastOutcome));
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
            LastOutcome = $"{handle.Task.Name}: {status.AsString()} ({message})";
            RaisePropertyChanged(nameof(LastOutcome));
            Logger.Info($"[ObsServices] Run next observation: {LastOutcome}");

            if (error is OperationCanceledException && token.IsCancellationRequested) {
                throw error; // the sequence was stopped: let N.I.N.A. see it
            }
        } finally {
            agent.ExternalRunnerActive = false;
        }
    }

    private async Task RunTaskAsync(NinaSiteAgent agent, Plugin plugin, TaskHandle handle, IProgress<ApplicationStatus> progress, CancellationToken token) {
        var plan = agent.PlanTask(handle);

        if (plan.NothingLeft) {
            await handle.EventAsync($"{plan.TaskName}: the service holds every frame already");
            await handle.FramesAsync(plan.TotalFrames, plan.TotalFrames);
            return;
        }

        if (!NinaSequencerHost.TryGetFactory(sequencer, out var factory, out var reason)) {
            throw new InvalidOperationException(reason ?? "the sequencer factory is not available");
        }

        var settings = profiles.ActiveProfile.AstrometrySettings;
        var filters = profiles.ActiveProfile.FilterWheelSettings.FilterWheelFilters?.ToList() ?? new();
        var taken = plan.FramesHeld;
        var totalSeconds = Math.Max(plan.Exposures.Sum(e => e.Seconds), double.Epsilon);
        var doneSeconds = 0.0;
        string? currentFilter = null;

        // the target container: N.I.N.A.'s own, so Take Exposure finds its target and the enclosing triggers see a target
        var dso = await OnUiThreadAsync(() => {
            var container = factory!.GetContainer<DeepSkyObjectContainer>();
            container.Name = plan.TaskName;
            container.Target = new InputTarget(Angle.ByDegree(settings.Latitude), Angle.ByDegree(settings.Longitude), settings.Horizon) { TargetName = plan.TargetName };
            container.Target.InputCoordinates.Coordinates = new Coordinates(Angle.ByDegree(plan.RaJ2000Deg), Angle.ByDegree(plan.DecJ2000Deg), Epoch.J2000);

            if (plan.NeedsSlew) {
                // inherits the container's coordinates
                container.Add(factory.GetItem<SlewScopeToRaDec>());
            } else {
                container.Add(new SlotMarker("already on target", _ => handle.ProgressAsync(0.0, $"already on {plan.TargetName}, not slewing")));
            }

            if (plan.FramesHeld > 0) {
                container.Add(new SlotMarker("frames held", _ => handle.EventAsync($"{plan.TaskName}: the service holds {plan.FramesHeld} of {plan.TotalFrames} frames; taking the rest")));
            }

            foreach (var exposure in plan.Exposures) {
                if (exposure.Filter != null && !string.Equals(exposure.Filter, currentFilter, StringComparison.OrdinalIgnoreCase)) {
                    var info = filters.FirstOrDefault(f => string.Equals(f.Name, exposure.Filter, StringComparison.OrdinalIgnoreCase));

                    if (info != null) {
                        var sw = factory.GetItem<SwitchFilter>();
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
                    return handle.ProgressAsync(doneSeconds / totalSeconds, $"exposing {slot.Filter ?? "current filter"} {slot.Seconds:0.#}s ({slot.Index + 1}/{plan.TotalFrames})");
                }));
                var te = factory.GetItem<TakeExposure>();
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

            Items.Add(container);
            container.AttachNewParent(this);
            return container;
        });

        // the task's cancel from the service stops the N.I.N.A. instructions too
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, handle.Cancelled);

        try {
            await dso.Run(progress, linked.Token);
        } finally {
            await OnUiThreadAsync(() => { Items.Remove(dso); return 0; });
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
