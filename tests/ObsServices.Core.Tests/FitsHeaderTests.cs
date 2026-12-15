using System.Text;
using NUnit.Framework;
using ObsServices.Core.Imaging;

namespace ObsServices.Core.Tests;

/// <summary>Header cards with characters FITS does not allow, as N.I.N.A. writes them (ISO-8859-1).</summary>
public class FitsHeaderTests {
    /// <summary>A small frame whose OBJECT and TELESCOP carry what a person may type: an accent, a degree sign, a no-break space.</summary>
    private static byte[] Latin1Frame(out byte[] pixels) {
        var data = new ushort[] { 1, 2, 3, 4, 5, 6 };
        var fits = Fits.Write(data, 3, 2, new[] {
            new FitsCard("OBJECT", "Cafe@ 5#N", "Name of the object of interest"),
            new FitsCard("TELESCOP", "Mount~X", "Name of telescope"),
            new FitsCard("EXPTIME", 90.0, "seconds"),
        });
        // in place, one byte each, as ISO-8859-1 has them
        Replace(fits, "Cafe@", "Café ");
        Replace(fits, "5#N", "5°N");
        Replace(fits, "Mount~X", "Mount X");
        // six pixels: one block of data after one of header
        pixels = fits[^Fits.Block..];
        return fits;
    }

    private static void Replace(byte[] fits, string find, string with) {
        var at = Encoding.ASCII.GetString(fits).IndexOf(find, StringComparison.Ordinal);
        Assert.That(at, Is.GreaterThan(0), find);
        Encoding.Latin1.GetBytes(with).CopyTo(fits, at);
    }

    [Test]
    public void AHeaderNotInAsciiIsRefusedByItsCardsName() {
        var fits = Latin1Frame(out _);
        var e = Assert.Throws<FitsException>(() => Fits.ParseHeader(fits));
        Assert.That(e!.Message, Is.EqualTo("non-ASCII header card OBJECT"));
    }

    [Test]
    public void ItIsSpelledInAsciiInPlaceAndTheDataLeftAlone() {
        var fits = Latin1Frame(out var data);
        var length = fits.Length;

        var changed = Fits.AsciiHeader(fits);

        Assert.That(changed, Is.EqualTo(new[] { "OBJECT", "TELESCOP" }));
        Assert.That(fits.Length, Is.EqualTo(length));
        var header = Fits.ParseHeader(fits).Header;
        Assert.That(header["OBJECT"]!.GetValue<string>(), Is.EqualTo("Cafe  5dN"));
        Assert.That(header["TELESCOP"]!.GetValue<string>(), Is.EqualTo("Mount X"));
        Assert.That(header["EXPTIME"]!.GetValue<double>(), Is.EqualTo(90.0), "the cards keep their columns");
        Assert.That(fits[^data.Length..], Is.EqualTo(data), "the data is not touched");
        Assert.That(Fits.AsciiHeader(fits), Is.Empty, "nothing left to change");
    }

    [Test]
    public void EveryByteFoldsToOnePrintableCharacterAndNeverAQuote() {
        Assert.That(Fits.Latin1Fold, Has.Length.EqualTo(128));
        Assert.That(Fits.Latin1Fold.All(c => c is >= ' ' and <= '~' && c != '\''), Is.True, Fits.Latin1Fold);
    }
}
