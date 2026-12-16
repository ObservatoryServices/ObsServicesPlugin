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

    /// <summary>
    /// A string card as N.I.N.A.'s <c>FITSHeaderCard</c> makes it and encodes it (NINA.Image/FileFormat/FITS): quotes
    /// doubled, cut, padded, then ISO-8859-1 by .NET, whose best-fit fallback spells ’ and ′ as a quote.
    /// </summary>
    private static byte[] NinaStringCard(string key, string value, string comment) {
        value = value.Replace("'", "''");
        const int total = 68, separator = 3;
        var max = !string.IsNullOrWhiteSpace(comment) && value.Length <= total - separator - 1 ? total - separator - 1 : total;

        if (value.Length > max) {
            value = value[..max];
        }

        var commentLength = Math.Min(47, Math.Max(0, total - value.Length - separator));

        if (comment.Length > commentLength) {
            comment = comment[..commentLength];
        }

        var text = $"{key.ToUpperInvariant().PadRight(8)}= {$"'{value}'".PadRight(total - commentLength - separator + 2).PadLeft(20)}";

        if (!string.IsNullOrWhiteSpace(comment)) {
            text += " / ";
        }

        text += comment.PadRight(80 - text.Length);
        return Encoding.GetEncoding("iso-8859-1").GetBytes(text);
    }

    /// <summary>A frame whose header N.I.N.A. wrote: the cards a frame must start with, then <paramref name="strings"/>, then EXPTIME.</summary>
    private static byte[] NinaFrame((string Key, string Value, string Comment)[] strings, out List<WrittenCard> written, out byte[] pixels) {
        var plain = Fits.Write(new ushort[] { 1, 2, 3, 4, 5, 6 }, 3, 2, new[] { new FitsCard("EXPTIME", 90.0, "seconds") });
        var head = new List<byte[]>();
        written = new List<WrittenCard>();

        for (var at = 0; ; at += Fits.Card) {
            var key = Encoding.ASCII.GetString(plain, at, 8).TrimEnd();

            if (key == "EXPTIME") {
                foreach (var (k, v, c) in strings) {
                    head.Add(NinaStringCard(k, v, c));
                    written.Add(new WrittenCard(k, v, c));
                }
            }

            head.Add(plain[at..(at + Fits.Card)]);

            if (key == "END") {
                break;
            }

            written.Add(new WrittenCard(key, null, null));
        }

        pixels = plain[^Fits.Block..];
        var headerBytes = (head.Count * Fits.Card + Fits.Block - 1) / Fits.Block * Fits.Block;
        var fits = new byte[headerBytes + Fits.Block];
        Array.Fill(fits, (byte)' ', 0, headerBytes);

        for (var i = 0; i < head.Count; i++) {
            head[i].CopyTo(fits, i * Fits.Card);
        }

        pixels.CopyTo(fits, headerBytes);
        return fits;
    }

    [Test]
    public void ANameEndingInAPrimeIsSpelledAgainFromTheTextNinaMadeItsCardFrom() {
        var fits = NinaFrame(new[] {
            ("OBJECT", "00h 45.9m −24° 57.2′", "Name of the object of interest"),
            ("TELESCOP", "Barnard’s refractor", "Name of telescope"),
            ("OBSERVER", "O'Brien", "Observer name"),
            ("INSTRUME", "Café cam", "Imaging instrument name"),
        }, out var written, out var pixels);

        // what N.I.N.A. hands over: the prime spelled as a quote nothing doubled, so the closing one reads as doubled;
        // spelling it in ASCII byte by byte (all the plugin did) does not help
        var asBefore = fits.ToArray();
        Fits.AsciiHeader(asBefore);
        var e = Assert.Throws<FitsException>(() => Fits.ParseHeader(asBefore));
        Assert.That(e!.Message, Is.EqualTo("unterminated string in card OBJECT"));

        var changed = Fits.RespellStrings(fits, written);

        Assert.That(changed, Is.EqualTo(new[] { "OBJECT", "TELESCOP", "INSTRUME" }), "a card all in ASCII is left as N.I.N.A. wrote it");
        Assert.That(Fits.AsciiHeader(fits), Is.Empty, "nothing outside ASCII is left");
        var header = Fits.ParseHeader(fits).Header;
        Assert.That(header["OBJECT"]!.GetValue<string>(), Is.EqualTo("00h 45.9m -24d 57.2'"));
        Assert.That(header["TELESCOP"]!.GetValue<string>(), Is.EqualTo("Barnard's refractor"), "not cut short at the quote");
        Assert.That(header["OBSERVER"]!.GetValue<string>(), Is.EqualTo("O'Brien"));
        Assert.That(header["INSTRUME"]!.GetValue<string>(), Is.EqualTo("Cafe cam"));
        Assert.That(header["EXPTIME"]!.GetValue<double>(), Is.EqualTo(90.0), "the cards keep their places");
        Assert.That(fits[^pixels.Length..], Is.EqualTo(pixels), "the data is not touched");
        var once = fits.ToArray();
        Fits.RespellStrings(fits, written);
        Assert.That(fits, Is.EqualTo(once), "spelled again, the same");
    }

    [Test]
    public void ALongNameWithAQuoteIsCutWithoutSplittingTheDoubledPair() {
        var name = new string('a', 67) + "'s nebula";
        var fits = NinaFrame(new[] { ("OBJECT", name, "Name of the object of interest") }, out var written, out _);

        // N.I.N.A. cuts after doubling: 67 letters and half the pair
        Assert.That(Assert.Throws<FitsException>(() => Fits.ParseHeader(fits))!.Message, Is.EqualTo("unterminated string in card OBJECT"));

        Assert.That(Fits.RespellStrings(fits, written), Is.EqualTo(new[] { "OBJECT" }), "spelled again though all in ASCII");
        Assert.That(Fits.ParseHeader(fits).Header["OBJECT"]!.GetValue<string>(), Is.EqualTo(new string('a', 67)), "the half pair dropped");

        // and the cards the plugin writes itself
        Assert.That(Fits.StringClosed(Fits.FormatCard(new FitsCard("OBJECT", name, "Name of the object of interest"))), Is.True);
        var whole = Encoding.ASCII.GetString(Fits.FormatCard(new FitsCard("OBJECT", new string('b', 66) + "'s")));
        Assert.That(whole[10..], Is.EqualTo("'" + new string('b', 66) + "'''"), "a whole pair fits");
    }

    [Test]
    public void CardsThatAreNotWhereTheyWereSaidToBeAreLeftAlone() {
        var fits = NinaFrame(new[] { ("OBJECT", "57.2′", "Name of the object of interest") }, out var written, out _);
        var before = fits.ToArray();

        Assert.That(Fits.RespellStrings(fits, written.Skip(1).ToList()), Is.Empty);
        Assert.That(fits, Is.EqualTo(before));
    }

    [Test]
    public void EveryByteFoldsToOnePrintableCharacterAndNeverAQuote() {
        Assert.That(Fits.Latin1Fold, Has.Length.EqualTo(128));
        Assert.That(Fits.Latin1Fold.All(c => c is >= ' ' and <= '~' && c != '\''), Is.True, Fits.Latin1Fold);
    }
}
