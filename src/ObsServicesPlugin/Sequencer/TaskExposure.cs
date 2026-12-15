using System.ComponentModel.Composition;
using Newtonsoft.Json;
using NINA.Astrometry;
using NINA.Core.Model;
using NINA.Core.Model.Equipment;
using NINA.Core.Utility;
using NINA.Equipment.Equipment.MyCamera;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Equipment.Model;
using NINA.Image.ImageData;
using NINA.Image.Interfaces;
using NINA.Profile.Interfaces;
using NINA.Sequencer.Container;
using NINA.Sequencer.Interfaces;
using NINA.Sequencer.SequenceItem;
using NINA.Sequencer.Utility;
using NINA.Sequencer.Validations;
using NINA.WPF.Base.Interfaces.Mediator;
using NINA.WPF.Base.Interfaces.ViewModel;
using ObsServices.Core.Agent;
using ObsServices.Core.Protocol;
using ObsServicesPlugin.Nina;

namespace ObsServicesPlugin.Sequencer;

/// <summary>
/// The Observation slot's exposure step: N.I.N.A.'s Take Exposure with the camera asks a task may carry (protocol v9),
/// a binning mode and a part of the sensor. It goes through the same path as the stock instruction (capture, image
/// history, the target's name and coordinates into the metadata, the save pipeline), so file naming, plate solving
/// and the frame hook all see its frames. Binning null means "as the camera stands"; a part null means the whole frame.
/// The stock subframe instruction takes an explicit rectangle only on N.I.N.A. 3.3, hence a step of our own.
/// </summary>
[ExportMetadata("Name", "Take task exposure")]
[ExportMetadata("Description", "Take Exposure with a binning mode and a part of the sensor; the step Run next observation uses for its frames.")]
[ExportMetadata("Icon", "CameraSVG")]
[ExportMetadata("Category", "Telescope Control")]
[Export(typeof(ISequenceItem))]
[JsonObject(MemberSerialization.OptIn)]
public class TaskExposure : SequenceItem, IExposureItem, IValidatable {
    private readonly IProfileService profileService;
    private readonly ICameraMediator cameraMediator;
    private readonly IImagingMediator imagingMediator;
    private readonly IImageSaveMediator imageSaveMediator;
    private readonly IImageHistoryVM imageHistoryVM;
    private Task? imageProcessingTask;
    private double exposureTime = 60;
    private int gain = -1;
    private int offset = -1;
    private BinningMode? binning;
    private string imageType = CaptureSequence.ImageTypes.LIGHT;
    private int exposureCount;
    private Roi? roi;

    /// <summary>The task slot the next exposure fills, set by Run next observation; null for an exposure of no task.</summary>
    public (string TaskId, int Index, int Attempt)? Slot { get; set; }

    /// <summary>
    /// The next exposure is of a followed target (a satellite), readied by the agent: the frame records its place at
    /// mid-exposure and how the mount followed it. Set by Run next observation; null otherwise.
    /// </summary>
    public FollowedFrame? Followed { get; set; }

    /// <summary>What a frame is of, as it stood when its exposure started; <paramref name="Cards"/> are more header cards for it.</summary>
    public sealed record Subject(string? TargetName, Coordinates? Coordinates, double PositionAngle, (string TaskId, int Index, int Attempt)? Slot, IReadOnlyList<ObsServices.Core.Imaging.FitsCard>? Cards = null) {
        /// <summary>The subject of a followed target's frame: its place at mid-exposure, and the cards saying how it was followed.</summary>
        public Subject Following(FollowedFrame? followed) => followed == null ? this : this with {
            Coordinates = new Coordinates(Angle.ByDegree(followed.Middle.RaJ2000Deg), Angle.ByDegree(followed.Middle.DecJ2000Deg), Epoch.J2000),
            Cards = followed.Cards,
        };
    }

    /// <summary>
    /// The target and the slot now, by value. A frame is processed in the background after its exposure step has
    /// returned, and by then Run next observation may have pointed the same target object at the next task: reading
    /// the target then put the next task's name and coordinates on the last frame of the one before.
    /// </summary>
    public static Subject SubjectOf(InputTarget? target, (string TaskId, int Index, int Attempt)? slot) {
        if (target == null) {
            return new Subject(null, null, 0, slot);
        }

        var c = target.InputCoordinates?.Coordinates;
        return new Subject(
            target.DeepSkyObject?.NameAsAscii ?? target.TargetName,
            c == null ? null : new Coordinates(Angle.ByDegree(c.RADegrees), Angle.ByDegree(c.Dec), c.Epoch),
            target.PositionAngle,
            slot);
    }

    /// <summary>Writes the subject into a frame's metadata: the target, and the task slot as the keywords the frame hook reads back.</summary>
    public static void Stamp(ImageMetaData meta, Subject subject) {
        if (subject.TargetName != null) {
            meta.Target.Name = subject.TargetName;
            meta.Target.PositionAngle = subject.PositionAngle;

            if (subject.Coordinates != null) {
                meta.Target.Coordinates = subject.Coordinates;
            }
        }

        if (subject.Slot is { } slot && NinaFrameSource.SlotOf(meta).TaskId == null) {
            meta.GenericHeaders.Add(new StringMetaDataHeader(NinaCamera.TaskKey, slot.TaskId, "observatory service task"));
            meta.GenericHeaders.Add(new IntMetaDataHeader(NinaCamera.FrameKey, slot.Index, "exposure number within the task, 0-based"));
            meta.GenericHeaders.Add(new IntMetaDataHeader(NinaCamera.AttemptKey, slot.Attempt, "starts of the task before this run"));
            NinaCamera.AddCards(meta, subject.Cards);
        }
    }

    [ImportingConstructor]
    public TaskExposure(IProfileService profileService, ICameraMediator cameraMediator, IImagingMediator imagingMediator, IImageSaveMediator imageSaveMediator, IImageHistoryVM imageHistoryVM) {
        this.profileService = profileService;
        this.cameraMediator = cameraMediator;
        this.imagingMediator = imagingMediator;
        this.imageSaveMediator = imageSaveMediator;
        this.imageHistoryVM = imageHistoryVM;
    }

    [JsonProperty]
    public double ExposureTime {
        get => exposureTime;
        set { exposureTime = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(Summary)); }
    }

    /// <summary>−1 = the camera's own.</summary>
    [JsonProperty]
    public int Gain {
        get => gain;
        set { gain = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(Summary)); }
    }

    /// <summary>−1 = the camera's own.</summary>
    [JsonProperty]
    public int Offset {
        get => offset;
        set { offset = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(Summary)); }
    }

    /// <summary>Null = whatever binning the camera is set to when the exposure starts.</summary>
    [JsonProperty]
    public BinningMode Binning {
        get => binning!;
        set { binning = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(Summary)); }
    }

    [JsonProperty]
    public string ImageType {
        get => imageType;
        set { imageType = value; RaisePropertyChanged(); }
    }

    /// <summary>The frame's number within its task (0-based), shown while it runs; the block sets it per slot.</summary>
    [JsonProperty]
    public int ExposureCount {
        get => exposureCount;
        set { exposureCount = value; RaisePropertyChanged(); }
    }

    /// <summary>The part of the sensor to read out, in unbinned sensor pixels; null = the whole frame.</summary>
    public Roi? Roi {
        get => roi;
        set { roi = value; RaisePropertyChanged(); RaisePropertyChanged(nameof(Part)); RaisePropertyChanged(nameof(Summary)); }
    }

    /// <summary><see cref="Roi"/> as text, <c>x,y,width,height</c>; empty for the whole frame. What a saved sequence keeps.</summary>
    [JsonProperty]
    public string Part {
        get => roi?.Text() ?? string.Empty;
        set => Roi = ObsServices.Core.Protocol.Roi.Parse(value);
    }

    /// <summary>"2×2 · 800×600 at 100,50 · gain 100", or empty when nothing beyond time is asked.</summary>
    public string Summary {
        get {
            var parts = new List<string>();

            if (binning != null && (binning.X != 1 || binning.Y != 1)) {
                parts.Add($"{binning.X}×{binning.Y}");
            }

            if (roi != null) {
                parts.Add($"{roi.Width}×{roi.Height} at {roi.X},{roi.Y}");
            }

            if (gain > -1) {
                parts.Add($"gain {gain}");
            }

            if (offset > -1) {
                parts.Add($"offset {offset}");
            }

            return string.Join(" · ", parts);
        }
    }

    public override async Task Execute(IProgress<ApplicationStatus> progress, CancellationToken token) {
        var info = cameraMediator.GetInfo();
        // by value, now: the processing below outlives this step
        var subject = SubjectOf(RetrieveTarget(Parent)?.Target, Slot).Following(Followed);
        var bin = binning ?? (info is { Connected: true, BinX: > 0, BinY: > 0 } ? new BinningMode(info.BinX, info.BinY) : new BinningMode(1, 1));
        var capture = new CaptureSequence(ExposureTime, ImageType, null, bin, 1) {
            Gain = Gain,
            Offset = Offset,
            ProgressExposureCount = ExposureCount + 1,
            TotalExposureCount = ExposureCount + 2,
        };

        if (roi is { } part) {
            if (info?.CanSubSample == true) {
                capture.EnableSubSample = true;
                capture.SubSambleRectangle = new ObservableRectangle(part.X, part.Y, part.Width, part.Height);
            } else {
                Logger.Warning($"[ObsServices] Take task exposure: a part {part.Text()} was asked, but the camera cannot take sub frames; exposing the whole frame");
            }
        }

        var exposureData = await imagingMediator.CaptureImage(capture, token, progress);

        if (IsLightSequence()) {
            imageHistoryVM.Add(exposureData.MetaData.Image.Id, ImageType);
        }

        if (imageProcessingTask != null) {
            await imageProcessingTask;
        }

        imageProcessingTask = ProcessImageData(subject, exposureData, progress, token);
        ExposureCount++;
    }

    private async Task ProcessImageData(Subject subject, IExposureData exposureData, IProgress<ApplicationStatus> progress, CancellationToken token) {
        try {
            var imageParams = IsLightSequence() ? new PrepareImageParameters(true, true) : new PrepareImageParameters(null, false);
            var imageData = await exposureData.ToImageData(progress, token);
            Stamp(imageData.MetaData, subject);
            var prepareTask = imagingMediator.PrepareImage(imageData, imageParams, token);

            if (IsLightSequence()) {
                imageHistoryVM.PopulateStatistics(imageData.MetaData.Image.Id, await imageData.Statistics);
            }

            var root = ItemUtility.GetRootContainer(Parent);

            if (root != null) {
                imageData.MetaData.Sequence.Title = root.SequenceTitle;
            }

            await imageSaveMediator.Enqueue(imageData, prepareTask, progress, token);
        } catch (Exception e) {
            Logger.Error(e);
            throw;
        }
    }

    private bool IsLightSequence() => ImageType == CaptureSequence.ImageTypes.SNAPSHOT || ImageType == CaptureSequence.ImageTypes.LIGHT;

    private static IDeepSkyObjectContainer? RetrieveTarget(ISequenceContainer? parent) {
        while (parent != null) {
            if (parent is IDeepSkyObjectContainer container) {
                return container;
            }

            parent = parent.Parent;
        }

        return null;
    }

    public override void AfterParentChanged() {
        base.AfterParentChanged();
        Validate();
    }

    public override object Clone() => new TaskExposure(profileService, cameraMediator, imagingMediator, imageSaveMediator, imageHistoryVM) {
        Icon = Icon,
        Name = Name,
        Category = Category,
        Description = Description,
        ExposureTime = ExposureTime,
        Gain = Gain,
        Offset = Offset,
        Binning = binning!,
        ImageType = ImageType,
        Roi = Roi,
    };

    public IList<string> Issues { get; private set; } = new List<string>();

    public bool Validate() {
        var issues = new List<string>();
        var info = cameraMediator.GetInfo();

        if (info == null || !info.Connected) {
            issues.Add("the camera is not connected");
        } else {
            if (binning != null && info.BinningModes != null && info.BinningModes.Count > 0 && !info.BinningModes.Any(m => m.X == binning.X && m.Y == binning.Y)) {
                issues.Add($"the camera has no {binning.X}×{binning.Y} binning");
            }

            if (roi is { } part) {
                if (!info.CanSubSample) {
                    issues.Add("the camera cannot take sub frames");
                } else if (part.Check(info.XSize > 0 ? info.XSize : null, info.YSize > 0 ? info.YSize : null) is { } why) {
                    issues.Add(why);
                }
            }
        }

        var fileSettings = profileService.ActiveProfile.ImageFileSettings;

        if (string.IsNullOrWhiteSpace(fileSettings.FilePath)) {
            issues.Add("the image file path is empty");
        } else if (!System.IO.Directory.Exists(fileSettings.FilePath)) {
            issues.Add("the image file path does not exist");
        }

        Issues = issues;
        RaisePropertyChanged(nameof(Issues));
        return issues.Count == 0;
    }

    public override TimeSpan GetEstimatedDuration() => TimeSpan.FromSeconds(ExposureTime);

    public override string ToString() => $"Category: {Category}, Item: {nameof(TaskExposure)}, ExposureTime {ExposureTime}, Gain {Gain}, Offset {Offset}, ImageType {ImageType}, Binning {binning?.Name ?? "camera"}, Part {Part}";
}
