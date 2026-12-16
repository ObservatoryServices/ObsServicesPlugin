using System.IO;
using Moq;
using NINA.Astrometry;
using NINA.Equipment.Equipment.MyTelescope;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Profile;
using NINA.Profile.Interfaces;
using NUnit.Framework;
using ObsServices.Core.Devices;
using ObsServices.Core.Pilot;
using ObsServicesPlugin.Nina;

namespace ObsServicesPlugin.Tests {

    /// <summary>Windows-only (the N.I.N.A. assemblies need the desktop runtime), but compiles everywhere.</summary>
    public class PluginTests {
        private Mock<IProfileService> profiles = null!;
        private PluginSettings pluginSettings = null!;

        [SetUp]
        public void SetUp() {
            pluginSettings = new PluginSettings();
            var profile = new Mock<IProfile>();
            profile.SetupGet(p => p.PluginSettings).Returns(pluginSettings);
            profiles = new Mock<IProfileService>();
            profiles.SetupGet(p => p.ActiveProfile).Returns(profile.Object);
        }

        private Plugin Create() => new Plugin(profiles.Object, new DeviceSet());

        [Test]
        public void ManifestHasValidIdentityAndHostBaseline() {
            var plugin = Create();

            Assert.That(Guid.TryParse(plugin.Identifier, out _), Is.True);
            Assert.That(plugin.Name, Is.Not.Empty);
            Assert.That(plugin.MinimumApplicationVersion.ToString(), Is.EqualTo("3.3.0.1060"));
        }

        [Test]
        public void OptionsTemplateKeyMatchesThePluginTitle() {
            // N.I.N.A. looks the page up as "<Name>_Options" in the application resources.
            var xaml = File.ReadAllText(Path.Combine(FindSourceRoot(), "src", "ObsServicesPlugin", "Options.xaml"));

            Assert.That(xaml, Does.Contain($"x:Key=\"{Create().Name}_Options\""), "rename the DataTemplate key when the Title in Plugin.props changes");
        }

        [Test]
        public void SettingsRoundTripThroughTheProfile() {
            var plugin = Create();

            plugin.ServiceUrl = " http://localhost:7421/ ";
            plugin.SiteId = "oakland";
            plugin.AgentToken = "tca_secret";
            plugin.AutoConnect = true;
            plugin.StateIntervalSeconds = 0.5;

            var again = Create();
            Assert.That(again.ServiceUrl, Is.EqualTo("http://localhost:7421/"));
            Assert.That(again.SiteId, Is.EqualTo("oakland"));
            Assert.That(again.AgentToken, Is.EqualTo("tca_secret"));
            Assert.That(again.AutoConnect, Is.True);
            Assert.That(again.StateIntervalSeconds, Is.EqualTo(0.5));
            Assert.That(again.Settings.IsComplete, Is.True);
        }

        [Test]
        public void TelemetryOnlyIsTheDefaultAndPersists() {
            var plugin = Create();
            Assert.That(plugin.TelemetryOnly, Is.True, "a fresh install never accepts remote control");
            Assert.That(plugin.ModeDescription, Does.StartWith("Telemetry only"));

            plugin.TelemetryOnly = false;

            Assert.That(Create().TelemetryOnly, Is.False);
            Assert.That(plugin.ModeDescription, Does.StartWith("Full control"));
        }

        [Test]
        public async Task ConnectWithoutConfigurationReportsInsteadOfStarting() {
            var plugin = Create();

            await plugin.ConnectAsync();

            Assert.That(plugin.IsConnected, Is.False);
            Assert.That(plugin.Status, Is.EqualTo("Not configured"));
        }

        [Test]
        public async Task InitializeHonoursAutoConnectAndTeardownStops() {
            var plugin = Create();
            plugin.ServiceUrl = "http://127.0.0.1:1";   // nothing listens: the agent retries in the background
            plugin.SiteId = "site";
            plugin.AgentToken = "tca_x";
            plugin.AutoConnect = true;

            await plugin.Initialize();
            Assert.That(plugin.IsConnected, Is.True);
            Assert.That(plugin.Status, Does.StartWith("Connecting"));

            await plugin.Teardown();
            Assert.That(plugin.IsConnected, Is.False);
            Assert.That(plugin.Status, Is.EqualTo("Disconnected"));
        }

        private static string FindSourceRoot() {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);

            while (dir != null && !(File.Exists(Path.Combine(dir.FullName, "ObsServicesPlugin.slnx")) || File.Exists(Path.Combine(dir.FullName, "ObsServicesPlugin.sln")))) {
                dir = dir.Parent;
            }

            return dir?.FullName ?? throw new DirectoryNotFoundException("repository root");
        }
    }

    public class NinaMountTests {
        [Test]
        public void ReadsHoursAsDegreesAndDerivesTheMode() {
            var mediator = new Mock<ITelescopeMediator>();
            mediator.Setup(m => m.GetInfo()).Returns(new TelescopeInfo {
                Connected = true,
                TrackingEnabled = true,
                SiderealTime = 6.0,
                RightAscension = 5.5,
                Declination = -5.4,
                Altitude = 40.0,
                Azimuth = 170.0,
                Coordinates = new Coordinates(Angle.ByHours(5.5), Angle.ByDegree(-5.4), Epoch.J2000),
                SideOfPier = NINA.Core.Enum.PierSide.pierWest,
            });
            var mount = new NinaMount(mediator.Object);

            var r = mount.Read();

            Assert.That(r.PierSide, Is.EqualTo(PierSide.West));

            Assert.That(r.Connected, Is.True);
            Assert.That(r.State, Is.EqualTo(MountState.Tracking));
            Assert.That(r.SiderealTimeDeg, Is.EqualTo(90.0));
            // a mount that works in J2000: of date is N.I.N.A.'s JNOW of what it reports
            var jnow = new Coordinates(Angle.ByHours(5.5), Angle.ByDegree(-5.4), Epoch.J2000).Transform(Epoch.JNOW);
            Assert.That(r.RightAscensionDeg, Is.EqualTo(jnow.RADegrees).Within(1e-6));
            Assert.That(r.DeclinationDeg, Is.EqualTo(jnow.Dec).Within(1e-6));
            Assert.That(r.RightAscensionDeg, Is.Not.EqualTo(82.5).Within(0.05), "precessed since J2000");
            Assert.That(r.RightAscensionJ2000Deg, Is.EqualTo(82.5).Within(1e-9));
            Assert.That(r.AltitudeDeg, Is.EqualTo(40.0));
        }

        [Test]
        public void AMountThatWorksOfDateReadsAsItReports() {
            var mediator = new Mock<ITelescopeMediator>();
            mediator.Setup(m => m.GetInfo()).Returns(new TelescopeInfo {
                Connected = true,
                TrackingEnabled = false,
                SiderealTime = 6.0,
                RightAscension = 5.5,
                Declination = -5.4,
                Coordinates = new Coordinates(Angle.ByHours(5.5), Angle.ByDegree(-5.4), Epoch.JNOW),
            });

            var r = new NinaMount(mediator.Object).Read();

            Assert.That(r.State, Is.EqualTo(MountState.Stopped));
            Assert.That((r.RightAscensionDeg, r.DeclinationDeg), Is.EqualTo(((double?)82.5, (double?)-5.4)));
        }

        [Test]
        public void DrivesAreWhatTheDriverCanDo() {
            var mediator = new Mock<ITelescopeMediator>();
            var info = new TelescopeInfo { Connected = true, TrackingModes = new List<NINA.Equipment.Interfaces.TrackingMode> { NINA.Equipment.Interfaces.TrackingMode.Sidereal, NINA.Equipment.Interfaces.TrackingMode.Lunar, NINA.Equipment.Interfaces.TrackingMode.Stopped } };
            mediator.Setup(m => m.GetInfo()).Returns(() => info);
            // as N.I.N.A. answers: SetTrackingEnabled with the tracking afterwards, SetTrackingMode with whether it took
            mediator.Setup(m => m.SetTrackingEnabled(It.IsAny<bool>())).Returns<bool>(on => info.TrackingEnabled = on);
            mediator.Setup(m => m.SetTrackingMode(It.IsAny<NINA.Equipment.Interfaces.TrackingMode>())).Callback(() => info.TrackingEnabled = true).Returns(true);
            mediator.Setup(m => m.SlewToCoordinatesAsync(It.IsAny<Coordinates>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var mount = new NinaMount(mediator.Object);

            Assert.That(mount.Drives, Is.EqualTo(new[] { MountDrive.Sidereal, MountDrive.Lunar }), "N.I.N.A. lists stopped for every mount; this driver cannot turn tracking off");
            info.CanSetTrackingEnabled = true;
            Assert.That(mount.Drives, Is.EqualTo(new[] { MountDrive.Sidereal, MountDrive.Lunar, MountDrive.Stopped }));

            // rates: only a driver that takes both axes' (N.I.N.A.'s Custom, which its own panel never shows)
            info.CanSetRightAscensionRate = true;
            Assert.That(mount.CanSetRates, Is.False);
            info.CanSetDeclinationRate = true;
            Assert.That(mount.CanSetRates, Is.True);
            // (the driver's own word is logged once, whatever it leaves out)
            Assert.That(mount.Read().Connected, Is.True);
            Assert.That(mount.Read().Connected, Is.True);

            mount.SetDriveAsync(MountDrive.Stopped, default).Wait();
            mediator.Verify(m => m.SetTrackingEnabled(false));
            mount.SetDriveAsync(MountDrive.Lunar, default).Wait();
            mediator.Verify(m => m.SetTrackingMode(NINA.Equipment.Interfaces.TrackingMode.Lunar));

            // a fixed target after a lunar-rate one is tracked at the stars' rate again
            mount.SlewAsync(100, 20, default).Wait();
            mediator.Verify(m => m.SetTrackingMode(NINA.Equipment.Interfaces.TrackingMode.Sidereal), Times.Once());

            // a slew of date goes to N.I.N.A. as JNOW, untouched
            mount.SlewOfDateAsync(120, -6, default).Wait();
            mediator.Verify(m => m.SlewToCoordinatesAsync(It.Is<Coordinates>(c => c.Epoch == Epoch.JNOW && Math.Abs(c.RADegrees - 120) < 1e-9 && Math.Abs(c.Dec + 6) < 1e-9), It.IsAny<CancellationToken>()));
        }

        [Test]
        public void StoppingWaitsForNinaToSayItHasAndFailsOnlyWhenTheMountStillTracks() {
            var mediator = new Mock<ITelescopeMediator>();
            var info = new TelescopeInfo { Connected = true, TrackingEnabled = true, CanSetTrackingEnabled = true };
            mediator.Setup(m => m.GetInfo()).Returns(() => info);
            // the driver stops at once (N.I.N.A. answers false: not tracking); its snapshot says so a poll later
            mediator.Setup(m => m.SetTrackingEnabled(false)).Returns(false).Callback(() => Task.Delay(300).ContinueWith(_ => info.TrackingEnabled = false));
            var mount = new NinaMount(mediator.Object);

            var watch = System.Diagnostics.Stopwatch.StartNew();
            mount.SetDriveAsync(MountDrive.Stopped, default).Wait();
            Assert.That(watch.ElapsedMilliseconds, Is.GreaterThanOrEqualTo(250), "returned once the reading shows it");
            Assert.That(mount.Read().State, Is.EqualTo(MountState.Stopped));

            // a driver that ignores it: N.I.N.A. answers true, still tracking
            info.TrackingEnabled = true;
            mediator.Setup(m => m.SetTrackingEnabled(false)).Returns(true);
            Assert.ThrowsAsync<InvalidOperationException>(() => mount.SetDriveAsync(MountDrive.Stopped, default));
        }

        [Test]
        public void ParkedAndSlewingWinOverTracking() {
            var mediator = new Mock<ITelescopeMediator>();
            var info = new TelescopeInfo { Connected = true, TrackingEnabled = true, AtPark = true };
            mediator.Setup(m => m.GetInfo()).Returns(() => info);
            var mount = new NinaMount(mediator.Object);

            Assert.That(mount.Read().State, Is.EqualTo(MountState.Parked));
            info = new TelescopeInfo { Connected = true, TrackingEnabled = true, Slewing = true };
            Assert.That(mount.Read().State, Is.EqualTo(MountState.Slewing));
            info = new TelescopeInfo { Connected = true, SideOfPier = NINA.Core.Enum.PierSide.pierUnknown };
            Assert.That(mount.Read().PierSide, Is.EqualTo(PierSide.Unknown));
            info = new TelescopeInfo { Connected = false };
            Assert.That(mount.Read(), Is.EqualTo(MountReading.Disconnected));
        }

        [Test]
        public async Task SlewPassesJ2000CoordinatesAndFailsLoudly() {
            var mediator = new Mock<ITelescopeMediator>();
            Coordinates? sent = null;
            mediator.Setup(m => m.SlewToCoordinatesAsync(It.IsAny<Coordinates>(), It.IsAny<CancellationToken>()))
                .Callback<Coordinates, CancellationToken>((c, _) => sent = c)
                .ReturnsAsync(true);
            var mount = new NinaMount(mediator.Object);

            await mount.SlewAsync(37.95, 89.26, default);

            Assert.That(sent!.Epoch, Is.EqualTo(Epoch.J2000));
            Assert.That(sent.RADegrees, Is.EqualTo(37.95).Within(1e-9));
            Assert.That(sent.Dec, Is.EqualTo(89.26).Within(1e-9));

            mediator.Setup(m => m.SlewToCoordinatesAsync(It.IsAny<Coordinates>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);
            Assert.ThrowsAsync<InvalidOperationException>(() => mount.SlewAsync(0, 0, default));
        }

        [Test]
        public async Task RatesGoToNinaAsItsCustomTrackingAndAreClearedBeforeAnythingElse() {
            var mediator = new Mock<ITelescopeMediator>();
            var info = new TelescopeInfo { Connected = true, TrackingEnabled = true, CanSetTrackingEnabled = true, CanSetRightAscensionRate = true, CanSetDeclinationRate = true };
            mediator.Setup(m => m.GetInfo()).Returns(() => info);
            var sent = new List<SiderealShiftTrackingRate>();
            // as N.I.N.A. does: rates other than none turn tracking on
            mediator.Setup(m => m.SetCustomTrackingRate(It.IsAny<SiderealShiftTrackingRate>()))
                .Callback<SiderealShiftTrackingRate>(r => {
                    sent.Add(r);
                    info.TrackingEnabled |= r.RAArcsecsPerSec != 0 || r.DecArcsecsPerSec != 0;
                })
                .Returns(true);
            mediator.Setup(m => m.SetTrackingEnabled(It.IsAny<bool>())).Returns<bool>(on => info.TrackingEnabled = on);
            mediator.Setup(m => m.SetTrackingMode(It.IsAny<NINA.Equipment.Interfaces.TrackingMode>())).Callback(() => info.TrackingEnabled = true).Returns(true);
            mediator.Setup(m => m.SlewToCoordinatesAsync(It.IsAny<Coordinates>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
            var mount = new NinaMount(mediator.Object);
            Assert.That(mount.CanSetRates, Is.True);

            // 15.04″/s of right ascension and 1.5″/s of declination go to N.I.N.A. as degrees an hour (arcseconds a second)...
            await mount.SetRatesAsync(15.04 / 3600, 1.5 / 3600, default);
            Assert.That(sent, Has.Count.EqualTo(1));
            Assert.That(sent[0].Enabled, Is.True);
            Assert.That(sent[0].RAArcsecsPerSec, Is.EqualTo(15.04).Within(1e-9));
            Assert.That(sent[0].DecArcsecsPerSec, Is.EqualTo(1.5).Within(1e-9));
            // ...which it gives the driver in ASCOM's: seconds of right ascension a sidereal second
            Assert.That(sent[0].RASecondsPerSiderealSecond, Is.EqualTo(15.04 / (15 * 1.00273791552838)).Within(1e-9));

            // a slew clears them first, with rates of none (N.I.N.A.'s sidereal would leave them in the driver)
            await mount.SlewAsync(100, 20, default);
            Assert.That(sent, Has.Count.EqualTo(2));
            Assert.That((sent[1].Enabled, sent[1].RAArcsecsPerSec, sent[1].DecArcsecsPerSec), Is.EqualTo((true, 0.0, 0.0)));

            // so does a drive, once; nothing to clear after
            await mount.SetRatesAsync(1.0 / 3600, 0, default);
            await mount.SetDriveAsync(MountDrive.Stopped, default);
            await mount.SetDriveAsync(MountDrive.Sidereal, default);
            await mount.SlewOfDateAsync(10, 20, default);
            Assert.That(sent.Select(r => r.RAArcsecsPerSec), Is.EqualTo(new[] { 15.04, 0.0, 1.0, 0.0 }).Within(1e-9));
            Assert.ThrowsAsync<ArgumentException>(() => mount.SetDriveAsync(MountDrive.Rates, default));

            // a driver without custom rates: N.I.N.A. throws, and so does the mount
            mediator.Setup(m => m.SetCustomTrackingRate(It.IsAny<SiderealShiftTrackingRate>())).Throws(new NotSupportedException("Custom tracking rate not supported"));
            Assert.ThrowsAsync<NotSupportedException>(() => mount.SetRatesAsync(1.0 / 3600, 0, default));
        }

        [Test]
        public async Task SlewsNinaMakesOnItsOwnAreSaidAndOursAreNot() {
            var mediator = new Mock<ITelescopeMediator>();
            static Coordinates J2000(double ra, double dec) => new(Angle.ByDegree(ra), Angle.ByDegree(dec), Epoch.J2000);
            // N.I.N.A. says a slew settled from inside it, ours as much as its own
            mediator.Setup(m => m.SlewToCoordinatesAsync(It.IsAny<Coordinates>(), It.IsAny<CancellationToken>()))
                .Callback<Coordinates, CancellationToken>((c, _) => mediator.Raise(m => m.Slewed += null, mediator.Object, new MountSlewedEventArgs(J2000(0, 0), c)))
                .ReturnsAsync(true);
            var mount = new NinaMount(mediator.Object);
            var heard = new List<HostSlew>();
            mount.HostSlewed += heard.Add;

            await mount.SlewAsync(10, 20, default);
            await mount.SlewOfDateAsync(10, 20, default);
            Assert.That(heard, Is.Empty, "the agent's own slews are the agent's to keep");

            // its centring, say: given of date, said in J2000
            var to = new Coordinates(Angle.ByDegree(31), Angle.ByDegree(41), Epoch.JNOW).Transform(Epoch.J2000);
            mediator.Raise(m => m.Slewed += null, mediator.Object, new MountSlewedEventArgs(J2000(30, 40), new Coordinates(Angle.ByDegree(31), Angle.ByDegree(41), Epoch.JNOW)));
            Assert.That(heard, Has.Count.EqualTo(1));
            Assert.That(heard[0].ToRaJ2000Deg, Is.EqualTo(to.RADegrees).Within(1e-6));
            Assert.That(heard[0].ToDecJ2000Deg, Is.EqualTo(to.Dec).Within(1e-6));
            Assert.That(heard[0].FromRaJ2000Deg, Is.EqualTo(30.0).Within(1e-9));
            Assert.That(heard[0].FromDecJ2000Deg, Is.EqualTo(40.0).Within(1e-9));
        }
    }
}
