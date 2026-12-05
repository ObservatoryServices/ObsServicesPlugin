using NUnit.Framework;
using ObsServices.Core;
using ObsServices.Core.Agent;
using ObsServices.Core.Devices;
using ObsServices.Core.Protocol;
using ObsServices.Core.Tests.Fakes;

namespace ObsServices.Core.Tests;

/// <summary>Binding and telemetry mapping, without a server.</summary>
public class SiteBindingTests {
    private static Manifest TwoInstrumentSite() => new() {
        Entities = {
            new Entity { Id = "shed", Kind = EntityKind.Component, Name = "shed", Instance = "shed", Properties = { new PropertyInfo { Name = "roof", Joint = "roof" }, PropertyInfo.Text("state") } },
            new Entity { Id = "m1", Kind = EntityKind.Component, Name = "mount", Instance = "mount", Properties = { new PropertyInfo { Name = "ra", Joint = "ra" }, new PropertyInfo { Name = "dec", Joint = "dec" }, PropertyInfo.Text("mode") } },
            new Entity { Id = "ota1", Kind = EntityKind.Component, Name = "ota", Instance = "ota", Parent = "m1" },
            new Entity { Id = "fw1", Kind = EntityKind.Component, Name = "wheel", Instance = "wheel", Parent = "ota1", Properties = { new PropertyInfo { Name = "wheel", Joint = "wheel" }, PropertyInfo.Text("filter") } },
            new Entity { Id = "foc1", Kind = EntityKind.Component, Name = "focuser", Instance = "focuser", Parent = "ota1", Properties = { new PropertyInfo { Name = "focus", Joint = "focus" } } },
            new Entity { Id = "cam1", Kind = EntityKind.Component, Name = "cam", Instance = "cam", Parent = "foc1", Properties = { PropertyInfo.Text("state") } },
            new Entity { Id = "m2", Kind = EntityKind.Component, Name = "altaz", Instance = "altaz", Properties = { new PropertyInfo { Name = "azimuth", Joint = "azimuth" }, new PropertyInfo { Name = "elevation", Joint = "elevation" } } },
        },
        Instruments = {
            new InstrumentInfo { Id = "m1", Name = "mount", Mount = "m1", Optics = "ota1", Camera = "cam1" },
            new InstrumentInfo { Id = "m2", Name = "altaz", Mount = "m2" },
        },
        Enclosures = { new EnclosureInfo { Entity = "shed", Opening = { new OpeningInfo { Joint = "roof", Closed = 0, Open = 4600 } } } },
    };

    private static readonly Dictionary<string, string> Keys = new() {
        [Endpoint.Mount] = "mount:m", [Endpoint.Camera] = "camera:c", [Endpoint.FilterWheel] = "filter_wheel:w", [Endpoint.Focuser] = "focuser:f", [Endpoint.Enclosure] = "enclosure:r",
    };

    private static Manifest Bound(Manifest site, string agent, params (string Entity, string Endpoint)[] bindings) {
        site.Bindings.AddRange(bindings.Select(b => new BindingInfo { Entity = b.Entity, Agent = agent, Endpoint = b.Endpoint }));
        return site;
    }

    /// <summary>v12: nothing is found by looking; a part is this agent's when the site has bound it to one of its endpoints.</summary>
    [Test]
    public void NothingIsBoundUntilTheSiteSaysSo() {
        var b = SiteBinding.FromManifest(TwoInstrumentSite(), "me", Keys);
        Assert.That(b.BoundEntities, Is.Empty, "the first instrument is no longer taken by default");
        Assert.That((b.MountKey, b.CameraKey, b.PowerKey), Is.EqualTo(("mount:m", "camera:c", (string?)null)), "what it reports under is known all the same");
        Assert.That(b.InstrumentId, Is.Null);
    }

    [Test]
    public void BindsWhatTheSiteBoundToThisAgentsEndpoints() {
        var site = Bound(TwoInstrumentSite(), "me", ("m1", "mount:m"), ("cam1", "camera:c"), ("fw1", "filter_wheel:w"), ("foc1", "focuser:f"), ("shed", "enclosure:r"));
        site.Bindings[2].Slots = new() { "Lum", "Red" };
        var b = SiteBinding.FromManifest(site, "me", Keys);

        Assert.That(b.InstrumentId, Is.EqualTo("m1"));
        Assert.That(b.MountEntity, Is.EqualTo("m1"));
        Assert.That(b.IsAltAz, Is.False);
        Assert.That((b.HaJoint, b.DecJoint), Is.EqualTo(("ra", "dec")));
        Assert.That((b.CameraEntity, b.FilterWheelEntity, b.FocuserEntity, b.RoofEntity), Is.EqualTo(("cam1", "fw1", "foc1", "shed")));
        Assert.That(b.FilterSlots, Is.EqualTo(new[] { "Lum", "Red" }), "what the site calls the wheel's slots, by position");
        Assert.That(b.RoofAzimuthProperty, Is.Null, "a roof does not turn");
    }

    [Test]
    public void AnotherAgentsBindingsAndAnotherKeyAreNotThisAgents() {
        var site = Bound(TwoInstrumentSite(), "other", ("m1", "mount:m"));
        Bound(site, "me", ("cam1", "camera:old-driver"));
        var b = SiteBinding.FromManifest(site, "me", Keys);
        Assert.That(b.BoundEntities, Is.Empty, "a part bound to another agent, or to a device this agent no longer reaches under that key");
    }

    /// <summary>The mount's joints and a dome's bearing are read off the part it is bound to.</summary>
    [Test]
    public void AnAltAzMountAndADomeTakeTheirPropertiesFromTheirParts() {
        var site = TwoInstrumentSite();
        site.Entities.Add(new Entity { Id = "dome", Kind = EntityKind.Component, Instance = "dome", Properties = { new PropertyInfo { Name = "azimuth", Joint = "azimuth" }, new PropertyInfo { Name = "shutter", Joint = "shutter" } } });
        site.Enclosures.Add(new EnclosureInfo { Entity = "dome", Opening = { new OpeningInfo { Joint = "shutter", Closed = 0, Open = 82.5 } }, Azimuth = "azimuth" });
        var b = SiteBinding.FromManifest(Bound(site, "me", ("m2", "mount:m"), ("dome", "enclosure:r")), "me", Keys);
        Assert.That(b.InstrumentId, Is.EqualTo("m2"));
        Assert.That(b.IsAltAz, Is.True);
        Assert.That((b.HaJoint, b.DecJoint), Is.EqualTo(("azimuth", "elevation")));
        Assert.That(b.CameraEntity, Is.Null);
        Assert.That((b.RoofEntity, b.RoofAzimuthProperty), Is.EqualTo(("dome", "azimuth")), "the enclosure it was bound to, with the property that is its bearing");
    }

    /// <summary>v11: a bound switch carries its outlets as the site has them wired.</summary>
    [Test]
    public void ABoundSwitchCarriesItsOutlets() {
        var site = TwoInstrumentSite();
        site.Entities.Add(new Entity { Id = "sw", Kind = EntityKind.Component, Instance = "switch" });
        site.Power.Add(new PowerInfo { Entity = "sw", Outlets = { new OutletInfo { Outlet = 1, Property = "outlet_1", Name = "camera", Feeds = { "cam1" } }, new OutletInfo { Outlet = 2, Property = "outlet_2", Critical = true } } });
        var keys = new Dictionary<string, string>(Keys) { [Endpoint.PowerSwitch] = "power_switch:s" };
        var b = SiteBinding.FromManifest(Bound(site, "me", ("sw", "power_switch:s")), "me", keys);
        Assert.That((b.PowerEntity, b.Outlets.Count, b.Outlets[1].Critical), Is.EqualTo(("sw", 2, true)));
    }
}

/// <summary>Telemetry mapping through a bound agent with fake devices, read back through the protocol.</summary>
public class ObservatoryAgentStateTests {
    private sealed class Probe : ObservatoryAgent {
        public Probe(IDeviceSet devices, ObservatoryAgentOptions? options = null) : base("http://localhost:1", "site", "tca_x", devices, options) {
        }

        public Task<SetReply> Set(string entity, Dictionary<string, Value> values) => (Task<SetReply>)typeof(ObservatoryAgent).GetMethod("OnSetAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(this, new object[] { "r1", entity, values, CancellationToken.None })!;

        public Task<CommandReply> Command(string kind, string id = "c1") => (Task<CommandReply>)typeof(ObservatoryAgent).GetMethod("OnCommandAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(this, new object[] { new Command { Id = id, Kind = kind }, CancellationToken.None })!;

        /// <summary>
        /// Bind as a person would in the site's Hardware window, then hand the agent the manifest: each of this agent's
        /// endpoints to the first part of its kind (the first instrument's mount and camera, the first wheel, focuser,
        /// enclosure, switch and sequencer), unless <paramref name="m"/> says its own bindings.
        /// </summary>
        public Task Bind(Manifest m) {
            if (m.Bindings.Count == 0) {
                var first = m.Instruments.FirstOrDefault();
                string? Part(string role) => role switch {
                    Endpoint.Mount => first?.Mount,
                    Endpoint.Camera => first?.Camera,
                    Endpoint.FilterWheel => m.Entities.FirstOrDefault(e => e.Property(Channels.Filter) != null)?.Id,
                    Endpoint.Focuser => m.Entities.FirstOrDefault(e => e.Property(Channels.Focus) != null)?.Id,
                    Endpoint.Enclosure => m.Enclosures.FirstOrDefault()?.Entity,
                    Endpoint.PowerSwitch => m.Power.FirstOrDefault()?.Entity,
                    Endpoint.Sequencer => m.Entities.FirstOrDefault(e => e.Component == Channels.SequencerComponent)?.Id,
                    _ => null,
                };

                foreach (var e in Endpoints()) {
                    if (Part(e.Role) is { } part) {
                        m.Bindings.Add(new BindingInfo { Entity = part, Agent = AgentKey, Endpoint = e.Key });
                    }
                }
            }

            manifest = m;
            return (Task)typeof(ObservatoryAgent).GetMethod("OnManifestAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(this, new object[] { m, CancellationToken.None })!;
        }

        private Manifest manifest = new();

        /// <summary>A state sample as the service keeps it: what is said under an endpoint's key is put on the part it is bound to.</summary>
        public async Task<StateMsg?> Sample() {
            var raw = await Raw();

            if (raw == null) {
                return null;
            }

            var m = new StateMsg(raw.T);

            foreach (var (name, props) in raw.State) {
                var entity = manifest.BoundTo(AgentKey, name)?.Entity ?? name;

                foreach (var (p, v) in props) {
                    m.Set(entity, p, v);
                }
            }

            return m;
        }

        /// <summary>A state sample as the agent sends it: under its endpoints' keys.</summary>
        public Task<StateMsg?> Raw() => (Task<StateMsg?>)typeof(ObservatoryAgent).GetMethod("StateAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(this, new object[] { CancellationToken.None })!;

        public Task Identify(string endpoint) => (Task)typeof(ObservatoryAgent).GetMethod("OnIdentifyAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(this, new object[] { endpoint, CancellationToken.None })!;

        public bool Mine(ObservationTask task) => (bool)typeof(ObservatoryAgent).GetMethod("IsMine", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(this, new object[] { task })!;

        public List<Entity> Declared() => ((IEnumerable<Entity>)typeof(ObservatoryAgent).GetMethod("DeclaredEntities", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(this, Array.Empty<object>())!).ToList();
    }

    /// <summary>v10: a dome reports its state (error for a fault), bearing and flags, and declares what its driver can set.</summary>
    [Test]
    public async Task ADomeReportsItsBearingAndFlagsAndDeclaresWhatItCanSet() {
        var clock = new FakeClock();
        var dome = new FakeRoof(clock) { AzimuthDeg = 90, CanFollow = false };
        var agent = new Probe(new DeviceSet { Mount = new FakeMount(clock, 37.8, -122.3), Roof = dome });
        var manifest = new Manifest {
            Entities = {
                new Entity { Id = "dome", Kind = EntityKind.Component, Instance = "dome", Properties = { new PropertyInfo { Name = "azimuth", Joint = "azimuth" }, new PropertyInfo { Name = "shutter", Joint = "shutter" } } },
                new Entity { Id = "m", Kind = EntityKind.Component, Instance = "mount", Parent = "dome", Properties = { new PropertyInfo { Name = "ra", Joint = "ra" }, new PropertyInfo { Name = "dec", Joint = "dec" } } },
            },
            Instruments = { new InstrumentInfo { Id = "m", Mount = "m" } },
            Enclosures = { new EnclosureInfo { Entity = "dome", Opening = { new OpeningInfo { Joint = "shutter", Closed = 0, Open = 82.5 } }, Azimuth = "azimuth" } },
        };
        await agent.Bind(manifest);

        var declared = agent.Declared().Single(e => e.Id == "dome");
        Assert.That(declared.Property("state")!.Writable, Is.True, "the driver opens and closes");
        Assert.That(declared.Property("state")!.Values, Is.EqualTo(new[] { "closed", "opening", "open", "closing", "error" }));
        Assert.That(declared.Property("azimuth")!.Writable, Is.True);
        Assert.That(declared.Property("following")!.Writable, Is.False, "this driver cannot follow; the library's word is overridden");
        Assert.That(declared.Properties.Any(p => p.Name == "shutter"), Is.False, "never the joints that open it");

        var s = (await agent.Sample())!;
        Assert.That(s.State["dome"]["state"].AsText(), Is.EqualTo("closed"));
        Assert.That(s.State["dome"]["azimuth"].AsDouble(), Is.EqualTo(90));
        Assert.That((s.State["dome"]["slewing"].AsBool(), s.State["dome"]["following"].AsBool(), s.State["dome"]["at_park"].AsBool(), s.State["dome"]["at_home"].AsBool()), Is.EqualTo((false, false, false, true)));
        Assert.That(s.State["dome"].ContainsKey("shutter"), Is.False);

        dome.Fault = true;
        Assert.That((await agent.Sample())!.State["dome"]["state"].AsText(), Is.EqualTo("error"), "a shutter fault is an error, not closed");
        dome.Fault = false;

        // sets: the state, the bearing (which stops following), and following where the driver can
        var set = typeof(ObservatoryAgent).GetMethod("OnSetAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.That(set, Is.Not.Null, "the set handler the service's `set` command reaches");
        Task<SetReply> Set(string prop, Value v) => (Task<SetReply>)set!.Invoke(agent, new object[] { "r1", "dome", new Dictionary<string, Value> { [prop] = v }, CancellationToken.None })!;
        var opened = await Set("state", "open");
        Assert.That((opened.Status, dome.Read().Activity), Is.EqualTo((SetStatus.Done, RoofActivity.Open)));
        Assert.That((await Set("state", "ajar")).Status, Is.EqualTo(SetStatus.Unsupported));
        var turned = await Set("azimuth", 180.0);
        Assert.That((turned.Status, dome.AzimuthDeg, turned.Observed!["azimuth"].AsDouble()), Is.EqualTo((SetStatus.Done, (double?)180.0, (double?)180.0)));
        Assert.That((await Set("following", true)).Status, Is.EqualTo(SetStatus.Unsupported), "this driver cannot follow");
        dome.CanFollow = true;
        Assert.That(((await Set("following", true)).Status, dome.Following), Is.EqualTo((SetStatus.Done, true)));
        await Set("azimuth", 45.0);
        Assert.That(dome.Following, Is.False, "turning it by hand stops it following");
        Assert.That((await Set("shutter", 10.0)).Status, Is.EqualTo(SetStatus.Unsupported), "the joints that open it are the service's to pose");
    }

    /// <summary>v9: the camera's binning modes and whether it reads out a part are declared together, once the camera is connected.</summary>
    [Test]
    public async Task TheCameraDeclaresItsBinningModesAndPartsAndReportsWhatItIsSetTo() {
        var clock = new FakeClock();
        var camera = new FakeCamera(clock) { Width = 96, Height = 64 };
        var agent = new Probe(new DeviceSet { Mount = new FakeMount(clock, 37.8, -122.3), Camera = camera });
        var manifest = new Manifest {
            Entities = {
                new Entity { Id = "m", Kind = EntityKind.Component, Instance = "mount", Properties = { new PropertyInfo { Name = "ra", Joint = "ra" }, new PropertyInfo { Name = "dec", Joint = "dec" } } },
                new Entity { Id = "cam", Kind = EntityKind.Component, Instance = "cam", Parent = "m" },
            },
            Instruments = { new InstrumentInfo { Id = "m", Mount = "m", Camera = "cam" } },
        };
        await agent.Bind(manifest);

        var cam = agent.Declared().Single(e => e.Id == "cam");
        Assert.That(cam.Property(Channels.CameraBinning)!.Values, Is.EqualTo(new[] { "1x1", "2x2" }));
        Assert.That(cam.Property(Channels.CameraRoi)!.Values, Is.EqualTo(new[] { "full", "free" }));
        Assert.That(cam.Property(Channels.CameraBinning)!.Writable, Is.Null, "the mode is asked per exposure, not set");

        camera.CanSubSample = false;
        Assert.That(agent.Declared().Single(e => e.Id == "cam").Property(Channels.CameraRoi)!.Values, Is.EqualTo(new[] { "full" }), "a camera that reads out its whole frame only says so");

        camera.Connected = false;
        Assert.That(agent.Declared().Any(e => e.Id == "cam"), Is.False, "nothing is said of a camera that is not connected; the library's list stands until it is");
        camera.Connected = true;

        // telemetry says the mode and the part the camera is set to
        var idle = (await agent.Sample())!;
        Assert.That(idle.State["cam"][Channels.CameraBinning].AsText(), Is.EqualTo("1x1"));
        Assert.That(idle.State["cam"][Channels.CameraRoi].AsText(), Is.EqualTo("full"));
        await camera.ExposeAsync(new ExposureRequest(0.01, "L", "x", 0, 0, "t", "t", 0, 1, Binning: 2, Roi: new Roi(8, 8, 48, 32)), default);
        var binned = (await agent.Sample())!;
        Assert.That(binned.State["cam"][Channels.CameraBinning].AsText(), Is.EqualTo("2x2"));
        Assert.That(binned.State["cam"][Channels.CameraRoi].AsText(), Is.EqualTo("8,8,48,32"));
        Assert.That(camera.Frames, Is.Empty, "no sink, no frame");
    }

    private static Manifest CameraSite() => new() {
        Entities = {
            new Entity { Id = "shed", Kind = EntityKind.Component, Instance = "shed", Properties = { new PropertyInfo { Name = "roof", Joint = "roof" } } },
            new Entity { Id = "m", Kind = EntityKind.Component, Instance = "mount", Properties = { new PropertyInfo { Name = "ra", Joint = "ra" }, new PropertyInfo { Name = "dec", Joint = "dec" } } },
            new Entity { Id = "cam", Kind = EntityKind.Component, Instance = "cam", Parent = "m" },
        },
        Instruments = { new InstrumentInfo { Id = "m", Mount = "m", Camera = "cam" } },
        Enclosures = { new EnclosureInfo { Entity = "shed", Opening = { new OpeningInfo { Joint = "roof", Closed = 0, Open = 2400 } } } },
    };

    private static Manifest FullSite() => new() {
        Entities = {
            new Entity { Id = "shed", Kind = EntityKind.Component, Name = "Shed", Instance = "shed", Properties = { new PropertyInfo { Name = "roof", Joint = "roof" } } },
            new Entity { Id = "m", Kind = EntityKind.Component, Name = "Mount", Instance = "mount", Properties = { new PropertyInfo { Name = "ra", Joint = "ra" }, new PropertyInfo { Name = "dec", Joint = "dec" } } },
            new Entity { Id = "fw", Kind = EntityKind.Component, Name = "Wheel", Instance = "fw", Parent = "m", Properties = { PropertyInfo.Text("filter") } },
            new Entity { Id = "foc", Kind = EntityKind.Component, Name = "Focuser", Instance = "foc", Parent = "m", Properties = { new PropertyInfo { Name = "focus", Joint = "focus" } } },
            new Entity { Id = "cam", Kind = EntityKind.Component, Name = "Camera", Instance = "cam", Parent = "m" },
            new Entity { Id = "sw", Kind = EntityKind.Component, Name = "Switch", Instance = "switch" },
        },
        Instruments = { new InstrumentInfo { Id = "m", Mount = "m", Camera = "cam" } },
        Enclosures = { new EnclosureInfo { Entity = "shed", Opening = { new OpeningInfo { Joint = "roof", Closed = 0, Open = 2400 } } } },
        Power = { new PowerInfo { Entity = "sw", Outlets = { new OutletInfo { Outlet = 1, Property = "outlet_1", Name = "camera", Feeds = { "cam" } }, new OutletInfo { Outlet = 2, Property = "outlet_2", Name = "site computer", Critical = true }, new OutletInfo { Outlet = 3, Property = "outlet_3" }, new OutletInfo { Outlet = 4, Property = "outlet_4" } } } },
    };

    /// <summary>v12: the agent lists every device it reaches, as it found it, and what it reaches decides nothing.</summary>
    [Test]
    public async Task EveryDeviceIsListedAsAnEndpoint() {
        var clock = new FakeClock();
        var camera = new FakeCamera(clock) { Width = 96, Height = 64, Serial = "cam-0042" };
        var wheel = new FakeFilterWheel(clock, "Filter 1", "Filter 2", "Filter 3");
        var power = new FakePowerSwitch(clock, 3);
        var agent = new Probe(new DeviceSet { Mount = new FakeMount(clock, 37.8, -122.3), Camera = camera, FilterWheel = wheel, Focuser = new FakeFocuser { EndpointId = null }, Roof = new FakeRoof(clock), Power = power });
        await agent.Bind(FullSite());

        var list = agent.Endpoints();
        Assert.That(list.Select(e => (e.Role, e.Key)), Is.EqualTo(new[] { ("mount", "mount:fake.mount"), ("camera", "camera:fake.camera"), ("filter_wheel", "filter_wheel:fake.wheel"), ("enclosure", "enclosure:fake.roof"), ("power_switch", "power_switch:fake.switch") }), "a kind with no device chosen is not listed");
        var cam = list.Single(e => e.Role == "camera");
        Assert.That(cam.Identity, Is.EqualTo(new[] { new Identity(IdentityBy.Driver, "fake.camera"), new Identity(IdentityBy.Serial, "cam-0042") }));
        Assert.That((cam.Label, cam.Present, cam.Facts["sensor_w"].AsDouble(), cam.Facts["sensor_h"].AsDouble()), Is.EqualTo(("Fake camera", true, (double?)96, (double?)64)), "the sensor's size is what a camera is matched to a part by");
        Assert.That(list.Single(e => e.Role == "filter_wheel").Slots, Is.EqualTo(new[] { "Filter 1", "Filter 2", "Filter 3" }), "the driver's names for the slots");
        var sw = list.Single(e => e.Role == "power_switch");
        Assert.That((sw.Slots, sw.Facts["outlets"].AsDouble()), Is.EqualTo((new List<string> { "Relay 1", "Relay 2", "Relay 3" }, (double?)3)));
        Assert.That(sw.Identity, Has.Some.EqualTo(new Identity(IdentityBy.Network, "10.0.0.9:80")));

        // a camera that is chosen and not connected is still listed, absent, with nothing read off it
        camera.Connected = false;
        cam = agent.Endpoints().Single(e => e.Role == "camera");
        Assert.That((cam.Key, cam.Present, cam.Facts.ContainsKey("sensor_w")), Is.EqualTo(("camera:fake.camera", false, false)));

        // another driver is another endpoint: the camera part's binding no longer names anything this agent reaches
        camera.Connected = true;
        Assert.That(agent.Binding.CameraEntity, Is.EqualTo("cam"));
        camera.EndpointId = "other.camera";
        await agent.Raw();
        Assert.That((agent.Binding.CameraKey, agent.Binding.CameraEntity), Is.EqualTo(("camera:other.camera", (string?)null)), "it is not taken for the camera that was bound");
        Assert.That(agent.BindingReport().Single(r => r.Role == "camera").Part, Is.Null);
        Assert.That(agent.BindingReport().Single(r => r.Role == "mount").Part, Is.EqualTo("Mount"));
    }

    /// <summary>A device bound to nothing is reported under its endpoint's key and is not driven: no set, no task, no command.</summary>
    [Test]
    public async Task ADeviceBoundToNothingIsReportedAndNotDriven() {
        var clock = new FakeClock();
        var mount = new FakeMount(clock, 37.8, -122.3);
        var wheel = new FakeFilterWheel(clock, "L", "R");
        var roof = new FakeRoof(clock);
        var agent = new Probe(new DeviceSet { Mount = mount, Camera = new FakeCamera(clock), FilterWheel = wheel, Roof = roof, Focuser = new FakeFocuser { Position = 10 } });
        var site = FullSite();
        site.Bindings.Add(new BindingInfo { Entity = "m", Agent = "another agent", Endpoint = "mount:lx200" });
        await agent.Bind(site);
        Assert.That(agent.Binding.BoundEntities, Is.Empty);

        var raw = (await agent.Raw())!;
        Assert.That(raw.State.Keys.Where(k => k.Contains(':')), Is.EquivalentTo(new[] { "mount:fake.mount", "camera:fake.camera", "filter_wheel:fake.wheel", "focuser:fake.focuser", "enclosure:fake.roof" }), "under the endpoints' keys, for whoever binds them to see");
        Assert.That(raw.State["mount:fake.mount"]["mode"].AsText(), Is.EqualTo("parked"));
        Assert.That(raw.State["mount:fake.mount"].ContainsKey("ra"), Is.False, "the axes go under the joints of a part, and it is no part yet");
        Assert.That(raw.State["filter_wheel:fake.wheel"]["filter"].AsText(), Is.EqualTo("L"));
        Assert.That(agent.Declared().Where(e => e.Kind == EntityKind.Component), Is.Empty, "nothing is declared of parts it does not drive");

        Assert.That((await agent.Set("m", new() { [Channels.MountMode] = "tracking" })).Status, Is.EqualTo(SetStatus.Unbound));
        Assert.That((await agent.Set("shed", new() { [Channels.RoofState] = "open" })).Status, Is.EqualTo(SetStatus.Unbound));
        Assert.That(async () => await agent.Command(CommandKinds.Park), Throws.TypeOf<NotSupportedException>(), "a command goes to every agent of the site: this one has no part in it");
        Assert.That(async () => await agent.Command(CommandKinds.OpenRoof), Throws.TypeOf<NotSupportedException>());
        Assert.That(async () => await agent.Command(CommandKinds.Safe), Throws.TypeOf<NotSupportedException>());
        Assert.That(agent.Mine(new ObservationTask { Id = "t", Instrument = "m" }), Is.False, "a task for an instrument it does not drive is left to whoever does");
        Assert.That((mount.Calls, roof.Calls, wheel.Changes), Is.EqualTo((new List<string>(), new List<string>(), new List<string>())));
    }

    /// <summary>The site names a bound wheel's slots by position, and the agent says those names in everything.</summary>
    [Test]
    public async Task ABoundWheelSpeaksTheSitesNamesForItsSlots() {
        var clock = new FakeClock();
        var wheel = new FakeFilterWheel(clock, "Filter 1", "Filter 2", "Filter 3");
        var agent = new Probe(new DeviceSet { Mount = new FakeMount(clock, 37.8, -122.3), Camera = new FakeCamera(clock), FilterWheel = wheel });
        var site = FullSite();
        site.Bindings.Add(new BindingInfo { Entity = "m", Agent = "", Endpoint = "mount:fake.mount" });
        site.Bindings.Add(new BindingInfo { Entity = "fw", Agent = "", Endpoint = "filter_wheel:fake.wheel", Slots = { "L", "Ha" } });
        await agent.Bind(site);

        Assert.That(agent.Endpoints().Single(e => e.Role == "filter_wheel").Slots[0], Is.EqualTo("Filter 1"), "the endpoint keeps the driver's names");
        Assert.That(agent.Declared().Single(e => e.Id == "fw").Property("filter")!.Values, Is.EqualTo(new[] { "L", "Ha", "Filter 3" }), "a slot the site has not named keeps the driver's");
        Assert.That((await agent.Sample())!.State["fw"]["filter"].AsText(), Is.EqualTo("L"));

        var set = await agent.Set("fw", new() { [Channels.Filter] = "Ha" });
        Assert.That((set.Status, set.Observed!["filter"].AsText(), wheel.CurrentFilter), Is.EqualTo((SetStatus.Done, "Ha", "Filter 2")), "the driver is asked by its own name");
        Assert.That((await agent.Sample())!.State["fw"]["filter"].AsText(), Is.EqualTo("Ha"));
        Assert.That((await agent.Set("fw", new() { [Channels.Filter] = "Filter 2" })).Status, Is.EqualTo(SetStatus.Rejected), "the driver's name for a slot the site has named is no name of the part's");
        Assert.That((agent.DriverFilter("Ha"), agent.DriverFilter("Filter 3"), agent.SiteFilter("Filter 1")), Is.EqualTo(("Filter 2", "Filter 3", "L")), "what a host that switches filters itself asks its wheel for");

        // a frame the host names by the driver's filter is announced by the site's
        var info = agent.Complete(new ObsServices.Core.Imaging.FrameInfo { Filter = "Filter 2" });
        Assert.That((info.Filter, info.Filters["fw"], info.Camera), Is.EqualTo(("Ha", "Ha", agent.CameraEntity)));
    }

    /// <summary>Showing which thing an endpoint is: a wheel a slot on and back, a focuser a few steps and back; nothing else moves.</summary>
    [Test]
    public async Task IdentifyMovesAWheelOrAFocuserThereAndBack() {
        var clock = new FakeClock();
        var wheel = new FakeFilterWheel(clock, "L", "R", "G");
        var focuser = new FakeFocuser { Position = 1000 };
        var mount = new FakeMount(clock, 37.8, -122.3);
        var options = new ObservatoryAgentOptions();
        var agent = new Probe(new DeviceSet { Mount = mount, FilterWheel = wheel, Focuser = focuser }, options);
        await agent.Bind(FullSite());

        await agent.Identify("filter_wheel:fake.wheel");
        Assert.That((wheel.Changes, wheel.CurrentFilter), Is.EqualTo((new List<string> { "R", "L" }, "L")));
        await agent.Identify("focuser:fake.focuser");
        Assert.That(focuser.Position, Is.EqualTo(1000), "and back");
        Assert.That(async () => await agent.Identify("mount:fake.mount"), Throws.TypeOf<NotSupportedException>(), "a mount is not moved to show which it is");
        Assert.That(async () => await agent.Identify("camera:nope"), Throws.TypeOf<NotSupportedException>().With.Message.Contains("no such thing"));
        Assert.That(mount.Calls, Is.Empty);
        options.TelemetryOnly = true;
        Assert.That(async () => await agent.Identify("filter_wheel:fake.wheel"), Throws.InvalidOperationException.With.Message.Contains("telemetry-only"));
    }

    /// <summary>v11: a power switch's outlets are reported on or off and set on, off or cycle; a critical one is never switched off.</summary>
    [Test]
    public async Task APowerSwitchReportsItsOutletsAndTakesOnOffAndCycle() {
        var clock = new FakeClock { TimeScale = 0.01 };
        var power = new FakePowerSwitch(clock, 3);
        var options = new ObservatoryAgentOptions { CycleOff = TimeSpan.FromMilliseconds(150) };
        var agent = new Probe(new DeviceSet { Mount = new FakeMount(clock, 37.8, -122.3), Power = power }, options);
        await agent.Bind(FullSite());
        Assert.That(agent.Binding.PowerEntity, Is.EqualTo("sw"));

        var declared = agent.Declared().Single(e => e.Id == "sw");
        Assert.That(declared.Properties.Select(p => (p.Name, p.Writable)), Is.EqualTo(new[] { ("outlet_1", (bool?)true), ("outlet_2", (bool?)true), ("outlet_3", (bool?)true), ("outlet_4", (bool?)false) }), "the part has four outlets and this switch three");
        var s = (await agent.Sample())!;
        Assert.That((s.State["sw"]["outlet_1"].AsText(), s.State["sw"]["outlet_3"].AsText(), s.State["sw"].ContainsKey("outlet_4")), Is.EqualTo(("on", "on", false)));

        var off = await agent.Set("sw", new() { ["outlet_1"] = "off" });
        Assert.That((off.Status, off.Observed!["outlet_1"].AsText(), power.Outlets[0].On), Is.EqualTo((SetStatus.Done, "off", false)));
        Assert.That(off.Message, Is.EqualTo("camera off"), "by the name the site gave the outlet");
        Assert.That((await agent.Sample())!.State["sw"]["outlet_1"].AsText(), Is.EqualTo("off"));
        Assert.That(((await agent.Set("sw", new() { ["outlet_1"] = "on" })).Status, power.Outlets[0].On), Is.EqualTo((SetStatus.Done, true)));

        // critical: never off from afar; a cycle is the site's to allow, and it is
        var no = await agent.Set("sw", new() { ["outlet_2"] = "off" });
        Assert.That((no.Status, power.Outlets[1].On), Is.EqualTo((SetStatus.Rejected, true)));
        Assert.That(no.Message, Does.Contain("critical"));
        var cycle = await agent.Set("sw", new() { ["outlet_2"] = "cycle" });
        Assert.That(cycle.Status, Is.EqualTo(SetStatus.Accepted), "done follows once it is on again");
        await Task.Delay(60);
        Assert.That(power.Outlets[1].On, Is.False, "off, for the wait");
        await Task.Delay(600);
        Assert.That((power.Outlets[1].On, power.Calls), Is.EqualTo((true, new List<string> { "1 off", "1 on", "2 off", "2 on" })));

        Assert.That((await agent.Set("sw", new() { ["outlet_4"] = "on" })).Status, Is.EqualTo(SetStatus.Unsupported), "an outlet this switch does not have");
        Assert.That((await agent.Set("sw", new() { ["outlet_1"] = "dim" })).Status, Is.EqualTo(SetStatus.Rejected));
        Assert.That((await agent.Set("sw", new() { ["outlet_1"] = "off", ["outlet_3"] = "off" })).Status, Is.EqualTo(SetStatus.Unsupported), "one outlet at a time");
        power.Connected = false;
        Assert.That((await agent.Set("sw", new() { ["outlet_1"] = "off" })).Status, Is.EqualTo(SetStatus.Unbound));
    }

    /// <summary>A camera's cooler: reported, declared settable where the driver takes a temperature, and set by `cooler` and `cooler_setpoint_c`.</summary>
    [Test]
    public async Task ACoolerIsReportedDeclaredAndSet() {
        var clock = new FakeClock();
        var camera = new FakeCamera(clock);
        var agent = new Probe(new DeviceSet { Mount = new FakeMount(clock, 37.8, -122.3), Camera = camera });
        await agent.Bind(CameraSite());

        var cam = agent.Declared().Single(e => e.Id == "cam");
        Assert.That(cam.Property(Channels.CameraCooler)!.Values, Is.EqualTo(new[] { "off", "on", "warming" }));
        Assert.That((cam.Property(Channels.CameraCooler)!.Writable, cam.Property(Channels.CameraCoolerSetpointC)!.Writable), Is.EqualTo(((bool?)true, (bool?)true)));
        Assert.That(cam.Property(Channels.CameraCoolerPowerPct)!.Writable, Is.Null, "power is read only");
        Assert.That(cam.Properties.Any(p => p.Name == Channels.CameraTemperatureC && p.Writable == true), Is.False, "what the sensor measures is never set");

        var s = (await agent.Sample())!;
        Assert.That((s.State["cam"][Channels.CameraCooler].AsText(), s.State["cam"][Channels.CameraCoolerSetpointC].AsDouble(), s.State["cam"][Channels.CameraCoolerPowerPct].AsDouble()), Is.EqualTo(("on", (double?)-10.0, (double?)35.0)));

        // the temperature to hold, and what the cooler should do; both in one set, the temperature first
        var held = await agent.Set("cam", new() { [Channels.CameraCoolerSetpointC] = -20.0 });
        Assert.That((held.Status, held.Observed![Channels.CameraCoolerSetpointC].AsDouble(), camera.CoolerSetpointC), Is.EqualTo((SetStatus.Done, (double?)-20.0, -20.0)));
        var off = await agent.Set("cam", new() { [Channels.CameraCooler] = "off" });
        Assert.That((off.Status, off.Observed![Channels.CameraCooler].AsText(), camera.Cooler), Is.EqualTo((SetStatus.Done, "off", CoolerActivity.Off)));
        Assert.That(camera.CoolerSetpointC, Is.EqualTo(-20.0), "the setpoint is kept while the cooler is off");
        var still = await agent.Set("cam", new() { [Channels.CameraCooler] = "warming" });
        Assert.That((still.Status, still.Observed![Channels.CameraCooler].AsText()), Is.EqualTo((SetStatus.Done, "off")), "warming a cooler that is off is nothing to do");
        camera.CoolerCalls.Clear();
        var both = await agent.Set("cam", new() { [Channels.CameraCooler] = "on", [Channels.CameraCoolerSetpointC] = -5.0 });
        Assert.That((both.Status, both.Observed![Channels.CameraCooler].AsText(), both.Observed![Channels.CameraCoolerSetpointC].AsDouble()), Is.EqualTo((SetStatus.Done, "on", (double?)-5.0)));
        Assert.That(camera.CoolerCalls, Is.EqualTo(new[] { "setpoint -5", "on" }));

        // warming is answered at once and reported while it runs; when it ends the cooler is off
        var warming = await agent.Set("cam", new() { [Channels.CameraCooler] = "warming" });
        Assert.That((warming.Status, warming.Observed![Channels.CameraCooler].AsText()), Is.EqualTo((SetStatus.Done, "warming")));
        Assert.That((await agent.Sample())!.State["cam"][Channels.CameraCooler].AsText(), Is.EqualTo("warming"));
        camera.FinishWarming();
        Assert.That((await agent.Sample())!.State["cam"][Channels.CameraCooler].AsText(), Is.EqualTo("off"));

        // what is not a cooler's
        Assert.That((await agent.Set("cam", new() { [Channels.CameraCooler] = "frozen" })).Status, Is.EqualTo(SetStatus.Rejected));
        Assert.That((await agent.Set("cam", new() { [Channels.CameraCoolerSetpointC] = "cold" })).Status, Is.EqualTo(SetStatus.Rejected));
        Assert.That((await agent.Set("cam", new() { [Channels.CameraTemperatureC] = -20.0 })).Status, Is.EqualTo(SetStatus.Unsupported), "the measured temperature is never set");

        // a driver that takes no temperature: said so, and a set is unsupported
        camera.CanSetCooler = false;
        cam = agent.Declared().Single(e => e.Id == "cam");
        Assert.That((cam.Property(Channels.CameraCooler)!.Writable, cam.Property(Channels.CameraCoolerSetpointC)!.Writable), Is.EqualTo(((bool?)false, (bool?)false)), "the library's word is overridden");
        Assert.That((await agent.Set("cam", new() { [Channels.CameraCooler] = "on" })).Status, Is.EqualTo(SetStatus.Unsupported));

        // no cooler at all: nothing reported
        camera.HasCooler = false;
        Assert.That((await agent.Sample())!.State["cam"].ContainsKey(Channels.CameraCooler), Is.False);
        Assert.That(agent.Declared().Single(e => e.Id == "cam").Properties.Any(p => p.Name == Channels.CameraCoolerPowerPct), Is.False);

        camera.Connected = false;
        Assert.That((await agent.Set("cam", new() { [Channels.CameraCooler] = "on" })).Status, Is.EqualTo(SetStatus.Unbound));
    }

    /// <summary>A set that moves something is done at once when it is quick, and accepted with done to follow when it is not.</summary>
    [Test]
    public async Task ASlowSetIsAcceptedRatherThanWaitedOn() {
        var clock = new FakeClock { TimeScale = 0.01 };
        var roof = new FakeRoof(clock);
        var options = new ObservatoryAgentOptions();
        var agent = new Probe(new DeviceSet { Mount = new FakeMount(clock, 37.8, -122.3), Roof = roof }, options);
        await agent.Bind(CameraSite());

        var quick = await agent.Set("shed", new() { [Channels.RoofState] = "open" });
        Assert.That((quick.Status, roof.Read().Activity), Is.EqualTo((SetStatus.Done, RoofActivity.Open)));

        options.SetGrace = TimeSpan.FromMilliseconds(20);
        roof.TravelSeconds = 50;
        var slow = await agent.Set("shed", new() { [Channels.RoofState] = "closed" });
        Assert.That((slow.Status, slow.Message, roof.Read().Activity), Is.EqualTo((SetStatus.Accepted, "closing", RoofActivity.Closing)), "answered before the service gives up on it");
        await Task.Delay(700);
        Assert.That(roof.Read().Activity, Is.EqualTo(RoofActivity.Closed), "and carried out all the same");
    }

    /// <summary>Commands are accepted and done when what they asked for is so; a later one that contradicts cuts the earlier short.</summary>
    [Test]
    public async Task CommandsAreDoneWhenCarriedOutAndCutShortByALaterOne() {
        var clock = new FakeClock { TimeScale = 0.01 };
        var roof = new FakeRoof(clock);
        var mount = new FakeMount(clock, 37.8, -122.3);
        var options = new ObservatoryAgentOptions();
        var agent = new Probe(new DeviceSet { Mount = mount, Roof = roof }, options);
        await agent.Bind(CameraSite());

        var open = await agent.Command(CommandKinds.OpenRoof);
        Assert.That((open.Message, open.Until != null), Is.EqualTo(("opening", true)), "taken, and on its way");
        Assert.That(await open.Until!, Is.EqualTo("open"));
        Assert.That(roof.Read().Activity, Is.EqualTo(RoofActivity.Open));

        // a close while it opens: the open ends superseded, the close is done
        await (await agent.Command(CommandKinds.CloseRoof)).Until!;
        roof.TravelSeconds = 100;
        var cut = await agent.Command(CommandKinds.OpenRoof, "c2");
        await Task.Delay(50);
        roof.TravelSeconds = 20;
        var close = await agent.Command(CommandKinds.CloseRoof, "c3");
        Assert.That(async () => await cut.Until!, Throws.TypeOf<CommandSupersededException>().With.Message.Contains("close_roof"));
        Assert.That(await close.Until!, Is.EqualTo("closed"));

        // a stop is done at once and cuts a park short
        await mount.UnparkAsync(default);
        clock.TimeScale = 1;
        var park = await agent.Command(CommandKinds.Park, "c4");
        var stop = await agent.Command(CommandKinds.Stop, "c5");
        Assert.That((stop.Message, stop.Until), Is.EqualTo(("stopped", (Task<string?>?)null)));
        Assert.That(async () => await park.Until!, Throws.TypeOf<CommandSupersededException>());
        clock.TimeScale = 0.01;

        // safe: parked and closed, or what was left alone said
        await roof.OpenAsync(default);
        Assert.That(await (await agent.Command(CommandKinds.Safe, "c6")).Until!, Is.EqualTo("parked and closed"));
        Assert.That((mount.Read().State, roof.Read().Activity), Is.EqualTo((MountState.Parked, RoofActivity.Closed)));
        options.CloseRoofOnSafe = false;
        await roof.OpenAsync(default);
        Assert.That(await (await agent.Command(CommandKinds.Safe, "c7")).Until!, Is.EqualTo("parked; the enclosure is left as it is"));
        Assert.That(roof.Read().Activity, Is.EqualTo(RoofActivity.Open));

        // a shutter that faults is a refusal with what it reports
        roof.Fault = true;
        Assert.That(async () => await (await agent.Command(CommandKinds.CloseRoof, "c8")).Until!, Throws.InvalidOperationException.With.Message.Contains("error"));
        roof.Fault = false;

        Assert.That(async () => await agent.Command("set_time_scale", "c9"), Throws.TypeOf<NotSupportedException>());
        options.TelemetryOnly = true;
        Assert.That(async () => await agent.Command(CommandKinds.Park, "c10"), Throws.InvalidOperationException.With.Message.Contains("telemetry-only"));
    }

    [Test]
    public async Task MountStateBecomesHourAngleJointsAndMode() {
        var clock = new FakeClock();
        var mount = new FakeMount(clock, 37.8, -122.3);
        var camera = new FakeCamera(clock);
        var wheel = new FakeFilterWheel(clock, "L", "R");
        var roof = new FakeRoof(clock);
        var agent = new Probe(new DeviceSet { Mount = mount, Camera = camera, FilterWheel = wheel, Roof = roof, Focuser = new FakeFocuser { Position = 1234 } });
        var manifest = new Manifest {
            Entities = {
                new Entity { Id = "shed", Kind = EntityKind.Component, Instance = "shed", Properties = { new PropertyInfo { Name = "roof", Joint = "roof" } } },
                new Entity { Id = "m", Kind = EntityKind.Component, Instance = "mount", Properties = { new PropertyInfo { Name = "ra", Joint = "ra" }, new PropertyInfo { Name = "dec", Joint = "dec" } } },
                new Entity { Id = "fw", Kind = EntityKind.Component, Instance = "fw", Parent = "m", Properties = { PropertyInfo.Text("filter") } },
                new Entity { Id = "foc", Kind = EntityKind.Component, Instance = "foc", Parent = "m", Properties = { new PropertyInfo { Name = "focus", Joint = "focus" } } },
                new Entity { Id = "cam", Kind = EntityKind.Component, Instance = "cam", Parent = "m" },
            },
            Instruments = { new InstrumentInfo { Id = "m", Mount = "m", Camera = "cam" } },
            Enclosures = { new EnclosureInfo { Entity = "shed", Opening = { new OpeningInfo { Joint = "roof", Closed = 0, Open = 2400 } } } },
        };
        await agent.Bind(manifest);

        var parked = (await agent.Sample())!;
        Assert.That(parked.State["m"]["mode"].AsText(), Is.EqualTo("parked"));
        Assert.That(parked.State["shed"]["state"].AsText(), Is.EqualTo("closed"));
        Assert.That(parked.State["shed"].ContainsKey("roof"), Is.False, "the state is reported, never the joints that open it; the service poses the twin");
        Assert.That(parked.State["fw"]["filter"].AsText(), Is.EqualTo("L"));
        Assert.That(parked.State["foc"]["focus"].AsDouble(), Is.EqualTo(1234));
        Assert.That(parked.State["cam"]["state"].AsText(), Is.EqualTo("idle"));
        Assert.That(parked.State[Channels.SiteEntityId("site")]["lst_deg"].AsDouble(), Is.Not.Null, "sidereal time comes from the mount");

        await mount.UnparkAsync(default);
        await mount.SlewAsync(37.95, 89.26, default);
        await roof.OpenAsync(default);
        var tracking = (await agent.Sample())!;
        var reading = mount.Read();
        Assert.That(tracking.State["m"]["mode"].AsText(), Is.EqualTo("tracking"));
        Assert.That(tracking.State["m"]["ra"].AsDouble(), Is.EqualTo(Astro.HourAngleDeg(reading.SiderealTimeDeg!.Value, 37.95)).Within(0.01), "the ra joint is the hour angle");
        Assert.That(tracking.State["m"]["dec"].AsDouble(), Is.EqualTo(89.26).Within(1e-9));
        Assert.That(tracking.State["m"]["ra_deg"].AsDouble(), Is.EqualTo(37.95).Within(0.01), "ra_deg is the sky right ascension");
        Assert.That(tracking.State["shed"]["state"].AsText(), Is.EqualTo("open"));
        Assert.That(tracking.State["shed"].ContainsKey("slewing"), Is.False, "a roof does not turn, so it has no bearing flags");

        Assert.That(tracking.State["m"]["dec_deg"].AsDouble(), Is.EqualTo(89.26).Within(1e-9), "sky declination beside the joint");
        Assert.That(tracking.State["m"].ContainsKey("pier_side"), Is.False, "a fork mount has no pier side");

        mount.Connected = false;
        camera.Connected = false;
        var offline = (await agent.Sample())!;
        Assert.That(offline.State.ContainsKey("m"), Is.False, "disconnected devices publish nothing");
        Assert.That(offline.State.ContainsKey("cam"), Is.False);
        Assert.That(offline.State.ContainsKey("shed"), Is.True);
    }

    [Test]
    public async Task GermanEquatorialJointsFollowThePierSide() {
        var clock = new FakeClock();
        var mount = new FakeMount(clock, 37.8, -122.3);
        var agent = new Probe(new DeviceSet { Mount = mount });
        await agent.Bind(new Manifest {
            Entities = {
                new Entity { Id = "g", Kind = EntityKind.Component, Instance = "gem", Properties = {
                    new PropertyInfo { Name = "ra", Joint = "ra" }, new PropertyInfo { Name = "dec", Joint = "dec" },
                    PropertyInfo.Text("pier_side", new[] { "east", "west" }) } },
            },
            Instruments = { new InstrumentInfo { Id = "g", Mount = "g" } },
        });
        Assert.That(agent.Binding.IsGermanEquatorial, Is.True);
        await mount.UnparkAsync(default);
        await mount.SlewAsync(37.95, 20.0, default);
        var reading = mount.Read();
        var ha = Astro.HourAngleDeg(reading.SiderealTimeDeg!.Value, 37.95);

        // the driver says east: the normal pose, joints are the sky pose
        mount.PierSide = PierSide.East;
        var east = (await agent.Sample())!.State["g"];
        Assert.That(east["pier_side"].AsText(), Is.EqualTo("east"));
        Assert.That(east["ra"].AsDouble(), Is.EqualTo(Astro.Wrap180(ha)).Within(0.01));
        Assert.That(east["dec"].AsDouble(), Is.EqualTo(20.0).Within(1e-6));
        Assert.That(east["dec_deg"].AsDouble(), Is.EqualTo(20.0).Within(1e-6));

        // the driver says west: both axes through 180°, the twin carries the tube west of the pier
        mount.PierSide = PierSide.West;
        var west = (await agent.Sample())!.State["g"];
        Assert.That(west["pier_side"].AsText(), Is.EqualTo("west"));
        Assert.That(west["ra"].AsDouble(), Is.EqualTo(Astro.Wrap180(ha + 180.0)).Within(0.01));
        Assert.That(west["dec"].AsDouble(), Is.EqualTo(160.0).Within(1e-6));
        Assert.That(west["dec_deg"].AsDouble(), Is.EqualTo(20.0).Within(1e-6), "sky declination unchanged");
        Assert.That(Astro.GemSky(west["ra"].AsDouble()!.Value, west["dec"].AsDouble()!.Value).DecDeg, Is.EqualTo(20.0).Within(1e-6));

        // the driver cannot say: the usual choice, flipped while east of the meridian
        mount.PierSide = PierSide.Unknown;
        var guessed = (await agent.Sample())!.State["g"];
        Assert.That(guessed["pier_side"].AsText(), Is.EqualTo(ha < 0 ? "west" : "east"));
    }
}
