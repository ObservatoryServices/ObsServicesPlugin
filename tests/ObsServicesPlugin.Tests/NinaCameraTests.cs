using NINA.Equipment.Equipment.MyCamera;
using NUnit.Framework;
using ObsServices.Core.Devices;
using ObsServices.Core.Protocol;
using ObsServicesPlugin.Nina;

namespace ObsServicesPlugin.Tests {

    /// <summary>The capture the camera adapter hands N.I.N.A. for a task's asks (protocol v9).</summary>
    public class NinaCameraTests {
        [Test]
        public void NothingAskedLeavesTheCameraAsItStands() {
            var info = new CameraInfo { Connected = true, BinX = 2, BinY = 2, XSize = 4000, YSize = 3000 };
            var s = NinaCamera.CaptureFor(30, null, null, null, null, info, 1, 3);
            Assert.That((s.Binning.X, s.Binning.Y), Is.EqualTo(((short)2, (short)2)), "the camera's current binning, not 1x1");
            Assert.That((s.Gain, s.Offset), Is.EqualTo((-1, -1)), "the camera's own gain and offset");
            Assert.That(s.EnableSubSample, Is.False);
            Assert.That((s.ExposureTime, s.ProgressExposureCount, s.TotalExposureCount), Is.EqualTo((30.0, 1, 3)));

            var cold = NinaCamera.CaptureFor(30, null, null, null, null, null, 1, 1);
            Assert.That((cold.Binning.X, cold.Binning.Y), Is.EqualTo(((short)1, (short)1)), "no camera info: 1x1");
        }

        [Test]
        public void BinningAndAPartAreAppliedInUnbinnedSensorPixels() {
            var info = new CameraInfo { Connected = true, BinX = 1, BinY = 1, XSize = 4000, YSize = 3000 };
            var s = NinaCamera.CaptureFor(10, 2, 100, 10, new Roi(100, 50, 800, 600), info, 1, 1);
            Assert.That((s.Binning.X, s.Binning.Y), Is.EqualTo(((short)2, (short)2)));
            Assert.That((s.Gain, s.Offset), Is.EqualTo((100, 10)));
            Assert.That(s.EnableSubSample, Is.True);
            Assert.That((s.SubSambleRectangle.X, s.SubSambleRectangle.Y, s.SubSambleRectangle.Width, s.SubSambleRectangle.Height), Is.EqualTo((100.0, 50.0, 800.0, 600.0)), "as asked; the driver divides by the binning itself");
            Assert.That(NinaCamera.Describe(2, new Roi(100, 50, 800, 600)), Is.EqualTo("2×2 800×600 at 100,50"));
            Assert.That(NinaCamera.Describe(1, null), Is.Empty);
        }

        [Test]
        public void ACoolerIsWarmingOnlyWhileOurWarmUpRunsAndThenSaysTheSetpointItHeld() {
            var on = NinaCamera.CoolerState(true, false, -10, null, 42);
            Assert.That((on.Activity, on.SetpointC, on.PowerPct), Is.EqualTo((CoolerActivity.On, (double?)-10.0, (double?)42.0)));

            // N.I.N.A. steps the driver's setpoint up while it warms: the one held before is what is said
            var warming = NinaCamera.CoolerState(true, true, 4, -10, 12);
            Assert.That((warming.Activity, warming.SetpointC), Is.EqualTo((CoolerActivity.Warming, (double?)-10.0)));

            var off = NinaCamera.CoolerState(false, true, 20, -10, 0);
            Assert.That((off.Activity, off.SetpointC), Is.EqualTo((CoolerActivity.Off, (double?)20.0)), "the cooler is off: the warm-up is over whatever the run says");

            var unknown = NinaCamera.CoolerState(true, false, double.NaN, null, double.NaN);
            Assert.That((unknown.SetpointC, unknown.PowerPct), Is.EqualTo(((double?)null, (double?)null)), "a driver that reports neither says nothing of them");
        }
    }
}
