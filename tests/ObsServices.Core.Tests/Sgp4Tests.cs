using System.Globalization;
using NUnit.Framework;
using ObsServices.Core.Sky;

namespace ObsServices.Core.Tests;

/// <summary>
/// The port of SGP4 against the published verification set, as the sgp4 crate (the service's propagator) checks
/// itself: same cases, same mode. Every state agrees to the fixture's rounding (5e-9 km) but those of 23333, an
/// orbit of eccentricity 0.97 reaching 240 000 km, which differ from the crate's by 4 mm; hence 1 cm, not the crate's
/// 1e-6 km.
/// </summary>
public class Sgp4Tests {
    private sealed record State(double Minutes, double[]? Position, double[]? Velocity, string? Error);

    private sealed record Case(string Line1, string Line2, List<State> States);

    private static List<Case> Cases() {
        var path = Path.Combine(TestContext.CurrentContext.TestDirectory, "Fixtures", "sgp4", "test_cases.toml");
        var cases = new List<Case>();
        Case? current = null;
        string? line1 = null;
        State? state = null;

        void EndState() {
            if (state != null) {
                current!.States.Add(state);
                state = null;
            }
        }

        foreach (var raw in File.ReadLines(path)) {
            var line = raw.Trim();

            if (line.Length == 0 || line.StartsWith('#')) {
                continue;
            }

            if (line == "[[list]]") {
                EndState();
                current = null;
                line1 = null;
                continue;
            }

            if (line == "[[list.states]]") {
                EndState();
                state = new State(0, null, null, null);
                continue;
            }

            var eq = line.IndexOf('=');
            var key = line[..eq].Trim();
            var value = line[(eq + 1)..].Trim();

            switch (key) {
                case "line1":
                    line1 = value.Trim('"');
                    break;
                case "line2":
                    current = new Case(line1!, value.Trim('"'), new List<State>());
                    cases.Add(current);
                    break;
                case "time":
                    state = state! with { Minutes = double.Parse(value, CultureInfo.InvariantCulture) };
                    break;
                case "position":
                    state = state! with { Position = Vector(value) };
                    break;
                case "velocity":
                    state = state! with { Velocity = Vector(value) };
                    break;
                case "error":
                    state = state! with { Error = value.Trim('"') };
                    break;
            }
        }

        EndState();
        return cases;
    }

    private static double[] Vector(string value) =>
        value.Trim('[', ']').Split(',').Select(v => double.Parse(v.Trim(), CultureInfo.InvariantCulture)).ToArray();

    [Test]
    public void ThePortPropagatesTheVerificationSetAsTheCrateDoes() {
        var cases = Cases();
        Assert.That(cases, Has.Count.EqualTo(33), "the fixture's cases");
        var states = 0;

        foreach (var c in cases) {
            var tle = Tle.Parse(c.Line1, c.Line2);
            var sgp4 = Sgp4.FromTleAfspc(tle);

            foreach (var s in c.States) {
                if (s.Error != null) {
                    var e = Assert.Throws<Sgp4Exception>(() => sgp4.Propagate(s.Minutes), $"{tle.NoradId} at {s.Minutes} min should fail ({s.Error})")!;
                    var expected = s.Error == "negative semi-latus rectum" ? Sgp4Failure.NegativeSemiLatusRectum : Sgp4Failure.OutOfRangePerturbedEccentricity;
                    Assert.That(e.Failure, Is.EqualTo(expected), $"{tle.NoradId} at {s.Minutes} min");
                    Assert.That(e.Minutes, Is.EqualTo(s.Minutes));
                    continue;
                }

                var (position, velocity) = sgp4.Propagate(s.Minutes);

                for (var i = 0; i < 3; i++) {
                    Assert.That(position[i], Is.EqualTo(s.Position![i]).Within(1e-5), $"{tle.NoradId} at {s.Minutes} min, position {i}");
                    Assert.That(velocity[i], Is.EqualTo(s.Velocity![i]).Within(2e-9), $"{tle.NoradId} at {s.Minutes} min, velocity {i}");
                }

                states++;
            }
        }

        TestContext.Out.WriteLine($"{states} states agree");
    }

    [Test]
    public void ElementLinesAreReadByTheirColumns() {
        var tle = Tle.Parse(
            "1 00005U 58002B   00179.78495062  .00000023  00000-0  28098-4 0  4753",
            "2 00005  34.2682 348.7242 1859667 331.7664  19.3264 10.82419157413667");
        Assert.Multiple(() => {
            Assert.That(tle.NoradId, Is.EqualTo(5));
            Assert.That(tle.InclinationDeg, Is.EqualTo(34.2682));
            Assert.That(tle.RightAscensionDeg, Is.EqualTo(348.7242));
            Assert.That(tle.Eccentricity, Is.EqualTo(0.1859667).Within(1e-12));
            Assert.That(tle.ArgumentOfPerigeeDeg, Is.EqualTo(331.7664));
            Assert.That(tle.MeanAnomalyDeg, Is.EqualTo(19.3264));
            Assert.That(tle.MeanMotionRevPerDay, Is.EqualTo(10.82419157));
            Assert.That(tle.DragTerm, Is.EqualTo(0.28098e-4).Within(1e-15));
            // 2000, day 179.78495062: 27 June 18:50:19.733568 UTC
            var epoch = DateTime.UnixEpoch.AddSeconds(tle.EpochUnixSeconds);
            Assert.That(epoch, Is.EqualTo(new DateTime(2000, 6, 27, 18, 50, 19, 733, DateTimeKind.Utc)).Within(TimeSpan.FromMilliseconds(1)));
            Assert.That(tle.EpochYearsSinceJ2000, Is.EqualTo((tle.EpochUnixSeconds - 946_728_000.0) / 86400.0 / 365.25).Within(1e-12));
        });

        Assert.That(Tle.Parse("1 A0005U 58002B   00179.78495062  .00000023  00000-0  28098-4 0  4753", "2 A0005  34.2682 348.7242 1859667 331.7664  19.3264 10.82419157413667").NoradId, Is.EqualTo(100005), "Alpha-5");
        Assert.Throws<FormatException>(() => Tle.Parse("1 00005U", "2 00005"));
        Assert.Throws<FormatException>(() => Tle.Parse(
            "1 00005U 58002B   00179.78495062  .00000023  00000-0  28098-4 0  4753",
            "2 00006  34.2682 348.7242 1859667 331.7664  19.3264 10.82419157413667"));
    }
}
