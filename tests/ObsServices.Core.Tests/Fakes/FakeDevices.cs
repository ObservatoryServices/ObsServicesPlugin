using ObsServices.Core;
using ObsServices.Core.Devices;
using ObsServices.Core.Sky;
using ObsServices.Core.Imaging;
using ObsServices.Core.Protocol;

namespace ObsServices.Core.Tests.Fakes;

/// <summary>
/// Software devices with the timing of real ones scaled down: a mount that slews at a rate and
/// tracks, a camera that takes the requested seconds times <see cref="TimeScale"/>, a roof, a
/// wheel and a focuser. The conformance reference for <see cref="Agent.ObservatoryAgent"/> on Linux.
/// </summary>
public sealed class FakeClock {
    /// <summary>Wall seconds per simulated second. 0.01 makes a 10 s exposure take 100 ms.</summary>
    public double TimeScale { get; set; } = 0.01;

    public Task SleepAsync(double simulatedSeconds, CancellationToken ct) => Task.Delay(TimeSpan.FromSeconds(simulatedSeconds * TimeScale), ct);
}

public sealed class FakeMount : IMountDevice {
    /// <summary>What the driver calls this device; null = the host has none chosen. A serial makes its identity strong.</summary>
    public string? EndpointId { get; set; } = "fake.mount";

    public string? Serial { get; set; }

    public EndpointInfo? Endpoint => EndpointId == null ? null : new EndpointInfo(EndpointId, "Fake mount", Serial == null ? new[] { new Identity(IdentityBy.Driver, EndpointId) } : new[] { new Identity(IdentityBy.Driver, EndpointId), new Identity(IdentityBy.Serial, Serial) });

    private readonly FakeClock clock;
    private readonly double lonDeg;
    private readonly double latDeg;
    private readonly object gate = new();
    private MountState state = MountState.Parked;
    private double ha;
    private double dec;
    private (double Ra, double Dec)? target;
    // rates against the stars (degrees per second of right ascension and declination), from when they were set
    private (double Ra, double Dec) rates;
    private double ratesSince;

    public FakeMount(FakeClock clock, double latDeg, double lonDeg) {
        this.clock = clock;
        this.latDeg = latDeg;
        this.lonDeg = lonDeg;
    }

    public bool Connected { get; set; } = true;

    public double SlewDegPerSecond { get; set; } = 4.0;

    /// <summary>What the driver reports; East (the normal pose) unless a test says otherwise.</summary>
    public PierSide PierSide { get; set; } = PierSide.East;

    public List<string> Calls { get; } = new();

    private double Lst => Astro.LstDeg(Protocol.Timestamp.Now(), lonDeg);

    public MountReading Read() {
        lock (gate) {
            if (!Connected) {
                return MountReading.Disconnected;
            }

            var lst = Lst;

            if (state == MountState.Tracking && target is { } t) {
                var moved = Protocol.Timestamp.Now() - ratesSince;
                ha = Astro.HourAngleDeg(lst, t.Ra + rates.Ra * moved);
                dec = t.Dec + rates.Dec * moved;
            }

            var ra = Astro.RaDeg(lst, ha);
            var (alt, az) = Astro.AltAz(ha, dec, latDeg);
            return new MountReading(true, state, lst, ra, dec, ra, dec, alt, az, PierSide);
        }
    }

    /// <summary>Where it stands: what N.I.N.A.'s profile would say.</summary>
    public SiteLocation? Location => new(latDeg, lonDeg, 0);

    /// <summary>The drives it offers; the default two unless a test takes one away.</summary>
    public IReadOnlyList<MountDrive> Drives { get; set; } = new[] { MountDrive.Sidereal, MountDrive.Stopped };

    /// <summary>Its driver takes right ascension and declination rates.</summary>
    public bool CanSetRates { get; set; }

    /// <summary>The rates it was last set, degrees per second; zero when none (or cleared).</summary>
    public (double Ra, double Dec) Rates {
        get {
            lock (gate) return rates;
        }
    }

    public Task SetRatesAsync(double raDegPerSec, double decDegPerSec, CancellationToken cancellationToken) {
        if (!CanSetRates) {
            return Task.FromException(new NotSupportedException("this fake takes no rates"));
        }

        Read();

        lock (gate) {
            Calls.Add($"rates {raDegPerSec * 3600:0.###} {decDegPerSec * 3600:0.###}");

            if (state == MountState.Parked) {
                throw new InvalidOperationException("mount is parked");
            }

            // from where it stands now, tracking (as N.I.N.A. turns it on for rates)
            target = (Astro.RaDeg(Lst, ha), dec);
            rates = (raDegPerSec, decDegPerSec);
            ratesSince = Protocol.Timestamp.Now();

            if (raDegPerSec != 0 || decDegPerSec != 0) {
                state = MountState.Tracking;
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>Rates end where the mount stands; under the lock.</summary>
    private void ClearRatesLocked() {
        if (rates != default && state == MountState.Tracking && target is { } t) {
            var moved = Protocol.Timestamp.Now() - ratesSince;
            target = (t.Ra + rates.Ra * moved, t.Dec + rates.Dec * moved);
        }

        rates = default;
    }

    // The fake has one frame: it reports the same place as of date and J2000, so a slew of date goes where a J2000 one would.
    public Task SlewOfDateAsync(double raDeg, double decDeg, CancellationToken ct) => SlewToAsync($"slew of date {raDeg:0.##} {decDeg:0.##}", raDeg, decDeg, ct);

    public Task SlewAsync(double raJ2000Deg, double decJ2000Deg, CancellationToken ct) => SlewToAsync($"slew {raJ2000Deg:0.##} {decJ2000Deg:0.##}", raJ2000Deg, decJ2000Deg, ct);

    private async Task SlewToAsync(string call, double raJ2000Deg, double decJ2000Deg, CancellationToken ct) {
        double distance;

        lock (gate) {
            Calls.Add(call);

            if (state == MountState.Parked) {
                throw new InvalidOperationException("mount is parked");
            }

            var targetHa = Astro.HourAngleDeg(Lst, raJ2000Deg);
            distance = Math.Max(Math.Abs(targetHa - ha), Math.Abs(decJ2000Deg - dec));
            state = MountState.Slewing;
            target = (raJ2000Deg, decJ2000Deg);
            // as N.I.N.A.'s mount here: a slew leaves no rates
            rates = default;
        }

        try {
            await clock.SleepAsync(distance / SlewDegPerSecond, ct);
        } catch (OperationCanceledException) {
            lock (gate) state = MountState.Stopped;
            throw;
        }

        lock (gate) {
            ha = Astro.HourAngleDeg(Lst, raJ2000Deg);
            dec = decJ2000Deg;
            state = MountState.Tracking;
        }
    }

    public Task SetTrackingAsync(bool enabled, CancellationToken ct) {
        lock (gate) {
            Calls.Add($"tracking {enabled}");
            ClearRatesLocked();

            if (state != MountState.Parked) {
                if (enabled && state != MountState.Tracking) {
                    // tracking from where it stopped, not back to where it last slewed
                    target = (Astro.RaDeg(Lst, ha), dec);
                }

                state = enabled ? MountState.Tracking : MountState.Stopped;
            }
        }

        return Task.CompletedTask;
    }

    public async Task ParkAsync(CancellationToken ct) {
        lock (gate) {
            Calls.Add("park");
            state = MountState.Slewing;
            target = null;
        }

        await clock.SleepAsync(5, ct);

        lock (gate) {
            ha = 90;
            dec = latDeg >= 0 ? 90 : -90;
            state = MountState.Parked;
        }
    }

    public Task UnparkAsync(CancellationToken ct) {
        lock (gate) {
            Calls.Add("unpark");
            state = MountState.Stopped;
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken ct) {
        lock (gate) {
            Calls.Add("stop");

            if (state != MountState.Parked) {
                state = MountState.Stopped;
                target = null;
            }
        }

        return Task.CompletedTask;
    }
}

public sealed class FakeCamera : ICameraDevice {
    /// <summary>What the driver calls this device; null = the host has none chosen. A serial makes its identity strong.</summary>
    public string? EndpointId { get; set; } = "fake.camera";

    public string? Serial { get; set; }

    public EndpointInfo? Endpoint => EndpointId == null ? null : new EndpointInfo(EndpointId, "Fake camera", Serial == null ? new[] { new Identity(IdentityBy.Driver, EndpointId) } : new[] { new Identity(IdentityBy.Driver, EndpointId), new Identity(IdentityBy.Serial, Serial) }, Connected);

    private readonly FakeClock clock;
    private readonly object gate = new();
    private CameraActivity activity = CameraActivity.Idle;
    private double exposure;
    private DateTime exposureEnd;

    public FakeCamera(FakeClock clock) {
        this.clock = clock;
    }

    public bool Connected { get; set; } = true;

    public double ReadoutSeconds { get; set; } = 2.0;

    public List<ExposureRequest> Exposures { get; } = new();

    /// <summary>The modes the camera offers; 1×1 and 2×2 by default. Set empty to declare nothing.</summary>
    public List<(int X, int Y)> BinningModes { get; set; } = new() { (1, 1), (2, 2) };

    public bool CanSubSample { get; set; } = true;

    public CameraCapabilities Capabilities => Connected ? new CameraCapabilities(BinningModes, CanSubSample, Width, Height, HasCooler && CanSetCooler) : CameraCapabilities.Unknown;

    /// <summary>A cooled camera; false = none, nothing reported of it.</summary>
    public bool HasCooler { get; set; } = true;

    /// <summary>The driver takes a temperature to hold.</summary>
    public bool CanSetCooler { get; set; } = true;

    public CoolerActivity Cooler { get; private set; } = CoolerActivity.On;

    public double CoolerSetpointC { get; private set; } = -10.0;

    /// <summary>What was asked of the cooler, in order.</summary>
    public List<string> CoolerCalls { get; } = new();

    /// <summary>The warm-up ends: the cooler is off.</summary>
    public void FinishWarming() {
        lock (gate) {
            if (Cooler == CoolerActivity.Warming) {
                Cooler = CoolerActivity.Off;
            }
        }
    }

    public Task<double> SetCoolerSetpointAsync(double celsius, CancellationToken ct) {
        lock (gate) {
            CoolerCalls.Add($"setpoint {celsius:0.#}");
            CoolerSetpointC = celsius;
            return Task.FromResult(CoolerSetpointC);
        }
    }

    public Task<CoolerActivity> SetCoolerAsync(CoolerActivity to, CancellationToken ct) {
        lock (gate) {
            CoolerCalls.Add(to.ToString().ToLowerInvariant());

            // (warming a cooler that is off is nothing to do: it stays off)
            if (!(to == CoolerActivity.Warming && Cooler == CoolerActivity.Off)) {
                Cooler = to;
            }

            return Task.FromResult(Cooler);
        }
    }

    /// <summary>What the camera is set to: the last exposure's asks, as a real camera keeps them.</summary>
    private int bin = 1;
    private Roi? roi;

    /// <summary>Sensor size of the synthetic frames; small so a test moves little.</summary>
    public int Width { get; set; } = 64;

    public int Height { get; set; } = 48;

    /// <summary>Every frame taken, as the FITS bytes the sink was handed.</summary>
    public List<(string Hash, byte[] Fits, FrameInfo Info)> Frames { get; } = new();

    /// <summary>Where frames go once read out (the agent's announce); null discards them.</summary>
    public Func<ReadOnlyMemory<ushort>, int, int, byte[], FrameInfo, Task>? FrameTaken { get; set; }

    /// <summary>A deterministic sky: a pedestal with noise and a few Gaussian stars, seeded by the frame count.</summary>
    public static ushort[] Synthesize(int width, int height, int seed) {
        var rng = new Random(seed);
        var px = new double[width * height];

        for (var i = 0; i < px.Length; i++) {
            px[i] = 500 + 8 * Gauss(rng);
        }

        for (var s = 0; s < 12; s++) {
            double cx = rng.NextDouble() * width, cy = rng.NextDouble() * height, amp = 200 + rng.NextDouble() * 20000, sig = 1.2 + rng.NextDouble() * 1.3;
            var r = (int)Math.Ceiling(4 * sig);

            for (var y = Math.Max(0, (int)cy - r); y < Math.Min(height, (int)cy + r + 1); y++) {
                for (var x = Math.Max(0, (int)cx - r); x < Math.Min(width, (int)cx + r + 1); x++) {
                    var d2 = Math.Pow(x + 0.5 - cx, 2) + Math.Pow(y + 0.5 - cy, 2);
                    px[y * width + x] += amp * Math.Exp(-d2 / (2 * sig * sig));
                }
            }
        }

        return px.Select(v => (ushort)Math.Clamp(Math.Round(v), 0, 65535)).ToArray();
    }

    private static double Gauss(Random rng) => Math.Sqrt(-2.0 * Math.Log(Math.Max(rng.NextDouble(), 1e-12))) * Math.Cos(2 * Math.PI * rng.NextDouble());

    public CameraReading Read() {
        lock (gate) {
            if (!Connected) {
                return CameraReading.Disconnected;
            }

            var remaining = activity == CameraActivity.Exposing ? Math.Max(0, (exposureEnd - DateTime.UtcNow).TotalSeconds / clock.TimeScale) : 0;
            var cooler = HasCooler ? new CoolerReading(Cooler, CoolerSetpointC, Cooler == CoolerActivity.On ? 35.0 : Cooler == CoolerActivity.Warming ? 10.0 : 0.0) : null;
            return new CameraReading(true, activity, -10.0, activity == CameraActivity.Exposing ? exposure : 0, remaining, bin, bin, roi, cooler);
        }
    }

    public async Task ExposeAsync(ExposureRequest request, CancellationToken ct) {
        int b;
        Roi? part;

        lock (gate) {
            activity = CameraActivity.Exposing;
            exposure = request.Seconds;
            exposureEnd = DateTime.UtcNow + TimeSpan.FromSeconds(request.Seconds * clock.TimeScale);
            bin = b = request.Binning ?? bin;
            roi = part = request.Roi;
        }

        // the frame as the camera reads it out: the part asked for (whole sensor otherwise), binned
        var width = Math.Max(1, (part?.Width ?? Width) / b);
        var height = Math.Max(1, (part?.Height ?? Height) / b);

        var started = Timestamp.Now();

        try {
            await clock.SleepAsync(request.Seconds, ct);
            lock (gate) activity = CameraActivity.ReadingOut;
            await clock.SleepAsync(ReadoutSeconds, ct);
            int seed;

            lock (gate) {
                Exposures.Add(request);
                seed = Exposures.Count;
            }

            if (FrameTaken is { } sink) {
                var pixels = Synthesize(width, height, seed);
                var fits = Fits.Write(pixels, width, height, new[] {
                    new FitsCard("IMAGETYP", "LIGHT", "frame type"),
                    new FitsCard("EXPTIME", request.Seconds, "seconds"),
                    new FitsCard("FILTER", request.Filter),
                    new FitsCard("OBJECT", request.TargetName),
                    new FitsCard("DATE-OBS", DateTimeOffset.FromUnixTimeMilliseconds((long)(started * 1000)).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff")),
                    new FitsCard("GAIN", request.Gain ?? 100),
                    new FitsCard("OFFSET", request.Offset ?? 50),
                    new FitsCard("XBINNING", b),
                    new FitsCard("YBINNING", b),
                    new FitsCard("CCD-TEMP", -10.0),
                    new FitsCard("OBSTASK", request.TaskId, "observatory service task"),
                    new FitsCard("OBSFRAME", request.FrameIndex, "exposure number within the task, 0-based"),
                }.Concat(request.Cards ?? Array.Empty<FitsCard>()));
                var info = new FrameInfo {
                    Kind = ImageKind.Light,
                    CapturedAt = started,
                    ExposureS = request.Seconds,
                    Filter = request.Filter,
                    TaskId = request.TaskId,
                    FrameIndex = request.FrameIndex,
                    Attempt = request.Attempt,
                    Gain = request.Gain ?? 100,
                    Offset = request.Offset ?? 50,
                    Binning = b,
                    TemperatureC = -10.0,
                    FileName = $"{request.TargetName}_{request.Filter}_{request.FrameIndex + 1:000}.fits",
                };
                lock (gate) Frames.Add((Fits.HashOfUInt16(pixels), fits, info));
                await sink(pixels, width, height, fits, info);
            }
        } finally {
            lock (gate) activity = CameraActivity.Idle;
        }
    }
}

public sealed class FakeFilterWheel : IFilterWheelDevice {
    /// <summary>What the driver calls this device; null = the host has none chosen. A serial makes its identity strong.</summary>
    public string? EndpointId { get; set; } = "fake.wheel";

    public string? Serial { get; set; }

    public EndpointInfo? Endpoint => EndpointId == null ? null : new EndpointInfo(EndpointId, "Fake wheel", Serial == null ? new[] { new Identity(IdentityBy.Driver, EndpointId) } : new[] { new Identity(IdentityBy.Driver, EndpointId), new Identity(IdentityBy.Serial, Serial) });

    private readonly FakeClock clock;

    public FakeFilterWheel(FakeClock clock, params string[] filters) {
        this.clock = clock;
        Filters = filters;
        CurrentFilter = filters.FirstOrDefault();
    }

    public bool Connected { get; set; } = true;

    public IReadOnlyList<string> Filters { get; }

    public string? CurrentFilter { get; private set; }

    public List<string> Changes { get; } = new();

    public async Task ChangeFilterAsync(string filter, CancellationToken ct) {
        if (!Filters.Contains(filter)) {
            throw new ArgumentException($"no filter {filter}");
        }

        await clock.SleepAsync(3, ct);
        CurrentFilter = filter;
        Changes.Add(filter);
    }
}

public sealed class FakeRoof : IRoofDevice {
    /// <summary>What the driver calls this device; null = the host has none chosen. A serial makes its identity strong.</summary>
    public string? EndpointId { get; set; } = "fake.roof";

    public string? Serial { get; set; }

    public EndpointInfo? Endpoint => EndpointId == null ? null : new EndpointInfo(EndpointId, "Fake roof", Serial == null ? new[] { new Identity(IdentityBy.Driver, EndpointId) } : new[] { new Identity(IdentityBy.Driver, EndpointId), new Identity(IdentityBy.Serial, Serial) });

    private readonly FakeClock clock;
    private RoofActivity activity = RoofActivity.Closed;

    public FakeRoof(FakeClock clock) {
        this.clock = clock;
    }

    public bool Connected { get; set; } = true;

    public double TravelSeconds { get; set; } = 20;

    /// <summary>A dome: it turns. Null azimuth = a roof.</summary>
    public double? AzimuthDeg { get; set; }

    public bool Following { get; private set; }

    public bool Slewing { get; private set; }

    public bool CanSetShutter { get; set; } = true;

    public bool CanSetAzimuth { get; set; } = true;

    public bool CanFollow { get; set; } = true;

    /// <summary>Make the shutter report a fault.</summary>
    public bool Fault { get; set; }

    public List<string> Calls { get; } = new();

    public RoofReading Read() => new(Fault ? RoofActivity.Error : activity, AzimuthDeg, Slewing, Following, AtPark: AzimuthDeg is 0, AtHome: AzimuthDeg is 90, CanSetShutter: CanSetShutter, CanSetAzimuth: CanSetAzimuth, CanFollow: CanFollow);

    public async Task OpenAsync(CancellationToken ct) {
        Calls.Add("open");

        if (activity == RoofActivity.Open) {
            return;
        }

        activity = RoofActivity.Opening;
        await clock.SleepAsync(TravelSeconds, ct);
        activity = RoofActivity.Open;
    }

    public async Task CloseAsync(CancellationToken ct) {
        Calls.Add("close");

        if (activity == RoofActivity.Closed) {
            return;
        }

        activity = RoofActivity.Closing;
        await clock.SleepAsync(TravelSeconds, ct);
        activity = RoofActivity.Closed;
    }

    public async Task SlewToAzimuthAsync(double degrees, CancellationToken ct) {
        Calls.Add($"slew {degrees:0.#}");

        if (AzimuthDeg == null) {
            throw new NotSupportedException("a roof does not turn");
        }

        Following = false;
        Slewing = true;
        await clock.SleepAsync(TravelSeconds / 4, ct);
        AzimuthDeg = degrees;
        Slewing = false;
    }

    public Task SetFollowingAsync(bool on, CancellationToken ct) {
        Calls.Add(on ? "follow" : "unfollow");

        if (AzimuthDeg == null) {
            throw new NotSupportedException("a roof does not turn");
        }

        Following = on;
        return Task.CompletedTask;
    }
}

/// <summary>A power switch: outlets that are on or off, switched after a moment.</summary>
public sealed class FakePowerSwitch : IPowerSwitchDevice {
    private readonly FakeClock clock;
    private readonly bool[] on;

    public FakePowerSwitch(FakeClock clock, int outlets = 8) {
        this.clock = clock;
        on = Enumerable.Repeat(true, outlets).ToArray();
    }

    public string? EndpointId { get; set; } = "fake.switch";

    public EndpointInfo? Endpoint => EndpointId == null ? null : new EndpointInfo(EndpointId, "Fake switch", new[] { new Identity(IdentityBy.Driver, EndpointId), new Identity(IdentityBy.Network, "10.0.0.9:80") });

    public bool Connected { get; set; } = true;

    /// <summary>Simulated seconds a relay takes.</summary>
    public double SwitchSeconds { get; set; } = 1;

    public List<string> Calls { get; } = new();

    public IReadOnlyList<OutletReading> Outlets => on.Select((o, i) => new OutletReading($"Relay {i + 1}", o)).ToList();

    public async Task SwitchAsync(int outlet, bool to, CancellationToken ct) {
        lock (Calls) Calls.Add($"{outlet} {(to ? "on" : "off")}");
        await clock.SleepAsync(SwitchSeconds, ct);
        on[outlet - 1] = to;
    }
}

public sealed class FakeFocuser : IFocuserDevice {
    /// <summary>What the driver calls this device; null = the host has none chosen. A serial makes its identity strong.</summary>
    public string? EndpointId { get; set; } = "fake.focuser";

    public string? Serial { get; set; }

    public EndpointInfo? Endpoint => EndpointId == null ? null : new EndpointInfo(EndpointId, "Fake focuser", Serial == null ? new[] { new Identity(IdentityBy.Driver, EndpointId) } : new[] { new Identity(IdentityBy.Driver, EndpointId), new Identity(IdentityBy.Serial, Serial) });

    public bool Connected { get; set; } = true;

    public int? Position { get; set; } = 15000;

    public Task MoveAsync(int position, CancellationToken cancellationToken) {
        Position = position;
        return Task.CompletedTask;
    }
}

/// <summary>
/// A sequencer in software: "runs" a program by sleeping through the digest's exposures in scaled
/// time, one frame at a time, and remembers the bodies it was handed.
/// </summary>
public sealed class FakeSequencerHost : ISequencerHost {
    /// <summary>What the driver calls this device; null = the host has none chosen. A serial makes its identity strong.</summary>
    public string? EndpointId { get; set; } = "fake.sequencer";

    public string? Serial { get; set; }

    public EndpointInfo? Endpoint => EndpointId == null ? null : new EndpointInfo(EndpointId, "Fake sequencer", Serial == null ? new[] { new Identity(IdentityBy.Driver, EndpointId) } : new[] { new Identity(IdentityBy.Driver, EndpointId), new Identity(IdentityBy.Serial, Serial) });

    private readonly FakeClock clock;
    private bool running;
    private string? program;
    private string? runningItem;

    public FakeSequencerHost(FakeClock clock, params string[] formats) {
        this.clock = clock;
        Formats = formats.Length == 0 ? new[] { "nina.sequence", "nina.target", "nina.template" } : formats;
    }

    public bool Connected { get; set; } = true;

    public IReadOnlyList<string> Formats { get; }

    public List<string> Extensions { get; } = new() { "DaleGhent.NINA.AstroPhysicsTools" };

    public List<(string Id, long Revision, string Sha256, int BodyLength)> Runs { get; } = new();

    public SequencerReading Read() => Connected
        ? new SequencerReading(true, "N.I.N.A.", "3.3.0.1060", "Test profile", running, program, runningItem, Extensions)
        : SequencerReading.Disconnected;

    public async Task RunProgramAsync(ObsServices.Core.Protocol.ProgramRef p, ObsServices.Core.Protocol.ObservationTask task, IProgress<int> progress, CancellationToken cancellationToken) {
        Runs.Add((p.Id, p.Revision, p.Sha256, p.Body?.Length ?? 0));
        running = true;
        program = p.Id;

        try {
            var frames = task.Sequence.SelectMany(e => Enumerable.Repeat(e, e.Count)).ToList();
            var done = 0;

            foreach (var frame in frames) {
                cancellationToken.ThrowIfCancellationRequested();
                runningItem = $"Take Exposure {frame.Filter} {frame.Seconds:0}s";
                await clock.SleepAsync(frame.Seconds, cancellationToken);
                progress.Report(++done);
            }
        } finally {
            running = false;
            runningItem = null;
        }
    }
}
