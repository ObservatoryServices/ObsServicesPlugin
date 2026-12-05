using NINA.Equipment.Equipment;
using NINA.Equipment.Interfaces;
using ObsServices.Core.Devices;
using ObsServices.Core.Protocol;

namespace ObsServicesPlugin.Nina;

/// <summary>
/// A N.I.N.A. device as an endpoint (protocol v12). N.I.N.A. holds one device of each kind, the one chosen in the
/// equipment tab, so each kind is one endpoint: its id is N.I.N.A.'s device id (an ASCOM ProgID, an Alpaca unique id,
/// a vendor SDK's name for the device), which makes another driver chosen later another endpoint. A device that is
/// chosen and not connected is listed as absent, so its binding stays in view.
/// <para>
/// What identifies it is mostly weak: N.I.N.A. gives a plugin the driver's id, and nothing of the serial number or the
/// USB port. An Alpaca device's unique id is a network identity, which is strong.
/// </para>
/// </summary>
public static class NinaEndpoint {
    /// <summary>N.I.N.A.'s id for "no device chosen".</summary>
    public const string NoDevice = "No_Device";

    public static bool IsNone(string? id) => string.IsNullOrWhiteSpace(id) || id == NoDevice;

    /// <param name="info">The mediator's device info.</param>
    /// <param name="device">The connected device itself, for its category; may throw or be null.</param>
    /// <param name="chosenId">The profile's chosen device of this kind, for one that is not connected.</param>
    public static EndpointInfo? Of(DeviceInfo? info, Func<IDevice?> device, string? chosenId, IReadOnlyDictionary<string, Value>? facts = null) {
        if (info is not { Connected: true }) {
            return IsNone(chosenId) ? null : EndpointInfo.ByDriver(chosenId!, chosenId!, present: false);
        }

        var id = IsNone(info.DeviceId) ? chosenId : info.DeviceId;

        if (IsNone(id)) {
            return null;
        }

        string? category = null;

        try {
            category = device()?.Category;
        } catch (Exception) {
            // the category only strengthens the identity
        }

        return Describe(id!, info.DisplayName, info.Name, category, facts);
    }

    /// <summary>The endpoint of a connected device: the label a person reads, the model as a fact, and a network identity for an Alpaca device.</summary>
    public static EndpointInfo Describe(string id, string? displayName, string? name, string? category, IReadOnlyDictionary<string, Value>? facts = null) {
        var label = !string.IsNullOrWhiteSpace(displayName) ? displayName! : !string.IsNullOrWhiteSpace(name) ? name! : id;
        var identity = new List<Identity>();

        if (category != null && category.Contains("Alpaca", StringComparison.OrdinalIgnoreCase)) {
            identity.Add(new Identity(IdentityBy.Network, id));
        }

        identity.Add(new Identity(IdentityBy.Driver, id));
        var all = new Dictionary<string, Value>();

        if (!string.IsNullOrWhiteSpace(name)) {
            all["model"] = name!.Length > 120 ? name[..120] : name;
        }

        foreach (var (k, v) in facts ?? new Dictionary<string, Value>()) {
            all[k] = v;
        }

        return new EndpointInfo(id, label, identity) { Facts = all };
    }
}
