using NUnit.Framework;
using ObsServices.Core.Protocol;
using ObsServicesPlugin.Nina;

namespace ObsServicesPlugin.Tests {

    /// <summary>The pieces of the frame hook that need no N.I.N.A. runtime.</summary>
    public class NinaFrameSourceTests {
        [Test]
        public void SharingFollowsTheKindSwitches() {
            var off = new FrameSharing(false, true, true);
            Assert.That(off.Shares(ImageKind.Light), Is.False);

            var lightsOnly = new FrameSharing(true, false, false);
            Assert.That(lightsOnly.Shares(ImageKind.Light), Is.True);
            Assert.That(lightsOnly.Shares(ImageKind.Dark), Is.False);
            Assert.That(lightsOnly.Shares(ImageKind.Other), Is.False);

            var all = new FrameSharing(true, true, true);
            Assert.That(new[] { ImageKind.Bias, ImageKind.Dark, ImageKind.Flat, ImageKind.Light, ImageKind.Other }.All(all.Shares), Is.True);
        }

        [Test]
        public void ExposureStartIsReadAsLocalTimeUnlessMarkedUtc() {
            var utc = new DateTime(2026, 11, 7, 3, 0, 0, DateTimeKind.Utc);
            Assert.That(NinaFrameSource.UnixSeconds(utc), Is.EqualTo(new DateTimeOffset(utc).ToUnixTimeSeconds()));

            var local = new DateTime(2026, 11, 7, 3, 0, 0, DateTimeKind.Local);
            Assert.That(NinaFrameSource.UnixSeconds(local), Is.EqualTo(new DateTimeOffset(local).ToUnixTimeSeconds()));

            // N.I.N.A. hands over DateTime.Now, whose kind is Local; an unspecified kind is read the same way
            var unspecified = new DateTime(2026, 11, 7, 3, 0, 0, DateTimeKind.Unspecified);
            Assert.That(NinaFrameSource.UnixSeconds(unspecified), Is.EqualTo(NinaFrameSource.UnixSeconds(local)));

            Assert.That(NinaFrameSource.UnixSeconds(DateTime.MinValue), Is.EqualTo(Timestamp.Now()).Within(5), "no stamp: now");
        }

        [Test]
        public void ImageTypesMapToKinds() {
            Assert.That(ImageKindExtensions.ParseImageKind("LIGHT"), Is.EqualTo(ImageKind.Light));
            Assert.That(ImageKindExtensions.ParseImageKind("DARKFLAT"), Is.EqualTo(ImageKind.Dark));
            Assert.That(ImageKindExtensions.ParseImageKind("SNAPSHOT"), Is.EqualTo(ImageKind.Other));
            Assert.That(ImageKindExtensions.ParseImageKind(null), Is.EqualTo(ImageKind.Other));
        }
    
        [Test]
        public void ReadsTheSlotStampedOnATaskExposureAndNothingOnAHandShot() {
            var meta = new NINA.Image.ImageData.ImageMetaData();
            Assert.That(NinaFrameSource.SlotOf(meta), Is.EqualTo(((string?)null, (int?)null, (int?)null)), "a frame the user shot by hand");

            meta.GenericHeaders.Add(new NINA.Image.ImageData.StringMetaDataHeader(NinaCamera.TaskKey, "task-1"));
            meta.GenericHeaders.Add(new NINA.Image.ImageData.IntMetaDataHeader(NinaCamera.FrameKey, 4));
            Assert.That(NinaFrameSource.SlotOf(meta), Is.EqualTo(("task-1", (int?)4, (int?)0)), "no attempt header means the first start");

            meta.GenericHeaders.Add(new NINA.Image.ImageData.IntMetaDataHeader(NinaCamera.AttemptKey, 2));
            Assert.That(NinaFrameSource.SlotOf(meta), Is.EqualTo(("task-1", (int?)4, (int?)2)));
        }

        [Test]
        public void ATargetNameEndingInAPrimeIsSharedWithItsStringClosed() {
            var meta = new NINA.Image.ImageData.ImageMetaData();
            meta.Target.Name = "00h 45.9m \u221224\u00b0 57.2\u2032";
            meta.Telescope.Name = "Barnard\u2019s refractor";
            meta.Image.ImageType = "LIGHT";
            meta.Image.ExposureTime = 90;
            var fits = new NINA.Image.FileFormat.FITS.FITS(new ushort[] { 1, 2, 3, 4, 5, 6 }, 3, 2);
            fits.PopulateHeaderCards(meta);
            byte[] bytes;

            using (var ms = new System.IO.MemoryStream()) {
                fits.Write(ms);
                bytes = ms.ToArray();
            }

            // as N.I.N.A. writes it, the prime is a quote nothing doubled and the string runs off the card
            var asWritten = bytes.ToArray();
            ObsServices.Core.Imaging.Fits.AsciiHeader(asWritten);
            Assert.That(Assert.Throws<ObsServices.Core.Imaging.FitsException>(() => ObsServices.Core.Imaging.Fits.ParseHeader(asWritten))!.Message,
                Is.EqualTo("unterminated string in card OBJECT"));

            var changed = ObsServices.Core.Imaging.Fits.RespellStrings(bytes, NinaFrameSource.WrittenCards(fits));
            ObsServices.Core.Imaging.Fits.AsciiHeader(bytes);

            Assert.That(changed, Does.Contain("OBJECT").And.Contain("TELESCOP"));
            var header = ObsServices.Core.Imaging.Fits.ParseHeader(bytes).Header;
            Assert.That(header["OBJECT"]!.GetValue<string>(), Is.EqualTo("00h 45.9m -24d 57.2'"));
            Assert.That(header["TELESCOP"]!.GetValue<string>(), Is.EqualTo("Barnard's refractor"));
            Assert.That(header["IMAGETYP"]!.GetValue<string>(), Is.EqualTo("LIGHT"));
        }
    }
}
