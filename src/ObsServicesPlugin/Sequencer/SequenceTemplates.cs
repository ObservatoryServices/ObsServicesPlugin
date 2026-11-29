using System.IO;
using NINA.Profile.Interfaces;
using NINA.Sequencer.Container;
using NINA.Sequencer.Interfaces.Mediator;
using NINA.Sequencer.Trigger.Autofocus;
using NINA.Sequencer.Trigger.Guider;
using NINA.Sequencer.Trigger.MeridianFlip;
using ObsServicesPlugin.Nina;

namespace ObsServicesPlugin.Sequencer;

/// <summary>
/// The sequence most sites want, as a template the user can drop between their own start and end steps: a loop
/// that holds <see cref="RunNextObservation"/> (slots seeded) under the usual triggers (meridian flip, dither after
/// exposures, autofocus after filter and temperature change), looping while connected to the service. Written to
/// N.I.N.A.'s user template folder, where its template panel picks it up.
/// </summary>
public static class SequenceTemplates {
    public const string ObserveTemplateName = "Telescope Control observe";
    public const string TemplateFileExtension = ".template.json";

    public static string ObserveTemplatePath(IProfileService profiles) =>
        Path.Combine(profiles.ActiveProfile.SequenceSettings.SequencerTemplatesFolder, ObserveTemplateName + TemplateFileExtension);

    /// <summary>Build the template and write it; returns where. Needs the advanced sequencer to be up.</summary>
    public static async Task<string> InstallObserveTemplateAsync(IProfileService profiles, ISequenceMediator sequencer, CancellationToken ct) {
        if (!NinaSequencerHost.TryGetFactory(sequencer, out var factory, out var reason)) {
            throw new InvalidOperationException(reason ?? "the advanced sequencer is not available yet");
        }

        var loop = factory!.GetContainer<SequentialContainer>();
        loop.Name = ObserveTemplateName;
        loop.Add(factory.GetCondition<ServiceConnectedCondition>());
        TryAdd(loop, () => factory.GetTrigger<MeridianFlipTrigger>());
        TryAdd(loop, () => factory.GetTrigger<DitherAfterExposures>());
        TryAdd(loop, () => factory.GetTrigger<AutofocusAfterFilterChange>());
        TryAdd(loop, () => factory.GetTrigger<AutofocusAfterTemperatureChangeTrigger>());
        var block = factory.GetItem<RunNextObservation>();
        block.EnsureSeeded();
        loop.Add(block);

        var path = ObserveTemplatePath(profiles);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await sequencer.SaveContainer(loop, path, ct);
        return path;
    }

    private static void TryAdd(SequentialContainer container, Func<NINA.Sequencer.Trigger.ISequenceTrigger> make) {
        try {
            container.Add(make());
        } catch (Exception e) {
            NINA.Core.Utility.Logger.Warning($"[ObsServices] template: a trigger could not be added: {e.Message}");
        }
    }
}
