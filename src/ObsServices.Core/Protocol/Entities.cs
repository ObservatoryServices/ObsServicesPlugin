using System.Text.Json.Serialization;

namespace ObsServices.Core.Protocol;

// Enums serialize as snake_case strings through the naming policy registered in ProtocolJson.Options.
public enum PropertyKind {
    Number,
    Text,
    Bool,
}

public enum EntityKind {
    /// <summary>The site as a whole (sidereal time, site-wide readings).</summary>
    Site,
    /// <summary>The agent process (its clock, time scale).</summary>
    Agent,
    /// <summary>An instance of a library component in the site's assembly.</summary>
    Component,
    /// <summary>Something the agent drives that is not modelled in the assembly.</summary>
    Device,
    /// <summary>An observation task.</summary>
    Task,
}

/// <summary>A property an entity publishes.</summary>
public sealed class PropertyInfo {
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("type")]
    public PropertyKind Kind { get; set; } = PropertyKind.Number;

    public string? Unit { get; set; }

    public string? Description { get; set; }

    /// <summary>Allowed values of a text property (informational).</summary>
    public List<string> Values { get; set; } = new();

    /// <summary>The assembly joint this property drives (component entities).</summary>
    public string? Joint { get; set; }

    /// <summary>
    /// The service may ask the agent to set it (<c>set</c> command). The library decides; an agent's
    /// annotation (hello or an <c>entities</c> message) overrides it when stated. Null = not stated.
    /// </summary>
    public bool? Writable { get; set; }

    [JsonIgnore]
    public bool IsWritable => Writable == true;

    public PropertyInfo AsWritable() {
        Writable = true;
        return this;
    }

    public static PropertyInfo Number(string name, string? unit = null, string? description = null) =>
        new() { Name = name, Kind = PropertyKind.Number, Unit = string.IsNullOrEmpty(unit) ? null : unit, Description = description };

    public static PropertyInfo Text(string name, IEnumerable<string>? values = null, string? description = null) =>
        new() { Name = name, Kind = PropertyKind.Text, Values = values?.ToList() ?? new List<string>(), Description = description };
}

/// <summary>
/// Something with identity and state. <see cref="Id"/> is a UUID minted per site; <see cref="Name"/>
/// is the label every surface shows instead of it.
/// </summary>
public sealed class Entity {
    public string Id { get; set; } = string.Empty;

    public EntityKind Kind { get; set; } = EntityKind.Component;

    public string Name { get; set; } = string.Empty;

    /// <summary>Component definition id (kind <c>component</c>).</summary>
    public string? Component { get; set; }

    /// <summary>Assembly instance name (kind <c>component</c>).</summary>
    public string? Instance { get; set; }

    /// <summary>Entity this one is mated under in the assembly, when any.</summary>
    public string? Parent { get; set; }

    public List<PropertyInfo> Properties { get; set; } = new();

    public PropertyInfo? Property(string name) => Properties.FirstOrDefault(p => p.Name == name);

    /// <summary>Names of the joint properties: the axes an agent is expected to publish.</summary>
    public IReadOnlyList<string> Joints() => Properties.Where(p => p.Joint != null).Select(p => p.Name).ToList();
}

/// <summary>A schedulable telescope chain: a mount entity (whose id is the instrument's id) and what hangs under it.</summary>
public sealed class InstrumentInfo {
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>Mount entity (same as <see cref="Id"/>).</summary>
    public string Mount { get; set; } = string.Empty;

    /// <summary>Objective entity of the primary optical train.</summary>
    public string? Optics { get; set; }

    /// <summary>Sensor entity at the end of the primary imaging train.</summary>
    public string? Camera { get; set; }
}

/// <summary>One joint that opens an enclosure: where it stands closed and where open (degrees or millimetres, the joint's own unit).</summary>
public sealed class OpeningInfo {
    public string Joint { get; set; } = string.Empty;

    public double Closed { get; set; }

    public double Open { get; set; }
}

/// <summary>
/// An enclosure of the site (v10): what stands between its telescopes and the sky, a roll-off roof, a clamshell or a
/// dome. An agent binds its roof or dome driver to <see cref="Entity"/> and reports its <c>state</c> and, for one that
/// turns, its bearing under the property <see cref="Azimuth"/> names with whether it is turning, following, parked or
/// at home. An agent reports the state and never the joints that open it: the service poses the twin from
/// <see cref="Opening"/>.
/// </summary>
public sealed class EnclosureInfo {
    public string Entity { get; set; } = string.Empty;

    public List<OpeningInfo> Opening { get; set; } = new();

    /// <summary>The property that is its bearing (compass sense, 0 north, 90 east), when it turns.</summary>
    public string? Azimuth { get; set; }
}

/// <summary>One outlet of a power switch (v11), as the site has it wired.</summary>
public sealed class OutletInfo {
    /// <summary>Its number on the switch, from 1.</summary>
    public int Outlet { get; set; }

    /// <summary>The switch's property that is this outlet (<c>outlet_3</c>): reported <c>on</c> or <c>off</c>, set to switch it, set <c>cycle</c> for off, a wait and on again.</summary>
    public string Property { get; set; } = string.Empty;

    /// <summary>What the site calls it, when it has said.</summary>
    public string? Name { get; set; }

    /// <summary>The entities it feeds, when the site has said.</summary>
    public List<string> Feeds { get; set; } = new();

    /// <summary>Off would cut the way back (it feeds the agent's own computer, or the network): it may be cycled and is never switched off from afar. An agent refuses <c>off</c> for it too.</summary>
    public bool Critical { get; set; }
}

/// <summary>A power switch of the site (v11): a part with outlets, whatever it is.</summary>
public sealed class PowerInfo {
    public string Entity { get; set; } = string.Empty;

    public List<OutletInfo> Outlets { get; set; } = new();
}

/// <summary>How an endpoint is told from every other (v12), strongest first.</summary>
public enum IdentityBy {
    /// <summary>The device's own serial number: the same on any port of any computer.</summary>
    Serial,
    /// <summary>Where it is on the network (a MAC, a host and port, an Alpaca unique id).</summary>
    Network,
    /// <summary>Which USB port it is plugged into: good until a cable moves.</summary>
    Usb,
    /// <summary>What the driver calls it (an ASCOM ProgID): changes with a reinstall.</summary>
    Driver,
    /// <summary>Its place in something else (outlet 3 of a switch).</summary>
    Position,
}

public sealed record Identity(IdentityBy By, string Value);

/// <summary>
/// One controllable or readable thing an agent's software reaches (v12), as it found it. The agent lists every one,
/// bound or not; the site keeps which part each is bound to and says it back in <see cref="Manifest.Bindings"/>.
/// Values are reported under <see cref="Key"/> where an entity id stands in a state message.
/// </summary>
public sealed class Endpoint {
    /// <summary>The agent's own stable name for it, unique among its endpoints. Never an identity by itself.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>One of <see cref="Roles"/>.</summary>
    public string Role { get; set; } = string.Empty;

    /// <summary>What the driver calls it, for a person to read.</summary>
    public string Label { get; set; } = string.Empty;

    /// <summary>Every identifying fact the agent could read.</summary>
    public List<Identity> Identity { get; set; } = new();

    /// <summary>What its positions are called by the driver, in order: a wheel's filters, a switch's outlets.</summary>
    public List<string> Slots { get; set; } = new();

    /// <summary>Facts that help tell it from its siblings and match it to a part: <c>sensor_w</c>, <c>sensor_h</c>, <c>pixel_um</c>, <c>outlets</c>, <c>model</c>.</summary>
    public Dictionary<string, Value> Facts { get; set; } = new();

    /// <summary>Whether it answers now. One that was seen and is gone may still be listed, absent.</summary>
    public bool Present { get; set; } = true;

    public const string Mount = "mount";
    public const string Camera = "camera";
    public const string Focuser = "focuser";
    public const string FilterWheel = "filter_wheel";
    public const string Rotator = "rotator";
    public const string Enclosure = "enclosure";
    public const string PowerSwitch = "power_switch";
    public const string Sequencer = "sequencer";
    public const string Weather = "weather";
    public const string Safety = "safety";
    public const string Guider = "guider";

    public static readonly string[] Roles = { Mount, Camera, Focuser, FilterWheel, Rotator, Enclosure, PowerSwitch, Sequencer, Weather, Safety, Guider };

    /// <summary>The capability an agent lists in <c>hello</c> when it reports endpoints.</summary>
    public const string Capability = "endpoints";

    // the service's limits (telescope_protocol::endpoints): a list that breaks one is not taken at all
    public const int MaxKey = 200;
    public const int MaxLabel = 120;
    public const int MaxSlots = 32;
    public const int MaxSlotName = 60;
}

/// <summary>One binding, as the manifest says it (v12): this part is driven through this endpoint of this agent.</summary>
public sealed class BindingInfo {
    public string Entity { get; set; } = string.Empty;

    /// <summary>Which agent of the site (its key: the agent token it connects with).</summary>
    public string Agent { get; set; } = string.Empty;

    public string Endpoint { get; set; } = string.Empty;

    /// <summary>
    /// What the site calls the endpoint's slots, in the endpoint's own order (a wheel's filters): the agent uses these
    /// names in everything it says of the part. Empty: the driver's names stand.
    /// </summary>
    public List<string> Slots { get; set; } = new();
}

/// <summary>What a site is made of, as the agent needs to see it. Arrives in <c>welcome</c>.</summary>
public sealed class Manifest {
    /// <summary>The site's power switches (v11) with what each outlet feeds.</summary>
    public List<PowerInfo> Power { get; set; } = new();

    /// <summary>Which part is driven through which endpoint of which agent (v12), as the site has it.</summary>
    public List<BindingInfo> Bindings { get; set; } = new();

    /// <summary>The power switch an entity is, when it is one.</summary>
    public PowerInfo? PowerSwitch(string entity) => Power.FirstOrDefault(p => p.Entity == entity);

    /// <summary>The part an endpoint of the agent <paramref name="agent"/> is bound to.</summary>
    public BindingInfo? BoundTo(string agent, string endpoint) => Bindings.FirstOrDefault(b => b.Agent == agent && b.Endpoint == endpoint);

    public List<Entity> Entities { get; set; } = new();

    public List<InstrumentInfo> Instruments { get; set; } = new();

    /// <summary>The site's enclosures (v10); a site under open sky, or an older server, lists none.</summary>
    public List<EnclosureInfo> Enclosures { get; set; } = new();

    /// <summary>The enclosure an entity is, when it is one.</summary>
    public EnclosureInfo? Enclosure(string entity) => Enclosures.FirstOrDefault(e => e.Entity == entity);

    public Entity? Entity(string id) => Entities.FirstOrDefault(e => e.Id == id);

    public IEnumerable<Entity> OfKind(EntityKind kind) => Entities.Where(e => e.Kind == kind);

    /// <summary>The component entity for an assembly instance name.</summary>
    public Entity? Instance(string name) => Entities.FirstOrDefault(e => e.Kind == EntityKind.Component && e.Instance == name);

    /// <summary>Component entities mated (directly or further down) under <paramref name="id"/>.</summary>
    public List<Entity> Under(string id) {
        var result = new List<Entity>();

        foreach (var e in Entities) {
            var current = e.Parent;
            var hops = 0;

            while (current != null && hops < 32) {
                if (current == id) {
                    result.Add(e);
                    break;
                }

                current = Entity(current)?.Parent;
                hops++;
            }
        }

        return result;
    }

    /// <summary>By id, by the instrument's name, or by the mount's assembly instance name.</summary>
    public InstrumentInfo? Instrument(string key) {
        foreach (var i in Instruments) {
            if (i.Id == key || i.Name == key) {
                return i;
            }

            if (Entity(i.Mount)?.Instance == key) {
                return i;
            }
        }

        return null;
    }
}
