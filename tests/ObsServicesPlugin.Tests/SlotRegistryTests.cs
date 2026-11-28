using NUnit.Framework;
using ObsServicesPlugin.Sequencer;

namespace ObsServicesPlugin.Tests {

    /// <summary>Frames N.I.N.A.'s own Take Exposure took for a task are matched to their slot by the exposure's start time.</summary>
    public class SlotRegistryTests {
        [Test]
        public void TheLatestMarkBeforeTheExposureStartWins() {
            var slots = new SlotRegistry();
            Assert.That(slots.Resolve(1000), Is.Null, "nothing marked");

            slots.Mark("t1", 0, 0, atUnixSeconds: 1000);
            slots.Mark("t1", 1, 0, atUnixSeconds: 1030);
            slots.Mark("t2", 0, 1, atUnixSeconds: 1100);

            Assert.That(slots.Resolve(1001), Is.EqualTo(("t1", 0, 0)));
            Assert.That(slots.Resolve(1031.5), Is.EqualTo(("t1", 1, 0)), "the second exposure, saved late, still finds its own mark");
            Assert.That(slots.Resolve(1099), Is.EqualTo(("t1", 1, 0)), "an exposure starting before the next mark belongs to the previous slot");
            Assert.That(slots.Resolve(1100.5), Is.EqualTo(("t2", 0, 1)));
            Assert.That(slots.Resolve(999), Is.Null, "an exposure that started before any mark is not a task frame");
            Assert.That(slots.Resolve(1098.5), Is.EqualTo(("t2", 0, 1)), "two seconds of slack for the time between our mark and the shutter");

            slots.Clear();
            Assert.That(slots.Resolve(1100.5), Is.Null);
        }

        [Test]
        public void OldMarksAreForgotten() {
            var slots = new SlotRegistry { Memory = TimeSpan.FromMinutes(10) };
            slots.Mark("old", 0, 0, atUnixSeconds: 1000);
            Assert.That(slots.Resolve(1000 + 11 * 60), Is.Null, "a mark older than the memory never claims a frame");
            slots.Mark("new", 0, 0, atUnixSeconds: 1000 + 11 * 60);
            Assert.That(slots.Resolve(1000 + 11 * 60 + 1), Is.EqualTo(("new", 0, 0)));
        }
    
        [Test]
        public void ACountingMarkNumbersAProgramsFramesAsTheyCome() {
            var slots = new SlotRegistry();
            slots.MarkCounting("prog", firstIndex: 2, attempt: 0, atUnixSeconds: 1000);
            Assert.That(slots.Resolve(1010), Is.EqualTo(("prog", 2, 0)));
            Assert.That(slots.Resolve(1040), Is.EqualTo(("prog", 3, 0)));
            Assert.That(slots.Resolve(1070), Is.EqualTo(("prog", 4, 0)));

            // a per-slot mark after it takes over as usual
            slots.Mark("t", 0, 0, atUnixSeconds: 1100);
            Assert.That(slots.Resolve(1101), Is.EqualTo(("t", 0, 0)));
            Assert.That(slots.Resolve(1102), Is.EqualTo(("t", 0, 0)), "a plain mark does not count");
        }
    }
}
