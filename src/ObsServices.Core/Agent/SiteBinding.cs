using ObsServices.Core.Protocol;

namespace ObsServices.Core.Agent;

/// <summary>
/// Which parts of the site the host's devices are, as the site has bound them (protocol v12). The agent says what it
/// reaches (one endpoint a device, keyed by role and the driver's id) and reports each device's values under its
/// endpoint's key; a person binds parts to endpoints on the service, and the manifest says the bindings back. A device
/// with a key and no entity is reported and not driven: no set names it, no task uses it.
/// </summary>
public sealed class SiteBinding {
    // ---- what this agent reports under (null: the host has no such device) -------------------------

    public string? MountKey { get; init; }

    public string? CameraKey { get; init; }

    public string? FilterWheelKey { get; init; }

    public string? FocuserKey { get; init; }

    public string? RoofKey { get; init; }

    public string? SequencerKey { get; init; }

    public string? PowerKey { get; init; }

    // ---- the parts they are bound to (null: bound to nothing) -------------------------------------

    /// <summary>The instrument whose mount is bound to this agent's mount: the one whose tasks it takes.</summary>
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

    /// <summary>What the site calls the wheel's slots, in the driver's order; empty: the driver's names stand.</summary>
    public IReadOnlyList<string> FilterSlots { get; init; } = Array.Empty<string>();

    public string? FocuserEntity { get; init; }

    /// <summary>The enclosure this agent's roof or dome driver is bound to.</summary>
    public string? RoofEntity { get; init; }

    /// <summary>The property that is the enclosure's bearing, when it turns (a dome); null for a roof.</summary>
    public string? RoofAzimuthProperty { get; init; }

    /// <summary>The site's <c>sequencer</c> part this agent's sequencer is bound to.</summary>
    public string? SequencerEntity { get; init; }

    /// <summary>The power switch part this agent's switch is bound to, with its outlets as the site has them wired.</summary>
    public string? PowerEntity { get; init; }

    public IReadOnlyList<OutletInfo> Outlets { get; init; } = Array.Empty<OutletInfo>();

    public static readonly SiteBinding Empty = new();

    /// <summary>The entities this agent drives, for a person to read: role → the part's name.</summary>
    public IEnumerable<string> BoundEntities => new[] { MountEntity, CameraEntity, FilterWheelEntity, FocuserEntity, RoofEntity, SequencerEntity, PowerEntity }.Where(e => e != null)!;

    /// <summary>
    /// The binding of the agent <paramref name="agent"/> (its key from <c>welcome</c>) whose endpoints are keyed
    /// <paramref name="keys"/> by role, read off the manifest's <c>bindings</c>.
    /// </summary>
    public static SiteBinding FromManifest(Manifest manifest, string agent, IReadOnlyDictionary<string, string> keys) {
        string? Key(string role) => keys.TryGetValue(role, out var k) ? k : null;
        BindingInfo? Bound(string role) => Key(role) is { } k ? manifest.BoundTo(agent, k) : null;

        var mountEntity = Bound(Endpoint.Mount)?.Entity;
        var mount = mountEntity == null ? null : manifest.Entity(mountEntity);
        var instrument = mountEntity == null ? null : manifest.Instruments.FirstOrDefault(i => i.Mount == mountEntity);
        var joints = mount?.Joints() ?? Array.Empty<string>();
        var ha = joints.FirstOrDefault(j => j is "ra" or "ha");
        var az = joints.FirstOrDefault(j => j is "azimuth" or "az");
        var alt = joints.FirstOrDefault(j => j is "elevation" or "alt");
        var altAz = ha == null && az != null && alt != null;
        var wheel = Bound(Endpoint.FilterWheel);
        var roof = Bound(Endpoint.Enclosure)?.Entity;
        var power = Bound(Endpoint.PowerSwitch)?.Entity;

        return new SiteBinding {
            MountKey = Key(Endpoint.Mount),
            CameraKey = Key(Endpoint.Camera),
            FilterWheelKey = Key(Endpoint.FilterWheel),
            FocuserKey = Key(Endpoint.Focuser),
            RoofKey = Key(Endpoint.Enclosure),
            SequencerKey = Key(Endpoint.Sequencer),
            PowerKey = Key(Endpoint.PowerSwitch),
            InstrumentId = instrument?.Id,
            MountEntity = mountEntity,
            IsAltAz = altAz,
            IsGermanEquatorial = !altAz && mount?.Property(Channels.MountPierSide) != null,
            HaJoint = altAz ? az! : ha ?? "ra",
            DecJoint = altAz ? alt! : joints.FirstOrDefault(j => j == "dec") ?? "dec",
            CameraEntity = Bound(Endpoint.Camera)?.Entity,
            FilterWheelEntity = wheel?.Entity,
            FilterSlots = wheel?.Slots ?? (IReadOnlyList<string>)Array.Empty<string>(),
            FocuserEntity = Bound(Endpoint.Focuser)?.Entity,
            RoofEntity = roof,
            RoofAzimuthProperty = roof == null ? null : manifest.Enclosure(roof)?.Azimuth,
            SequencerEntity = Bound(Endpoint.Sequencer)?.Entity,
            PowerEntity = power,
            Outlets = power == null ? Array.Empty<OutletInfo>() : manifest.PowerSwitch(power)?.Outlets ?? (IReadOnlyList<OutletInfo>)Array.Empty<OutletInfo>(),
        };
    }
}
