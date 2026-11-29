using System.ComponentModel.Composition;
using Newtonsoft.Json;
using NINA.Core.Enum;
using NINA.Core.Model;
using NINA.Sequencer.Conditions;
using NINA.Sequencer.Container;
using NINA.Sequencer.SequenceItem;
using NINA.Sequencer.Trigger;
using NINA.Sequencer.Validations;

namespace ObsServicesPlugin.Sequencer;

/// <summary>
/// A container that runs its steps only when the task being run by <see cref="RunNextObservation"/> has a parameter
/// with the given name and, when one is given, value. Parameters are the task's free <c>parameters</c> plus its typed
/// knobs under fixed names: <c>guide</c> (<c>yes</c>/<c>no</c>), <c>dither_every</c>, <c>rotation_deg</c>, <c>task</c>,
/// <c>target</c>, <c>program</c>. Names and values compare case-insensitively. Outside a task it never runs.
/// </summary>
[ExportMetadata("Name", "If task parameter")]
[ExportMetadata("Description", "Runs its steps only when the observation task being run has the named parameter (and value, when one is given). Put it in Before target or After target to branch on what the request asks for: guide, dither_every, rotation_deg, or any free parameter.")]
[ExportMetadata("Icon", "ObservatorySVG")]
[ExportMetadata("Category", "Telescope Control")]
[Export(typeof(ISequenceItem))]
[Export(typeof(ISequenceContainer))]
[JsonObject(MemberSerialization.OptIn)]
public class IfTaskParameter : SequentialContainer, IValidatable {
    private string key = "guide";
    private string value = "yes";
    private bool invert;

    [ImportingConstructor]
    public IfTaskParameter() {
    }

    /// <summary>The parameter's name.</summary>
    [JsonProperty]
    public string Key {
        get => key;
        set {
            key = (value ?? string.Empty).Trim();
            RaisePropertyChanged();
        }
    }

    /// <summary>The value it must have; empty = any value, the parameter only has to be there.</summary>
    [JsonProperty]
    public string Value {
        get => value;
        set {
            this.value = (value ?? string.Empty).Trim();
            RaisePropertyChanged();
        }
    }

    /// <summary>Run the steps when the parameter does <em>not</em> match instead.</summary>
    [JsonProperty]
    public bool Invert {
        get => invert;
        set {
            invert = value;
            RaisePropertyChanged();
        }
    }

    /// <summary>Whether the steps would run for the task running now.</summary>
    public bool Matches() {
        var context = RunNextObservation.Active;

        if (context == null || Key.Length == 0) {
            return false;
        }

        var present = context.Parameters.TryGetValue(Key, out var have);
        var match = Value.Length == 0 ? present : present && string.Equals(have, Value, StringComparison.OrdinalIgnoreCase);
        return Invert ? !match : match;
    }

    public override async Task Execute(IProgress<ApplicationStatus> progress, CancellationToken token) {
        if (!Matches()) {
            foreach (var item in GetItemsSnapshot()) {
                if (item.Status != SequenceEntityStatus.DISABLED) {
                    item.Status = SequenceEntityStatus.SKIPPED;
                }
            }

            return;
        }

        await base.Execute(progress, token);
    }

    public override object Clone() {
        var clone = new IfTaskParameter {
            Icon = Icon,
            Name = Name,
            Category = Category,
            Description = Description,
            Key = Key,
            Value = Value,
            Invert = Invert,
        };

        foreach (var item in GetItemsSnapshot()) {
            clone.Add((ISequenceItem)item.Clone());
        }

        foreach (var condition in GetConditionsSnapshot()) {
            clone.Add((ISequenceCondition)condition.Clone());
        }

        foreach (var trigger in GetTriggersSnapshot()) {
            clone.Add((ISequenceTrigger)trigger.Clone());
        }

        return clone;
    }

    public IList<string> Issues { get; private set; } = new List<string>();

    public bool Validate() {
        var issues = new List<string>();

        if (Key.Length == 0) {
            issues.Add("name the task parameter to test");
        }

        Issues = issues;
        RaisePropertyChanged(nameof(Issues));
        return issues.Count == 0;
    }
}
