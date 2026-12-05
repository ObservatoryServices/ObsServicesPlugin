using NINA.Equipment.Interfaces.Mediator;
using NINA.Profile.Interfaces;
using ObsServices.Core.Devices;

namespace ObsServicesPlugin.Nina;

public sealed class NinaFocuser : IFocuserDevice {
    private readonly IFocuserMediator focuser;
    private readonly IProfileService? profiles;

    public NinaFocuser(IFocuserMediator focuser, IProfileService? profiles = null) {
        this.focuser = focuser;
        this.profiles = profiles;
    }

    public EndpointInfo? Endpoint => NinaEndpoint.Of(focuser.GetInfo(), () => focuser.GetDevice() as NINA.Equipment.Interfaces.IDevice, profiles?.ActiveProfile?.FocuserSettings?.Id);

    public bool Connected => focuser.GetInfo()?.Connected == true;

    public int? Position => focuser.GetInfo() is { Connected: true } info ? info.Position : null;

    public async Task MoveAsync(int position, CancellationToken cancellationToken) {
        await focuser.MoveFocuser(position, cancellationToken);
    }
}
