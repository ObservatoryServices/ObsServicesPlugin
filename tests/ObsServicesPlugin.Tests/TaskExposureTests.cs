using NINA.Astrometry;
using NINA.Image.ImageData;
using NUnit.Framework;
using ObsServicesPlugin.Nina;
using ObsServicesPlugin.Sequencer;

namespace ObsServicesPlugin.Tests {

    /// <summary>What a task frame is stamped with: the target and the slot as they stood when its exposure started.</summary>
    public class TaskExposureTests {
        private static InputTarget Target(string name, double raDeg, double decDeg, double pa) {
            var t = new InputTarget(Angle.ByDegree(37.8), Angle.ByDegree(-122.3), null) { TargetName = name, PositionAngle = pa };
            t.InputCoordinates.Coordinates = new Coordinates(Angle.ByDegree(raDeg), Angle.ByDegree(decDeg), Epoch.J2000);
            return t;
        }

        [Test]
        public void AFrameKeepsTheTargetAndSlotOfItsOwnTaskWhenTheNextTaskTakesTheTargetOver() {
            // Run next observation holds one target object and points it at each task in turn
            var target = Target("Vega", 279.23, 38.78, 15);
            var subject = TaskExposure.SubjectOf(target, ("task-a", 4, 1));

            // the frame is still being processed when the next task is claimed
            target.TargetName = "Altair";
            target.InputCoordinates.Coordinates = new Coordinates(Angle.ByDegree(297.70), Angle.ByDegree(8.87), Epoch.J2000);
            target.PositionAngle = 90;

            var meta = new ImageMetaData();
            TaskExposure.Stamp(meta, subject);
            Assert.That((meta.Target.Name, meta.Target.PositionAngle), Is.EqualTo(("Vega", 15.0)));
            Assert.That((meta.Target.Coordinates.RADegrees, meta.Target.Coordinates.Dec), Is.EqualTo((279.23, 38.78)).Within(1e-6));
            Assert.That(NinaFrameSource.SlotOf(meta), Is.EqualTo(("task-a", (int?)4, (int?)1)), "the slot rides on the frame, not on when it is saved");
        }

        [Test]
        public void AnExposureOfNoTaskOrNoTargetIsLeftAsItIs() {
            var meta = new ImageMetaData();
            meta.Target.Name = "by hand";
            TaskExposure.Stamp(meta, TaskExposure.SubjectOf(null, null));
            Assert.That(meta.Target.Name, Is.EqualTo("by hand"));
            Assert.That(NinaFrameSource.SlotOf(meta).TaskId, Is.Null);

            // a slot already on the frame is not stamped twice
            TaskExposure.Stamp(meta, TaskExposure.SubjectOf(null, ("task-a", 0, 0)));
            TaskExposure.Stamp(meta, TaskExposure.SubjectOf(null, ("task-b", 1, 0)));
            Assert.That((NinaFrameSource.SlotOf(meta), meta.GenericHeaders.Count), Is.EqualTo((("task-a", (int?)0, (int?)0), 3)));
        }
    }
}
