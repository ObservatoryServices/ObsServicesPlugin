using System.Text.Json;
using NUnit.Framework;
using ObsServices.Core;
using ObsServices.Core.Agent;
using ObsServices.Core.Devices;
using ObsServices.Core.Protocol;

namespace ObsServices.Core.Tests;

/// <summary>The wire contract, mirroring the service's own `wire.rs` and protocol unit tests.</summary>
public class ProtocolTests {
    [Test]
    public void StateMessagesRoundTripTagged() {
        var m = new StateMsg(1.0);
        m.Set("m1", "ra", 12.5).Set("c1", "state", "idle").Set("c1", "cooler", true);
        var json = ProtocolJson.Encode(m);

        Assert.That(json, Does.StartWith("{\"type\":\"state\""));
        Assert.That(json, Does.Contain("\"m1\":{\"ra\":12.5}"));
        Assert.That(json, Does.Contain("\"state\":\"idle\""));
        Assert.That(json, Does.Contain("\"cooler\":true"));

        var back = (StateMsg)ProtocolJson.DecodeUp(json);
        Assert.That(back.T, Is.EqualTo(1.0));
        Assert.That(back.State["m1"]["ra"].AsDouble(), Is.EqualTo(12.5));
        Assert.That(back.State["c1"]["state"].AsText(), Is.EqualTo("idle"));
        Assert.That(back.State["c1"]["cooler"].AsBool(), Is.True);
        Assert.That(back.Flat().Select(kv => kv.Key), Is.EquivalentTo(new[] { "m1.ra", "c1.state", "c1.cooler" }));
    }

    [Test]
    public void HelloCarriesIdentityAndDeclaredEntities() {
        var hello = new Hello {
            Agent = "nina",
            Version = "1.0.0.0",
            Capabilities = { "mount", "camera" },
            Entities = { new Entity { Id = "dev-1", Kind = EntityKind.Device, Name = "weather", Properties = { PropertyInfo.Number("sky_temp_c", "C", "Sky temperature") } } },
        };
        var json = ProtocolJson.Encode(hello);
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.That(root.GetProperty("type").GetString(), Is.EqualTo("hello"));
        Assert.That(root.GetProperty("protocol").GetInt32(), Is.EqualTo(13));
        Assert.That(root.GetProperty("entities")[0].GetProperty("kind").GetString(), Is.EqualTo("device"));
        Assert.That(root.GetProperty("entities")[0].GetProperty("properties")[0].GetProperty("type").GetString(), Is.EqualTo("number"));
        Assert.That(root.GetProperty("entities")[0].GetProperty("properties")[0].GetProperty("unit").GetString(), Is.EqualTo("C"));
        Assert.That(root.GetProperty("entities")[0].TryGetProperty("parent", out _), Is.False, "nulls are omitted");
    }

    [Test]
    public void TaskUpdatesAreStateWrites() {
        var up = StateMsg.TaskUpdate("t1", ObservationStatus.Running, 0.5, "half", 2.0);

        Assert.That(up.State["t1"]["status"].AsText(), Is.EqualTo("running"));
        Assert.That(up.State["t1"]["progress"].AsDouble(), Is.EqualTo(0.5));
        Assert.That(ObservationStatusExtensions.Parse("running"), Is.EqualTo(ObservationStatus.Running));
        Assert.That(ObservationStatusExtensions.Parse("flying"), Is.Null);
        Assert.That(ObservationStatus.Completed.IsTerminal(), Is.True);
        Assert.That(ObservationStatus.Accepted.IsTerminal(), Is.False);
    }

    [Test]
    public void AckAndEventSerializeWithSnakeCaseNames() {
        // every answer says how far it got (v13): there is no `ok`
        var ack = ProtocolJson.Encode(new Ack { CommandId = "c1", Status = SetStatus.Rejected, Message = "no", T = 3.0 });
        Assert.That(ack, Is.EqualTo("{\"type\":\"ack\",\"command_id\":\"c1\",\"message\":\"no\",\"status\":\"rejected\",\"t\":3}"));
        var stale = ProtocolJson.Encode(new Ack { CommandId = "c3", Status = SetStatus.Stale, Message = "too far", Seen = 12, T = 1.0 });
        Assert.That(stale, Does.Contain("\"status\":\"stale\"").And.Contain("\"seen\":12"));

        var ev = ProtocolJson.Encode(new Event { T = 4.0, Level = Level.Warn, Message = "roof stuck" });
        Assert.That(ev, Is.EqualTo("{\"type\":\"event\",\"t\":4,\"level\":\"warn\",\"message\":\"roof stuck\"}"));
    }

    /// <summary>The service's own wire test (<c>a_command_may_carry_an_envelope_and_a_journal_answers_in_statuses_of_its_own</c>).</summary>
    [Test]
    public void ACommandCarriesAnEnvelopeV13() {
        var json = """{"type":"command","id":"c1","kind":"park","env":{"lane":"park","seq":3,"good_for_ms":9500,"age_ms":500,"session":77,"class":"safe_to_repeat","safer":true}}""";
        var c = (Command)ProtocolJson.DecodeDown(json);
        Assert.That((c.Id, c.Kind, c.Args.ContainsKey("env")), Is.EqualTo(("c1", "park", false)), "the envelope is not an argument");
        var e = c.Env!;
        Assert.That((e.Lane, e.Seq, e.GoodForMs, e.AgeMs, e.Session, e.Class, e.Safer, e.Earlier), Is.EqualTo(("park", 3UL, 9500UL, 500UL, 77UL, CommandClass.SafeToRepeat, true, false)));

        // an envelope that says nothing of its class is not safe to repeat
        var bare = (Command)ProtocolJson.DecodeDown("""{"type":"command","id":"c2","kind":"open_roof","env":{"good_for_ms":1,"session":1,"class":"not_safe_to_repeat","earlier":true}}""");
        Assert.That((bare.Env!.Class, bare.Env.Lane, bare.Env.Safer, bare.Env.Earlier), Is.EqualTo((CommandClass.NotSafeToRepeat, (string?)null, false, true)));
        var set = (Command)ProtocolJson.DecodeDown("""{"type":"command","id":"s1","kind":"set","entity":"m","values":{"ra_deg":1.5},"env":{"lane":"m.ra_deg","seq":1,"good_for_ms":5000,"session":2,"class":"safe_to_repeat"}}""");
        Assert.That((set.SetEntity, set.SetValues().Keys.Single(), set.Env!.Lane), Is.EqualTo(("m", "ra_deg", "m.ra_deg")));

        Assert.That(new[] { SetStatus.Unknown, SetStatus.Expired, SetStatus.Stale }.Select(x => ProtocolJson.Encode(new Ack { CommandId = "x", Status = x, T = 1 })), Has.Some.Contains("\"unknown\"").And.Some.Contains("\"expired\"").And.Some.Contains("\"stale\""));
        Assert.That((SetStatus.Stale.IsTerminal(), SetStatus.Accepted.IsTerminal(), SetStatus.Unknown.IsTerminal(), SetStatus.Expired.IsTerminal()), Is.EqualTo((false, false, true, true)));
    }

    [Test]
    public void WelcomeDecodesTheManifest() {
        const string json = """
            {"type":"welcome","site_id":"oakland","server_time":1700000000.5,"manifest":{
              "entities":[
                {"id":"s","kind":"site","name":"Oakland","properties":[{"name":"lst_deg","type":"number","unit":"deg"}]},
                {"id":"m","kind":"component","name":"mount","component":"gem_mount","instance":"mount",
                 "properties":[{"name":"ra","joint":"ra"},{"name":"dec","joint":"dec"},{"name":"mode","type":"text","values":["parked","tracking"]}]},
                {"id":"o","kind":"component","name":"ota","instance":"ota","parent":"m","properties":[]},
                {"id":"c","kind":"component","name":"cam","instance":"cam","parent":"o","properties":[{"name":"state","type":"text"}]}
              ],
              "instruments":[{"id":"m","name":"mount","mount":"m","optics":"o","camera":"c"}]}}
            """;
        var welcome = (Welcome)ProtocolJson.DecodeDown(json);

        Assert.That(welcome.SiteId, Is.EqualTo("oakland"));
        Assert.That(welcome.ServerTime, Is.EqualTo(1700000000.5));
        var manifest = welcome.Manifest;
        Assert.That(manifest.Entity("m")!.Joints(), Is.EqualTo(new[] { "ra", "dec" }));
        Assert.That(manifest.Entity("m")!.Property("mode")!.Kind, Is.EqualTo(PropertyKind.Text));
        Assert.That(manifest.Instance("cam")!.Id, Is.EqualTo("c"));
        Assert.That(manifest.Under("m").Select(e => e.Id), Is.EquivalentTo(new[] { "o", "c" }));
        Assert.That(manifest.Instrument("mount")!.Camera, Is.EqualTo("c"));
        Assert.That(manifest.OfKind(EntityKind.Site).Single().Id, Is.EqualTo("s"));
    }

    [Test]
    public void DownMessagesDecodeByTag() {
        var assign = (TaskAssign)ProtocolJson.DecodeDown("""{"type":"task_assign","id":"t1","name":"M31","instrument":"m","target":{"name":"M31","ra_deg":10.68,"dec_deg":41.27},"sequence":[{"filter":"Ha","seconds":300,"count":6},{"seconds":120}],"constraints":{"min_altitude_deg":30,"priority":2}}""");
        Assert.That(assign.Task.Id, Is.EqualTo("t1"));
        Assert.That(assign.Task.Target.RaDeg, Is.EqualTo(10.68));
        Assert.That(assign.Task.Sequence[1].Filter, Is.EqualTo("L"), "filter defaults to L");
        Assert.That(assign.Task.Sequence[1].Count, Is.EqualTo(1), "count defaults to 1");
        Assert.That(assign.Task.Constraints.MinAltitudeDeg, Is.EqualTo(30));
        Assert.That(assign.Task.Constraints.Earliest, Is.Null);
        Assert.That(assign.Task.TotalExposureSeconds, Is.EqualTo(300 * 6 + 120));
        Assert.That(assign.Task.TotalFrames, Is.EqualTo(7));

        var cancel = (TaskCancel)ProtocolJson.DecodeDown("""{"type":"task_cancel","task_id":"t1"}""");
        Assert.That(cancel.TaskId, Is.EqualTo("t1"));

        var plan = (Plan)ProtocolJson.DecodeDown("""{"type":"plan","instrument":null,"order":["a","b"]}""");
        Assert.That(plan.Instrument, Is.Null);
        Assert.That(plan.Order, Is.EqualTo(new[] { "a", "b" }));

        var manifest = (ManifestUpdate)ProtocolJson.DecodeDown("""{"type":"manifest","entities":[{"id":"x","kind":"device","name":"x"}],"instruments":[]}""");
        Assert.That(manifest.Manifest.Entities.Single().Kind, Is.EqualTo(EntityKind.Device));
    }

    [Test]
    public void CommandsCarryTheirKindAndFlattenedArguments() {
        var park = (Command)ProtocolJson.DecodeDown("""{"type":"command","id":"c1","kind":"park"}""");
        Assert.That(park.Kind, Is.EqualTo(CommandKinds.Park));
        Assert.That(park.TimeScaleFactor, Is.Null);

        var scale = (Command)ProtocolJson.DecodeDown("""{"type":"command","id":"c2","kind":"set_time_scale","factor":30}""");
        Assert.That(scale.Kind, Is.EqualTo(CommandKinds.SetTimeScale));
        Assert.That(scale.TimeScaleFactor, Is.EqualTo(30.0));
        Assert.That(scale.Args.Keys, Is.EquivalentTo(new[] { "factor" }), "id and kind are typed, the rest is arguments");

        // what the service's serde emits, reproduced for the round trip
        var json = ProtocolJson.Encode(new Command { Id = "c2", Kind = "set_time_scale", Args = { ["factor"] = JsonSerializer.SerializeToElement(30.0) } });
        Assert.That(json, Is.EqualTo("{\"type\":\"command\",\"id\":\"c2\",\"kind\":\"set_time_scale\",\"factor\":30}"));
    }

    [Test]
    public void SetCommandsAndTheirAcksMatchTheServiceWire() {
        // what the service sends: `{"type":"command","id":"c2","kind":"set","entity":"m1","values":{"ra":12.5,"dec":-5.4}}`
        var set = (Command)ProtocolJson.DecodeDown("""{"type":"command","id":"c2","kind":"set","entity":"m1","values":{"ra":12.5,"dec":-5.4,"mode":"tracking","on":true}}""");
        Assert.That(set.Kind, Is.EqualTo(CommandKinds.Set));
        Assert.That(set.SetEntity, Is.EqualTo("m1"));
        var values = set.SetValues();
        Assert.That(values["ra"].AsDouble(), Is.EqualTo(12.5));
        Assert.That(values["mode"].AsText(), Is.EqualTo("tracking"));
        Assert.That(values["on"].AsBool(), Is.True);
        Assert.That(((Command)ProtocolJson.DecodeDown("""{"type":"command","id":"c","kind":"park"}""")).SetValues(), Is.Empty);

        var done = ProtocolJson.Encode(Ack.ForSet("c2", SetStatus.Done, "reached", new Dictionary<string, Value> { ["ra"] = 12.49 }, 3.0));
        Assert.That(done, Is.EqualTo("{\"type\":\"ack\",\"command_id\":\"c2\",\"message\":\"reached\",\"status\":\"done\",\"observed\":{\"ra\":12.49},\"t\":3}"));
        var busy = ProtocolJson.Encode(Ack.ForSet("c3", SetStatus.Busy, "a task is running", null, 4.0));
        Assert.That(busy, Does.Not.Contain("\"ok\"").And.Contain("\"status\":\"busy\"").And.Not.Contain("observed"));
        Assert.That(SetReply.Unsupported().Status, Is.EqualTo(SetStatus.Unsupported));
    }

    [Test]
    public void EntitiesAnnotationsAndProgramsAreV4() {
        var entities = ProtocolJson.Encode(new EntitiesMsg { Entities = { new Entity { Id = "w1", Kind = EntityKind.Component, Name = "wheel", Properties = { PropertyInfo.Text("filter", new[] { "L", "Ha" }, "Filter in the light path").AsWritable() } } } });
        Assert.That(entities, Does.StartWith("{\"type\":\"entities\",\"entities\":[{\"id\":\"w1\""));
        Assert.That(entities, Does.Contain("\"writable\":true"));
        var back = (EntitiesMsg)ProtocolJson.DecodeUp(entities);
        Assert.That(back.Entities[0].Properties[0].IsWritable, Is.True);

        var plain = new PropertyInfo { Name = "ra" };
        Assert.That(ProtocolJson.Encode(new EntitiesMsg { Entities = { new Entity { Id = "x", Properties = { plain } } } }), Does.Not.Contain("writable"), "unstated stays absent");

        var assign = (TaskAssign)ProtocolJson.DecodeDown("""{"type":"task_assign","id":"t","name":"M57","target":{"name":"M 57","ra_deg":283.4,"dec_deg":33.03},"sequence":[{"filter":"Ha","seconds":30,"count":3,"filters":{"w1":"Ha","w2":"ND3"}}],"program":{"id":"prg_1","format":"nina.sequence","revision":2,"sha256":"ab","body":"{}"}}""");
        var p = assign.Task.Program!;
        Assert.That((p.Id, p.Format, p.Revision, p.Sha256, p.Body), Is.EqualTo(("prg_1", "nina.sequence", 2L, "ab", "{}")));
        Assert.That(assign.Task.NeedsCapability, Is.EqualTo("program:nina.sequence"));
        Assert.That(ProgramRef.CapabilityFormat("program:ekos.esq"), Is.EqualTo("ekos.esq"));
        Assert.That(ProgramRef.CapabilityFormat("slew"), Is.Null);
        Assert.That(ProgramRef.CapabilityFormat("program:"), Is.Null);
        var e = assign.Task.Sequence[0];
        Assert.That(e.FilterFor("w1"), Is.EqualTo("Ha"));
        Assert.That(e.FilterFor("w9"), Is.Null, "a wheel the exposure does not name stays put");
        Assert.That(new Exposure { Filter = "L" }.FilterFor("w9"), Is.EqualTo("L"), "no per-wheel map: the label is the choice");

        var minimal = (TaskAssign)ProtocolJson.DecodeDown("""{"type":"task_assign","id":"t","name":"n","target":{"name":"x","ra_deg":0,"dec_deg":0},"program":{"id":"p","format":"python.script"}}""");
        Assert.That((minimal.Task.Program!.Revision, minimal.Task.Program.Sha256, minimal.Task.Program.Body), Is.EqualTo((0L, "", (string?)null)));
        Assert.That(ProtocolJson.Version, Is.EqualTo(13));
    }

    [Test]
    public void ImageMessagesAreV6() {
        var inventory = new ImageInventory { Frames = { new InventoryFrame { Hash = new string('a', 64), Bytes = 2880 } }, FreeBytes = 1L << 40 };
        var json = ProtocolJson.Encode(inventory);
        Assert.That(json, Is.EqualTo("{\"type\":\"image_inventory\",\"frames\":[{\"hash\":\"" + new string('a', 64) + "\",\"bytes\":2880}],\"free_bytes\":1099511627776}"));
        Assert.That(ProtocolJson.DecodeUp(json), Is.InstanceOf<ImageInventory>());

        var captured = new ImageCaptured { Hash = new string('b', 64), Bytes = 10, Kind = ImageKind.Dark, Camera = "cam", CapturedAt = 1.5, ExposureS = 2, Width = 2, Height = 1, Bitpix = 16, Filters = { ["w"] = "Ha" }, Stats = new ImageStats { Median = 500 } };
        json = ProtocolJson.Encode(captured);
        Assert.That(json, Does.StartWith("{\"type\":\"image_captured\",\"hash\":\"bbbb"));
        Assert.That(json, Does.Contain("\"kind\":\"dark\"").And.Contain("\"filters\":{\"w\":\"Ha\"}").And.Contain("\"stats\":{\"median\":500}"));
        Assert.That(json, Does.Not.Contain("preview_png").And.Not.Contain("task_id"), "nulls are left out");
        var back = (ImageCaptured)ProtocolJson.DecodeUp(json);
        Assert.That((back.Kind, back.Filters["w"], back.Stats!.Median, back.Stats.Sigma), Is.EqualTo((ImageKind.Dark, "Ha", 500.0, (double?)null)));

        var grant = (ImageGrant)ProtocolJson.DecodeDown("{\"type\":\"image_grant\",\"hashes\":[\"h1\"],\"upload_url\":\"http://x/agent/s/images/\",\"token\":\"tcg_1\",\"expires_at\":99.5,\"max_concurrency\":2,\"max_chunk\":8388608}");
        Assert.That((grant.Hashes[0], grant.UploadUrl, grant.Token, grant.ExpiresAt, grant.MaxConcurrency, grant.MaxChunk, grant.RateBps), Is.EqualTo(("h1", "http://x/agent/s/images/", "tcg_1", 99.5, 2, 8388608L, (long?)null)));
        var release = (ImageRelease)ProtocolJson.DecodeDown("{\"type\":\"image_release\",\"hashes\":[\"h1\",\"h2\"]}");
        Assert.That(release.Hashes, Is.EqualTo(new[] { "h1", "h2" }));

        Assert.That(Images.IsHash(new string('0', 64)), Is.True);
        Assert.That(Images.IsHash(new string('A', 64)), Is.False, "lowercase only");
        Assert.That(ImageKindExtensions.ParseImageKind("DARKFLAT"), Is.EqualTo(ImageKind.Dark));
        Assert.That(ImageKindExtensions.ParseImageKind("SNAPSHOT"), Is.EqualTo(ImageKind.Other));
        Assert.That(ProtocolJson.Version, Is.EqualTo(13));
    }

    [Test]
    public void MovingTargetsAreV5() {
        // a v4 target (no body) still parses and writes no body
        var plain = (TaskAssign)ProtocolJson.DecodeDown("""{"type":"task_assign","id":"t","name":"n","target":{"name":"M31","ra_deg":10,"dec_deg":41}}""");
        Assert.That(plain.Task.Target.Body, Is.Null);
        Assert.That(plain.Task.Target.Capability, Is.Null);
        Assert.That(ProtocolJson.Encode(plain), Does.Not.Contain("body"));

        var sat = (TaskAssign)ProtocolJson.DecodeDown("""{"type":"task_assign","id":"t","name":"ISS","target":{"name":"ISS","ra_deg":1,"dec_deg":2,"body":{"kind":"tle","norad_id":25544,"line1":"1 25544U","line2":"2 25544","epoch":1.5}}}""");
        var b = sat.Task.Target.Body!;
        Assert.That((b.Kind, b.NoradId, b.Line1, b.Line2, b.Epoch), Is.EqualTo(("tle", 25544L, "1 25544U", "2 25544", 1.5)));
        Assert.That(sat.Task.Target.Capability, Is.EqualTo("target:tle"));
        Assert.That(sat.Task.RequiredCapabilities, Is.EqualTo(new[] { "target:tle" }));
        Assert.That(Body.CapabilityKind("target:major"), Is.EqualTo("major"));
        Assert.That(Body.CapabilityKind("program:x"), Is.Null);

        var moon = (TaskAssign)ProtocolJson.DecodeDown("""{"type":"task_assign","id":"t","name":"Moon","target":{"name":"Moon","ra_deg":1,"dec_deg":2,"body":{"kind":"major","body":"moon"}}}""");
        Assert.That(moon.Task.Target.Body!.BodyName, Is.EqualTo("moon"));
        Assert.That(ProtocolJson.Encode(moon), Does.Contain("\"body\":{\"kind\":\"major\",\"body\":\"moon\"}"));

        var eph = (TaskAssign)ProtocolJson.DecodeDown("""{"type":"task_assign","id":"t","name":"c","target":{"name":"c","ra_deg":359,"dec_deg":10,"body":{"kind":"ephemeris","points":[{"t":0,"ra_deg":359,"dec_deg":10},{"t":100,"ra_deg":1,"dec_deg":12}]}}}""");
        Assert.That(eph.Task.Target.Body!.Interpolate(50), Is.EqualTo((0.0, 11.0)));
        Assert.That(eph.Task.Target.Body!.Interpolate(101), Is.Null);

        var altaz = (TaskAssign)ProtocolJson.DecodeDown("""{"type":"task_assign","id":"t","name":"f","target":{"name":"f","ra_deg":0,"dec_deg":0,"body":{"kind":"altaz","alt_deg":70,"az_deg":0}}}""");
        Assert.That((altaz.Task.Target.Body!.AltDeg, altaz.Task.Target.Body!.AzDeg), Is.EqualTo((70.0, 0.0)));
    }

    [Test]
    public void UnknownTagsAreRejected() {
        Assert.Throws<JsonException>(() => ProtocolJson.DecodeDown("""{"type":"teleport","to":"mars"}"""));
        Assert.Throws<JsonException>(() => ProtocolJson.DecodeDown("""{"no":"type"}"""));
    }

    [Test]
    public void ChannelsSplitOnTheLastDot() {
        Assert.That(Channels.Channel("abc", "ra"), Is.EqualTo("abc.ra"));
        Assert.That(Channels.SplitChannel("abc.def.ra"), Is.EqualTo(("abc.def", "ra")));
        Assert.That(Channels.SplitChannel("ra"), Is.EqualTo(("", "ra")));
    }

    [Test]
    public void DerivedEntityIdsMatchTheService() {
        // reference values from observatory.channels (Python) for site "oakland"
        Assert.That(Channels.SiteEntityId("oakland"), Is.EqualTo("077a09d4-4235-5f8d-b22c-d1fab8d6d136"));
        Assert.That(Channels.AgentEntityId("oakland"), Is.EqualTo("3601a47d-ef2c-5793-8be0-53035257c6fe"));
        Assert.That(Channels.DeviceEntityId("oakland", "weather"), Is.EqualTo("5e54b3b1-f289-5b0a-88a0-77985a3d924f"));
    }

    [Test]
    public void LogLinesAndTheVerbosityMessageAreV8() {
        var line = new LogLine { T = 5.5, Seq = 3, Source = "plugin.camera", Msg = "exposing" };
        Assert.That(JsonSerializer.Serialize(line, ProtocolJson.Options), Is.EqualTo("{\"t\":5.5,\"seq\":3,\"level\":\"info\",\"source\":\"plugin.camera\",\"msg\":\"exposing\"}"), "level defaults to info; task, entity and fields are left out when absent");
        var back = JsonSerializer.Deserialize<LogLine>("{\"t\":5.5,\"seq\":3,\"source\":\"nina\",\"msg\":\"m\",\"task\":\"t1\",\"fields\":{\"n\":2}}", ProtocolJson.Options)!;
        Assert.That((back.Level, back.Task, back.Fields!["n"]!.ToString()), Is.EqualTo((LogLevel.Info, "t1", "2")));
        Assert.That(LogLevel.Trace < LogLevel.Debug && LogLevel.Warn < LogLevel.Error);

        var ack = JsonSerializer.Deserialize<LogAck>("{\"run\":\"r1\",\"ack\":9,\"stored\":4,\"floor\":\"warn\",\"floor_until\":99.5}", ProtocolJson.Options)!;
        Assert.That((ack.Ack, ack.Stored, ack.Floor, ack.FloorUntil, ack.RetryAfterS), Is.EqualTo((9L, 4, (LogLevel?)LogLevel.Warn, (double?)99.5, (double?)null)));

        var down = (LogLevelRequest)ProtocolJson.DecodeDown("{\"type\":\"log_level\",\"source\":\"plugin\",\"level\":\"trace\",\"until\":99.0}");
        Assert.That((down.Source, down.Level, down.Until), Is.EqualTo(("plugin", LogLevel.Trace, 99.0)));
        Assert.That(ProtocolJson.Encode(down), Is.EqualTo("{\"type\":\"log_level\",\"source\":\"plugin\",\"level\":\"trace\",\"until\":99}"));

        Assert.That(Logs.CleanSource("  Plugin.Camera!"), Is.EqualTo("plugin.camera-"));
        Assert.That(Logs.Covers("plugin", "plugin.camera"), Is.True);
        Assert.That(Logs.Covers("plugin", "plugins"), Is.False);
        Assert.That(Logs.Capability, Is.EqualTo("logs"));
        Assert.That(ProtocolJson.Version, Is.EqualTo(13));
    }

    [Test]
    public void TaskKnobsAndParametersAreV8() {
        var assign = (TaskAssign)ProtocolJson.DecodeDown("""{"type":"task_assign","id":"t","name":"n","target":{"name":"M 34","ra_deg":10,"dec_deg":41,"rotation_deg":12.5},"sequence":[{"filter":"Ha","seconds":300,"count":2,"binning":2,"gain":100,"offset":10,"readout_mode":1}],"guide":false,"dither_every":3,"parameters":{"Program":"survey","depth":"deep"}}""");
        var t = assign.Task;
        Assert.That(t.Target.RotationDeg, Is.EqualTo(12.5));
        Assert.That((t.Sequence[0].Binning, t.Sequence[0].Gain, t.Sequence[0].Offset, t.Sequence[0].ReadoutMode), Is.EqualTo(((int?)2, (int?)100, (int?)10, (int?)1)));
        Assert.That((t.Guide, t.DitherEvery), Is.EqualTo(((bool?)false, (int?)3)));
        var p = TaskPlan.ParametersOf(t);
        Assert.That((p["program"], p["DEPTH"], p["guide"], p["dither_every"], p["rotation_deg"], p["target"]), Is.EqualTo(("survey", "deep", "no", "3", "12.5", "M 34")), "free parameters, typed knobs under fixed names, case-insensitive");

        var plain = (TaskAssign)ProtocolJson.DecodeDown("""{"type":"task_assign","id":"t","name":"n","target":{"name":"x","ra_deg":0,"dec_deg":0},"sequence":[{"filter":"L","seconds":1}]}""");
        Assert.That((plain.Task.Target.RotationDeg, plain.Task.Sequence[0].Binning, plain.Task.Guide, plain.Task.Parameters), Is.EqualTo(((double?)null, (int?)null, (bool?)null, (Dictionary<string, string>?)null)), "all optional");
        Assert.That(TaskPlan.ParametersOf(plain.Task).ContainsKey("guide"), Is.False);
    }

    /// <summary>v9: an exposure may ask for a binning mode and a part of the sensor; both absent read and write as before.</summary>
    [Test]
    public void BinningModesAndPartsOfTheSensorAreV9() {
        var assign = (TaskAssign)ProtocolJson.DecodeDown("""{"type":"task_assign","id":"t","name":"n","target":{"name":"x","ra_deg":0,"dec_deg":0},"sequence":[{"filter":"L","seconds":30,"count":2,"binning":2,"roi":{"x":100,"y":50,"width":800,"height":600}},{"filter":"R","seconds":30}]}""");
        var (binned, plain) = (assign.Task.Sequence[0], assign.Task.Sequence[1]);
        Assert.That(binned.Binning, Is.EqualTo(2));
        Assert.That(binned.Roi, Is.EqualTo(new Roi(100, 50, 800, 600)));
        Assert.That(binned.Roi!.Text(), Is.EqualTo("100,50,800,600"));
        Assert.That((plain.Binning, plain.Roi), Is.EqualTo(((int?)null, (Roi?)null)), "an exposure written before v9 still reads");

        var roundTrip = System.Text.Json.JsonSerializer.Serialize(binned, ProtocolJson.Options);
        Assert.That(roundTrip, Does.Contain("\"binning\":2").And.Contain("\"roi\":{\"x\":100,\"y\":50,\"width\":800,\"height\":600}"));
        Assert.That(System.Text.Json.JsonSerializer.Serialize(plain, ProtocolJson.Options), Does.Not.Contain("binning").And.Not.Contain("roi"), "absent, not null, when nothing is asked");

        // a part is checked the way the service checks it
        var roi = new Roi(100, 50, 800, 600);
        Assert.That(roi.Check(900, 650), Is.Null);
        Assert.That(roi.Check(), Is.Null, "a sensor of unknown size checks the shape only");
        Assert.That(roi.Check(899, 650), Does.Contain("does not lie within"));
        Assert.That(new Roi(0, 0, 8, 600).Check(), Does.Contain("at least"));
        Assert.That(Roi.Parse("100, 50, 800, 600"), Is.EqualTo(roi));
        Assert.That((Roi.Parse("full"), Roi.Parse(""), Roi.Parse("1,2,3")), Is.EqualTo(((Roi?)null, (Roi?)null, (Roi?)null)));

        // a camera's modes as its property writes them
        Assert.That(new[] { "1x1", "2X2", " 3 × 3 ", "4" }.Select(Channels.BinningOf), Is.EqualTo(new int?[] { 1, 2, 3, 4 }));
        Assert.That(new[] { "2x1", "0x0", "17x17", "fast" }.Select(Channels.BinningOf), Is.EqualTo(new int?[] { null, null, null, null }), "not square, or not a mode");
        Assert.That(Channels.BinningMode(2), Is.EqualTo("2x2"));

        // the asks become task parameters when the exposures agree
        var p = TaskPlan.ParametersOf(assign.Task);
        Assert.That((p["binning"], p["roi"]), Is.EqualTo(("2", "100,50,800,600")));
        assign.Task.Sequence[1].Binning = 4;
        Assert.That(TaskPlan.ParametersOf(assign.Task).ContainsKey("binning"), Is.False, "two modes in one task: no single answer");
        Assert.That(ProtocolJson.Version, Is.EqualTo(13));
    }

    /// <summary>v10: the manifest names the site's enclosures, each with the joints that open it and, for a dome, its bearing property.</summary>
    [Test]
    public void TheManifestNamesTheSitesEnclosuresV10() {
        var welcome = (Welcome)ProtocolJson.DecodeDown("""{"type":"welcome","site_id":"s","server_time":1,"manifest":{"entities":[],"instruments":[],"enclosures":[{"entity":"dome-1","opening":[{"joint":"shutter","closed":0.0,"open":82.5},{"joint":"dropout","closed":0.0,"open":90.0}],"azimuth":"azimuth"},{"entity":"roof-1","opening":[{"joint":"roof","closed":0.0,"open":4600.0}]}]}}""");
        var m = welcome.Manifest;
        Assert.That(m.Enclosure("dome-1")!.Azimuth, Is.EqualTo("azimuth"));
        Assert.That(m.Enclosure("dome-1")!.Opening.Select(o => (o.Joint, o.Closed, o.Open)), Is.EqualTo(new[] { ("shutter", 0.0, 82.5), ("dropout", 0.0, 90.0) }));
        Assert.That((m.Enclosure("roof-1")!.Azimuth, m.Enclosure("roof-1")!.Opening[0].Open), Is.EqualTo(((string?)null, 4600.0)), "a roof has no bearing");
        Assert.That(m.Enclosure("pier"), Is.Null);
        var before = (Welcome)ProtocolJson.DecodeDown("""{"type":"welcome","site_id":"s","server_time":1,"manifest":{"entities":[],"instruments":[]}}""");
        Assert.That(before.Manifest.Enclosures, Is.Empty, "a manifest written before v10, and a site under open sky, have none");
        Assert.That(Channels.RoofStates, Is.EqualTo(new[] { "closed", "opening", "open", "closing", "error" }));
        Assert.That((Channels.EnclosureSlewing, Channels.EnclosureFollowing, Channels.EnclosureAtPark, Channels.EnclosureAtHome), Is.EqualTo(("slewing", "following", "at_park", "at_home")));
        Assert.That(ObservatoryAgent.RoofStateOf(RoofActivity.Unknown), Is.EqualTo("error"), "not knowing is not closed");
        Assert.That(ProtocolJson.Version, Is.EqualTo(13));
    }

    /// <summary>v11: the manifest lists every outlet of every power switch with what the site says it feeds.</summary>
    [Test]
    public void TheManifestListsPowerSwitchesV11() {
        var welcome = (Welcome)ProtocolJson.DecodeDown("""{"type":"welcome","site_id":"s","server_time":1,"manifest":{"entities":[],"instruments":[],"power":[{"entity":"sw","outlets":[{"outlet":1,"property":"outlet_1","name":"camera","feeds":["cam"]},{"outlet":2,"property":"outlet_2","name":"site computer","critical":true},{"outlet":3,"property":"outlet_3"}]}]}}""");
        var sw = welcome.Manifest.PowerSwitch("sw")!;
        Assert.That(sw.Outlets.Select(o => (o.Outlet, o.Property, o.Name, o.Critical)), Is.EqualTo(new[] { (1, "outlet_1", (string?)"camera", false), (2, "outlet_2", (string?)"site computer", true), (3, "outlet_3", (string?)null, false) }));
        Assert.That(sw.Outlets[0].Feeds, Is.EqualTo(new[] { "cam" }));
        Assert.That(welcome.Manifest.PowerSwitch("cam"), Is.Null);
        Assert.That((Channels.PowerOn, Channels.PowerOff, Channels.PowerCycle, Channels.PowerOutlet(3)), Is.EqualTo(("on", "off", "cycle", "outlet_3")));
        Assert.That((Channels.PowerOutletOf("outlet_12"), Channels.PowerOutletOf("outlet_0"), Channels.PowerOutletOf("outlet_x"), Channels.PowerOutletOf("state")), Is.EqualTo(((int?)12, (int?)null, (int?)null, (int?)null)));
    }

    /// <summary>v12: an agent says what it reaches, the manifest says what each is bound to, the welcome says which agent this is.</summary>
    [Test]
    public void EndpointsAndBindingsAreV12() {
        var up = new EndpointsMsg {
            Endpoints = {
                new Endpoint { Key = "camera:ASCOM.X.Camera", Role = Endpoint.Camera, Label = "X camera", Identity = { new Identity(IdentityBy.Network, "uid-1"), new Identity(IdentityBy.Driver, "ASCOM.X.Camera") }, Facts = { ["sensor_w"] = 6248, ["model"] = "X" } },
                new Endpoint { Key = "filter_wheel:w", Role = Endpoint.FilterWheel, Slots = { "Filter 1", "Filter 2" }, Present = false },
            },
        };
        using var doc = JsonDocument.Parse(ProtocolJson.Encode(up));
        var root = doc.RootElement;
        Assert.That(root.GetProperty("type").GetString(), Is.EqualTo("endpoints"));
        var cam = root.GetProperty("endpoints")[0];
        Assert.That((cam.GetProperty("key").GetString(), cam.GetProperty("role").GetString(), cam.GetProperty("present").GetBoolean()), Is.EqualTo(("camera:ASCOM.X.Camera", "camera", true)));
        Assert.That(cam.GetProperty("identity").EnumerateArray().Select(i => (i.GetProperty("by").GetString(), i.GetProperty("value").GetString())), Is.EqualTo(new[] { ("network", "uid-1"), ("driver", "ASCOM.X.Camera") }));
        Assert.That((cam.GetProperty("facts").GetProperty("sensor_w").GetDouble(), cam.GetProperty("facts").GetProperty("model").GetString()), Is.EqualTo((6248.0, "X")));
        Assert.That(root.GetProperty("endpoints")[1].GetProperty("slots").EnumerateArray().Select(x => x.GetString()), Is.EqualTo(new[] { "Filter 1", "Filter 2" }));
        Assert.That(root.GetProperty("endpoints")[1].GetProperty("present").GetBoolean(), Is.False);
        Assert.That(((EndpointsMsg)ProtocolJson.DecodeUp(ProtocolJson.Encode(up))).Endpoints[0].Identity[0], Is.EqualTo(new Identity(IdentityBy.Network, "uid-1")));
        Assert.That(Endpoint.Roles, Is.EqualTo(new[] { "mount", "camera", "focuser", "filter_wheel", "rotator", "enclosure", "power_switch", "sequencer", "weather", "safety", "guider" }));
        Assert.That(Endpoint.Capability, Is.EqualTo("endpoints"));

        var welcome = (Welcome)ProtocolJson.DecodeDown("""{"type":"welcome","site_id":"s","server_time":1,"agent":"tok-7","manifest":{"entities":[],"instruments":[],"bindings":[{"entity":"fw","agent":"tok-7","endpoint":"filter_wheel:w","slots":["L","R"]},{"entity":"cam","agent":"other","endpoint":"camera:c"}]}}""");
        Assert.That(welcome.Agent, Is.EqualTo("tok-7"));
        Assert.That(welcome.Manifest.BoundTo("tok-7", "filter_wheel:w")!.Slots, Is.EqualTo(new[] { "L", "R" }));
        Assert.That(welcome.Manifest.BoundTo("tok-7", "camera:c"), Is.Null, "another agent's");
        var before = (Welcome)ProtocolJson.DecodeDown("""{"type":"welcome","site_id":"s","server_time":1,"manifest":{"entities":[],"instruments":[]}}""");
        Assert.That((before.Agent, before.Manifest.Bindings.Count, before.Manifest.Power.Count), Is.EqualTo((string.Empty, 0, 0)), "a service before v12");

        var identify = ProtocolJson.DecodeDown("""{"type":"identify","endpoint":"filter_wheel:w"}""");
        Assert.That(((Identify)identify).Endpoint, Is.EqualTo("filter_wheel:w"));
    }

    [Test]
    public void SlotsAndHaveAreV7() {
        var captured = new ImageCaptured { Hash = new string('a', 64), Bytes = 2880, Kind = ImageKind.Light, Camera = "cam", CapturedAt = 1.7e9, ExposureS = 10, Width = 1, Height = 1, Bitpix = 16, TaskId = "t1", FrameIndex = 3, Attempt = 1 };
        using var doc = JsonDocument.Parse(ProtocolJson.Encode(captured));
        Assert.That(doc.RootElement.GetProperty("frame_index").GetInt32(), Is.EqualTo(3));
        Assert.That(doc.RootElement.GetProperty("attempt").GetInt32(), Is.EqualTo(1));

        var loose = new ImageCaptured { Hash = new string('b', 64), Bytes = 2880, Kind = ImageKind.Flat, Camera = "cam", CapturedAt = 1.7e9, ExposureS = 1, Width = 1, Height = 1, Bitpix = 16 };
        using var doc2 = JsonDocument.Parse(ProtocolJson.Encode(loose));
        Assert.That(doc2.RootElement.TryGetProperty("frame_index", out _), Is.False, "a frame not taken for a task carries no slot");

        var assign = ProtocolJson.DecodeDown("""{"type":"task_assign","id":"t1","name":"n","target":{"name":"x","ra_deg":1,"dec_deg":2},"sequence":[{"filter":"L","seconds":5,"count":3}],"have":[0,2]}""");
        Assert.That(assign, Is.TypeOf<TaskAssign>());
        Assert.That(((TaskAssign)assign).Task.Have, Is.EqualTo(new[] { 0, 2 }));
        var plain = ProtocolJson.DecodeDown("""{"type":"task_assign","id":"t2","name":"n","target":{"name":"x","ra_deg":1,"dec_deg":2},"sequence":[{"filter":"L","seconds":5,"count":1}]}""");
        Assert.That(((TaskAssign)plain).Task.Have, Is.Empty, "absent have means take everything");
    }
}

public class AstroTests {
    [Test]
    public void LocalSiderealTimeMatchesTheReferenceAgent() {
        // observatory.agent._lst_deg(1700000000.0, -122.2712)
        Assert.That(Astro.LstDeg(1700000000.0, -122.2712), Is.EqualTo(264.81632585823536).Within(1e-9));
    }

    [Test]
    public void AltAzMatchesTheReferenceAgent() {
        // observatory.agent._alt_az(30.0, 45.0, 37.8044)
        var (alt, az) = Astro.AltAz(30.0, 45.0, 37.8044);
        Assert.That(alt, Is.EqualTo(66.5307526015283).Within(1e-9));
        Assert.That(az, Is.EqualTo(297.40785140950777).Within(1e-9));
    }

    [Test]
    public void HourAngleIsWestPositiveInHalfOpenRange() {
        Assert.That(Astro.HourAngleDeg(100, 90), Is.EqualTo(10));
        Assert.That(Astro.HourAngleDeg(90, 100), Is.EqualTo(-10));
        Assert.That(Astro.HourAngleDeg(0, 180), Is.EqualTo(180));
        Assert.That(Astro.HourAngleDeg(10, 350), Is.EqualTo(20));
        Assert.That(Astro.RaDeg(100, Astro.HourAngleDeg(100, 250)), Is.EqualTo(250).Within(1e-12));
        Assert.That(Astro.HoursToDeg(5.588), Is.EqualTo(83.82).Within(1e-12));
    }

    [Test]
    public void GermanEquatorialAxesFlipThroughThePoleAndRoundTrip() {
        // normal pose: axis angles are the sky pose
        Assert.That(Astro.GemAxes(30.0, 20.0, tubeWest: false), Is.EqualTo((30.0, 20.0)));
        // flipped pose: both axes through 180°, as the service's virtual agent does
        var (raAxis, decAxis) = Astro.GemAxes(-3.0, 20.0, tubeWest: true);
        Assert.That(raAxis, Is.EqualTo(177.0).Within(1e-9));
        Assert.That(decAxis, Is.EqualTo(160.0).Within(1e-9));
        Assert.That(Astro.GemSky(raAxis, decAxis), Is.EqualTo((-3.0, 20.0, true)));
        Assert.That(Astro.GemSky(30.0, 20.0), Is.EqualTo((30.0, 20.0, false)));
        // southern sky in the flipped pose goes past -90
        var south = Astro.GemAxes(100.0, -40.0, tubeWest: true);
        Assert.That(south.DecAxisDeg, Is.EqualTo(-140.0).Within(1e-9));
        Assert.That(Astro.GemSky(south.RaAxisDeg, south.DecAxisDeg).DecDeg, Is.EqualTo(-40.0).Within(1e-9));
        Assert.That(Astro.Wrap180(180.0), Is.EqualTo(180.0));
        Assert.That(Astro.Wrap180(181.0), Is.EqualTo(-179.0));
    }
}
