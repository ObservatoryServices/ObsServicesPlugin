using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Profile.Interfaces;
using ObsServices.Core.Devices;

namespace ObsServicesPlugin.Nina;

/// <summary>
/// The N.I.N.A. dome as the site's enclosure (v10). A roll-off roof driver presents itself as a dome with a shutter in
/// ASCOM, so the same device stands for a roof, a clamshell or a dome: the shutter is the state, and a dome that turns
/// also reports its azimuth, whether it is slewing, following the telescope, parked or at home.
/// </summary>
public sealed class NinaRoof : IRoofDevice {
    private readonly IDomeMediator dome;
    private readonly IProfileService? profiles;

    public NinaRoof(IDomeMediator dome, IProfileService? profiles = null) {
        this.dome = dome;
        this.profiles = profiles;
    }

    public EndpointInfo? Endpoint => NinaEndpoint.Of(dome.GetInfo(), () => dome.GetDevice() as IDevice, profiles?.ActiveProfile?.DomeSettings?.Id);

    public bool Connected => dome.GetInfo()?.Connected == true;

    public RoofReading Read() {
        var info = dome.GetInfo();

        if (info == null || !info.Connected) {
            return RoofReading.Unknown;
        }

        var activity = info.ShutterStatus switch {
            ShutterState.ShutterOpen => RoofActivity.Open,
            ShutterState.ShutterOpening => RoofActivity.Opening,
            ShutterState.ShutterClosed => RoofActivity.Closed,
            ShutterState.ShutterClosing => RoofActivity.Closing,
            ShutterState.ShutterError => RoofActivity.Error,
            _ => RoofActivity.Unknown,
        };
        return new RoofReading(
            activity,
            double.IsNaN(info.Azimuth) ? null : info.Azimuth,
            info.Slewing,
            info.DriverFollowing || dome.IsFollowingScope,
            info.AtPark,
            info.AtHome,
            info.CanSetShutter,
            info.CanSetAzimuth,
            info.DriverCanFollow || info.CanSetAzimuth); // N.I.N.A. follows for a dome whose driver cannot, by slewing it itself
    }

    public async Task OpenAsync(CancellationToken cancellationToken) {
        if (!await dome.OpenShutter(cancellationToken)) {
            throw new InvalidOperationException("N.I.N.A. could not open the shutter");
        }
    }

    public async Task CloseAsync(CancellationToken cancellationToken) {
        if (!await dome.CloseShutter(cancellationToken)) {
            throw new InvalidOperationException("N.I.N.A. could not close the shutter");
        }
    }

    public async Task SlewToAzimuthAsync(double degrees, CancellationToken cancellationToken) {
        if (dome.IsFollowingScope) {
            await dome.DisableFollowing(cancellationToken);
        }

        if (!await dome.SlewToAzimuth(degrees, cancellationToken)) {
            throw new InvalidOperationException($"N.I.N.A. could not turn the dome to {degrees:0.#}°");
        }
    }

    public async Task SetFollowingAsync(bool on, CancellationToken cancellationToken) {
        if (!await (on ? dome.EnableFollowing(cancellationToken) : dome.DisableFollowing(cancellationToken))) {
            throw new InvalidOperationException(on ? "N.I.N.A. could not start the dome following" : "N.I.N.A. could not stop the dome following");
        }
    }
}
