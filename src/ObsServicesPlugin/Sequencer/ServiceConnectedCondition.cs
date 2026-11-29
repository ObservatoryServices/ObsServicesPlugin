using System.ComponentModel.Composition;
using Newtonsoft.Json;
using NINA.Sequencer.Conditions;
using NINA.Sequencer.SequenceItem;

namespace ObsServicesPlugin.Sequencer;

/// <summary>
/// Loops while the plugin is connected to the observatory service and, when <see cref="IdleMinutes"/> is set, while a
/// task ran within that long. Meant on the container that holds <see cref="RunNextObservation"/>: the loop ends when
/// the service is gone or has had nothing for a while, and the sequence's end steps take over.
/// </summary>
[ExportMetadata("Name", "While connected to the service")]
[ExportMetadata("Description", "Loop while the Telescope Control plugin is connected to the service and, optionally, while it ran a task within the last so many minutes.")]
[ExportMetadata("Icon", "ObservatorySVG")]
[ExportMetadata("Category", "Telescope Control")]
[Export(typeof(ISequenceCondition))]
[JsonObject(MemberSerialization.OptIn)]
public class ServiceConnectedCondition : SequenceCondition {
    private int idleMinutes;
    private DateTime? since;

    [ImportingConstructor]
    public ServiceConnectedCondition() {
    }

    /// <summary>End the loop after this many minutes without a task; 0 = never for that reason.</summary>
    [JsonProperty]
    public int IdleMinutes {
        get => idleMinutes;
        set {
            idleMinutes = Math.Max(0, value);
            RaisePropertyChanged();
        }
    }

    public string StatusText {
        get {
            var plugin = Plugin.Current;

            if (plugin == null || !plugin.IsConnected) {
                return "not connected";
            }

            var idle = IdleSince();
            return idle == null ? "connected" : $"connected, idle {(DateTime.UtcNow - idle.Value).TotalMinutes:0} min";
        }
    }

    public override void SequenceBlockInitialize() {
        since = DateTime.UtcNow;
        base.SequenceBlockInitialize();
    }

    private DateTime? IdleSince() {
        if (RunNextObservation.Active != null) {
            return null;
        }

        var last = RunNextObservation.LastTaskAt;
        return last == null ? since : since == null ? last : last > since ? last : since;
    }

    public override bool Check(ISequenceItem previousItem, ISequenceItem nextItem) {
        RaisePropertyChanged(nameof(StatusText));
        var plugin = Plugin.Current;

        if (plugin == null || !plugin.IsConnected) {
            return false;
        }

        if (IdleMinutes > 0 && IdleSince() is { } idle && (DateTime.UtcNow - idle).TotalMinutes >= IdleMinutes) {
            return false;
        }

        return true;
    }

    public override object Clone() => new ServiceConnectedCondition { Icon = Icon, Name = Name, Category = Category, Description = Description, IdleMinutes = IdleMinutes };

    public override string ToString() => $"Condition: {nameof(ServiceConnectedCondition)}, IdleMinutes: {IdleMinutes}";
}
