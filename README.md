# ObsServicesPlugin

**Branch `nina-3.2`: the build for N.I.N.A. 3.2.0.9001 (stable), on .NET 8.** Feature work happens on `dev`
(N.I.N.A. 3.3 nightlies, .NET 10); this branch carries the same code with only configuration differences:
`Directory.Build.props` (frameworks and the NINA package version), `global.json`, the solution file (.sln here,
.slnx on dev), `Plugin.props`
(`MinimumNinaVersion`), the MVVM toolkit version N.I.N.A. 3.2 ships, and the composition test, which does not
export the symbol broker that only exists in 3.3. Merge `dev` into this branch to bring changes across; conflicts
should only ever be in those files.

A plugin for NINA 3.2.0.9001 or later, targeting .NET 8. Metadata lives in Plugin.props. The plugin GUID is permanent.

It makes a N.I.N.A. installation a **site agent** of the telescope_control service (observatory.services): the
plugin connects outbound to `/ws/agent/{site}`, publishes mount, camera and roof state to the site's entities,
and carries out the observation tasks the service assigns through N.I.N.A.'s own equipment mediators.

## Layout

```
src/ObsServices.Core          net10.0, no N.I.N.A. or WPF: the agent protocol (Protocol/), channel names and
                              derived entity ids (Channels.cs), sidereal-time helpers (Astro.cs), Update/ (git sync, build and
                              staging for the in-app updater), the agent
                              runtime (Agent/SiteAgent.cs: socket, reconnect, backlog replay, state cadence,
                              task dispatch, command acks, the frame spool and its uploads), the device interfaces
                              a host implements (Devices/), the generic agent that drives them
                              (Agent/ObservatoryAgent.cs: manifest binding, telemetry mapping, task execution,
                              commands, frame announcements; Agent/Follower.cs keeps a mount on a moving target),
                              Pilot/ (OTA_pilot: every slew goes through it; the pointing journal),
                              Sky/ (SGP4, element lines, frames of date, a satellite's place over the site) and Imaging/
                              (FITS decoding, the pixel hash, statistics, previews, the on-disk spool, the resumable
                              uploader). Builds and tests anywhere.
src/ObsServicesPlugin         net10.0-windows: the N.I.N.A. plugin. Plugin.cs is the manifest and agent host (settings,
                              connect/disconnect, options page in Options.xaml); Nina/ implements the core's device
                              interfaces over N.I.N.A.'s mediators (mount, camera + image save pipeline, filter wheel,
                              dome shutter as roof, focuser); Sequencer/ is the "Run next observation" Advanced
                              Sequencer instruction and the slot registry behind it. Runs on Windows only.
tests/ObsServices.Core.Tests  protocol/astro unit tests plus an integration test that starts the real
                              telescope_control server and drives a software site through the protocol.
tests/ObsServicesPlugin.Tests N.I.N.A.-hosted tests; need the Windows desktop runtime.
```

## How it fits together

1. In N.I.N.A., Options > Plugins > this plugin: enter the service URL (one address, or several separated by commas),
   the site id and an agent token from the site's *Agent tokens* window, then Connect (or tick *Connect when N.I.N.A. starts*). Settings are per profile.
   The plugin starts in **telemetry only** mode: the service sees the rig but tasks come back as `skipped` and
   commands are refused in their ack. Untick it to allow remote observations and commands; the switch is live.
2. The plugin opens the agent socket and tells the service what N.I.N.A. reaches: one **endpoint** for each device
   chosen in the equipment tab. In the site's *Hardware* window a person binds each part of the site to one of
   them, once; the manifest then says which parts are this plugin's, and it drives those and no others (see
   *Hardware: endpoints and bindings* below).
3. Every state interval it publishes what N.I.N.A.'s mediators report: the mount's axis angles (the twin's
   joints: hour angle and declination, or on a German equatorial the flipped pose past the pole when N.I.N.A.
   reports the tube west of the pier), `pier_side`, mode, sky RA and Dec, camera state and temperature, filter,
   focus position, shutter state.
4. Tasks run **one at a time, in the order received** (or the order of the service's last `plan`); a task is
   judged only when its turn comes: one whose `constraints.latest` has passed is reported `skipped` with
   `its window had closed` and never moves the hardware (the link may have been down while it waited). A
   task that is already running is never aborted for its window. Stop and the like drop the queue too.
5. Tasks the service assigns run through N.I.N.A.: open the shutter, unpark, slew (J2000 in, N.I.N.A. transforms;
   skipped when the mount already tracks within 1′ of the target, as it does across the short tasks of a request),
   change filter, expose through the imaging mediator and the normal image save pipeline, report frames and
   progress on the task entity. Cancel aborts the exposure. Commands stop, park, unpark, open/close roof and
   safe map to the matching mediator calls; `set_time_scale` is acked as unsupported. Tasks that carry a
   program run through N.I.N.A.'s sequencer instead (next section). A satellite is followed frame by frame instead
   of slewed to once (*Satellites* below).

## Running tasks from the Advanced Sequencer

By default the agent runs tasks itself. Tick **Tasks run by the sequence** and it only accepts and queues them; a
**Run next observation** instruction (category *Telescope Control*) placed in a loop in the Advanced Sequencer claims
the next task and runs it, reporting progress and the outcome on the task entity. It returns after one task, or after
waiting its *Wait* (60 s) for none, so the loop's own conditions end the night and the user's start and end steps
bracket it. The division of labour: the **service says what** (target, exposures, window, and the knobs below), the
**sequence says how** (acquiring a target, guiding, flips, dithering, focus) and **N.I.N.A. does the mechanics**. The
plugin itself only changes filters and takes exposures; everything that moves or settles the rig is a slot of yours,
named for the moment the plugin wants it:

```
Start:  cool, unpark, open roof                                        (yours)
Loop while connected to the service   [meridian flip, dither, autofocus triggers]
  └─ Run next observation                                              (ours)
       ├─ Acquire target:   Slew, Center, Start guiding     when the mount is not on the task's target
       ├─ Before exposures: (empty)                         every task
       ├─ Observation:      Switch filter, Take exposure    the plugin's own, set per task
       ├─ After exposures:  (empty)                         every task
       ├─ Release target:   Stop guiding                    when the next task is elsewhere, or none came
       └─ When idle:        (empty)                         after an empty wait
End:    park, warm, close roof                                         (yours)
```

**Acquire target** runs only when needed: the task's target differs from the one held or the mount no longer tracks
within range of it, "range" being the *Same target within* setting (1′ by default; the same setting decides when the
agent skips a slew in agent mode). Three tasks in a row on one target acquire once and keep guiding; a task on another
target runs *Release target* first, then *Acquire target*. An empty wait releases the held target too, so the rig is
not left guiding on nothing. Empty *Acquire target* and nothing ever moves the mount. A re-center on every task
belongs in *Before exposures*. A freshly dropped instruction seeds Acquire with Slew to target (inheriting the
instruction's target), Center and Start Guiding, and Release with Stop Guiding; edit or delete freely, an emptied slot
stays empty.

The instruction has a **fixed shape**: nothing is added to or removed from the sequence while it runs. It is itself the
target container, so when a task is claimed its name, coordinates and rotation become the target that Slew, Center,
Take Exposure, the file pattern and everything in the slots read, exactly as they read a hand-made target. Per task it
sets the Observation steps' filter, exposure time, binning, part of the sensor, gain and offset and runs them in a
loop, one exposure per frame (the block's own **Take task exposure** step: N.I.N.A.'s Take Exposure plus a binning
mode and a sub-frame, since the stock subframe instruction takes an explicit rectangle only on 3.3). Around every step it runs the triggers of every enclosing container the way N.I.N.A.'s own sequential
strategy does, so a meridian flip, dither or autofocus trigger on the loop fires between frames. A task that carries a
`nina.template` or `nina.target` program runs that program's steps in place of the exposures, its frames numbered as
they come; a `nina.sequence` program is skipped.

**Install template** on the options page writes a *Telescope Control observe* template into N.I.N.A.'s template
folder: the loop above with Meridian Flip, Dither After Exposures, Autofocus After Filter Change and Autofocus After
Temperature Change triggers, the **While connected to the service** condition (optionally ending after so many idle
minutes), and a seeded Run next observation. Drop it between your own start and end steps and edit it like any sequence.

**Parameters from the request** reach the sequence three ways. The target context carries name, coordinates and
`rotation_deg`. The Observation steps take an exposure's `binning` and `roi` (protocol v9; absent = as the camera
stands, and the whole frame), `gain`, `offset` (and the task's `dither_every`, which the nearest Dither trigger
follows for that task). Everything else is a name the user's own logic can branch on with the **If task parameter**
container: the request's free `parameters`, plus `guide` (`yes`/`no`), `dither_every`, `rotation_deg`, `task`,
`target`, `program`, and `binning` / `roi` when the task's exposures agree, under fixed names. The container runs its steps when the
parameter is present (and equal to the value, when one is given), or the opposite with *not* ticked; outside a task
it never runs. All of these are optional in the request and absent by default.

The closed-window skip and `have` apply as in agent mode; a filter the wheel lacks is reported and the frame taken
through the current one. Each exposure is marked with its slot just before N.I.N.A. takes it and the frame hook
stamps `OBSTASK`/`OBSFRAME`/`OBSTRY` on the frame, so attribution and the spool work unchanged. The sequencer entity's
`runner` property reads `agent`, `sequence` (the instruction is waiting or running) or `waiting` (hand-off mode, no
instruction running). Stopping the sequence mid-task reports it `cancelled by the host`; a stop from the service
cancels the N.I.N.A. steps. Telemetry, the queue, frames and uploads stay with the agent whether or not a sequence runs.

## Programs and the sequencer entity (protocol v4)

The service can hand N.I.N.A. one of its **programs** instead of a declarative task: a sequence, target or
template file uploaded to the organisation (`/api/orgs/{org}/programs`) and queued on the site. The plugin
announces `program:nina.sequence`, `program:nina.target` and `program:nina.template`; a target or template is
injected into the advanced sequencer's target area, a whole sequence replaces the loaded one (off until *Allow
whole-sequence programs* is ticked). Add a **`sequencer`** component to the site's assembly and the plugin
publishes N.I.N.A.'s state to it: software, version, profile, idle/running, the loaded program, the running
item, installed plugin assemblies, and the telemetry-only switch, which the service can flip through a `set`.
`set` also slews the mount (`ra_deg`/`dec_deg`), parks or stops it (`mode`), changes filter and focus, and
opens or closes the enclosure (`state`), turns a dome (its bearing) or starts and stops its following; the agent
declares exactly those as writable. See `docs/PLAN.md`.

## Frames (protocol v6, slots in v7)

With *Share the frames N.I.N.A. saves with the service* ticked, every frame N.I.N.A. saves is **announced** to the
service: its pixel hash (SHA-256 of the pixels as 32-bit floats, the same name the service and Fits_Utils use),
dimensions, kind, exposure, filter, gain, offset, binning, sensor temperature, the FITS header, N.I.N.A.'s
statistics and star count, and a small PNG preview. Never the pixels: the service **grants** uploads when it wants
a frame, and the plugin moves it over HTTP in resumable 8 MiB chunks, two at a time, retrying through network
trouble and resuming at the committed offset after a restart. The service **releases** a frame once it holds it in
both of its remote stores, which can be hours after the upload, and only then does the plugin drop its copy;
**uploaded is not released**. A grant for a frame the plugin already sent (a store lost it) is answered by sending
it again. Lights are shared by default; calibration frames and snapshots have their own
switches. The plugin writes its own plain FITS copy into a **spool** folder (default
`%LOCALAPPDATA%\NINA\ObsServices\spool`) with N.I.N.A.'s FITS writer, so the user's XISF, TIFF or compressed output
is untouched and irrelevant; the spool survives restarts, and its cap (20 GB by default) is a warning in the options
page, never a reason to drop a frame. Its **floor** is not: with under 2 GB free on the spool's disk the plugin stops
copying new frames into the spool (so they are not shared) and says so loudly, in the options page, N.I.N.A.'s log
and the service's events, leaving the disk to N.I.N.A.'s own files and to telemetry. Each frame's announcement is kept next to its file, and after every reconnect, and
every ten minutes while connected, the agent sends its inventory and **announces again** every held frame with no
upload under way: the service grants or releases each, and a frame it never heard of (the announcement lost with
the link, or sitting in the outbox when N.I.N.A. restarted) becomes known then. A spool from before announcements
were kept is rebuilt from the FITS header. A newer grant for a frame already uploading switches that upload to the
new token.
The service grants one frame per announcement; the plugin puts every granted frame into **one site-wide queue**,
oldest capture first, and uploads at most two at a time however many grants are open. Uploads share the uplink
with telemetry and task reports, which go first. Their rate is **learned from the agent socket's own health**: it
starts at 2 Mbit/s, grows a tenth every quiet half minute while uploads run, halves whenever a message to the
service takes over 1.5 s to send, and halves and holds for three minutes after a stall; a link that delivers far
less than the rate pulls it down to what it gives plus headroom. The learned rate is kept in the profile so a night
starts where the last one ended; *Upload rate* in the options can turn learning off and set a ceiling in Mbit/s
instead (or on top). The rate is shared by whatever is in flight, never above a grant's own `rate_bps`, chunks are
sized to about two seconds at it, and uploads pause at the next chunk whenever the agent socket is down, resuming
10 s after it is back. Add an **`uploader`** component to the
site's assembly and the plugin publishes the spool to it: frames and bytes waiting, free disk, upload rate, age of
the oldest frame. A frame taken for a task names its **slot** (v7): `task_id`,
`frame_index` (which exposure of the task, 0-based through the sequence with every count expanded) and `attempt`
(starts of the task before that run), stamped on the exposure in N.I.N.A.'s metadata so they survive its asynchronous
save pipeline and land in every header it writes as `OBSTASK`, `OBSFRAME` and `OBSTRY`. The service counts a task's
progress from these and marks a frame that does not fit what it asked for (wrong exposure, filter or time, or a
second frame for a slot) as "not as asked" or "extra", keeping it. Frames taken by hand are announced too, without a
slot; nothing is ever guessed from which task happens to be running. A task handed over again after a reconnect may
carry `have`, the exposures the service already holds: only the others are taken, and with everything held the task
completes at once without moving anything. Sharing is off by default and independent of telemetry-only mode: frames only ever
leave the machine, so the mode does not gate them.

## Binning modes and parts of the sensor (protocol v9)

The camera entity **declares** what the camera can do once it is connected: its `binning` property's values are the
modes N.I.N.A. reports (`1x1`, `2x2`, …), and its `roi` property's values are `full` plus `free` when the camera
takes sub-frames (every ASCOM camera does). The service holds requests to that: a mode the camera lacks, or a part for
a camera that reads out its whole frame only, is refused when the task is queued. The declaration is sent again
whenever it changes, so a camera connected after the plugin is still described (the wheel's filter list rides the
same way). Telemetry carries the mode and part the camera is set to (`binning` = `2x2`, `roi` = `full` or
`x,y,width,height`).

An exposure may ask for `binning` (n for n×n) and `roi` (`x`, `y`, `width`, `height` in the sensor's own pixels
before binning, from the top left, at least 16 a side; N.I.N.A.'s sub-sample convention is the same). Both modes
of running honour them: the agent's own captures and the sequencer block's Take task exposure. Absent means the
camera is left as it is for binning and the whole frame for the part, so one task's 2×2 never leaks into the next.
A frame's `XBINNING` is what the service checks a slot against; a frame binned otherwise than its slot asked is
refused there, which is why ignoring the mode is not an option. Gain, offset and readout mode are still parsed for
a future version; the service does not send them.

## Enclosures (protocol v10)

A task does **not** open the enclosure. A closed dome is often deliberate (a test, a dark run), so in agent mode a task
under a closed enclosure runs and says so in an event; open it from the service with a `set` or the open command, or
turn on **Open the dome for tasks** in the Control section to have the agent open it first. In sequencer mode the
sequence decides, as for everything else.

What stands between the telescope and the sky is one thing to the service, whatever it is built like: the welcome's
manifest names the site's **enclosures**, each with the joints that open it and, for a dome, the property that is its
bearing. N.I.N.A.'s dome (a roll-off roof driver is a dome with a shutter in ASCOM) is the enclosure it is bound to
in the site's *Hardware* window. It reports the enclosure's **`state`**
from the shutter status, `closed`, `opening`, `open`, `closing`, or `error` for a fault, and for a dome its azimuth,
`slewing`, `following` (N.I.N.A.'s own following counts), `at_park` and `at_home`. It never reports the joints that
open it: the service poses the twin from the state, so the old "roof open joint" setting is gone. A `set` of
`state` to `open` or `closed` moves it, a set of the bearing turns a dome (and stops it following), and a set of
`following` starts or stops it; each is declared writable only where N.I.N.A.'s driver says it can
(`CanSetShutter`, `CanSetAzimuth`, following). The telemetry-only switch refuses every set as before.

## Sent again until answered: the journal (protocol v13)

The service sends **every command and set again until the agent answers it**, and **every hand-over and cancel of a
task again until the agent says something of the task**. Each command carries an envelope: what it sets (its lane),
its number in that lane, how much longer it means anything, the service's session, whether it is safe to repeat and
whether it makes things safer. The plugin keeps a **journal** on disk
(`%LOCALAPPDATA%\NINA\ObsServices\journal\<site>-<service>.jsonl`), written before anything is carried out:

- a copy of a command it has answered is told the same answer and is **never carried out twice**; one still under
  way is told `accepted`;
- of two commands for the same thing the later wins: an earlier one that arrives after it is `superseded`;
- a copy that is out of date (a session that is over, numbered too far on) is `stale`, and one with no time left is
  `expired`; stop, park and close are never dropped this way;
- a command that is **not safe to repeat** (open the enclosure, cycle an outlet) that was begun when N.I.N.A. or
  the computer stopped, or that the service says it sent before to a session that is over and the journal does not
  know, is answered **`unknown`** and not carried out: a person decides. Close, stop, park and plain values are
  carried out again;
- **every copy of a hand-over is answered** with where the task stands (`accepted` while queued, `running`, or how it
  ended), and a task is run once however often it comes; one that ended is told how it ended, also after a restart;
- a **cancel** is answered with how the task ended; a cancel of a task the plugin never had is answered `cancelled`
  and remembered, so a hand-over that arrives after it is not run;
- when N.I.N.A. closes, or on *Disconnect*, the running task and the queued ones are said **`cancelled`
  ("agent stopped")** while the link is still up, and the service takes that as their end: they are not carried on
  after a restart (schedule them again). The journal keeps them as begun, not ended, so a task the service never
  heard that of (the link was already down) and hands over again is carried on, taking only the frames the service
  does not hold.

A command's work is not cut short by the link dropping: it finishes, and its answer is in the journal for the copy
the service sends in the next session. The journal keeps the last 10,000 commands and tasks.

## Any of several nodes (protocol v14)

The service may run on several machines (nodes), and the plugin reaches whichever serves the site:

- the **Service URL** holds one address or several, separated by commas, each an origin (`https://host[:port]`, no
  path). The service's `welcome` names the node reached (shown in the status line, *via …*) and gives the addresses to
  use for the site, in order. The plugin keeps that list on disk
  (`%LOCALAPPDATA%\NINA\ObsServices\nodes\<site>-<service>.json`) and connects through it, then through its own;
- it **takes an address from the service only when its host is one of the Service URL's hosts, or under one**
  (`n1.observatory.services` under `observatory.services`), never `http` where it was given `https`; an IP address has
  nothing under it. Anything else is said once in the log and dropped, so a list can send the plugin nowhere else;
- a node standing by answers **`go_to`** and closes: the plugin tries those addresses next. After four in a row with
  no welcome it waits as if every address had failed;
- it **stays where it is**: it moves only when the connection fails or it is sent on, never back by itself;
- the service says something at least every second (`beat`), and **four seconds with nothing is a dead connection**,
  whatever the socket says (a node that hangs never closes its sockets): the next address is tried at once. Arrival is
  counted where frames are read, apart from handling them, so a slow handler (binding the hardware) is never taken for
  silence. A service before v14 sends no beat and names no node; with one, the old keep-alive is what notices it gone;
- nothing but the `hello` goes to a node before its welcome: state, telemetry and the backlog only once welcomed;
- **a grant is good only while its connection lasts**: uploads under it stop with it, and the next node grants
  again (after the inventory and the frames announced again); an upload resumes from the offset that node's `HEAD` says;
- **telemetry's record and the log lines go to the node the plugin is connected to**. A request that makes no
  progress for 20 s is given up and sent again. The hour's five-minute segments are kept until the hour's block is
  written, and after every connection each one is asked about (`HEAD`) and sent to a node that lacks it.

## Satellites (`target:tle`)

The agent follows Earth satellites itself: its `hello` lists `target:tle`, so the service hands it a satellite's
element lines (not a table of places, not a fixed place). The plugin propagates them with its own SGP4, a port of the
`sgp4` crate the service uses, checked against that crate's verification set. It places the satellite from where
N.I.N.A.'s profile says the site is (Options › General › Astrometry: latitude, longitude, elevation), so set those right.

`target:tle` is said only while the mount can follow: it is connected, its driver can turn tracking off or takes
rates, and the profile gives the site's place. A mount that connects after the agent does is said in a `hello` sent
again, and the service then hands over the satellites it held back. When the mount can no longer follow (it
disconnected, or its driver can neither stop nor take rates), the next connection's `hello` leaves `target:tle` out.
Until then, a satellite that arrives is refused, with the reason.

**What the mount can do** goes to the service on the mount's entity, which is its instrument's, as the service's
`telescope_protocol::mount` has it:
- **declared** once the mount is connected, as the values of `drives` (`sidereal`, `lunar`, `solar`, `king`,
  `stopped`, and `rates` when the driver takes both a right ascension and a declination rate) and `follow` (`repoint`,
  stop and point again, while the mount can stop; `rates`, while the driver takes them). The `mode` values leave out
  `stopped` for a mount whose tracking cannot be turned off.
- **reported** with the mount's state: `follow_max_rate_deg_s` 0 when the only way is to point again (that holds only
  what does not cross the sky), nothing with rates (how fast a mount keeps to them is not measured yet);
  `slew_rate_deg_s` and `settle_s` once the follower has measured them, never its first guesses.
  What it learns is kept for the mount across targets, and starts again for another driver.

The service never refuses work by these: a pass faster than the mount follows is queued with a warning that it will
trail. The driver's own flags are never sent. N.I.N.A.'s log gets one line for them when the mount connects
(`[ObsServices] mount …: tracking modes …; can set right ascension rate …`), which is also how to tell whether a
driver takes custom rates: N.I.N.A.'s own panel never shows its Custom mode.

- **One follower for anything that moves.** It measures how fast the target moves against each drive the mount has:
  sidereal; the driver's lunar, solar and King rates; and stopped, when the driver can turn tracking off. It puts the
  mount in the drive the target moves least under. A geostationary satellite hangs over the site, so its drive is
  **stopped**. One kept on station then drifts about a hundredth of an arcsecond a second; one inclined 5° drifts
  about 1.3″/s. Geostationary satellites are not a special case: a lower orbit goes the same way and is re-pointed as
  often as it runs off.
- **Rates**, on a mount whose driver takes them (N.I.N.A.'s custom tracking, which its own panel never shows): when the
  best of the mount's own drives would smear the satellite by more than 1″ over a frame, the mount is set to the
  satellite's own motion over that frame, against the stars, and set again before every frame. An inclined
  geostationary satellite then stands still to a fraction of an arcsecond, where stopped it drifts about 1.3″/s. A
  mount whose tracking cannot be turned off holds a geostationary one this way too. What is left is only how the
  satellite's motion bends during the frame (`SMEAR`).
  - The follower checks the mount moved at the rates it was set, judged from where they would have taken it across
    every time they were set again: one that strayed (more than 30″, plus 2 s at the rates, plus 30% of the way they
    took it; after 3 s, or after 1 s when it is to be pointed again anyway) is said to have, with what it did (`asked RA +14.98″/s…, it moved RA -14.98″/s…`:
    a sign the wrong way), as a task warning. Rates the driver refused or the mount did not keep to are not set again,
    nor any nearly as fast, for this mount; it follows by pointing again instead.
  - **After the task the rates are cleared**: the mount tracks the stars from where it stands, rather than wandering
    off along the satellite's last motion. Any slew, drive change, park or stop clears them first too (N.I.N.A.
    turning back to sidereal leaves a driver's rates as they were; drivers differ on whether a slew does).
- **Before each frame** the follower predicts where the mount and the satellite will be at mid-exposure. It
  re-points when they would be further apart than *Same target within* (1′). A slew is given in coordinates of date
  (N.I.N.A.'s JNOW). A J2000 slew would have N.I.N.A. add the stars' aberration, which a satellite does not have. A
  slew leaves the mount tracking until the drive is set, so the follower aims ahead by what it has learned re-pointing
  costs this mount (settling, slew speed). It tries up to four times a frame.
- **Smear is reported, never refused.** When following starts, and whenever the drive changes, a task event gives
  the drive, the drift rate and the smear over a frame; every frame records them too.
- **The minimum altitude.** A satellite below the task's minimum altitude is waited for until the task's `latest`;
  if it does not rise by then, the task fails. A frame that would end after the satellite has set fails the task, so
  the service can try again at the next pass with the frames it already holds.
- **The frame** carries the satellite's J2000 place at mid-exposure as its target coordinates (`OBJCTRA`/`OBJCTDEC`)
  and these cards:
  - `NORADID`, `TLEEPOCH`;
  - `TGTTIME`, the moment the place is for (the planned mid-exposure);
  - `TGTALT`, `TGTAZ`, `TGTRANGE` (km), `TGTLIT` (in sunlight);
  - `MNTDRIVE` (`stopped`, `sidereal`, `rates`…), `RATERA` and `RATEDEC` (the rates set, ″/s of the coordinates,
    against the stars), `DRIFT` (″/s against the mount), `SMEAR` (″ over the exposure);
  - `AIMOFF`, the predicted offset between mount and satellite (″).
- **After the task** the mount is left as it is: stopped, on the satellite (or, after rates, tracking the stars there).
  The next task on the same satellite keeps what the follower learned. A fixed target afterwards is slewed to and
  tracked as usual; a non-sidereal rate is put back to sidereal.
- **From the Advanced Sequencer** a satellite is the plugin's to follow:
  - *Acquire target* does not run for it (Slew and Center would go to the task's reference position, a fixed place).
  - The Observation steps run **without the triggers above**: a dither, a re-centre or an autofocus run would move the
    mount off the satellite, or take frames against trailing stars.
  - *Before exposures* and *After exposures* run as for any task.
  - The same target means the same satellite, by NORAD number.
  - A program cannot follow a satellite: such a task fails, with that reason.
- **The aim reticle** follows the satellite while a task follows it.

The place is geometric, with no refraction (as N.I.N.A.'s JNOW has none, so the mount treats it as it treats a star's)
and no light-time (a few arcseconds for a low orbit, nothing for a geostationary one). Not yet:
- how fast a mount keeps to rates, measured and reported (`follow_max_rate_deg_s`); low orbits, faster than offset
  rates are likely to go, by driving the axes;
- rates checked on a real mount (signs on both sides of the pier, whether a slew keeps them);
- mounts that take element lines themselves;
- correcting from the frames (closed loop).

## The pointing journal (OTA_pilot)

OTA_pilot (`src/ObsServices.Core/Pilot/`) is to own putting the telescope where it is wanted: aiming by what it has
learned of this mount, measuring where a slew landed, and correcting. The plan is in `docs/PLAN.md` ("OTA_pilot").
For now it keeps the record it will learn from, the **pointing journal**:
- **Where**: `%LOCALAPPDATA%\NINA\ObsServices\pointing\`, one file a night (`pointing-2026-12-15.jsonl` is the
  night that began on the evening of the 15th, noon to noon local time). One for the machine; never sent anywhere.
- **What**: a line of JSON for each
  - **slew**: who asked (`task`, `goto`, `follow`, or `host` for N.I.N.A.'s own: its centring, its sequencer, a person
    at its screen), the place asked for, what the mount said before and after, the time it took, and why it failed
    if it did;
  - **frame** (lights and snapshots): the pixel hash the service knows it by, so the service's solve of it can be put
    beside it; the slew it was taken after and how long after; and the header cards that bear on pointing (the
    mount's and target's places, pier side, alt/az, focus and temperatures, the site, a followed target's cards).
- Frames are kept only when the agent announces them: while connected, with sharing on.
- A journal that cannot write says so once in N.I.N.A.'s log; nothing else stops.

## Commands, slow sets and the camera's cooler

The service keeps a **record of every command** (stop, park, unpark, open roof, close roof, safe) and gives up on one
it hears nothing of in ten seconds, so the agent answers each with how far it got: `stop` is `done` at once; the
others are `accepted` when taken and `done` when what they asked for is so (the mount reads parked, the enclosure
reads open or closed; for `safe`, parked and closed). The devices' state is sent just ahead of every `done`, so the
service never hears "done" before the values that show it. A command still on its way that a later one contradicts
(a close while opening, a stop while parking) is cancelled and ends `superseded`. A kind the agent does not do is
`unsupported`; a failure, a fault the device reports afterwards, or telemetry-only mode is `rejected` with the
reason. With **Close the roof on safe** off, `safe` is done as "parked; the enclosure is left as it is". The service
also gives up on a command that is accepted and not done in three minutes: a dome slower than that reads `timeout`
there although it finishes.

**Sets that move something** (a filter, the focuser, the enclosure's state or bearing, parking through `mode`) are
answered `done` when the move ends within two seconds and `accepted`, with `done` to follow, when it does not, for
the same reason.

**The cooler** (no protocol change: properties, set through `set`). A cooled camera reports `cooler` (`off`, `on`,
`warming`), `cooler_setpoint_c` and `cooler_power_pct`, and declares the first two settable when N.I.N.A.'s driver
takes a temperature (`CanSetTemperature`); a camera that does not says so, and a set of them is `unsupported`. A set
of the cooler has nothing to do with an exposure: it is carried out while a task runs and touches nothing of it.
`cooler_setpoint_c` and `cooler` = `on` or `off` are written straight to the driver, as N.I.N.A.'s camera panel
does (no ramp). `cooler` = `warming` runs N.I.N.A.'s own warm-up over the profile's warming time (ten minutes when
the profile says none), is answered at once, and the cooler reads `off` when it ends; while it runs the setpoint
reported is the one held before, and the driver is given it back afterwards so `on` returns to it. Setting on or off
ends a warm-up. A warm-up started from N.I.N.A.'s own camera panel cannot be seen by a plugin and reads `on` until
the cooler switches off. `temperature_c` is what the sensor measures and is never set.

## Hardware: endpoints and bindings (protocol v12)

Which of the site's parts is which device is decided on the service, by a person, not in the plugin. The plugin's
*Instrument* and *Sequencer* settings are gone, and so is every guess (the first instrument, the first enclosure).

- **Endpoints.** On connecting, and again whenever it changes, the plugin sends the list of what N.I.N.A. reaches:
  the mount, camera, filter wheel, focuser, dome, switch hub and the Advanced Sequencer, one each, since N.I.N.A.
  holds one device of each kind. An endpoint's key is its kind and N.I.N.A.'s device id (`camera:ASCOM.…`), so
  choosing another driver makes another endpoint. A device that is chosen and not connected is listed as absent.
  Each carries a label, what identifies it, and facts that help match it (the camera's sensor size and pixel size,
  the wheel's slot names, the hub's outlet count).
- **Bindings.** In the site's *Hardware* window each part is bound to an endpoint; the service offers the obvious
  ones. The manifest carries the bindings, and the plugin drives exactly the parts bound to its own endpoints. What
  it reports goes out under the endpoint's key and the service puts it on the bound part. The options page shows
  what is bound under **Hardware**.
- **Bound to nothing.** A device no part is bound to is listed and left alone: no state on the site, no sets, and a
  command for that kind of thing is answered `unsupported`. **After updating to this version nothing is driven
  until each part has been bound once.**
- **Filter names are the site's.** A wheel's binding names its slots by position. The plugin reports the filter,
  takes sets and runs tasks by the site's names and asks N.I.N.A. for its own name of the same slot, so the two no
  longer have to be spelled alike. *Run next observation* does the same.
- **Identify.** *Identify* in the Hardware window moves the thing so you can see which it is: a filter wheel goes
  one slot on and back, a focuser 50 steps out and back. Other kinds are not moved. Refused in telemetry-only mode
  and while a task runs.
- **Several agents.** A site can have more than one agent (two N.I.N.A.s, or N.I.N.A. beside another program), each
  with its own token. A set goes to whoever drives the part and a task to whoever drives its instrument's mount; a
  command goes to all, and this plugin answers `unsupported` for what it does not drive.

Limits. N.I.N.A. gives a plugin a device's driver id and nothing of its serial number or USB port, so most
identities are weak: two cameras of one driver cannot be told apart by the service, and a swapped unit is not
noticed. An Alpaca device's unique id is the exception. State kept through an outage is keyed by endpoint; if the
device chosen changed meanwhile, the service cannot place it.

## Power switches (protocol v11)

N.I.N.A.'s **switch hub** is the endpoint for a power-switch part. Its outlets are the hub's writable switches that
are off or on (0 to 1), in the hub's order: outlet 1 of the part is the first of them. Dimmers and gauges (a dew
heater's power, a voltage) are not outlets. Each is reported as `outlet_n` = `on` or `off`, and takes a set of `on`,
`off` or `cycle` (off, five seconds, on again; `accepted` when taken, `done` once it is back on). An outlet the hub
does not have is declared not writable.

The service refuses `off` for an outlet the site marks critical, and the plugin refuses it too. `cycle` is allowed
on any outlet: who may do what is the site's to decide. Mind that an outlet feeding the computer N.I.N.A. runs on
will go off and not come back, because the plugin goes with it. A web power switch with no N.I.N.A. driver is not
driven by this plugin; it needs an agent of its own on the site.

## Logs (protocol v8)

With *Ship logs* ticked (the default), the plugin's log lines go to the service, where they sit on one timeline
with the site's events and frames and can be read back per night, source, level, task and text in the website.
They never travel on the agent socket: a **log spool** (default `%LOCALAPPDATA%\NINA\ObsServices\logs`, one
newline-delimited JSON file per run of N.I.N.A.) takes every line first, and a shipper posts gzip batches to
`POST /agent/{site}/logs` on a connection of its own every 5 s or whenever half a megabyte waits, dropping what the
service acknowledges by line number and sending the rest again after any failure. Lines wait through outages;
old runs are deleted once shipped, after 14 days, or when the spool passes 200 MB. The plugin wraps N.I.N.A.'s own
logger, so *N.I.N.A.'s log too* copies everything N.I.N.A. writes (filed as `nina.sequencer`, `nina.camera`,
`nina.mount` and so on by the file that wrote it; the plugin's lines as `plugin.socket`, `plugin.frames`,
`plugin.tasks`, …), while N.I.N.A.'s own file keeps the level the user set. Lines carry the task that was running
when they were written, and the service stamps them with its request, block and pass. *Level sent* (default info)
is the floor for what leaves unasked; everything down to debug is captured on disk regardless, so when the website
asks for more (`log_level`: a source or prefix, a level, up to an hour) the plugin answers from then on without
touching N.I.N.A.'s settings, capturing trace only while asked. A run that did not end cleanly is recognised at the
next start, and its last quarter hour is sent in full detail as a stream of its own, so the minutes before a crash
can be read at debug level. The service keeps a daily budget per site; past it, it asks for warnings and errors
only until midnight UTC, and the plugin complies. The options page shows what was sent, what waits, and any
request in force.

## Updating from a branch

The options page has an **Update from branch** panel. *Check* fetches the chosen branch (default `dev`; `nina-3.2` on
a 3.2 install) and says how far behind the running build is. *Update* syncs the branch, runs
`dotnet build -c Release -t:StageForNina` and copies the package into N.I.N.A.'s own plugin staging area
(`%LOCALAPPDATA%\NINA\PluginStaging\<version>\<plugin folder>`), which N.I.N.A. installs from at its next start,
before any plugin is loaded. Nothing N.I.N.A. has loaded is touched, so the update runs while N.I.N.A. is open and
imaging. *Restart N.I.N.A.* asks first and is refused while a sequence runs. The machine needs git and the .NET SDK;
the first build clones and restores, later ones take well under a minute. By default the plugin builds from its own
clone under `%LOCALAPPDATA%\NINA\ObsServices\src`, reset to the branch on every update; point *Source folder* at
your own checkout and it is only ever fast-forwarded, and left alone when it has uncommitted changes.

Every build is stamped with its commit (`GitCommit`, `GitBranch`, `GitDate`, `GitDirty` assembly metadata and an
informational version such as `1.0.0.0+dev.0102f69`); the page shows it and the agent reports it as its version.
The package carries a manifest (`.obsservices-files`), and at start-up the plugin moves assemblies in its folder
that the manifest does not list into N.I.N.A.'s deletion area, so a dependency a newer build dropped does not linger.
`dotnet build -t:DeployPlugin` still works for a closed N.I.N.A.

## When the service is unreachable

The agent retries forever: a connection that fails or drops is followed at once by the next address (see *Any of
several nodes* above), and only when every address has failed does it wait, 1 s doubling to a cap of 60 s (jittered,
so a fleet cut off together does not come back in step); a welcome resets the pause. Connecting and the handshake get
5 s; four seconds with nothing from a service that beats is a dead connection, and an unanswered WebSocket ping closes
a half-open connection after 30 s. The reason for the last failure, including the HTTP status of a refused
token, is in the plugin's status line and N.I.N.A.'s log, which also records every session's open and close with
its duration and reason. Nothing that publishes ever waits on the socket: messages go into an outbox that a sender
drains, so state keeps being sampled once a second through an outage **or a stalled link**, and up to 20,000
messages are replayed with their original timestamps once the service is back, so the site's history has no gap.
The outbox has lanes: task outcomes, acks, events and frame announcements go first, then the freshest telemetry
sample so the live state is current at once, then the backlog oldest first; a struggling link that only takes a few
messages per session spends them on what matters. A task the service hands over again gets one pending outcome
message, replaced rather than appended. A
message the socket does not accept within 15 s means the link is stalled (the service stopped reading, or the uplink
is choked): the socket is abandoned and the message kept for the next session. Running tasks continue locally and
report their outcome on reconnect; how each task ended is in the journal (see above), so a task the service hands
over again because its report was lost is answered with how it ended, never run twice. Disconnecting in the plugin
stops gracefully: tasks are said "agent stopped" before the socket is dropped, and stay begun in the journal.

## Develop on Linux

N.I.N.A. is WPF and does not run on Linux, but every project here compiles on Linux and the core tests run
there. `scripts/build.sh` wraps the official .NET 10 SDK container, so nothing needs installing beyond Docker:

```bash
scripts/build.sh build        # restore + build all four projects
scripts/build.sh test         # core unit tests + the integration test against telescope_control
scripts/build.sh shell        # a shell with the repo at /src
```

The integration test looks for `../telescope_control/target/debug/telescope-server` and `../telescope_control/library`
(override with `TELESCOPE_CONTROL`, or `TELESCOPE_SERVER_BIN` / `TELESCOPE_LIBRARY` inside the container) and skips
with a reason when they are missing. Build the server once with `cargo build -p telescope-server` in that checkout.
The tests start their own servers on free ports with their own stores; never point them at a live service. Protocol
v14 lives on telescope_control's `section-7` branch until it is merged:
`TELESCOPE_CONTROL=../telescope_control-s7 scripts/build.sh test`. `NodesTests` runs three servers on one sqlite store
(one standing by with `TELESCOPE_AGENTS_GO_TO`, two serving with `TELESCOPE_NODE` and `TELESCOPE_NODE_URLS`) and
freezes one with SIGSTOP, as the service's `python/tests/test_nodes.py` does.
The N.I.N.A.-hosted tests under `tests/ObsServicesPlugin.Tests` compile here but only run on Windows.

## Develop on Windows

Install the .NET 8.0.4xx SDK and PowerShell 7 on Windows. Open ObsServicesPlugin.sln in Visual Studio 2022 or use the CLI (this branch uses the classic .sln because the
.NET 8 SDK does not read .slnx).

```powershell
dotnet build
```

Run `dotnet test` for metadata, composition and selected feature tests. WPF tests use STA and isolated host data under their output directory.

Copy local.props.example to the ignored local.props and set NinaExecutable to your NINA installation. Close NINA before running the DeployPlugin target on the project under src. Normal builds do not deploy.

To build on Windows, from the root directory, run:

`dotnet build .\src\ObsServicesPlugin\ObsServicesPlugin.csproj -c Release -t:DeployPlugin`

## Selected examples

This project starts with the manifest and lifecycle skeleton. Generate a scratch project with feature switches to try the examples.

## Package

Set your real title, author, description and repository in Plugin.props. Add plugin-owned dependencies and assets to PluginPackageFile in build/Plugin.targets. Do not include NINA assemblies.

```powershell
./build/Build-Release.ps1 -Tag v1.0.0.0 -Repository you/your-plugin
```

This builds, tests and packages without uploading. ZIP and manifest files go to artifacts/release. Plugin versions have four numeric components.


## Learn more

Read the [NINA plugin developer handbook](https://github.com/isbeorn/nina.plugin.template/blob/master/docs/README.md), particularly [publishing](https://github.com/isbeorn/nina.plugin.template/blob/master/docs/publishing.md), [testing/debugging](https://github.com/isbeorn/nina.plugin.template/blob/master/docs/testing-and-debugging.md) and [adding examples later](https://github.com/isbeorn/nina.plugin.template/blob/master/docs/getting-started.md#add-another-example-later).
