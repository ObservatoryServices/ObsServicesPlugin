using NINA.Core.Model;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Profile.Interfaces;
using ObsServices.Core.Devices;

namespace ObsServicesPlugin.Nina;

/// <summary>
/// N.I.N.A.'s switch hub as a power switch (protocol v11). The outlets are the hub's writable switches that are on or
/// off (0 to 1 in steps of 1), in the hub's order: outlet 1 of the site's part is the first of them. Dimmers and
/// gauges (a dew heater's power, a voltage) are not outlets and are left out.
/// </summary>
public sealed class NinaSwitch : IPowerSwitchDevice {
    private readonly ISwitchMediator hub;
    private readonly IProfileService profiles;

    public NinaSwitch(ISwitchMediator hub, IProfileService profiles) {
        this.hub = hub;
        this.profiles = profiles;
    }

    public EndpointInfo? Endpoint => NinaEndpoint.Of(hub.GetInfo(), () => hub.GetDevice() as IDevice, profiles.ActiveProfile?.SwitchSettings?.Id);

    public bool Connected => hub.GetInfo()?.Connected == true;

    /// <summary>A switch that is an outlet: writable, and either off or on.</summary>
    public static bool IsOutlet(IWritableSwitch s) => s.Minimum == 0 && s.Maximum == 1 && (s.StepSize == 1 || s.StepSize == 0);

    /// <summary>The outlets with their place among the hub's writable switches, which is how N.I.N.A. addresses them.</summary>
    private List<(short Index, IWritableSwitch Switch)> Relays() {
        var info = hub.GetInfo();

        if (info is not { Connected: true } || info.WritableSwitches == null) {
            return new();
        }

        return info.WritableSwitches.Select((s, i) => ((short)i, s)).Where(x => x.s != null && IsOutlet(x.s)).ToList();
    }

    public IReadOnlyList<OutletReading> Outlets => Relays().Select((r, i) => new OutletReading(string.IsNullOrWhiteSpace(r.Switch.Name) ? $"Switch {i + 1}" : r.Switch.Name, r.Switch.Value >= 0.5)).ToList();

    public async Task SwitchAsync(int outlet, bool on, CancellationToken cancellationToken) {
        var relays = Relays();

        if (outlet < 1 || outlet > relays.Count) {
            throw new InvalidOperationException($"the switch hub has {relays.Count} outlet(s); there is no outlet {outlet}");
        }

        await hub.SetSwitchValue(relays[outlet - 1].Index, on ? 1 : 0, new Progress<ApplicationStatus>(), cancellationToken);
    }
}
