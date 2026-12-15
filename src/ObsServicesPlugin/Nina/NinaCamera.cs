using NINA.Astrometry;
using NINA.Core.Enum;
using NINA.Core.Model;
using NINA.Core.Model.Equipment;
using NINA.Core.Utility;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Equipment.Model;
using NINA.Image.ImageData;
using NINA.Profile.Interfaces;
using NINA.WPF.Base.Interfaces.Mediator;
using ObsServices.Core.Devices;
using ObsServices.Core.Protocol;

namespace ObsServicesPlugin.Nina;

/// <summary>
/// The N.I.N.A. camera as the core sees it. Frames go through the same path as the sequencer's
/// "Take Exposure": capture via the imaging mediator, then the image save pipeline with the target
/// written into the metadata, so file naming, plate solving and image history all see them.
/// </summary>
public sealed class NinaCamera : ICameraDevice {
    private readonly ICameraMediator camera;
    private readonly IImagingMediator imaging;
    private readonly IImageSaveMediator imageSave;
    private readonly IProfileService profiles;
    private readonly object gate = new();
    private DateTime exposureEnd;
    private double exposureSeconds;
    private bool exposing;
    private DateTime? externalStart;
    private double? expectedSeconds;

    public NinaCamera(ICameraMediator camera, IImagingMediator imaging, IImageSaveMediator imageSave, IProfileService profiles) {
        this.camera = camera;
        this.imaging = imaging;
        this.imageSave = imageSave;
        this.profiles = profiles;
    }

    public EndpointInfo? Endpoint {
        get {
            var info = camera.GetInfo();
            var facts = new Dictionary<string, Value>();

            if (info is { Connected: true, PixelSize: > 0 } && !double.IsNaN(info.PixelSize)) {
                facts["pixel_um"] = info.PixelSize;
            }

            return NinaEndpoint.Of(info, () => camera.GetDevice() as IDevice, profiles.ActiveProfile?.CameraSettings?.Id, facts);
        }
    }

    public CameraReading Read() {
        var info = camera.GetInfo();

        if (info == null || !info.Connected) {
            return CameraReading.Disconnected;
        }

        return ReadCamera(info) with { Cooler = CoolerOf(info) };
    }

    // ---- the cooler ---------------------------------------------------------------------------------
    //
    // The mediator offers N.I.N.A.'s cool and warm routines but no plain switch, so on, off and the temperature
    // to hold are written to the driver itself, as N.I.N.A.'s own camera panel does. Warming is N.I.N.A.'s
    // routine, which steps the driver's setpoint up over the profile's warming time and then switches the cooler
    // off; while it runs the setpoint reported is the one that was held before, and the driver is given it back
    // when the warm-up ends, so that `on` afterwards returns to it.

    /// <summary>The warm-up used when the profile asks for none: a setpoint jumped to ambient is not gentle.</summary>
    public static readonly TimeSpan DefaultWarming = TimeSpan.FromMinutes(10);

    private readonly object coolerGate = new();
    private CancellationTokenSource? warmingStop;
    private Task? warmingRun;
    private double? heldSetpoint;

    private ICamera? Driver => camera.GetInfo() is { Connected: true } ? camera.GetDevice() as ICamera : null;

    private ICamera RequireDriver() => Driver ?? throw new InvalidOperationException("the camera is not connected");

    /// <summary>The cooler as N.I.N.A. last read it; null on a camera that takes no temperature.</summary>
    private CoolerReading? CoolerOf(CameraInfo info) {
        if (!info.CanSetTemperature) {
            return null;
        }

        double? held;
        bool warming;

        lock (coolerGate) {
            warming = warmingRun is { IsCompleted: false };
            held = heldSetpoint;
        }

        return CoolerState(info.CoolerOn, warming, info.TemperatureSetPoint, held, info.CoolerPower);
    }

    /// <summary>What is reported of a cooler: <c>warming</c> only while a warm-up of ours runs on a cooler still on, and then the setpoint held before it.</summary>
    public static CoolerReading CoolerState(bool coolerOn, bool warming, double driverSetpoint, double? heldSetpoint, double power) {
        var activity = !coolerOn ? CoolerActivity.Off : warming ? CoolerActivity.Warming : CoolerActivity.On;
        var setpoint = warming && heldSetpoint is { } held ? held : driverSetpoint;
        return new CoolerReading(activity, double.IsNaN(setpoint) ? null : setpoint, double.IsNaN(power) ? null : Math.Clamp(power, 0, 100));
    }

    public Task<double> SetCoolerSetpointAsync(double celsius, CancellationToken cancellationToken) {
        var driver = RequireDriver();

        lock (coolerGate) {
            if (warmingRun is { IsCompleted: false }) {
                // N.I.N.A. is stepping the driver's setpoint: this is the one to return to
                heldSetpoint = celsius;
                return Task.FromResult(celsius);
            }
        }

        driver.TemperatureSetPoint = celsius;
        var reported = driver.TemperatureSetPoint;
        return Task.FromResult(double.IsNaN(reported) ? celsius : reported);
    }

    public async Task<CoolerActivity> SetCoolerAsync(CoolerActivity to, CancellationToken cancellationToken) {
        var driver = RequireDriver();

        if (to == CoolerActivity.Warming) {
            lock (coolerGate) {
                if (warmingRun is { IsCompleted: false }) {
                    return CoolerActivity.Warming;
                }

                if (!driver.CoolerOn) {
                    // (warming a cooler that is off is nothing to do: it stays off)
                    return CoolerActivity.Off;
                }

                var before = driver.TemperatureSetPoint;
                heldSetpoint = double.IsNaN(before) ? null : before;
                var stop = warmingStop = new CancellationTokenSource();
                var minutes = profiles.ActiveProfile.CameraSettings.WarmingDuration;
                var over = minutes > 0 ? TimeSpan.FromMinutes(minutes) : DefaultWarming;
                warmingRun = Task.Run(() => WarmAsync(over, stop));
            }

            return CoolerActivity.Warming;
        }

        await EndWarmingAsync().ConfigureAwait(false);
        driver.CoolerOn = to == CoolerActivity.On;
        return driver.CoolerOn ? CoolerActivity.On : CoolerActivity.Off;
    }

    private async Task WarmAsync(TimeSpan over, CancellationTokenSource stop) {
        try {
            await camera.WarmCamera(over, new Progress<ApplicationStatus>(), stop.Token).ConfigureAwait(false);
        } catch (OperationCanceledException) {
            // switched on or off meanwhile
        } catch (Exception e) {
            Logger.Warning($"ObsServices: warming the camera ended early: {e.Message}");
        } finally {
            // the driver gets back the temperature it held, so `on` returns to it
            double? held;

            lock (coolerGate) {
                held = heldSetpoint;
                heldSetpoint = null;
            }

            try {
                if (held is { } celsius && Driver is { } driver) {
                    driver.TemperatureSetPoint = celsius;
                }
            } catch (Exception e) {
                Logger.Warning($"ObsServices: the cooler's setpoint could not be put back to {held:0.#} °C: {e.Message}");
            }

            stop.Dispose();
        }
    }

    /// <summary>End a warm-up under way and wait until N.I.N.A. has let go of the setpoint.</summary>
    private async Task EndWarmingAsync() {
        Task? run;

        lock (coolerGate) {
            run = warmingRun;

            if (run is { IsCompleted: false }) {
                try {
                    warmingStop?.Cancel();
                } catch (ObjectDisposedException) {
                    // it ended just now
                }
            }
        }

        if (run != null) {
            await run.ConfigureAwait(false);
        }
    }

    private CameraReading ReadCamera(CameraInfo info) {
        lock (gate) {
            var activity = info.CameraState switch {
                CameraStates.Exposing or CameraStates.Waiting => CameraActivity.Exposing,
                CameraStates.Reading or CameraStates.Download => CameraActivity.ReadingOut,
                _ => exposing || info.IsExposing ? CameraActivity.Exposing : CameraActivity.Idle,
            };
            double? temperature = double.IsNaN(info.Temperature) ? null : info.Temperature;

            if (exposing) {
                // an exposure this wrapper started (agent mode): its own timing
                return new CameraReading(true, activity, temperature, exposureSeconds, Math.Max(0, (exposureEnd - DateTime.UtcNow).TotalSeconds));
            }

            if (info.IsExposing) {
                // an exposure N.I.N.A.'s own instruction started (sequencer mode, or the user): N.I.N.A. publishes when it
                // ends; the length is what the block announced, else what the end time implied when the exposure was first seen
                var now = DateTime.Now;
                externalStart ??= now;
                var remaining = Math.Max(0, (info.ExposureEndTime - now).TotalSeconds);
                var length = expectedSeconds ?? Math.Max(remaining, (info.ExposureEndTime - externalStart.Value).TotalSeconds);
                return new CameraReading(true, CameraActivity.Exposing, temperature, length, remaining);
            }

            externalStart = null;
            expectedSeconds = null;
            return new CameraReading(true, activity, temperature, 0, 0, info.BinX, info.BinY, CurrentRoi(info));
        }
    }

    /// <summary>The part the camera is set to read out, or null for the whole frame.</summary>
    private static Roi? CurrentRoi(CameraInfo info) =>
        info.IsSubSampleEnabled && info.SubSampleWidth > 0 && info.SubSampleHeight > 0 && (info.SubSampleX > 0 || info.SubSampleY > 0 || info.SubSampleWidth < info.XSize || info.SubSampleHeight < info.YSize)
            ? new Roi(info.SubSampleX, info.SubSampleY, info.SubSampleWidth, info.SubSampleHeight)
            : null;

    /// <summary>The camera's modes, sub-sampling and sensor size (v9), from N.I.N.A.'s camera info; unknown until connected.</summary>
    public CameraCapabilities Capabilities {
        get {
            var info = camera.GetInfo();

            if (info == null || !info.Connected) {
                return CameraCapabilities.Unknown;
            }

            var modes = (info.BinningModes ?? Enumerable.Empty<BinningMode>()).Where(m => m.X > 0 && m.Y > 0).Select(m => ((int)m.X, (int)m.Y)).Distinct().ToList();

            if (modes.Count == 0) {
                modes.Add((1, 1));
            }

            return new CameraCapabilities(modes, info.CanSubSample, info.XSize, info.YSize, info.CanSetTemperature);
        }
    }

    /// <summary>
    /// The capture N.I.N.A. is handed for one frame: the binning asked, else what the camera is set to; gain and offset
    /// asked, else the camera's own (−1); the part asked as a sub-sample in unbinned sensor pixels, which is the
    /// convention N.I.N.A.'s drivers expect (ASCOM divides by the binning itself).
    /// </summary>
    public static CaptureSequence CaptureFor(double seconds, int? binning, int? gain, int? offset, Roi? roi, CameraInfo? info, int progressCount, int totalCount) {
        var bin = binning is { } b && b > 0 ? (short)b : info is { Connected: true, BinX: > 0, BinY: > 0 } ? info.BinX : (short)1;
        var binY = binning is { } b2 && b2 > 0 ? (short)b2 : info is { Connected: true, BinX: > 0, BinY: > 0 } ? info.BinY : bin;
        var sequence = new CaptureSequence(seconds, CaptureSequence.ImageTypes.LIGHT, null, new BinningMode(bin, binY), 1) {
            Gain = gain ?? -1,
            Offset = offset ?? -1,
            ProgressExposureCount = progressCount,
            TotalExposureCount = totalCount,
        };

        if (roi != null) {
            sequence.EnableSubSample = true;
            sequence.SubSambleRectangle = new ObservableRectangle(roi.X, roi.Y, roi.Width, roi.Height);
        }

        return sequence;
    }

    /// <summary>What the Observation step shows for an exposure's camera asks: "2×2", "800×600 at 100,50", or nothing.</summary>
    public static string Describe(int? binning, Roi? roi) {
        var parts = new List<string>();

        if (binning is { } b && b > 1) {
            parts.Add($"{b}×{b}");
        }

        if (roi != null) {
            parts.Add($"{roi.Width}×{roi.Height} at {roi.X},{roi.Y}");
        }

        return string.Join(" ", parts);
    }

    /// <summary>An exposure of this length is about to be taken by N.I.N.A.'s own instruction (the sequencer block says so), so the telemetry can report its full length while it runs.</summary>
    public void ExpectExposure(double seconds) {
        lock (gate) {
            expectedSeconds = seconds > 0 ? seconds : null;
            externalStart = null;
        }
    }

    /// <summary>FITS keywords naming the slot a task frame fills; the frame hook reads them back from the metadata.</summary>
    public const string TaskKey = "OBSTASK";

    public const string FrameKey = "OBSFRAME";

    public const string AttemptKey = "OBSTRY";

    /// <summary>Header cards the core made for a frame (a followed target's) as N.I.N.A. metadata, which its writers put in every header.</summary>
    public static void AddCards(ImageMetaData meta, IEnumerable<ObsServices.Core.Imaging.FitsCard>? cards) {
        foreach (var card in cards ?? Array.Empty<ObsServices.Core.Imaging.FitsCard>()) {
            var comment = card.Comment ?? string.Empty;
            IGenericMetaDataHeader? header = card.Value switch {
                string text => new StringMetaDataHeader(card.Key, text, comment),
                bool flag => new BoolMetaDataHeader(card.Key, flag, comment),
                int n => new IntMetaDataHeader(card.Key, n, comment),
                long n when n is >= int.MinValue and <= int.MaxValue => new IntMetaDataHeader(card.Key, (int)n, comment),
                long n => new StringMetaDataHeader(card.Key, n.ToString(System.Globalization.CultureInfo.InvariantCulture), comment),
                double x => new DoubleMetaDataHeader(card.Key, x, comment),
                float x => new DoubleMetaDataHeader(card.Key, x, comment),
                _ => null,
            };

            if (header != null) {
                meta.GenericHeaders.Add(header);
            }
        }
    }

    public async Task ExposeAsync(ExposureRequest request, CancellationToken cancellationToken) {
        // The filter wheel is driven by the agent before the exposure, so no FilterType here.
        var sequence = CaptureFor(request.Seconds, request.Binning, request.Gain, request.Offset, request.Roi, camera.GetInfo(), request.FrameIndex + 1, request.FrameCount);
        var progress = new Progress<ApplicationStatus>();

        lock (gate) {
            exposing = true;
            exposureSeconds = request.Seconds;
            exposureEnd = DateTime.UtcNow + TimeSpan.FromSeconds(request.Seconds);
        }

        try {
            var exposureData = await imaging.CaptureImage(sequence, cancellationToken, progress, request.TargetName);
            var imageData = await exposureData.ToImageData(progress, cancellationToken);
            imageData.MetaData.Target.Name = request.TargetName;
            imageData.MetaData.Target.Coordinates = new Coordinates(Angle.ByDegree(request.RaJ2000Deg), Angle.ByDegree(request.DecJ2000Deg), Epoch.J2000);
            imageData.MetaData.Sequence.Title = request.TaskName;
            // the slot this frame fills (v7): rides in the metadata through N.I.N.A.'s asynchronous save pipeline, is read
            // back in the before-save hook, and lands in every FITS/XISF header N.I.N.A. writes, the spool copy included
            imageData.MetaData.GenericHeaders.Add(new StringMetaDataHeader(TaskKey, request.TaskId, "observatory service task"));
            imageData.MetaData.GenericHeaders.Add(new IntMetaDataHeader(FrameKey, request.FrameIndex, "exposure number within the task, 0-based"));
            imageData.MetaData.GenericHeaders.Add(new IntMetaDataHeader(AttemptKey, request.Attempt, "starts of the task before this run"));
            AddCards(imageData.MetaData, request.Cards);
            var prepared = imaging.PrepareImage(imageData, new PrepareImageParameters(true, true), cancellationToken);
            await imageSave.Enqueue(imageData, prepared, progress, cancellationToken);
        } catch (OperationCanceledException) {
            camera.AbortExposure();
            throw;
        } finally {
            lock (gate) {
                exposing = false;
            }
        }
    }
}
