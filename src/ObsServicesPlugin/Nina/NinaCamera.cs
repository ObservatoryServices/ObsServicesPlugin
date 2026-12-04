using NINA.Astrometry;
using NINA.Core.Enum;
using NINA.Core.Model;
using NINA.Core.Model.Equipment;
using NINA.Core.Utility;
using NINA.Equipment.Equipment.MyCamera;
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

    public CameraReading Read() {
        var info = camera.GetInfo();

        if (info == null || !info.Connected) {
            return CameraReading.Disconnected;
        }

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

            return new CameraCapabilities(modes, info.CanSubSample, info.XSize, info.YSize);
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
