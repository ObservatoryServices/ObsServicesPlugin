using ObsServices.Core.Devices;
using ObsServices.Core.Imaging;
using ObsServices.Core.Protocol;

namespace ObsServices.Core.Agent;

/// <summary>Settings of the generic agent. Read on use, so a host may change them while the agent runs.</summary>
public sealed class ObservatoryAgentOptions {
    /// <summary>Instrument to drive: id, name or mount instance name. Null means the site's first.</summary>
    public string? InstrumentKey { get; set; }

    /// <summary>The site's <c>sequencer</c> instance to publish to (id, instance or name). Null means the first.</summary>
    public string? SequencerKey { get; set; }

    /// <summary>
    /// Publish state but never act: tasks are reported back as <c>skipped</c> and commands are
    /// refused in their ack, with the reason. The safe default for a host that watches real hardware.
    /// </summary>
    public bool TelemetryOnly { get; set; }

    /// <summary>
    /// How long a set that moves something (a filter, the focuser, the enclosure, a park) is waited on before it is
    /// answered <c>accepted</c> with <c>done</c> to follow; one that ends sooner is answered <c>done</c> at once.
    /// The service gives up on a set it hears nothing of in ten seconds.
    /// </summary>
    public TimeSpan SetGrace { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>Enable tracking after a slew (mounts usually do this themselves).</summary>
    public bool EnsureTrackingAfterSlew { get; set; } = true;

    /// <summary>
    /// A task whose target lies within this of where the mount already tracks is not slewed to again: requests hand
    /// an instrument many short tasks on one target, and a fresh slew per task costs settling time (and a guider
    /// its lock) for nothing. Arcminutes; 0 slews every time.
    /// </summary>
    public double SlewToleranceArcmin { get; set; } = 1.0;

    /// <summary>Close the roof when a <c>safe</c> command arrives.</summary>
    public bool CloseRoofOnSafe { get; set; } = true;

    /// <summary>
    /// Open the enclosure before a task when it is closed. Off by default: a closed dome is often deliberate (a test,
    /// a dark run, weather the operator knows about), and the service can open it explicitly with a set or a command.
    /// Off, a task under a closed enclosure runs anyway and says so once.
    /// </summary>
    public bool OpenEnclosureForTasks { get; set; }
}

/// <summary>
/// The generic site agent: maps a <see cref="IDeviceSet"/> onto the site's entities and carries out
/// observation tasks with it. Hosts (the N.I.N.A. plugin, a simulator) only implement the device
/// interfaces. One instrument is driven; tasks run one at a time in arrival order.
/// </summary>
public class ObservatoryAgent : SiteAgent {
    private readonly IDeviceSet devices;
    private readonly ObservatoryAgentOptions options;
    private readonly SemaphoreSlim instrument = new(1, 1);
    private readonly object gate = new();
    private (double Ra, double Dec)? target;

    public ObservatoryAgent(string baseUrl, string siteId, string token, IDeviceSet devices, ObservatoryAgentOptions? options = null) : base(baseUrl, siteId, token) {
        this.devices = devices;
        this.options = options ?? new ObservatoryAgentOptions();
        Capabilities.AddRange(new[] { "mount", "camera", "roof" });

        if (devices.Sequencer != null) {
            Capabilities.AddRange(devices.Sequencer.Formats.Select(ProgramRef.Capability));
        }

        if (this.options.TelemetryOnly) {
            Capabilities.Add(TelemetryOnlyCapability);
        }
    }

    /// <summary>Advertised in <c>hello</c> when the agent starts in telemetry-only mode.</summary>
    public const string TelemetryOnlyCapability = "telemetry_only";

    public const string TelemetryOnlyReason = "agent is in telemetry-only mode";

    /// <summary>Live view of the option; hosts toggle it through the options object they passed in.</summary>
    public bool TelemetryOnly => options.TelemetryOnly;

    /// <summary>How the manifest was bound to the devices; empty until <c>welcome</c>.</summary>
    public SiteBinding Binding { get; private set; } = SiteBinding.Empty;

    /// <summary>Name of the device entity the agent declares for its camera when the instrument's optical train ends on no sensor.</summary>
    public const string FallbackCameraDevice = "camera";

    /// <summary>
    /// The entity the camera publishes to and frames are announced from: the instrument's sensor, or a
    /// device entity of the agent's own when the assembly has none there. Null without a camera device.
    /// </summary>
    public string? CameraEntity => Binding.CameraEntity ?? (devices.Camera != null && Binding.MountEntity != null ? DeviceId(FallbackCameraDevice) : null);

    /// <summary>The J2000 target the mount was last asked to point at, for the aim reticle.</summary>
    public (double Ra, double Dec)? CurrentTarget {
        get { lock (gate) return target; }
        private set { lock (gate) target = value; }
    }

    protected override async Task OnManifestAsync(Manifest manifest, CancellationToken cancellationToken) {
        Binding = SiteBinding.FromManifest(manifest, options.InstrumentKey, options.SequencerKey);

        if (Binding.MountEntity == null) {
            Log(Level.Warn, options.InstrumentKey == null ? "the site has no instrument; nothing to drive" : $"instrument `{options.InstrumentKey}` is not in the site");
        }

        if (devices.Sequencer != null && Binding.SequencerEntity == null) {
            Log(Level.Warn, "the site has no `sequencer` component; the sequencer's state has nowhere to go (add one to the site's assembly)");
        }

        lastDeclaration = null;
        await DeclareIfChangedAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Send the declaration when it differs from the last one sent: the wheel's filters and the camera's binning
    /// modes are known only once those devices connect, which is often after the agent does.
    /// </summary>
    private async Task DeclareIfChangedAsync() {
        var declared = DeclaredEntities().ToList();

        if (declared.Count == 0) {
            return;
        }

        var key = ProtocolJson.Encode(new EntitiesMsg { Entities = declared });

        if (key == lastDeclaration) {
            return;
        }

        lastDeclaration = key;
        await DeclareEntitiesAsync(declared).ConfigureAwait(false);
    }

    private string? lastDeclaration;

    /// <summary>
    /// What this agent tells the service about the bound entities beyond the library's declaration:
    /// the wheel's real filter list, and which properties a <c>set</c> may write. The library marks
    /// nothing writable; only an agent that can act says so.
    /// </summary>
    protected virtual IEnumerable<Entity> DeclaredEntities() {
        var b = Binding;

        if (b.MountEntity != null && devices.Mount != null) {
            var props = new List<PropertyInfo> {
                PropertyInfo.Number(Channels.MountRaDeg, "deg", "Sky right ascension to slew to (with dec_deg)").AsWritable(),
                PropertyInfo.Number(Channels.MountDecDeg, "deg", "Sky declination to slew to (with ra_deg)").AsWritable(),
                PropertyInfo.Text(Channels.MountMode, new[] { Channels.MountModeParked, Channels.MountModeSlewing, Channels.MountModeTracking, Channels.MountModeStopped }, "Set parked, stopped or tracking").AsWritable(),
            };
            yield return new Entity { Id = b.MountEntity, Kind = EntityKind.Component, Properties = props };
        }

        if (devices.Camera is { } cam) {
            // the camera's binning modes and whether it reads out a part (v9): declared together, since a declaration
            // replaces the last one whole; before the camera connects nothing is said and the library's list stands
            var caps = cam.Capabilities;
            var cameraProps = new List<PropertyInfo>();

            if (caps.BinningModes.Count > 0) {
                cameraProps.Add(PropertyInfo.Text(Channels.CameraBinning, caps.BinningValues, "The binning mode the sensor reads out in; the values are the modes the camera has"));
                cameraProps.Add(PropertyInfo.Text(Channels.CameraRoi, caps.RoiValues, "The part of the sensor read out: full, or x,y,width,height in the sensor's own pixels"));
            }

            if (cam.Read() is { Connected: true } now) {
                // the cooler: the library says it can be set, so a camera that has none, or whose driver takes no
                // temperature, is said so; nothing is said before the camera connects
                var settable = caps.CanSetCooler;
                cameraProps.Add(new PropertyInfo { Name = Channels.CameraCooler, Kind = PropertyKind.Text, Values = Channels.CoolerStates.ToList(), Description = "What the cooler is doing; set on or off, or warming to bring the sensor gently back to the air's temperature, after which it is off", Writable = settable });
                cameraProps.Add(new PropertyInfo { Name = Channels.CameraCoolerSetpointC, Kind = PropertyKind.Number, Unit = "C", Description = "The temperature the cooler is asked to hold; set it to change it", Writable = settable });

                if (now.Cooler != null) {
                    cameraProps.Add(PropertyInfo.Number(Channels.CameraCoolerPowerPct, "%", "How hard the cooler is working, 0 to 100"));
                }
            }

            if (b.CameraEntity is { } bound) {
                if (cameraProps.Count > 0) {
                    // (the library lets a one-off exposure be set by its length; this agent exposes for tasks only)
                    cameraProps.Add(new PropertyInfo { Name = Channels.CameraExposureS, Kind = PropertyKind.Number, Unit = "s", Description = "Length of the exposure in progress (0 when idle)", Writable = false });

                    yield return new Entity { Id = bound, Kind = EntityKind.Component, Properties = cameraProps };
                }
            } else if (CameraEntity is { } fallback) {
                // the assembly's imaging train ends on nothing: frames still need a camera entity to belong to
                var device = new Entity {
                    Id = fallback,
                    Kind = EntityKind.Device,
                    Name = FallbackCameraDevice,
                    Properties = {
                        PropertyInfo.Text(Channels.CameraState, new[] { Channels.CameraStateIdle, Channels.CameraStateReadingOut }, "idle | exposing <filter> | reading out"),
                        PropertyInfo.Number(Channels.CameraExposureS, "s", "Length of the exposure in progress"),
                        PropertyInfo.Number(Channels.CameraExposureRemainingS, "s", "Time left in the exposure"),
                        PropertyInfo.Number(Channels.CameraTemperatureC, "C", "Sensor temperature"),
                    },
                };
                device.Properties.AddRange(cameraProps);
                yield return device;
            }
        }

        if (b.FilterWheelEntity != null && devices.FilterWheel is { } wheel) {
            var filter = PropertyInfo.Text(Channels.Filter, wheel.Filters, "Filter in the light path").AsWritable();
            yield return new Entity { Id = b.FilterWheelEntity, Kind = EntityKind.Component, Properties = { filter } };
        }

        if (b.FocuserEntity != null && devices.Focuser != null) {
            yield return new Entity { Id = b.FocuserEntity, Kind = EntityKind.Component, Properties = { PropertyInfo.Number(Channels.Focus, "", "Focuser position").AsWritable() } };
        }

        if (b.RoofEntity != null && devices.Roof is { } enclosure) {
            // the enclosure (v10): what the driver can do decides what the service may set; the library says every
            // state and following is writable, so a driver that cannot is said so explicitly
            var r = enclosure.Read();
            var roof = new Entity { Id = b.RoofEntity, Kind = EntityKind.Component };
            roof.Properties.Add(new PropertyInfo { Name = Channels.RoofState, Kind = PropertyKind.Text, Values = Channels.RoofStates.ToList(), Description = "Whether it is open to the sky; set open or closed to move it", Writable = enclosure.Connected && r.CanSetShutter });

            if (b.RoofAzimuthProperty is { } bearing) {
                roof.Properties.Add(new PropertyInfo { Name = bearing, Kind = PropertyKind.Number, Unit = "deg", Description = "Bearing of the opening, 0 north, 90 east; set it to turn there, which stops following", Writable = enclosure.Connected && r.CanSetAzimuth });
                roof.Properties.Add(new PropertyInfo { Name = Channels.EnclosureFollowing, Kind = PropertyKind.Bool, Description = "It follows the telescope; set to start or stop", Writable = enclosure.Connected && r.CanFollow });
            }

            yield return roof;
        }

        if (b.SequencerEntity != null && devices.Sequencer != null) {
            yield return new Entity {
                Id = b.SequencerEntity,
                Kind = EntityKind.Component,
                Properties = {
                    new PropertyInfo { Name = Channels.SequencerTelemetryOnly, Kind = PropertyKind.Bool, Description = "Switch the agent between reporting only and full control" }.AsWritable(),
                    PropertyInfo.Text(Channels.SequencerState, new[] { Channels.SequencerStateIdle }, "Set idle to stop the running program").AsWritable(),
                },
            };
        }
    }

    // ---- telemetry --------------------------------------------------------------------------------

    protected override async Task<StateMsg?> StateAsync(CancellationToken cancellationToken) {
        await DeclareIfChangedAsync().ConfigureAwait(false);
        var b = Binding;
        var m = new StateMsg(Now());
        var mount = devices.Mount?.Read();

        if (mount is { Connected: true, SiderealTimeDeg: { } lst }) {
            m.Set(SiteEntityId, Channels.SiteLstDeg, lst);
        }

        if (b.MountEntity != null && mount is { Connected: true }) {
            PublishMount(m, b, mount);
        }

        if (CameraEntity is { } cameraEntity && devices.Camera?.Read() is { Connected: true } cam) {
            m.Set(cameraEntity, Channels.CameraState, cam.Activity switch {
                CameraActivity.Exposing => Channels.CameraStateExposing(devices.FilterWheel?.CurrentFilter ?? "L"),
                CameraActivity.ReadingOut => Channels.CameraStateReadingOut,
                _ => Channels.CameraStateIdle,
            });
            m.Set(cameraEntity, Channels.CameraExposureS, cam.ExposureSeconds);
            m.Set(cameraEntity, Channels.CameraExposureRemainingS, cam.ExposureRemainingSeconds);

            if (cam.TemperatureC is { } t) {
                m.Set(cameraEntity, Channels.CameraTemperatureC, t);
            }

            if (cam.Cooler is { } cooler) {
                m.Set(cameraEntity, Channels.CameraCooler, CoolerStateOf(cooler.Activity));

                if (cooler.SetpointC is { } setpoint) {
                    m.Set(cameraEntity, Channels.CameraCoolerSetpointC, setpoint);
                }

                if (cooler.PowerPct is { } power) {
                    m.Set(cameraEntity, Channels.CameraCoolerPowerPct, power);
                }
            }

            if (cam.BinX > 0 && cam.BinY > 0) {
                m.Set(cameraEntity, Channels.CameraBinning, Channels.BinningMode(cam.BinX, cam.BinY));
                m.Set(cameraEntity, Channels.CameraRoi, cam.Roi?.Text() ?? Channels.RoiFull);
            }
        }

        if (b.FilterWheelEntity != null && devices.FilterWheel is { Connected: true, CurrentFilter: { } filter }) {
            m.Set(b.FilterWheelEntity, Channels.Filter, filter);
        }

        if (b.FocuserEntity != null && devices.Focuser is { Connected: true, Position: { } position }) {
            m.Set(b.FocuserEntity, Channels.Focus, position);
        }

        if (b.SequencerEntity != null && devices.Sequencer is { } sequencer) {
            var s = sequencer.Read();
            var e = b.SequencerEntity;
            m.Set(e, Channels.SequencerState, !s.Connected ? Channels.SequencerStateDisconnected : s.Running ? Channels.SequencerStateRunning : Channels.SequencerStateIdle);
            m.Set(e, Channels.SequencerTelemetryOnly, options.TelemetryOnly);
            m.Set(e, Channels.SequencerRunner, Runner == TaskRunner.Agent ? Channels.SequencerRunnerAgent : ExternalRunnerActive ? Channels.SequencerRunnerSequence : Channels.SequencerRunnerWaiting);

            if (s.Connected) {
                m.Set(e, Channels.SequencerSoftware, s.Software);
                m.Set(e, Channels.SequencerVersion, s.Version);
                m.Set(e, Channels.SequencerProfile, s.Profile ?? string.Empty);
                m.Set(e, Channels.SequencerProgram, s.Program ?? string.Empty);
                m.Set(e, Channels.SequencerRunningItem, s.RunningItem ?? string.Empty);
                m.Set(e, Channels.SequencerExtensions, string.Join(",", s.Extensions));
                m.Set(e, Channels.SequencerInstrument, b.InstrumentId ?? string.Empty);
            }
        }

        if (b.RoofEntity != null && devices.Roof is { Connected: true } roof) {
            // the state, never the joints that open it: the service poses the twin (v10)
            var r = roof.Read();
            m.Set(b.RoofEntity, Channels.RoofState, RoofStateOf(r.Activity));

            if (b.RoofAzimuthProperty is { } bearing) {
                if (r.AzimuthDeg is { } az && !double.IsNaN(az)) {
                    m.Set(b.RoofEntity, bearing, az);
                }

                m.Set(b.RoofEntity, Channels.EnclosureSlewing, r.Slewing);
                m.Set(b.RoofEntity, Channels.EnclosureFollowing, r.Following);
                m.Set(b.RoofEntity, Channels.EnclosureAtPark, r.AtPark);
                m.Set(b.RoofEntity, Channels.EnclosureAtHome, r.AtHome);
            }
        }

        return m.State.Count == 0 ? null : m;
    }

    /// <summary>The enclosure's <c>state</c> word; a driver that does not know is <c>error</c>, not <c>closed</c>.</summary>
    public static string CoolerStateOf(CoolerActivity activity) => activity switch {
        CoolerActivity.On => Channels.CoolerOn,
        CoolerActivity.Warming => Channels.CoolerWarming,
        _ => Channels.CoolerOff,
    };

    public static string RoofStateOf(RoofActivity activity) => activity switch {
        RoofActivity.Open => Channels.RoofOpen,
        RoofActivity.Opening => Channels.RoofOpening,
        RoofActivity.Closing => Channels.RoofClosing,
        RoofActivity.Closed => Channels.RoofClosed,
        _ => Channels.RoofError,
    };

    private void PublishMount(StateMsg m, SiteBinding b, MountReading mount) {
        var entity = b.MountEntity!;

        if (b.IsAltAz) {
            if (mount.AzimuthDeg is { } az && mount.AltitudeDeg is { } alt) {
                m.Set(entity, b.HaJoint, az);
                m.Set(entity, b.DecJoint, alt);
            }
        } else if (mount.SiderealTimeDeg is { } lst && mount.RightAscensionDeg is { } ra && mount.DeclinationDeg is { } dec) {
            var ha = Astro.HourAngleDeg(lst, ra);

            if (b.IsGermanEquatorial) {
                // The joints are axis angles: the flipped pose turns both through 180°. Trust the
                // driver's side; when it cannot say, assume the usual choice (eastern targets on the
                // west side, so flipped while east of the meridian).
                var tubeWest = mount.PierSide switch {
                    PierSide.West => true,
                    PierSide.East => false,
                    _ => ha < 0.0,
                };
                var (raAxis, decAxis) = Astro.GemAxes(ha, dec, tubeWest);
                m.Set(entity, b.HaJoint, raAxis);
                m.Set(entity, b.DecJoint, decAxis);
                m.Set(entity, Channels.MountPierSide, tubeWest ? Channels.PierWest : Channels.PierEast);
            } else {
                m.Set(entity, b.HaJoint, ha);
                m.Set(entity, b.DecJoint, dec);
            }

            m.Set(entity, Channels.MountDecDeg, mount.DeclinationJ2000Deg ?? dec);
        }

        if (mount.RightAscensionJ2000Deg is { } raJ2000) {
            m.Set(entity, Channels.MountRaDeg, raJ2000);
        } else if (mount.RightAscensionDeg is { } raDate) {
            m.Set(entity, Channels.MountRaDeg, raDate);
        }

        m.Set(entity, Channels.MountMode, mount.State switch {
            MountState.Parked => Channels.MountModeParked,
            MountState.Slewing => Channels.MountModeSlewing,
            MountState.Tracking => Channels.MountModeTracking,
            _ => Channels.MountModeStopped,
        });

        if (CurrentTarget is { } t && mount.AltitudeDeg != null && mount.State is MountState.Tracking or MountState.Slewing) {
            // the aim reticle: where the mount was told to look (its own alt/az while tracking)
            m.Set(entity, Channels.MountTargetAltDeg, mount.AltitudeDeg.Value);

            if (mount.AzimuthDeg is { } az) {
                m.Set(entity, Channels.MountTargetAzDeg, az);
            }
        }
    }

    // ---- frames -----------------------------------------------------------------------------------

    /// <summary>
    /// A frame the host took: fill in what the binding knows (camera and mount entities, the running task,
    /// the bound wheel's filter) where <paramref name="info"/> leaves it open, then announce it through the
    /// spool. Hosts call this from their image-saved hook; frames taken outside any task are announced too.
    /// </summary>
    public Task<string> AnnounceFrameAsync(byte[] fits, FrameInfo info) => AnnounceImageAsync(fits, Complete(info));

    /// <summary>The same for an unsigned 16-bit frame still in memory, <paramref name="fits"/> being its encoding.</summary>
    public Task<string> AnnounceFrameAsync(ReadOnlyMemory<ushort> pixels, int width, int height, byte[] fits, FrameInfo info) =>
        AnnounceImageAsync(pixels, width, height, fits, Complete(info));

    /// <summary>The frame info with the binding's entity ids filled in where the host left them open.</summary>
    public FrameInfo Complete(FrameInfo info) {
        var b = Binding;
        info.Camera ??= CameraEntity ?? throw new InvalidOperationException("no camera entity to announce frames from (the agent is not bound to an instrument)");
        info.Instrument ??= b.MountEntity;
        // the task is the host's to name, from the exposure it made (v7 slots); a frame it does not attribute stays
        // unattributed rather than guessed from whatever task happens to be running

        if (info.Filters.Count == 0 && b.FilterWheelEntity != null) {
            var filter = info.Filter ?? devices.FilterWheel?.CurrentFilter;

            if (!string.IsNullOrEmpty(filter)) {
                info.Filters[b.FilterWheelEntity] = filter;
            }
        }

        info.Filter ??= info.Filters.Values.FirstOrDefault();
        return info;
    }

    // ---- tasks ------------------------------------------------------------------------------------

    protected override bool AcceptTask(ObservationTask task, out string? reason) {
        if (options.TelemetryOnly) {
            reason = TelemetryOnlyReason;
            return false;
        }

        return base.AcceptTask(task, out reason);
    }

    protected override async Task RunTaskAsync(TaskHandle handle) {
        var task = handle.Task;
        var ct = handle.Cancelled;
        var mount = devices.Mount ?? throw new InvalidOperationException("no mount device");
        var camera = devices.Camera ?? throw new InvalidOperationException("no camera device");

        if (Binding.InstrumentId != null && task.Instrument != null && task.Instrument != Binding.InstrumentId) {
            throw new InvalidOperationException($"task is for instrument {task.Instrument}; this agent drives {Binding.InstrumentId}");
        }

        if (task.TotalFrames > 0 && Enumerable.Range(0, task.TotalFrames).All(task.Have.Contains)) {
            // handed over again and the service holds every frame: nothing to take, nothing to move
            await handle.EventAsync($"{task.Name}: the service holds every frame already").ConfigureAwait(false);
            await handle.FramesAsync(task.TotalFrames, task.TotalFrames).ConfigureAwait(false);
            return;
        }

        await instrument.WaitAsync(ct).ConfigureAwait(false);

        try {
            if (!mount.Read().Connected) {
                throw new InvalidOperationException("mount is not connected");
            }

            if (!camera.Read().Connected) {
                throw new InvalidOperationException("camera is not connected");
            }

            if (options.OpenEnclosureForTasks) {
                await EnsureRoofOpenAsync(handle, ct).ConfigureAwait(false);
            } else if (Binding.RoofEntity != null && devices.Roof is { Connected: true } enclosure && enclosure.Read().Activity != RoofActivity.Open) {
                await handle.EventAsync($"{task.Name}: the enclosure is {RoofStateOf(enclosure.Read().Activity)}; exposing anyway (open it from the service, or turn on opening it for tasks)", Level.Warn).ConfigureAwait(false);
            }

            if (mount.Read().State == MountState.Parked) {
                await handle.EventAsync("unparking mount").ConfigureAwait(false);
                await mount.UnparkAsync(ct).ConfigureAwait(false);
            }

            CurrentTarget = (task.Target.RaDeg, task.Target.DecDeg);

            if (AlreadyOn(mount.Read(), task.Target.RaDeg, task.Target.DecDeg) is { } offset) {
                Log(Level.Info, $"task {task.Id}: already on {task.Target.Name} ({offset * 60:0.0}' off), not slewing");
                await handle.ProgressAsync(0.0, $"already on {task.Target.Name}, not slewing").ConfigureAwait(false);
            } else {
                await handle.ProgressAsync(0.0, $"slewing to {task.Target.Name}").ConfigureAwait(false);
                await mount.SlewAsync(task.Target.RaDeg, task.Target.DecDeg, ct).ConfigureAwait(false);

                if (options.EnsureTrackingAfterSlew && mount.Read().State != MountState.Tracking) {
                    await mount.SetTrackingAsync(true, ct).ConfigureAwait(false);
                }
            }

            var frames = task.Sequence.SelectMany(e => Enumerable.Repeat(e, Math.Max(0, e.Count))).ToList();
            // the service already holds these (the task was handed over again): take only the others
            var have = task.Have.Where(i => i >= 0 && i < frames.Count).ToHashSet();
            var total = Math.Max(frames.Where((_, i) => !have.Contains(i)).Sum(f => f.Seconds), double.Epsilon);
            var done = 0.0;
            var taken = have.Count;
            await handle.FramesAsync(taken, frames.Count).ConfigureAwait(false);

            if (have.Count > 0) {
                await handle.EventAsync($"{task.Name}: the service holds {have.Count} of {frames.Count} frames; taking the rest").ConfigureAwait(false);
            }

            for (var i = 0; i < frames.Count; i++) {
                if (have.Contains(i)) {
                    continue;
                }

                ct.ThrowIfCancellationRequested();
                var frame = frames[i];
                await SelectFilterAsync(handle, frame.FilterFor(Binding.FilterWheelEntity), ct).ConfigureAwait(false);
                await handle.ProgressAsync(done / total, $"exposing {frame.Filter} {frame.Seconds:0.#}s ({i + 1}/{frames.Count})").ConfigureAwait(false);
                var (binning, roi) = await CheckCameraAsksAsync(handle, camera, frame.Binning, frame.Roi).ConfigureAwait(false);
                var request = new ExposureRequest(frame.Seconds, frame.Filter, task.Target.Name, task.Target.RaDeg, task.Target.DecDeg, task.Id, task.Name, i, frames.Count, handle.Attempt, binning, roi, frame.Gain, frame.Offset);
                await camera.ExposeAsync(request, ct).ConfigureAwait(false);
                done += frame.Seconds;
                taken++;
                await handle.FramesAsync(taken, frames.Count).ConfigureAwait(false);
                await handle.ProgressAsync(done / total, $"{taken}/{frames.Count} exposures").ConfigureAwait(false);
            }
        } finally {
            instrument.Release();
        }
    }

    /// <summary>
    /// The binning and part an exposure asks for, or null for what the camera cannot do (said once per task as an
    /// event; the service refuses such requests at the door, so this only catches a camera that changed under it).
    /// </summary>
    public async Task<(int? Binning, Roi? Roi)> CheckCameraAsksAsync(TaskHandle handle, ICameraDevice camera, int? binning, Roi? roi) {
        var caps = camera.Capabilities;

        if (binning is { } n && (n < 1 || n > Channels.MaxBinning || (caps.BinningModes.Count > 0 && !caps.HasBinning(n)))) {
            await handle.EventAsync($"the camera has no {n}×{n} binning; exposing as it stands", Level.Warn).ConfigureAwait(false);
            binning = null;
        }

        if (roi is { } r) {
            var why = !caps.CanSubSample ? "the camera reads out its whole frame only" : r.Check(caps.SensorWidth > 0 ? caps.SensorWidth : null, caps.SensorHeight > 0 ? caps.SensorHeight : null);

            if (why != null) {
                await handle.EventAsync($"{why}; exposing the whole frame", Level.Warn).ConfigureAwait(false);
                roi = null;
            }
        }

        return (binning, roi);
    }

    /// <summary>
    /// What a host that runs a claimed task itself has to do: the target, whether a slew is due (false when the mount
    /// already tracks within tolerance), and the exposures still to take with their slots, the service's `have`
    /// removed. The host executes these with its own instructions and reports through the handle.
    /// </summary>
    public TaskPlan PlanTask(TaskHandle handle) {
        var task = handle.Task;
        var mount = devices.Mount;
        var frames = task.Sequence.SelectMany(e => Enumerable.Repeat(e, Math.Max(0, e.Count))).ToList();
        var have = task.Have.Where(i => i >= 0 && i < frames.Count).ToHashSet();
        var exposures = frames.Select((f, i) => new PlannedExposure(i, f.Seconds, f.FilterFor(Binding.FilterWheelEntity), f.Binning, f.Gain, f.Offset, f.ReadoutMode, f.Roi)).Where(p => !have.Contains(p.Index)).ToList();
        var reading = mount?.Read();
        var needsSlew = exposures.Count > 0 && (reading == null || AlreadyOn(reading, task.Target.RaDeg, task.Target.DecDeg) == null);
        var offArcmin = reading is { RightAscensionJ2000Deg: { } mra, DeclinationJ2000Deg: { } mdec } ? Astro.SeparationDeg(mra, mdec, task.Target.RaDeg, task.Target.DecDeg) * 60 : (double?)null;
        return new TaskPlan(task.Id, task.Name, task.Target.Name, task.Target.RaDeg, task.Target.DecDeg, needsSlew, handle.Attempt, frames.Count, have.Count, exposures) {
            MountState = reading?.State,
            MountOffArcmin = offArcmin,
            RotationDeg = task.Target.RotationDeg,
            Guide = task.Guide,
            DitherEvery = task.DitherEvery,
            Parameters = TaskPlan.ParametersOf(task),
        };
    }

    /// <summary>The mount's distance from the target, degrees, when it is tracking within <see cref="ObservatoryAgentOptions.SlewToleranceArcmin"/> of it; null when a slew is due.</summary>
    private double? AlreadyOn(MountReading mount, double raJ2000Deg, double decJ2000Deg) {
        if (options.SlewToleranceArcmin <= 0 || mount.State != MountState.Tracking || mount.RightAscensionJ2000Deg is not { } ra || mount.DeclinationJ2000Deg is not { } dec) {
            return null;
        }

        var off = Astro.SeparationDeg(ra, dec, raJ2000Deg, decJ2000Deg);
        return off * 60 <= options.SlewToleranceArcmin ? off : null;
    }

    /// <summary>A program task: handed to the sequencer host under the same one-instrument lock as a device task.</summary>
    protected override async Task RunProgramAsync(TaskHandle handle) {
        var program = handle.Task.Program ?? throw new InvalidOperationException("not a program task");
        var host = devices.Sequencer ?? throw new NotSupportedException($"this agent does not run {program.Format} programs");

        if (!host.Formats.Contains(program.Format)) {
            throw new NotSupportedException($"this agent does not run {program.Format} programs");
        }

        if (string.IsNullOrEmpty(program.Body)) {
            throw new InvalidOperationException($"program {program.Id} arrived without its body");
        }

        var ct = handle.Cancelled;
        await instrument.WaitAsync(ct).ConfigureAwait(false);

        try {
            if (!host.Read().Connected) {
                throw new InvalidOperationException("the sequencer is not available");
            }

            var total = handle.Task.TotalFrames;
            var totalSeconds = handle.Task.TotalExposureSeconds;
            await handle.ProgressAsync(0.0, $"running {program.Format} program {program.Id} (revision {program.Revision})").ConfigureAwait(false);

            if (total > 0) {
                await handle.FramesAsync(0, total).ConfigureAwait(false);
            }

            // reports are published in order and all of them before the final status, so a late
            // "3/3 frames" can never flip a completed task back to running
            var progress = new OrderedProgress(done => total > 0
                ? Task.WhenAll(handle.FramesAsync(done, total), handle.ProgressAsync(Math.Min(1.0, (double)done / total), $"{done}/{total} frames"))
                : Task.CompletedTask);
            await host.RunProgramAsync(program, handle.Task, progress, ct).ConfigureAwait(false);
            await progress.DrainAsync().ConfigureAwait(false);
        } finally {
            instrument.Release();
        }
    }

    /// <summary>An <see cref="IProgress{T}"/> that runs its async handler for each report in order and can be awaited to the end.</summary>
    private sealed class OrderedProgress : IProgress<int> {
        private readonly Func<int, Task> handler;
        private readonly object gate = new();
        private Task chain = Task.CompletedTask;

        public OrderedProgress(Func<int, Task> handler) {
            this.handler = handler;
        }

        public void Report(int value) {
            lock (gate) {
                chain = chain.ContinueWith(_ => handler(value), TaskScheduler.Default).Unwrap();
            }
        }

        public Task DrainAsync() {
            lock (gate) {
                return chain;
            }
        }
    }

    private async Task EnsureRoofOpenAsync(TaskHandle handle, CancellationToken ct) {
        var roof = devices.Roof;

        if (roof is not { Connected: true } || Binding.RoofEntity == null) {
            return;
        }

        if (roof.Read().Activity == RoofActivity.Open) {
            return;
        }

        await handle.EventAsync("opening roof").ConfigureAwait(false);
        await roof.OpenAsync(ct).ConfigureAwait(false);
        await handle.EventAsync("roof open").ConfigureAwait(false);
    }

    private async Task SelectFilterAsync(TaskHandle handle, string? filter, CancellationToken ct) {
        var wheel = devices.FilterWheel;

        // null: the exposure names other wheels and leaves this one where it is
        if (filter == null || wheel is not { Connected: true }) {
            return;
        }

        if (wheel.CurrentFilter == filter) {
            return;
        }

        if (!wheel.Filters.Contains(filter)) {
            await handle.EventAsync($"filter `{filter}` is not in the wheel ({string.Join(", ", wheel.Filters)}); exposing through {wheel.CurrentFilter ?? "the current filter"}", Level.Warn).ConfigureAwait(false);
            return;
        }

        await wheel.ChangeFilterAsync(filter, ct).ConfigureAwait(false);
    }

    // ---- sets -------------------------------------------------------------------------------------

    /// <summary>
    /// Property writes mapped onto the devices, with the semantics of the service's virtual agent:
    /// a slew is <c>ra_deg</c> and <c>dec_deg</c> together (accepted, then done with the axes reached);
    /// <c>mode</c> parks, stops or tracks; a wheel takes <c>filter</c>; a focuser <c>focus</c>; an enclosure
    /// <c>state</c>, its bearing and <c>following</c>; a camera <c>cooler</c> and <c>cooler_setpoint_c</c>, beside
    /// whatever it is doing; the sequencer <c>telemetry_only</c> and <c>state = idle</c>. A set that moves
    /// something is answered <c>done</c> when it ends within <see cref="ObservatoryAgentOptions.SetGrace"/>, and
    /// <c>accepted</c> with <c>done</c> to follow otherwise (<see cref="SettleAsync"/>).
    /// </summary>
    protected override async Task<SetReply> OnSetAsync(string requestId, string entity, IReadOnlyDictionary<string, Value> values, CancellationToken cancellationToken) {
        var b = Binding;

        if (entity == b.SequencerEntity && b.SequencerEntity != null) {
            return await SetSequencerAsync(values, cancellationToken).ConfigureAwait(false);
        }

        if (options.TelemetryOnly) {
            return SetReply.Rejected(TelemetryOnlyReason);
        }

        if (entity == b.MountEntity && b.MountEntity != null) {
            return await SetMountAsync(requestId, values, cancellationToken).ConfigureAwait(false);
        }

        if (entity == b.FilterWheelEntity && b.FilterWheelEntity != null) {
            if (devices.FilterWheel is not { Connected: true } wheel) {
                return SetReply.Unbound("the filter wheel is not connected");
            }

            if (values.TryGetValue(Channels.Filter, out var f) && f.AsText() is { } filter) {
                if (!wheel.Filters.Contains(filter)) {
                    return SetReply.Rejected($"this wheel holds {string.Join("/", wheel.Filters)}, not `{filter}`");
                }

                return await SettleAsync(requestId, $"changing to {filter}", async () => {
                    await wheel.ChangeFilterAsync(filter, cancellationToken).ConfigureAwait(false);
                    return SetReply.Done($"filter {filter}", Channels.Filter, filter);
                }, cancellationToken).ConfigureAwait(false);
            }

            return SetReply.Unsupported("only filter can be set on a wheel");
        }

        if (entity == b.FocuserEntity && b.FocuserEntity != null) {
            if (devices.Focuser is not { Connected: true } focuser) {
                return SetReply.Unbound("the focuser is not connected");
            }

            if (values.TryGetValue(Channels.Focus, out var f) && f.AsDouble() is { } position) {
                return await SettleAsync(requestId, $"moving to {position:0}", async () => {
                    await focuser.MoveAsync((int)Math.Round(position), cancellationToken).ConfigureAwait(false);
                    return SetReply.Done($"focus {focuser.Position}", Channels.Focus, focuser.Position ?? position);
                }, cancellationToken).ConfigureAwait(false);
            }

            return SetReply.Unsupported("only focus can be set on a focuser");
        }

        if (entity == b.RoofEntity && b.RoofEntity != null) {
            if (devices.Roof is not { Connected: true } roof) {
                return SetReply.Unbound("no roof or dome is connected");
            }

            var r = roof.Read();

            if (values.TryGetValue(Channels.RoofState, out var state) && state.AsText() is { } word) {
                if (!r.CanSetShutter) {
                    return SetReply.Unsupported("the driver cannot open or close it");
                }

                if (word is not (Channels.RoofOpen or Channels.RoofClosed)) {
                    return SetReply.Unsupported("set `state` to open or closed");
                }

                var open = word == Channels.RoofOpen;
                return await SettleAsync(requestId, open ? "opening" : "closing", async () => {
                    await (open ? roof.OpenAsync(cancellationToken) : roof.CloseAsync(cancellationToken)).ConfigureAwait(false);
                    return SetReply.Done(open ? "open" : "closed", Channels.RoofState, RoofStateOf(roof.Read().Activity));
                }, cancellationToken).ConfigureAwait(false);
            }

            if (b.RoofAzimuthProperty is { } bearing && values.TryGetValue(bearing, out var az) && az.AsDouble() is { } degrees) {
                if (!r.CanSetAzimuth) {
                    return SetReply.Unsupported("the driver cannot turn it");
                }

                return await SettleAsync(requestId, $"turning to {degrees:0.#}°", async () => {
                    await roof.SlewToAzimuthAsync(degrees, cancellationToken).ConfigureAwait(false);
                    return SetReply.Done($"turned to {degrees:0.#}°", bearing, roof.Read().AzimuthDeg ?? degrees);
                }, cancellationToken).ConfigureAwait(false);
            }

            if (b.RoofAzimuthProperty != null && values.TryGetValue(Channels.EnclosureFollowing, out var f) && f.AsBool() is { } follow) {
                if (!r.CanFollow) {
                    return SetReply.Unsupported("the driver cannot follow the telescope");
                }

                await roof.SetFollowingAsync(follow, cancellationToken).ConfigureAwait(false);
                return SetReply.Done(follow ? "following" : "not following", Channels.EnclosureFollowing, roof.Read().Following);
            }

            return SetReply.Unsupported(b.RoofAzimuthProperty != null ? "set `state`, the bearing or `following`" : "set `state` to open or closed");
        }

        if (CameraEntity is { } cameraEntity && entity == cameraEntity) {
            return await SetCameraAsync(values, cancellationToken).ConfigureAwait(false);
        }

        return SetReply.Unbound("this agent drives no device behind that entity");
    }

    /// <summary>
    /// A set that moves something: <c>done</c> when the move ends within the grace, else <c>accepted</c> now and
    /// the move's own answer when it ends. Without this a filter change or a shutter that takes longer than the
    /// service waits for a first answer would be given up on while it was being carried out.
    /// </summary>
    private async Task<SetReply> SettleAsync(string requestId, string underWay, Func<Task<SetReply>> move, CancellationToken cancellationToken) {
        var moving = Task.Run(move, CancellationToken.None);

        if (await Task.WhenAny(moving, Task.Delay(options.SetGrace, cancellationToken)).ConfigureAwait(false) == moving) {
            return await moving.ConfigureAwait(false);
        }

        _ = Task.Run(async () => {
            SetReply end;

            try {
                end = await moving.ConfigureAwait(false);
            } catch (NotSupportedException e) {
                end = SetReply.Unsupported(e.Message);
            } catch (Exception e) {
                end = SetReply.Rejected(e.Message);
            }

            await SetEndAsync(requestId, end, cancellationToken).ConfigureAwait(false);
        }, CancellationToken.None);
        return SetReply.Accepted(underWay);
    }

    /// <summary>
    /// The camera's cooler: <c>cooler_setpoint_c</c> changes what it holds, <c>cooler</c> says what it should do.
    /// Neither has anything to do with an exposure, so a running task is not in the way and is not touched. The
    /// service has already refused a setpoint outside the sensor's safe range.
    /// </summary>
    private async Task<SetReply> SetCameraAsync(IReadOnlyDictionary<string, Value> values, CancellationToken cancellationToken) {
        const string takes = "a camera takes cooler and cooler_setpoint_c";

        if (devices.Camera is not { } camera || !camera.Read().Connected) {
            return SetReply.Unbound("the camera is not connected");
        }

        if (values.Count == 0 || values.Keys.Any(k => k is not (Channels.CameraCooler or Channels.CameraCoolerSetpointC))) {
            return SetReply.Unsupported(takes);
        }

        if (!camera.Capabilities.CanSetCooler) {
            return SetReply.Unsupported("this camera has no cooler that can be set");
        }

        double? setpoint = null;
        CoolerActivity? to = null;

        if (values.TryGetValue(Channels.CameraCoolerSetpointC, out var c)) {
            if (c.AsDouble() is not { } celsius || double.IsNaN(celsius) || double.IsInfinity(celsius)) {
                return SetReply.Rejected("cooler_setpoint_c is a temperature in °C");
            }

            setpoint = celsius;
        }

        if (values.TryGetValue(Channels.CameraCooler, out var w)) {
            to = w.AsText() switch {
                Channels.CoolerOff => CoolerActivity.Off,
                Channels.CoolerOn => CoolerActivity.On,
                Channels.CoolerWarming => CoolerActivity.Warming,
                _ => null,
            };

            if (to == null) {
                return SetReply.Rejected($"a cooler is set {Channels.CoolerOff}, {Channels.CoolerOn} or {Channels.CoolerWarming}, not `{w}`");
            }
        }

        // the temperature first, so a cooler switched on in the same set goes to the new one
        var observed = new Dictionary<string, Value>();
        var said = new List<string>();

        if (setpoint is { } asked) {
            var holds = await camera.SetCoolerSetpointAsync(asked, cancellationToken).ConfigureAwait(false);
            observed[Channels.CameraCoolerSetpointC] = holds;
            said.Add($"holds {holds:0.#} °C");
        }

        if (to is { } activity) {
            var does = CoolerStateOf(await camera.SetCoolerAsync(activity, cancellationToken).ConfigureAwait(false));
            observed[Channels.CameraCooler] = does;
            said.Add($"cooler {does}");
        }

        return SetReply.Done(string.Join(", ", said), observed);
    }

    private Task<SetReply> SetSequencerAsync(IReadOnlyDictionary<string, Value> values, CancellationToken cancellationToken) {
        if (values.TryGetValue(Channels.SequencerTelemetryOnly, out var t) && t.AsBool() is { } telemetryOnly) {
            options.TelemetryOnly = telemetryOnly;
            Log(Level.Info, telemetryOnly ? "telemetry-only mode set by the service" : "full control enabled by the service");
            return Task.FromResult(SetReply.Done(telemetryOnly ? "telemetry only" : "full control", Channels.SequencerTelemetryOnly, telemetryOnly));
        }

        if (values.TryGetValue(Channels.SequencerState, out var s) && s.AsText() == Channels.SequencerStateIdle) {
            var running = RunningTasks;
            CancelRunningTasks();
            return Task.FromResult(SetReply.Done(running.Count == 0 ? "nothing was running" : $"stopping {running.Count} task(s)", Channels.SequencerState, Channels.SequencerStateIdle));
        }

        return Task.FromResult(SetReply.Unsupported("a sequencer takes telemetry_only and state = idle"));
    }

    private async Task<SetReply> SetMountAsync(string requestId, IReadOnlyDictionary<string, Value> values, CancellationToken cancellationToken) {
        var mount = devices.Mount;

        if (mount == null || !mount.Read().Connected) {
            return SetReply.Unbound("the mount is not connected");
        }

        if (RunningTasks.Count > 0 || instrument.CurrentCount == 0) {
            return SetReply.Busy("a task is running on this instrument");
        }

        var sky = values.ContainsKey(Channels.MountRaDeg) || values.ContainsKey(Channels.MountDecDeg);
        var axes = values.ContainsKey(Binding.HaJoint) || values.ContainsKey(Binding.DecJoint);

        if (sky && axes) {
            return SetReply.Rejected("set either the axes or ra_deg/dec_deg, not both");
        }

        if (values.TryGetValue(Channels.MountMode, out var modeValue)) {
            switch (modeValue.AsText()) {
                case Channels.MountModeParked:
                    return await SettleAsync(requestId, "parking", async () => {
                        await mount.ParkAsync(cancellationToken).ConfigureAwait(false);
                        CurrentTarget = null;
                        return SetReply.Done("parked", Channels.MountMode, Channels.MountModeParked);
                    }, cancellationToken).ConfigureAwait(false);
                case Channels.MountModeStopped:
                    await mount.StopAsync(cancellationToken).ConfigureAwait(false);
                    CurrentTarget = null;
                    return SetReply.Done("stopped", Channels.MountMode, Channels.MountModeStopped);
                case Channels.MountModeTracking:
                    return await SettleAsync(requestId, "unparking", async () => {
                        if (mount.Read().State == MountState.Parked) {
                            await mount.UnparkAsync(cancellationToken).ConfigureAwait(false);
                        }

                        await mount.SetTrackingAsync(true, cancellationToken).ConfigureAwait(false);
                        return SetReply.Done("tracking", Channels.MountMode, Channels.MountModeTracking);
                    }, cancellationToken).ConfigureAwait(false);
                default:
                    return SetReply.Rejected($"mode `{modeValue}` cannot be asked for; set ra_deg/dec_deg to slew");
            }
        }

        if (sky) {
            var reading = mount.Read();
            var ra = values.TryGetValue(Channels.MountRaDeg, out var r) ? r.AsDouble() : reading.RightAscensionJ2000Deg;
            var dec = values.TryGetValue(Channels.MountDecDeg, out var d) ? d.AsDouble() : reading.DeclinationJ2000Deg;

            if (ra is not { } raDeg || dec is not { } decDeg) {
                return SetReply.Rejected("ra_deg and dec_deg must be numbers");
            }

            if (decDeg is < -90 or > 90) {
                return SetReply.Rejected("dec_deg must be within ±90");
            }

            // accepted now; done (or rejected) once the slew settles, from a background task
            _ = Task.Run(async () => {
                try {
                    if (mount.Read().State == MountState.Parked) {
                        await mount.UnparkAsync(cancellationToken).ConfigureAwait(false);
                    }

                    CurrentTarget = (raDeg, decDeg);
                    await mount.SlewAsync(raDeg, decDeg, cancellationToken).ConfigureAwait(false);

                    if (options.EnsureTrackingAfterSlew && mount.Read().State != MountState.Tracking) {
                        await mount.SetTrackingAsync(true, cancellationToken).ConfigureAwait(false);
                    }

                    await SetDoneAsync(requestId, "tracking", AxesObserved(mount.Read())).ConfigureAwait(false);
                } catch (Exception e) {
                    await SetFailedAsync(requestId, e.Message).ConfigureAwait(false);
                }
            }, CancellationToken.None);
            return SetReply.Accepted("slewing");
        }

        if (axes) {
            return SetReply.Unsupported("this agent slews by ra_deg/dec_deg, not by axis angles");
        }

        return SetReply.Unsupported("set mode or ra_deg/dec_deg");
    }

    /// <summary>What a mount settled on, as the properties the service graphs.</summary>
    private Dictionary<string, Value> AxesObserved(MountReading r) {
        var observed = new Dictionary<string, Value>();

        if (r.RightAscensionJ2000Deg is { } ra) {
            observed[Channels.MountRaDeg] = ra;
        }

        if (r.DeclinationJ2000Deg is { } dec) {
            observed[Channels.MountDecDeg] = dec;
        }

        observed[Channels.MountMode] = r.State switch {
            MountState.Parked => Channels.MountModeParked,
            MountState.Slewing => Channels.MountModeSlewing,
            MountState.Tracking => Channels.MountModeTracking,
            _ => Channels.MountModeStopped,
        };
        return observed;
    }

    // ---- commands ---------------------------------------------------------------------------------

    /// <summary>
    /// Commands, answered as the service's own agents answer them: <c>stop</c> is done at once; <c>park</c>,
    /// <c>unpark</c>, <c>open_roof</c>, <c>close_roof</c> and <c>safe</c> are accepted and done when what they
    /// asked for is so (parked; open; for <c>safe</c>, parked and closed). One still on its way that a later
    /// command contradicts (a close while opening, a stop while parking) is cancelled and ends <c>superseded</c>.
    /// </summary>
    protected override async Task<CommandReply> OnCommandAsync(Command command, CancellationToken cancellationToken) {
        if (options.TelemetryOnly) {
            throw new InvalidOperationException($"{command.Kind} refused: {TelemetryOnlyReason}");
        }

        var mount = devices.Mount;
        var roof = devices.Roof;

        switch (command.Kind) {
            case CommandKinds.Stop:
                CancelRunningTasks();
                Supersede(command, CommandKinds.Park, CommandKinds.Safe);

                if (mount is { }) {
                    await mount.StopAsync(cancellationToken).ConfigureAwait(false);
                }

                return CommandReply.Done("stopped");

            case CommandKinds.Park: {
                var m = RequireMount();
                CancelRunningTasks();
                return Take(command, new[] { CommandKinds.Park, CommandKinds.Unpark }, "parking", async ct => {
                    await m.ParkAsync(ct).ConfigureAwait(false);
                    CurrentTarget = null;
                    await UntilAsync(() => m.Read().State == MountState.Parked, () => $"the mount reports {m.Read().State.ToString().ToLowerInvariant()}, not parked", ct).ConfigureAwait(false);
                    return "parked";
                }, cancellationToken);
            }

            case CommandKinds.Unpark: {
                var m = RequireMount();
                return Take(command, new[] { CommandKinds.Park, CommandKinds.Unpark, CommandKinds.Safe }, "unparking", async ct => {
                    await m.UnparkAsync(ct).ConfigureAwait(false);
                    await UntilAsync(() => m.Read().State != MountState.Parked, () => "the mount still reports parked", ct).ConfigureAwait(false);
                    return "unparked";
                }, cancellationToken);
            }

            case CommandKinds.OpenRoof: {
                var r = RequireRoof();
                return Take(command, new[] { CommandKinds.OpenRoof, CommandKinds.CloseRoof, CommandKinds.Safe }, "opening", async ct => {
                    await r.OpenAsync(ct).ConfigureAwait(false);
                    await UntilAsync(() => r.Read().Activity == RoofActivity.Open, () => $"the enclosure reports {RoofStateOf(r.Read().Activity)}, not open", ct).ConfigureAwait(false);
                    return "open";
                }, cancellationToken);
            }

            case CommandKinds.CloseRoof: {
                var r = RequireRoof();
                return Take(command, new[] { CommandKinds.OpenRoof, CommandKinds.CloseRoof }, "closing", async ct => {
                    await r.CloseAsync(ct).ConfigureAwait(false);
                    await UntilAsync(() => r.Read().Activity == RoofActivity.Closed, () => $"the enclosure reports {RoofStateOf(r.Read().Activity)}, not closed", ct).ConfigureAwait(false);
                    return "closed";
                }, cancellationToken);
            }

            case CommandKinds.Safe: {
                CancelRunningTasks();
                var parks = mount is { } pm && pm.Read().Connected ? pm : null;
                var closes = options.CloseRoofOnSafe && roof is { Connected: true } ? roof : null;
                return Take(command, new[] { CommandKinds.Park, CommandKinds.Unpark, CommandKinds.OpenRoof, CommandKinds.CloseRoof, CommandKinds.Safe }, closes != null ? "parking, closing" : "parking", async ct => {
                    if (parks != null) {
                        await parks.StopAsync(ct).ConfigureAwait(false);
                        await parks.ParkAsync(ct).ConfigureAwait(false);
                        CurrentTarget = null;
                        await UntilAsync(() => parks.Read().State == MountState.Parked, () => $"the mount reports {parks.Read().State.ToString().ToLowerInvariant()}, not parked", ct).ConfigureAwait(false);
                    }

                    if (closes != null) {
                        await closes.CloseAsync(ct).ConfigureAwait(false);
                        await UntilAsync(() => closes.Read().Activity == RoofActivity.Closed, () => $"the enclosure reports {RoofStateOf(closes.Read().Activity)}, not closed", ct).ConfigureAwait(false);
                    }

                    // (the service means parked and closed by a safe that is done: what was left alone is said)
                    var did = parks != null ? "parked" : "no mount is connected";
                    return closes != null ? $"{did} and closed" : roof is { Connected: true } ? $"{did}; the enclosure is left as it is" : did;
                }, cancellationToken);
            }

            default:
                throw new NotSupportedException(command.Kind);
        }

        IMountDevice RequireMount() => mount is { } d && d.Read().Connected ? d : throw new InvalidOperationException("mount is not connected");
        IRoofDevice RequireRoof() => roof is { Connected: true } d ? d : throw new InvalidOperationException("no roof is connected");
    }

    /// <summary>A command taken and not yet carried out.</summary>
    private sealed class OpenCommand {
        public OpenCommand(string kind, CancellationTokenSource stop) {
            Kind = kind;
            Stop = stop;
        }

        public string Kind { get; }

        public CancellationTokenSource Stop { get; }

        /// <summary>The kind of the later command that cut this one short.</summary>
        public volatile string? CutBy;
    }

    private readonly List<OpenCommand> openCommands = new();

    /// <summary>How long a device is given to report what its driver has just said is done.</summary>
    private static readonly TimeSpan ReportPatience = TimeSpan.FromSeconds(15);

    /// <summary>Take a command that takes time: those still on their way that it contradicts are cut short, and it is <c>done</c> when <paramref name="work"/> ends.</summary>
    private CommandReply Take(Command command, string[] cuts, string underWay, Func<CancellationToken, Task<string?>> work, CancellationToken cancellationToken) {
        Supersede(command, cuts);
        var open = new OpenCommand(command.Kind, CancellationTokenSource.CreateLinkedTokenSource(cancellationToken));

        lock (gate) {
            openCommands.Add(open);
        }

        return CommandReply.Accepted(underWay, Task.Run(async () => {
            try {
                var note = await work(open.Stop.Token).ConfigureAwait(false);
                return open.CutBy is { } late ? throw new CommandSupersededException($"cut short by {late}") : note;
            } catch (Exception) when (open.CutBy is { } by) {
                throw new CommandSupersededException($"cut short by {by}");
            } finally {
                lock (gate) {
                    openCommands.Remove(open);
                }

                open.Stop.Dispose();
            }
        }, CancellationToken.None));
    }

    /// <summary>Cut short the open commands of these kinds: their work is cancelled and they end <c>superseded</c>.</summary>
    private void Supersede(Command by, params string[] kinds) {
        List<OpenCommand> cut;

        lock (gate) {
            cut = openCommands.Where(o => o.CutBy == null && kinds.Contains(o.Kind)).ToList();
        }

        foreach (var o in cut) {
            o.CutBy = by.Kind;

            try {
                o.Stop.Cancel();
            } catch (ObjectDisposedException) {
                // it ended just now
            }
        }
    }

    /// <summary>Wait until a device reports what was asked of it (drivers answer before their state is read again); throw with <paramref name="otherwise"/> when it never does.</summary>
    private static async Task UntilAsync(Func<bool> so, Func<string> otherwise, CancellationToken cancellationToken) {
        var deadline = DateTime.UtcNow + ReportPatience;

        while (!so()) {
            if (DateTime.UtcNow >= deadline) {
                throw new InvalidOperationException(otherwise());
            }

            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>One exposure a host has to take for a task: its slot, length and filter label (null: whatever is in place).</summary>
/// <param name="Binning">n for n×n (v9); null = as the camera stands.</param>
/// <param name="Roi">The part of the sensor to read out (v9); null = the whole frame.</param>
public sealed record PlannedExposure(int Index, double Seconds, string? Filter, int? Binning = null, int? Gain = null, int? Offset = null, int? ReadoutMode = null, Roi? Roi = null);

/// <summary>A claimed task, laid out for a host that runs it with its own instructions. See <see cref="ObservatoryAgent.PlanTask"/>.</summary>
public sealed record TaskPlan(string TaskId, string TaskName, string TargetName, double RaJ2000Deg, double DecJ2000Deg, bool NeedsSlew, int Attempt, int TotalFrames, int FramesHeld, IReadOnlyList<PlannedExposure> Exposures) {
    /// <summary>Nothing to take: the service holds every frame already.</summary>
    public bool NothingLeft => Exposures.Count == 0;

    /// <summary>What the mount was doing when the plan was made (null: no mount reading).</summary>
    public MountState? MountState { get; init; }

    /// <summary>How far the mount pointed from the target when the plan was made, arcminutes (null: no coordinates).</summary>
    public double? MountOffArcmin { get; init; }

    /// <summary>Why <see cref="NeedsSlew"/> is what it is, for a log line.</summary>
    public string SlewReason => !NeedsSlew ? $"the mount tracks {MountOffArcmin:0.0}′ from it"
        : MountState == null ? "no mount reading"
        : MountState != Devices.MountState.Tracking ? $"the mount is {MountState.ToString()!.ToLowerInvariant()}, not tracking"
        : MountOffArcmin == null ? "the mount reports no coordinates"
        : $"the mount is {MountOffArcmin:0.0}′ off it";

    /// <summary>Camera rotation asked for, degrees east of north, or null.</summary>
    public double? RotationDeg { get; init; }

    public bool? Guide { get; init; }

    public int? DitherEvery { get; init; }

    /// <summary>
    /// Everything a host's own logic may branch on, by name: the task's free parameters plus the typed fields under
    /// fixed names (<c>guide</c> as <c>yes</c>/<c>no</c>, <c>dither_every</c>, <c>rotation_deg</c>, <c>task</c>,
    /// <c>target</c>, <c>program</c>, and <c>binning</c> / <c>roi</c> when the exposures agree). Keys compare
    /// case-insensitively.
    /// </summary>
    public IReadOnlyDictionary<string, string> Parameters { get; init; } = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

    public static IReadOnlyDictionary<string, string> ParametersOf(ObservationTask task) {
        var p = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        if (task.Parameters != null) {
            foreach (var (k, v) in task.Parameters) {
                p[k] = v;
            }
        }

        p["task"] = task.Name;
        p["target"] = task.Target.Name;

        if (task.Guide is { } g) {
            p["guide"] = g ? "yes" : "no";
        }

        if (task.DitherEvery is { } d) {
            p["dither_every"] = d.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        if (task.Target.RotationDeg is { } r) {
            p["rotation_deg"] = r.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
        }

        if (task.Program != null) {
            p["program"] = task.Program.Format;
        }

        // per-exposure asks become task parameters when the task's exposures agree on them
        var binnings = task.Sequence.Select(e => e.Binning).Where(b => b != null).Distinct().ToList();

        if (binnings.Count == 1) {
            p["binning"] = binnings[0]!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        var rois = task.Sequence.Select(e => e.Roi).Where(r => r != null).Distinct().ToList();

        if (rois.Count == 1) {
            p["roi"] = rois[0]!.Text();
        }

        return p;
    }
}
