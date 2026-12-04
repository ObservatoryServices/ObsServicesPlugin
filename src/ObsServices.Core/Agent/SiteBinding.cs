using ObsServices.Core.Protocol;

namespace ObsServices.Core.Agent;

/// <summary>
/// Which manifest entities the host's devices stand for. Derived from the manifest: the chosen
/// instrument's mount and camera, the filter wheel and focuser mated under that mount, and the site's first
/// enclosure (by role from the manifest's <c>enclosures</c>, v10; a component with a <c>roof…</c> joint on an older
/// server). Everything is optional; unbound devices are simply not published.
/// </summary>
public sealed class SiteBinding {
    public string? InstrumentId { get; init; }

    public string? MountEntity { get; init; }

    /// <summary>Joint names the mount publishes: hour angle and declination for an equatorial mount.</summary>
    public string HaJoint { get; init; } = "ra";

    public string DecJoint { get; init; } = "dec";

    public bool IsAltAz { get; init; }

    /// <summary>The mount declares <c>pier_side</c>: its joints are axis angles that flip through the pole.</summary>
    public bool IsGermanEquatorial { get; init; }

    public string? CameraEntity { get; init; }

    public string? FilterWheelEntity { get; init; }

    public string? FocuserEntity { get; init; }

    /// <summary>The enclosure this agent's roof or dome driver stands for.</summary>
    public string? RoofEntity { get; init; }

    /// <summary>The property that is the enclosure's bearing, when it turns (a dome); null for a roof.</summary>
    public string? RoofAzimuthProperty { get; init; }

    /// <summary>The site's <c>sequencer</c> component instance this agent publishes itself to, when the assembly has one.</summary>
    public string? SequencerEntity { get; init; }

    public static readonly SiteBinding Empty = new();

    /// <summary>
    /// Bind to the instrument named by <paramref name="instrumentKey"/> (id, name or mount instance
    /// name), or the site's first instrument when null.
    /// </summary>
    public static SiteBinding FromManifest(Manifest manifest, string? instrumentKey = null, string? sequencerKey = null) {
        var instrument = instrumentKey == null ? manifest.Instruments.FirstOrDefault() : manifest.Instrument(instrumentKey);
        var sequencers = manifest.OfKind(EntityKind.Component).Where(e => e.Component == Channels.SequencerComponent).ToList();
        var sequencer = sequencerKey == null ? sequencers.FirstOrDefault() : sequencers.FirstOrDefault(e => e.Id == sequencerKey || e.Instance == sequencerKey || e.Name == sequencerKey);
        var (roofEntity, roofAzimuth) = Enclosure(manifest);

        if (instrument == null) {
            return new SiteBinding { RoofEntity = roofEntity, RoofAzimuthProperty = roofAzimuth, SequencerEntity = sequencer?.Id };
        }

        var mount = manifest.Entity(instrument.Mount);
        var joints = mount?.Joints() ?? Array.Empty<string>();
        var ha = joints.FirstOrDefault(j => j is "ra" or "ha");
        var az = joints.FirstOrDefault(j => j is "azimuth" or "az");
        var alt = joints.FirstOrDefault(j => j is "elevation" or "alt");
        var altAz = ha == null && az != null && alt != null;
        var below = manifest.Under(instrument.Mount);

        return new SiteBinding {
            InstrumentId = instrument.Id,
            MountEntity = instrument.Mount,
            IsAltAz = altAz,
            IsGermanEquatorial = !altAz && mount?.Property(Channels.MountPierSide) != null,
            HaJoint = altAz ? az! : ha ?? "ra",
            DecJoint = altAz ? alt! : joints.FirstOrDefault(j => j == "dec") ?? "dec",
            CameraEntity = instrument.Camera,
            FilterWheelEntity = below.FirstOrDefault(e => e.Property(Channels.Filter) != null)?.Id,
            FocuserEntity = below.FirstOrDefault(e => e.Joints().Contains(Channels.Focus))?.Id,
            RoofEntity = roofEntity,
            RoofAzimuthProperty = roofAzimuth,
            SequencerEntity = sequencer?.Id,
        };
    }

    /// <summary>The site's first enclosure by role; on a server before v10, the first component with a <c>roof…</c> joint.</summary>
    private static (string? Entity, string? Azimuth) Enclosure(Manifest manifest) {
        if (manifest.Enclosures.FirstOrDefault() is { } declared) {
            return (declared.Entity, declared.Azimuth);
        }

        var legacy = manifest.OfKind(EntityKind.Component).FirstOrDefault(e => e.Joints().Any(j => j.StartsWith("roof", StringComparison.Ordinal)));
        return (legacy?.Id, null);
    }
}
