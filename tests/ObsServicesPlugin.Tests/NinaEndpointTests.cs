using Moq;
using NINA.Equipment.Equipment;
using NINA.Equipment.Interfaces;
using NUnit.Framework;
using ObsServices.Core.Protocol;
using ObsServicesPlugin.Nina;

namespace ObsServicesPlugin.Tests {

    /// <summary>N.I.N.A.'s devices as endpoints (protocol v12) and its switch hub's outlets (v11).</summary>
    public class NinaEndpointTests {
        [Test]
        public void AConnectedDeviceIsItsDriverIdWithTheNameAPersonReads() {
            var e = NinaEndpoint.Describe("ASCOM.Simulator.Telescope", "Telescope Simulator", "Simulator", "ASCOM");
            Assert.That((e.Id, e.Label, e.Present), Is.EqualTo(("ASCOM.Simulator.Telescope", "Telescope Simulator", true)));
            Assert.That(e.Identity, Is.EqualTo(new[] { new Identity(IdentityBy.Driver, "ASCOM.Simulator.Telescope") }), "a driver's id is all N.I.N.A. gives: a weak identity");
            Assert.That(e.Facts["model"], Is.EqualTo((Value)"Simulator"));

            var bare = NinaEndpoint.Describe("ZWO ASI2600MM", null, " ", null);
            Assert.That((bare.Label, bare.Facts.ContainsKey("model")), Is.EqualTo(("ZWO ASI2600MM", false)), "no name: the id is the label");
        }

        [Test]
        public void AnAlpacaDevicesUniqueIdIsANetworkIdentity() {
            var e = NinaEndpoint.Describe("a1b2c3", "Pegasus UPB", "UPB", "ASCOM Alpaca", new Dictionary<string, Value> { ["outlets"] = 4 });
            Assert.That(e.Identity, Is.EqualTo(new[] { new Identity(IdentityBy.Network, "a1b2c3"), new Identity(IdentityBy.Driver, "a1b2c3") }));
            Assert.That(e.Facts["outlets"], Is.EqualTo((Value)4), "the caller's facts are kept beside the model");
        }

        [Test]
        public void AChosenDeviceThatIsNotConnectedIsListedAsAbsentAndNoDeviceIsNotListed() {
            var off = NinaEndpoint.Of(new DeviceInfo { Connected = false }, () => null, "ASCOM.Some.Focuser");
            Assert.That((off!.Id, off.Present), Is.EqualTo(("ASCOM.Some.Focuser", false)), "its binding stays in view");
            Assert.That(NinaEndpoint.Of(null, () => null, NinaEndpoint.NoDevice), Is.Null);
            Assert.That(NinaEndpoint.Of(new DeviceInfo { Connected = false }, () => null, ""), Is.Null);

            // connected: the device's own id, and a device that throws for its category is still an endpoint
            var on = NinaEndpoint.Of(new DeviceInfo { Connected = true, DeviceId = "ASCOM.Some.Focuser", Name = "Some", DisplayName = "Some focuser" }, () => throw new InvalidOperationException("gone"), "other");
            Assert.That((on!.Id, on.Label, on.Present, on.Identity.Count), Is.EqualTo(("ASCOM.Some.Focuser", "Some focuser", true, 1)));
        }

        [Test]
        public void AnOutletIsAWritableSwitchThatIsOffOrOn() {
            static IWritableSwitch Switch(double min, double max, double step) {
                var s = new Mock<IWritableSwitch>();
                s.SetupGet(x => x.Minimum).Returns(min);
                s.SetupGet(x => x.Maximum).Returns(max);
                s.SetupGet(x => x.StepSize).Returns(step);
                return s.Object;
            }

            Assert.That(NinaSwitch.IsOutlet(Switch(0, 1, 1)), Is.True, "a relay");
            Assert.That(NinaSwitch.IsOutlet(Switch(0, 1, 0)), Is.True, "a driver that gives no step");
            Assert.That(NinaSwitch.IsOutlet(Switch(0, 100, 1)), Is.False, "a dew heater's power is a dimmer");
            Assert.That(NinaSwitch.IsOutlet(Switch(0, 1, 0.1)), Is.False, "a fraction is not on or off");
        }
    }
}
