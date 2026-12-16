using NINA.Astrometry;
using NINA.Core.Model;
using NINA.Core.Utility;
using NINA.Equipment.Interfaces;
using NINA.Equipment.Interfaces.Mediator;
using NINA.Profile.Interfaces;
using ObsServices.Core;
using ObsServices.Core.Devices;
using ObsServices.Core.Pilot;
using ObsServices.Core.Sky;

namespace ObsServicesPlugin.Nina;

/// <summary>The N.I.N.A. mount as the core sees it, through <see cref="ITelescopeMediator"/>.</summary>
public sealed class NinaMount : IMountDevice {
    private static readonly IProgress<ApplicationStatus> NoProgress = new Progress<ApplicationStatus>();
    private readonly ITelescopeMediator telescope;
    private readonly IProfileService? profiles;
    // a rate other than sidereal was set here: the driver keeps it through stopping, starting and slewing
    private bool offSidereal;
    // rates were set here: the driver keeps them until they are set again (N.I.N.A.'s sidereal leaves them as they are)
    private bool ratesSet;
    // the driver whose own word on what it can do was last logged; null while none is connected
    private string? described;
    // slews of ours under way: N.I.N.A. says each of them settled too, and they are not the host's
    private int ours;

    public NinaMount(ITelescopeMediator telescope, IProfileService? profiles = null) {
        this.telescope = telescope;
        this.profiles = profiles;
        telescope.Slewed += OnSlewed;
    }

    /// <summary>
    /// A slew N.I.N.A. made that was not asked for through here (its centring, its sequencer, a person at its screen),
    /// once it has settled: where to and where from, J2000. Syncs and meridian flips are not slews to N.I.N.A. and are
    /// not said.
    /// </summary>
    public event Action<HostSlew>? HostSlewed;

    private Task OnSlewed(object sender, MountSlewedEventArgs e) {
        if (Volatile.Read(ref ours) > 0 || e.To == null) {
            return Task.CompletedTask;
        }

        try {
            var to = e.To.Transform(Epoch.J2000);
            var from = e.From?.Transform(Epoch.J2000);
            HostSlewed?.Invoke(new HostSlew(to.RADegrees, to.Dec, from?.RADegrees, from?.Dec));
        } catch (Exception ex) {
            Logger.Warning($"[ObsServices] a slew N.I.N.A. made could not be kept in the pointing journal: {ex.Message}");
        }

        return Task.CompletedTask;
    }

    public EndpointInfo? Endpoint => NinaEndpoint.Of(telescope.GetInfo(), () => telescope.GetDevice() as NINA.Equipment.Interfaces.IDevice, profiles?.ActiveProfile?.TelescopeSettings?.Id);

    public MountReading Read() {
        var info = telescope.GetInfo();

        if (info == null || !info.Connected) {
            described = null;
            return MountReading.Disconnected;
        }

        DescribeOnce(info);
        var state = info.AtPark ? MountState.Parked
            : info.Slewing ? MountState.Slewing
            : info.TrackingEnabled ? MountState.Tracking
            : MountState.Stopped;

        // TelescopeInfo reports RA and sidereal time in hours, in the mount's own equatorial system.
        double? lst = double.IsNaN(info.SiderealTime) ? null : Astro.HoursToDeg(info.SiderealTime);
        double? ra = double.IsNaN(info.RightAscension) ? null : Astro.HoursToDeg(info.RightAscension);
        double? dec = double.IsNaN(info.Declination) ? null : info.Declination;
        double? raJ2000 = null;
        double? decJ2000 = null;

        if (info.Coordinates != null) {
            var j2000 = info.Coordinates.Transform(Epoch.J2000);
            raJ2000 = j2000.RADegrees;
            decJ2000 = j2000.Dec;

            if (info.Coordinates.Epoch != Epoch.JNOW) {
                // a mount that works in J2000: of date is N.I.N.A.'s JNOW of it, the frame slews of date are given in, so
                // a place slewed to of date reads back as itself
                var jnow = info.Coordinates.Transform(Epoch.JNOW);
                ra = jnow.RADegrees;
                dec = jnow.Dec;
            }
        }

        double? alt = double.IsNaN(info.Altitude) ? null : info.Altitude;
        double? az = double.IsNaN(info.Azimuth) ? null : info.Azimuth;
        var pierSide = info.SideOfPier switch {
            NINA.Core.Enum.PierSide.pierEast => PierSide.East,
            NINA.Core.Enum.PierSide.pierWest => PierSide.West,
            _ => PierSide.Unknown,
        };
        return new MountReading(true, state, lst, ra, dec, raJ2000, decJ2000, alt, az, pierSide);
    }

    /// <summary>Where the site is, as N.I.N.A.'s profile has it (Options › General › Astrometry); null without a profile.</summary>
    public SiteLocation? Location => profiles?.ActiveProfile?.AstrometrySettings is { } a ? new SiteLocation(a.Latitude, a.Longitude, a.Elevation) : null;

    /// <summary>
    /// Sidereal, the other rates the driver lists, and stopped when it can turn tracking off. (N.I.N.A. lists stopped
    /// for every mount; whether the driver can do it is <c>CanSetTracking</c>.)
    /// </summary>
    public IReadOnlyList<MountDrive> Drives {
        get {
            var info = telescope.GetInfo();
            var drives = new List<MountDrive> { MountDrive.Sidereal };

            if (info is not { Connected: true }) {
                return drives;
            }

            foreach (var mode in info.TrackingModes ?? Array.Empty<TrackingMode>()) {
                switch (mode) {
                    case TrackingMode.Lunar:
                        drives.Add(MountDrive.Lunar);
                        break;
                    case TrackingMode.Solar:
                        drives.Add(MountDrive.Solar);
                        break;
                    case TrackingMode.King:
                        drives.Add(MountDrive.King);
                        break;
                }
            }

            if (info.CanSetTrackingEnabled) {
                drives.Add(MountDrive.Stopped);
            }

            return drives;
        }
    }

    /// <summary>The driver takes both a right ascension and a declination rate (N.I.N.A. hides its Custom mode from its own panel).</summary>
    public bool CanSetRates => telescope.GetInfo() is { Connected: true } info && info.CanSetRightAscensionRate && info.CanSetDeclinationRate;

    /// <summary>
    /// The driver's own word on what it can do, logged once a connection, for whoever wonders why the service says what it
    /// does of the mount. Never sent: the service hears only what the agent makes of it.
    /// </summary>
    private void DescribeOnce(NINA.Equipment.Equipment.MyTelescope.TelescopeInfo info) {
        var who = $"{info.DeviceId}|{info.Name}";

        if (Interlocked.Exchange(ref described, who) == who) {
            return;
        }

        static string Rates(IList<(double, double)>? rates) =>
            rates is { Count: > 0 } ? string.Join(", ", rates.Select(r => $"{r.Item1:0.####}-{r.Item2:0.####}°/s")) : "none listed";

        Logger.Info($"[ObsServices] mount {info.Name}, driver {info.DriverVersion}: {info.AlignmentMode}, coordinates {info.EquatorialSystem}; "
            + $"tracking modes {string.Join(", ", info.TrackingModes ?? Array.Empty<TrackingMode>())}; can turn tracking off {info.CanSetTrackingEnabled}; "
            + $"can set right ascension rate {info.CanSetRightAscensionRate}, declination rate {info.CanSetDeclinationRate}; "
            + $"can move axes {info.CanMovePrimaryAxis}/{info.CanMoveSecondaryAxis} (primary {Rates(info.PrimaryAxisRates)}; secondary {Rates(info.SecondaryAxisRates)}); "
            + $"can slew {info.CanSlew}, to alt/az {info.CanSlewAltAz}; park {info.CanPark}, set park {info.CanSetPark}, find home {info.CanFindHome}; "
            + $"pulse guide {info.CanPulseGuide}; set pier side {info.CanSetPierSide}; "
            + $"actions {(info.SupportedActions is { Count: > 0 } actions ? string.Join(", ", actions) : "none")}");
    }

    /// <summary>
    /// Rates against the stars, through N.I.N.A.'s custom tracking (its <c>SetCustomTrackingRate</c>, which its own panel
    /// never offers): N.I.N.A. takes degrees an hour (arcseconds a second) of right ascension and of declination, and gives
    /// the driver ASCOM's units, seconds of right ascension a sidereal second and arcseconds of declination a second. Rates
    /// other than none put the driver at the sidereal rate and turn tracking on first. None (0, 0) is the one way to clear
    /// them: N.I.N.A. turning back to sidereal leaves the driver's rates as they were.
    /// </summary>
    public async Task SetRatesAsync(double raDegPerSec, double decDegPerSec, CancellationToken cancellationToken) {
        var none = raDegPerSec == 0 && decDegPerSec == 0;

        if (!telescope.SetCustomTrackingRate(SiderealShiftTrackingRate.Create(raDegPerSec * 3600.0, decDegPerSec * 3600.0))) {
            throw new InvalidOperationException("N.I.N.A. could not set the mount's rates (is it connected?)");
        }

        ratesSet = !none;

        if (!none) {
            offSidereal = false;
            await UntilReportedAsync(true, cancellationToken);
        }
    }

    /// <summary>Rates set here, cleared; a driver that will not is said in the log, and asked again next time.</summary>
    private void ClearRates() {
        if (!ratesSet) {
            return;
        }

        try {
            if (telescope.SetCustomTrackingRate(SiderealShiftTrackingRate.Create(0, 0))) {
                ratesSet = false;
            }
        } catch (Exception e) {
            Logger.Warning($"[ObsServices] the mount's rates could not be cleared: {e.Message}");
        }
    }

    public async Task SetDriveAsync(MountDrive to, CancellationToken cancellationToken) {
        if (to == MountDrive.Rates) {
            throw new ArgumentException("rates are set with SetRatesAsync", nameof(to));
        }

        // left set, they would come back with tracking, or ride on another rate
        ClearRates();

        // N.I.N.A. answers SetTrackingEnabled with the mount's tracking afterwards (false once it has stopped), and
        // SetTrackingMode with whether the mode took
        var ok = to switch {
            MountDrive.Stopped => !telescope.SetTrackingEnabled(false),
            MountDrive.Lunar => telescope.SetTrackingMode(TrackingMode.Lunar),
            MountDrive.Solar => telescope.SetTrackingMode(TrackingMode.Solar),
            MountDrive.King => telescope.SetTrackingMode(TrackingMode.King),
            _ => telescope.SetTrackingMode(TrackingMode.Sidereal),
        };

        if (!ok) {
            throw new InvalidOperationException($"N.I.N.A. could not set the mount to {MountDrives.Describe(to)}");
        }

        if (to != MountDrive.Stopped) {
            offSidereal = to != MountDrive.Sidereal;
        }

        await UntilReportedAsync(to != MountDrive.Stopped, cancellationToken);
    }

    /// <summary>
    /// N.I.N.A.'s readings are a snapshot taken every polling interval, and a slew waits for a fresh one but a change of
    /// tracking does not: wait (three intervals at most) for one that shows it, so the reading after it is not taken for
    /// the mount having left its drive.
    /// </summary>
    private async Task UntilReportedAsync(bool tracking, CancellationToken cancellationToken) {
        var poll = profiles?.ActiveProfile?.ApplicationSettings?.DevicePollingInterval ?? 2.0;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Max(3.0, 3 * poll));

        while (telescope.GetInfo() is { Connected: true } info && info.TrackingEnabled != tracking) {
            if (DateTime.UtcNow > deadline) {
                Logger.Warning($"[ObsServices] the mount was set {(tracking ? "tracking" : "stopped")}, but N.I.N.A. still reports it {(tracking ? "stopped" : "tracking")}");
                return;
            }

            await Task.Delay(50, cancellationToken);
        }
    }

    public async Task SlewAsync(double raJ2000Deg, double decJ2000Deg, CancellationToken cancellationToken) {
        await SlewToAsync(new Coordinates(Angle.ByDegree(raJ2000Deg), Angle.ByDegree(decJ2000Deg), Epoch.J2000), cancellationToken);

        if (offSidereal) {
            // a slew turns tracking on but keeps the rate: a fixed target after a followed one is tracked at the stars'
            await SetDriveAsync(MountDrive.Sidereal, cancellationToken);
        }
    }

    /// <summary>
    /// N.I.N.A.'s JNOW is the true equator and equinox of date: a mount that works in it is given these as they are; one
    /// that works in J2000 is given them through N.I.N.A.'s conversion and adds back what it takes away.
    /// </summary>
    public Task SlewOfDateAsync(double raDeg, double decDeg, CancellationToken cancellationToken) =>
        SlewToAsync(new Coordinates(Angle.ByDegree(raDeg), Angle.ByDegree(decDeg), Epoch.JNOW), cancellationToken);

    private async Task SlewToAsync(Coordinates coordinates, CancellationToken cancellationToken) {
        // drivers differ on whether a slew keeps rates: none are kept, and whoever wants them sets them again after
        ClearRates();
        bool ok;
        Interlocked.Increment(ref ours);

        try {
            // The mediator transforms to the mount's equatorial system and waits for the slew to settle.
            ok = await telescope.SlewToCoordinatesAsync(coordinates, cancellationToken);
        } finally {
            Interlocked.Decrement(ref ours);
        }

        if (!ok) {
            throw new InvalidOperationException("N.I.N.A. refused the slew (mount parked, disconnected, or below the horizon?)");
        }
    }

    public Task SetTrackingAsync(bool enabled, CancellationToken cancellationToken) {
        ClearRates();
        telescope.SetTrackingEnabled(enabled);
        return Task.CompletedTask;
    }

    public async Task ParkAsync(CancellationToken cancellationToken) {
        ClearRates();

        if (!await telescope.ParkTelescope(NoProgress, cancellationToken)) {
            throw new InvalidOperationException("N.I.N.A. could not park the mount");
        }
    }

    public async Task UnparkAsync(CancellationToken cancellationToken) {
        if (!await telescope.UnparkTelescope(NoProgress, cancellationToken)) {
            throw new InvalidOperationException("N.I.N.A. could not unpark the mount");
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) {
        telescope.StopSlew();
        ClearRates();
        return Task.CompletedTask;
    }
}
