# Implementation plan: programs, the sequencer entity and protocol v4

Status as of 2026-11-04. Phases 1 to 4 are done and tested on Linux; 5 to 7 are written and compile but have
not run against a live N.I.N.A. yet.

## What the service provides (telescope_control, protocol v4)

* **Programs** (`/api/orgs/{org}/programs`): opaque bodies in a named format (`nina.sequence`, `nina.target`,
  `nina.template`, …) stored per organisation with a digest (targets, exposures, required extensions). Queued on
  a site as a task carrying a `program` reference; the body is inlined in `task_assign`.
* **Capabilities**: an agent lists `program:<format>` in `hello`; a program task is only ever assigned to such
  an agent and otherwise waits ("waiting for an agent that runs nina.sequence programs").
* **The `sequencer` component**: the controller entity. A site owner adds one to the assembly; the agent binds
  to it and publishes `software`, `version`, `profile`, `state`, `program`, `running_item`, `instrument`,
  `extensions`, `telemetry_only`.
* **`set` commands** on writable entity properties, answered with `accepted` / `done` (+ `observed`) /
  `rejected` / `unbound` / `unsupported` / `busy`. The library marks nothing writable: the agent declares what
  it can set in an `entities` message after the manifest.

## Phases

1. **Protocol v4 in the core** — done. `ProgramRef`, `Exposure.Filters`, `PropertyInfo.Writable`, the
   `entities` message, `set` decoding with `SetReply`, `SetDoneAsync`/`SetFailedAsync`, `RunProgramAsync`
   with the capability gate, `NotSupportedException` → `skipped`. Wire tests mirror `wire.rs`.
2. **Sequencer host interface** — done. `ISequencerHost` (reading + `RunProgramAsync` per format);
   `SiteBinding.SequencerEntity`; `ObservatoryAgent` declares the host's formats as capabilities, publishes
   the sequencer properties, runs program tasks under the one-instrument lock with ordered, awaited frame
   progress (a late report can no longer flip a completed task back to running).
3. **Sets in the generic agent** — done. Mount `ra_deg`/`dec_deg` (accepted → done with observed axes),
   `mode` parked/stopped/tracking, wheel `filter`, focuser `focus`, roof travel joint, sequencer
   `telemetry_only` and `state = idle`. Busy while a task holds the instrument; telemetry-only rejects all but
   its own switch. After the manifest the agent declares the writable set and the wheel's carousel.
4. **Live-server tests** — done (`tests/ObsServices.Core.Tests`, 27 green): a site built inline from the
   observatory assembly plus a `sequencer`; the M57 reference sequence uploaded, queued, left waiting for a
   plain agent, run by a capable one with frames counted; sets for slew, mode, focus and roof; the
   sequencer's own controls; telemetry-only through a set.
5. **The N.I.N.A. sequencer host** — written (`src/ObsServicesPlugin/Nina/NinaSequencerHost.cs`), untested on
   Windows. `nina.sequence` replaces the loaded sequence and starts it (opt-in), `nina.target` is injected into
   the target area, `nina.template` is wrapped in a target container with the task's coordinates. Cancel maps
   to cancelling the sequence or interrupting the container. Frames come from `ImageSaved`.
6. **Deserialisation** — the sequencer factory is reached through the mediator's private `sequenceNavigation`
   field (same name in 3.2.0.9001 and 3.3). `NinaSequencerHostTests` asserts the field exists. Upstream ask:
   `ISequenceMediator.DeserializeContainer(string json)`, after which `TryGetFactory` goes away.
7. **Settings and page** — written. `Sequencer` (which instance), `AllowWholeSequences`, announced formats.

## First things to run on Windows

1. `dotnet test tests/ObsServicesPlugin.Tests` (never executed yet).
2. In N.I.N.A. with the simulators: connect, confirm the `sequencer` entity reports; upload a target container
   as a program and queue it; then a whole sequence with the option enabled; then `set` a slew from the
   entities window.
3. Confirm `InstalledExtensions()` lists the plugin assemblies the digest names (it reads loaded assemblies
   under N.I.N.A.'s plugins folder).

## Known gaps

* Program frames count light frames whose target name matches the task's; a program that renames its target
  mid-way under-counts. Progress is advisory; completion comes from the sequencer.
* A `nina.sequence` run returns when the whole sequence (start, targets, end) is over. If the user's end area
  parks and disconnects, that is what happens.
* Per-wheel `filters` on exposures: the device runner honours the entry for its bound wheel and leaves others
  alone; the N.I.N.A. filter wheel is one wheel.
* The 3.2 branch has the same code; only configuration differs. Merge `dev` into `nina-3.2` after each phase.

# Frames: protocol v6

Status as of 2026-11-07. Phases 1 to 3 are done and tested on Linux; 4 and 5 are written and compile but have not
run against a live N.I.N.A. yet. The core also carries protocol v5's moving targets (`Target.Body`; an agent
without `target:<kind>` declines what the service did not translate).

## What the service provides (telescope_control, protocol v6; `docs/IMAGES.md` there)

* A frame is named by its **pixel hash**: SHA-256 over every pixel of the primary HDU as little-endian `f32`
  after `BZERO`/`BSCALE`, row-major. The header is not hashed. Shared test vectors in `tests/fixtures/pixel_hash/`.
* `image_captured` (announce: everything but the pixels, including a ≤ 64 kB PNG preview), `image_inventory`
  (after `welcome`), `image_grant` (upload these: base URL, bearer token, expiry, concurrency, chunk size, rate),
  `image_release` (the service holds them; the spool may drop them). Capability `images:spool`.
* Uploads over HTTP: `HEAD` for the committed offset, `PATCH` chunks with `Content-Range` (202 next, 409 resume,
  201 received and verified, 422 hash/sha mismatch or not a FITS image, 507 store full). Only an uncompressed
  primary HDU verifies: `.fits.fz`, XISF and TIFF are not accepted.
* An `uploader` library component carries spool telemetry: `queued_frames`, `queued_bytes`, `free_bytes`,
  `rate_bps`, `oldest_unsent_s`.

## Phases

1. **FITS and the pixel hash in the core** — done. `Imaging/Fits.cs`: header parser (the service's JSON rules),
   decoder for BITPIX 8/16/32/64/−32/−64, the hash (plus a streaming 16-bit shortcut that needs no float array),
   a writer for 16-bit frames, statistics (median, 1.4826 × MAD; histogram path for 16-bit), an asinh preview
   through a minimal PNG encoder (`Png.cs`). `PixelHashTests` runs all ten of the service's vectors.
2. **Spool, uploader and messages** — done. `Protocol/Images.cs` (v6 types; `ProtocolJson.Version = 6`),
   `Imaging/FrameSpool.cs` (directory + `spool.json` index, owned vs referenced files, cap, release deletion),
   `Imaging/FrameUploader.cs` (HEAD/PATCH, 409 resume, rate pacing), `Imaging/FrameDescriber.cs` (the
   announcement from a file or from a 16-bit array). `SiteAgent`: `Spool`, `AnnounceImageAsync`, the capability
   in hello, inventory after welcome, grants run `max_concurrency` at a time with 5 attempts and backoff,
   releases call `OnImageReleasedAsync` then drop, `uploader` telemetry merged into every state message,
   `image_captured` replayed after an outage. `ObservatoryAgent.AnnounceFrameAsync` fills camera, instrument,
   running task and wheel; a camera device entity is declared when the instrument's train ends on no sensor.
3. **Live-server tests** — done (`ImageTests`, 50 core tests green): a task's two frames announced, granted,
   uploaded, verified, read back byte for byte with preview and record, released and deleted; the `uploader`
   entity reports; a frame left in the spool by an agent that ignored its grant is fetched through the next
   agent's inventory. `FrameSpoolTests` covers persistence, release, the cap and a chunked upload with a 409
   against a fake HTTP server.
4. **The N.I.N.A. hook** — written (`Nina/NinaFrameSource.cs`), untested on Windows. `BeforeImageSaved` hands
   over the raw 16-bit array and metadata; a plain FITS is written with N.I.N.A.'s `FITS` class on a worker,
   N.I.N.A.'s statistics and star detection are awaited from the prepare task, and the frame is announced.
   32-bit cameras (`FlatArrayInt`) are skipped with one warning.
5. **Settings and page** — written. Share frames (off), calibration frames, snapshots, spool folder, cap, delete
   on release; a status line with what is waiting and the last error.

## First things to run on Windows

1. Tick *Share frames*, connect, take a snapshot with the simulator camera with *snapshots* enabled: the frame
   should appear under the site's Images panel within seconds, and the spool folder should empty.
2. Run a short sequence: frames carry the task id when the service assigned it, and `filters` names the wheel.
3. Check the preview against N.I.N.A.'s stretched view, and the header against the saved file's.
4. Pull the network cable mid-upload: the upload resumes at the committed offset after the reconnect.

## Known gaps

* 32-bit camera data is not shared (needs BITPIX 32 through N.I.N.A.'s cfitsio writer).
* Frames from a camera whose frames are not `ushort[]` (RAW DSLR data) are skipped the same way.
* The preview is computed from the raw pixels, not from N.I.N.A.'s debayered or stretched image: OSC frames
  preview as grey mosaics.
* The spool cap only evicts frames the service received; if the service withholds grants for long the spool
  grows to whatever the disk allows, and the `uploader` telemetry is the warning.

# Updating from a branch inside N.I.N.A.

Done 2026-11-07. The locked-DLL problem (`DeployPlugin` cannot replace a loaded assembly) is sidestepped the way
N.I.N.A.'s own plugin manager does it: `PluginLoader.DeployFromStaging` moves whatever is in
`%LOCALAPPDATA%\NINA\PluginStaging\<version>\` into `Plugins\<version>\` at start-up, before loading. The plugin
builds into that folder and never touches its own files.

- `build/Plugin.targets`: `ObsGitStamp` (commit, branch, date, dirty as `AssemblyMetadata`, informational version
  `1.0.0.0+<branch>.<short>[.dirty]`; `IncludeSourceRevisionInInformationalVersion` off) and `StageForNina`
  (plain MSBuild `Copy` of `@(PluginPackageFile)` into `-p:NinaStageDirectory`, plus the `.obsservices-files` manifest;
  no PowerShell).
- `src/ObsServices.Core/Update/`: `CommandRunner` (git/dotnet out of process, streamed log, kill on cancel,
  `GIT_TERMINAL_PROMPT=0`), `GitRepository` (clone/fetch/sync; managed = `checkout -B` + `reset --hard`, unmanaged =
  refuse dirty, switch only when clean, `merge --ff-only`), `PluginUpdater` (open/clone, check = behind count, update =
  sync + build + verify manifest; clears a previous stage only when the manifest proves it is ours), `InstalledBuild`
  (reads the stamp), `StaleFiles` (manifest vs. assemblies in the plugin folder).
- `src/ObsServicesPlugin/Nina/NinaUpdater.cs`: paths (stage = `Constants.StagingFolder` + the folder the plugin was
  loaded from, else the sanitized title as Deploy-Plugin.ps1 makes it; managed clone =
  `%LOCALAPPDATA%\NINA\ObsServices\src`), Check/Update/Cancel/Restart commands, status and a 40-line log, the restart
  (profile release, start `Environment.ProcessPath`, shutdown; refused while a sequence runs; asks first), and the
  stale sweep into `Constants.DeletionFolder` at `Initialize`.
- Settings: `UpdateRepositoryUrl`, `UpdateBranch` (dev), `UpdateSourceDirectory` (empty = managed clone),
  `CheckUpdatesOnConnect` (fetch only). Options page: the "Update from branch" section.
- Options page rule: N.I.N.A.'s CheckBox template is an ON/OFF switch with no content presenter, so a CheckBox's
  `Content` never shows; every switch has a label in the left column and a hint TextBlock beside it.
- Tests: `UpdateTests` (core, Linux: local bare remote, managed clone follows and resets, user checkout refused when
  dirty or diverged and fast-forwarded otherwise, branch switch, real `dotnet build` of a stand-in project with a
  `StageForNina` target, stale files, stage ownership), `NinaUpdaterTests` (folder-name rules).

First things to try on Windows: Check (expect "This is the build N.I.N.A. is running" once a stamped build is
installed), Update on a branch with a new commit, confirm `%LOCALAPPDATA%\NINA\PluginStaging\3.0.0\Obs Services
Test Plugin\` fills, restart, confirm the Running line shows the new commit and the staging folder is gone.

Not done: rolling back to a previous build (pick an older commit by hand for now), a remote trigger through the
`sequencer` entity, CI-built packages instead of a local SDK.

# Observation requests: the task queue (2026-11-24)

The service now turns a started request into short, frequent `ObservationTask`s (one slew + one run of exposures,
two passes queued ahead per instrument; protocol still v6). `SiteAgent` therefore keeps an explicit queue:

- Tasks are queued in arrival order and run strictly one at a time (`current` + `queue`); `plan` reorders the
  not-yet-started ones (named ids first, the rest keep their relative order), as the virtual agent does.
- `running` is published when a task actually starts, not at receipt (before, every assigned task was reported
  running at once and serialised only by `ObservatoryAgent`'s instrument lock).
- At start, after `AcceptTask`: `constraints.latest` in the past → `skipped`, message `its window had closed`
  (the exact words of `virtual_agent.rs` and `python/observatory/agent.py`). Never aborts a running task;
  `earliest` and `min_altitude_deg` are not gated.
- `task_cancel` of a queued task drops it and reports `cancelled` at once; stop / sequencer idle / agent stop
  drop the queue as well (`cancelled` / `agent stopped`), matching the virtual agent's `stop`.
- `RunningTasks` is now the running task only (one at most); `QueuedTasks` lists the rest in start order.
- Test: `AgentIntegrationTests.TasksRunOneAtATimeInOrderAndAClosedWindowIsSkipped` (four tasks in a second, a
  `plan` through `POST /api/sites/{id}/plan`, never two `running`, exposures in planned order, late task skipped
  with no slew).

Not done, pending the owner's word: a filter the wheel does not have still logs a warning and exposes through the
current filter (`ObservatoryAgent.SelectFilterAsync`); the service's proposal is to fail the task instead. Stacked
filter wheels (`Exposure.Filters` with several wheels) stay as they are.

# The 2026-11-24 blackout: link hardening

Server-side analysis of the 02:14–03:02 UTC run: telemetry arrived once every ~61 s in stretches of minutes,
frame announcements and task completions were lost with it, and tasks whose completion was lost were handed over
again and run again (79 frames taken, 37 received, doubled exposures). Plugin-side reading of the code found a
mechanism that produces exactly that signature whatever stalls the socket: the publish loop was sample → send →
sleep, and a send had no timeout, so a stalled socket held the loop until the keep-alive watchdog (20 s ping +
30 s pong) aborted it; one sample per reconnect cycle, and the missing seconds were never sampled, so no replay
could fill them. Root cause of the stall not established (server deploy at 02:12 vs. uploads saturating the
uplink: the first night with frame sharing on, 68 frames in request 2, no rate cap).

Changes in `SiteAgent`:
- Outbox + sender: `SendAsync` only enqueues (cap `BacklogLimit`); `SendLoopAsync` drains it per session, dequeuing
  a message only once it is on the wire; after a session `PruneOutbox` keeps StateMsg/Event/ImageCaptured. Hello is
  sent directly first. `SendTimeout` (15 s) aborts a stalled socket and ends the session with
  "the socket accepted nothing for 15s (stalled link)". `Pending` = outbox size.
- `Remember`/`FinishedTask`: the last `FinishedMemory` (500) outcomes; a `task_assign` for a remembered id
  re-publishes the outcome instead of running (logged "handed over again").
- Uploads: `UploadRateCapBps` (plugin setting *Upload cap*, 8 Mbit/s default, split across the grant's lanes, min
  with the grant's `rate_bps`) and `UploadGateAsync` before every chunk (socket up and `UploadSettleDelay` = 10 s
  settled). `FrameUploader.UploadAsync` gained a `beforeChunk` gate. Upload start is logged with bytes and cap.
- Logging: session connected (with replay count), closed by the service / ended with reason, both with duration.

To confirm the cause next run: N.I.N.A. log lines `agent socket: session ended after …: …` (a stalled-link reason
means our side detected the stall; spacing shows the cycle), the spool's `spool.json` on the PC for frames never
announced, and on the server the image copies' `received` times against the bad stretches.

Follow-up (same day): the uploader was neither a stack nor a queue. The server grants one hash per announcement with
`max_concurrency` 2, and the agent ran every grant as its own two-lane pool, so N announcements meant up to N uploads
in flight (68 during request 2) and the new cap was split per grant, bounding nothing site-wide. Now one scheduler
(`pendingUploads` / `inFlight` / `PumpUploads` / `RetuneRates` in `SiteAgent`): every granted hash joins one queue,
ordered by the spool entry's `CapturedAt`, drained by `UploadConcurrency` (2) lanes, never more than a grant's own
`max_concurrency`; the cap is divided over what is in flight and retuned as lanes fill and empty (each lane holds
its own grant copy, whose `rate_bps` the uploader re-reads per chunk). A later grant for a queued hash refreshes its
token; one for a hash in flight is ignored. `UploadQueue` lists what waits. Test: `UploadSchedulerTests` (six frames
spooled newest first, six single-hash grants, a slow fake upload server: never more than two at once, both lanes
used, the frames that waited went oldest first).

# 2026-11-25: outbox lanes and the learned upload rate

Night of the 24th/25th: N.I.N.A. logged growing batches of "task … was handed over again; it already ended
completed" at each reconnect. The server applies a task status from any state message (no staleness check), so the
completions were simply not arriving: the single-FIFO outbox sent the oldest telemetry first and a stalled link that
takes a few messages per session never reached them; each reconnect appended more re-published outcomes.

- Outbox lanes (`urgent` list, `latestTelemetry`, `telemetry` queue; `PeekOutbound`/`DequeueOutbound`): everything
  but periodic samples goes first; then the newest sample; then the backlog oldest first. `SendOutcome` keeps one
  pending outcome per task (`pendingOutcomes`). `OutboxTests` checks the order and the dedupe.
- `Imaging/UploadRateController`: AIMD on the upload rate. Initial 2 Mbit/s, floor 256 kbit/s, max 1 Gbit/s,
  `Ceiling` = the user's cap. `OnSend(took)` ≥ 1.5 s → halve (one decrease per 10 s); `OnStall` → halve + 3 min
  hold; `Tick` once a second: a quiet 30 s window while uploading → ×1.1, or achieved < half the rate → follow
  achieved ×1.25. Wired in `SiteAgent`: sends are timed in `SendRawAsync` (a slow one is logged as "congested
  link"), the stall path calls `OnStall`, the publish loop ticks it with `UploadRateBps(30)`, `Changed` retunes the
  lanes (`EffectiveUploadRateBps`, `UploadRateAuto`, `UploadRateCapBps` = ceiling). Lane `max_chunk` ≈ 2 s at the
  rate, never above the grant's own (the retune first ignored the grant's `max_chunk`; the scheduler test caught
  it). `FrameUploader` re-reads `grant.MaxChunk` per chunk.
- Plugin: `UploadRateAuto` (on), `UploadRateMbps` now a ceiling (default 0 = none), `LearnedUploadRateBps`
  persisted from `UploadRate.Changed` and restored at connect; the spool status shows "uploads at ≤X Mbit/s
  (learned)". Options: the Upload rate row is a switch plus the ceiling field.
- If stalls continue while uploads sit at the floor, bandwidth is ruled out as the cause of the blackout.

# 2026-11-25 (later): the spool desync

Symptom: frames held in the spool, nothing outstanding on the server, no uploads, bandwidth available, after several
restarts. Cause: the server's `inventory` handler only grants frames it has a record for; frames whose
`image_captured` was lost (the blackout, or the in-memory outbox at a N.I.N.A. restart) are counted in a warning event
("spool inventory lists N frames this service never saw announced; they are not fetched") and ignored. Nothing on the
agent re-announced them.

- `FrameSpool.Insert` stores the announcement as `<hash>.json`; `Announcement(hash)` returns it, or rebuilds one from
  the file (kind/camera/task/captured_at from the index, EXPTIME/FILTER/GAIN/OFFSET/XBINNING/CCD-TEMP from the header);
  `Release` deletes the json too.
- `SiteAgent.ResyncSpoolAsync`: after welcome (with the inventory) and every `SpoolResyncInterval` (10 min) while
  connected, announce again up to `SpoolResyncBatch` (50) pending frames with no grant pending and no upload under
  way, oldest first; a frame that cannot be announced (file gone) is dropped from the spool with a warning.
- Double grants (inventory + re-announce) made the server replace the token mid-upload → 401 → the upload gave up.
  Now `RunGrantAsync` switches an in-flight lane to the newer token/url/expiry, and a 401 refusal is retried (the
  lane has the newer token by then) up to `UploadAttempts`.
- Test: `ImageTests.AFrameLeftInTheSpoolIsFetchedThroughTheInventoryOfTheNextAgent` now also spools two frames the
  service never saw, one without its stored announcement; both are fetched by the next agent, the rebuilt one with
  kind and exposure from the header, and the server's "never saw announced" event proves the inventory alone would
  not have done it. `UploadSchedulerTests` ordering check is per pair of lanes (two lanes freeing together).

Follow-up: a disconnect/reconnect "resumed" the drain because only the welcome resync (and the 10 min sweep)
announced the next batch; between them nothing fed the lanes. `ResyncWouldFeedALane` in the publish loop now
re-announces the next batch as soon as the grant queue is empty and a lane is free, no sooner than
`SpoolResyncMinSpacing` (30 s) after the last one; the recovery test runs with a batch of one to prove the feed.
The spool status reads "N new frame(s) this session, M waiting for upload, K uploading at ≤X Mbit/s" so the
session counter is not mistaken for the backlog.

# Protocol v7: slots and resumable tasks (2026-11-25)

Per the service's request list. `ProtocolJson.Version` = 7.

- `ImageCaptured.FrameIndex`/`Attempt` (`frame_index`, `attempt`), `FrameInfo` likewise, copied only when `TaskId` is
  set. `ObservationTask.Have` (`have`, a list of 0-based exposure numbers; absent = empty = take everything).
- `ExposureRequest.Attempt`; `TaskHandle.Attempt` = starts this agent has seen for the id (bounded memory), or at
  least 1 when `have` is non-empty (a restart lost the local count, but the service holding frames proves a prior
  start). Set in `SiteAgent.Pump`.
- `ObservatoryAgent.RunTaskAsync`: skips `have` indices, reports frames counting from `have.Count`, and with every
  frame held returns before the roof/unpark/slew. `Complete` no longer infers `task_id` from the single running task.
- N.I.N.A.: `NinaCamera.ExposeAsync` adds `StringMetaDataHeader OBSTASK`, `IntMetaDataHeader OBSFRAME` and `OBSTRY`
  to `imageData.MetaData.GenericHeaders` (N.I.N.A.'s FITS/XISF writers emit GenericHeaders, so the spool copy and
  the user's file both carry them); `NinaFrameSource.SlotOf(meta)` reads them back in the before-save hook. A hand
  shot has none and is announced without a slot. `FakeCamera` writes the same cards.
- Graceful stop: `SiteAgent.StopAsync(grace)` cancels running and queued tasks as "agent stopped" while the socket
  is up, waits (≤3 s) for the outbox to drain, then drops the connection; the plugin's Disconnect uses it. `Stop()`
  remains the hard stop.
- Filter not in the wheel: unchanged on purpose. The service now marks such a frame "not as asked" and keeps it;
  the earlier proposal to fail the task is withdrawn by the service's own list.
- Tests: `ProtocolTests.SlotsAndHaveAreV7` (note: `task_assign` carries the task's fields at the top level);
  `AgentIntegrationTests` queue test checks slots/attempt 0 on normal exposures, a `have`=[0,2] task taking only
  frame 1 as attempt 1, and an all-held task completing with no slew; `NinaFrameSourceTests` slot reading.

To verify on the site (from the service's list): frame cards read "<request> · pass n" without "inferred"; the block
label counts frames up; a finished pass opens exactly its frames; a mid-task reconnect yields no duplicates, or
"extra" ones.

Follow-up (2026-11-25): tasks on the target the mount already tracks re-slewed every time, costing settling (and a
guider its lock) across a request's short tasks. `ObservatoryAgentOptions.SlewToleranceArcmin` (1′; 0 = always slew):
`RunTaskAsync` reads the mount and, when it is tracking within tolerance of the task's J2000 target, logs "already
on …, not slewing" and skips the slew (`Astro.SeparationDeg` added). The queue test now expects one slew for three
Polaris tasks.

# Proposal (agreed 2026-11-25): "Run next observation" sequencer instruction

Move task execution into an Advanced Sequencer instruction the user loops; the agent keeps the socket, telemetry,
the queue, the spool and uploads unchanged. The instruction runs one task and returns, so N.I.N.A. re-evaluates the
loop's conditions (sun altitude, safety, time) between tasks and the user's own start/end steps bracket the night.

Per task: take the oldest queued task from the agent or wait (bounded, 60 s default, then return with nothing done);
apply the closed-window skip, `have` and the already-on-target test; execute as run-time N.I.N.A. instructions
(Slew or Center, SwitchFilter, TakeExposure per slot) inside a child sequential container, so the enclosing
sequence's triggers (meridian flip, autofocus, dither, center after drift) apply; report through the same TaskHandle;
stamp the slot on each exposure as `NinaCamera.ExposeAsync` does (keep our own exposure step in v1 so attribution
stays bound at exposure time, not file time).

Slots (child containers the user fills, each with a default equal to today's behaviour): Before target, Before
exposure, After target, While idle, On stop, On park, On safe, On roof open/close. A command mid-task cancels the task,
runs the bound container, acks with the outcome; with no sequence running, commands fall back to direct mediator
calls. Programs (`nina.template`) referenced by a task run in Before target: fixed slots for rig-local behaviour,
programs for what the organisation pushes.

Setting "Tasks run by": agent (today) | sequence. In sequence mode the agent accepts and queues but does not start;
sequencer entity gains `runner` = agent | sequence | waiting so the service UI can say tasks are waiting for the
sequence. Whoever runs the task handles commands; never both.

Phases: (1) instruction + wait + execution via N.I.N.A. instructions + reporting + the setting, with an agent-level
"hand me the next task" API testable on Linux (~3 days); (2) Before/After target, While idle, template in Before
target (1–2 days); (3) command slots with cancel/ack semantics and `runner` (2 days). Run phase 1 on the rig for a
night before shaping the slots.

Risks: attribution timing under asynchronous saves; triggers lengthening a task vs. the service's timing checks
(two-minute allowance around the task lifetime); instruction name/serialization stability for saved sequences;
same sequencer API on 3.2 and 3.3.

# Phase 1 of the sequencer instruction: done 2026-11-25 (untested in N.I.N.A.)

- Core: `SiteAgent.Runner` (`TaskRunner.Agent` | `External`); in External mode `Pump` does not start tasks and a host
  drives `ClaimNextTaskAsync(wait)` → `BeginClaimedAsync` (accept + window check, publishes running; false = skipped
  and finished) → run → `EndClaimedAsync(status, message)`; `OutcomeOf(handle, error)` maps an exception to the
  status (a host cancellation that is not the task's is "cancelled by the host"). `RunTaskWrapperAsync` uses the same
  primitives, so both paths share the judging and reporting. `ExternalRunnerActive` → sequencer `runner` telemetry
  (`agent` | `sequence` | `waiting`). `ObservatoryAgent.PlanTask(handle)` → `TaskPlan` (target, `NeedsSlew` from the
  already-on test, `Exposures` with slots minus `have`, attempt).
- Plugin: `Sequencer/RunNextObservation` (`SequentialContainer`, `IImmutableContainer`, `IValidatable`; MEF exports
  ISequenceItem + ISequenceContainer; `WaitSeconds` JSON property; clears its items on deserialize). Execute: claim →
  begin → build a `DeepSkyObjectContainer` from the factory (target set; `SlewScopeToRaDec` inheriting the target
  when `NeedsSlew`; `SwitchFilter` on filter change when the profile has the filter, else a warning event;
  `TakeExposure` per slot bracketed by `SlotMarker` items that mark the slot in `Plugin.Slots` and report
  progress/frames) → `Items.Add` + `AttachNewParent(this)` so ancestor triggers fire → `dso.Run` under a token linked
  to the task's cancel → remove → outcome. `SlotRegistry`: marks by time, `Resolve(exposureStart)` = latest mark at or
  before start (+2 s slack). `NinaFrameSource` falls back to it for LIGHT frames without `OBSTASK` and stamps the
  GenericHeaders then. `Plugin.Current`, `Plugin.Agent`, setting `TasksRunBySequence` (live), options row.
- Tests: `ExternalRunnerTests` (live: queued not started, claim/plan/begin/end, closed window at begin, empty claim
  wait, host cancellation outcome, hand-back to the agent), `SlotRegistryTests`.
- First night on the rig: validate the instruction appears under "Telescope Control", runs a task with a meridian
  flip/autofocus trigger on the root, frames arrive with slots and no "inferred" mark, and the UI shows the per-task
  container under the instruction while it runs. Then shape phase 2 (slots: Before/After target, While idle,
  template in Before target) and phase 3 (command slots, cancel/ack).

# Phase 2 of the sequencer instruction: done 2026-11-28 (untested in N.I.N.A.)

- `RunNextObservation` gains three `SequentialContainer` slots as JSON properties and visible children (`ShowSlots`
  after construction, deserialization and clone): Before target, After target, When idle. Before/After target are
  copied (`Clone`) into the per-task container around the exposures (disabled items skipped), so Center/autofocus
  resolve the task's target through the parent chain and progress shows on the copies; When idle runs in place
  (`ResetProgress` first) when the claim wait returns null.
- Programs in sequence mode (`LoadProgram`, N.I.N.A.'s `SequenceJsonConverter`): `nina.template` → its items are moved
  into the per-task container after Before target; `nina.target` → the deserialised DSO container is the task's
  container (target set from the task, Before/After target copied around its own items) and the registry gets a
  counting mark (`SlotRegistry.MarkCounting`: each resolved frame gets the next index); `nina.sequence` →
  `NotSupportedException` → the task is skipped with the reason.
- Still immutable at the top level (no stray drops beside the slots); the slots themselves accept drops as ordinary
  containers. Phase 3 (command slots, cancel/ack, `runner` already there) after the first night.

Follow-up (2026-11-28): on the rig the dropped instruction showed two "Before target" containers, one inside the
block and one beside it, colour-coded. Two causes, both fixed: (1) the slots were serialised twice, as the base
class's `Items` and as `[JsonProperty]` slot properties, so any JSON round trip (save/load, undo, duplicate) produced
two of each; now the slots live only in `Items` and are recognised by position on load (`OnDeserialized`), with fixed
names. (2) The instruction had no DataTemplate of its own, so N.I.N.A. fell back to the generic container template,
which in the 3.3 tree view renders children as tree nodes beside the block; `Options.xaml` now carries a
`DataTemplate` for `RunNextObservation` (a `SequenceBlockView` whose content lists `Items` inline with
`SequenceContainerView`, so the slots keep their drop zones, conditions and triggers) and a `_Mini` template keyed
`ObsServicesPlugin.Sequencer.RunNextObservation_Mini`.

Follow-up (2026-11-28): camera telemetry showed no exposure length/countdown in sequencer mode because `NinaCamera.Read`
only knew about exposures it started itself. It now reads N.I.N.A.'s `CameraInfo.IsExposing`/`ExposureEndTime` for
any exposure (the remaining time is exact; the length is what the block announced through `ExpectExposure(seconds)`
before each Take Exposure, else inferred from the end time when the exposure was first seen). `Plugin.Devices` exposes
the wrappers for that.

Follow-up (2026-11-28): N.I.N.A. crashed when a request was changed while its task ran (the service cancels the
running task). Hardened the cancel path: `SiteAgent.CancelHandle` fires a task's cancellation on a pool thread with
exceptions caught (callbacks such as abort-exposure ran on the socket thread inside `Cancel()`, and a throwing or
slow one could take the session down); `RunNextObservation` no longer links the task token straight into N.I.N.A.'s
instructions but relays the cancel to the UI dispatcher, where N.I.N.A.'s own Stop cancels from, with exceptions
caught. Crash cause still to be confirmed from the N.I.N.A. log ("Unhandled exception" stack).

Log reading (2026-11-28, ~/Documents/Logs): every N.I.N.A. log ends with the orderly shutdown lines except
`20261128-174306`, which stops at 17:46:32.158 ("image … received by the service") with no shutdown and no managed
exception: a hard process death, 12 s into a 30 s Take Exposure run by the block, consistent with the service
cancelling the running task and the cancel callbacks (N.I.N.A.'s abort-exposure → QSI ASCOM/COM driver) running on
the agent's socket thread. The two cancel-path fixes above address exactly that path. The agent now logs every
task_assign, task_cancel (noting "while running") and plan it receives, so the next incident shows what the service
sent in the seconds before.

## Logs to the service (protocol v8, 2026-11-28)

The service grew a log channel (`telescope_protocol::logs`, `telescope-server/src/logs.rs`): `POST /agent/{site}/logs`
with the agent token, NDJSON (gzip) of `{"meta":{run,levels}}` then `LogLine{t,seq,level,source,msg,task?,entity?,fields?}`,
answered by `LogAck{run,ack,stored,floor?,floor_until?,retry_after_s?}`; `logs` capability in `hello`; `log_level
{source,level,until}` down the socket to raise a source for up to an hour; a daily byte budget per site after which
only warn+ is kept; segments per ten minutes, 90 days, debug/trace thinned after 7. Plugin side, done:

- `Protocol/Logs.cs`: the types, `Logs.Capability`, `CleanSource`, `Covers`; `log_level` in the Down converter;
  `ProtocolJson.Version` 8.
- `Logging/LogSpool.cs`: one `<run>.log` per process, lines numbered from 1, buffered 250 ms (warnings flush at once);
  per-prefix send floors (`SetLevel`), boosts (`Boost`, capped at an hour), the service floor; `Streams()` lists
  earlier runs, the `-crash` detail stream of any run without an `.ended` marker (its last `CrashDetail` 15 min under
  the floor, renumbered), then this run; `Next()` reads a bounded batch from a cursor persisted in `<run>.ack`
  (seq + byte offset), filtering by the floor of now; `Taken()` advances and deletes finished streams; pruning by
  `Keep` 14 d and `MaxBytes` 200 MB on the first look and hourly.
- `Logging/LogShipper.cs`: posts every `Interval` 5 s or at `BatchTrigger` 512 KB, `BatchRawBytes` 2 MiB per batch;
  honours `floor`/`floor_until`, `retry_after_s`, 429/503 Retry-After, halves the batch on 413, backs off 2 s → 5 min on
  errors, sits out 5 min on 401/403; status (`Sent`, `LastAckAt`, `LastError`).
- `SiteAgent.Logs` (a spool) → `hello` lists `logs`, a shipper runs for the agent's life on its own `HttpClient`,
  `log_level` → `Logs.Boost` + `OnLogLevelAsync` hook; the base `Log` writes to the spool as `plugin.agent`;
  `CurrentTaskId` for attribution.
- N.I.N.A.: `NinaLogSink` wraps `Log.Logger` (N.I.N.A.'s own sinks still get every event at the user's level; a copy
  at debug, trace only during a boost, goes to the spool), files `[ObsServices]` lines under `plugin.*` by how they
  start and N.I.N.A.'s under `nina.*` by the source file, stamps the running task and `fields.at` (file.member).
  `Plugin` opens the spool in `Initialize`, attaches it on connect, closes it with `MarkEnded` in `Teardown`; settings
  `ShipLogs` (on), `ShipNinaLog` (on), `LogLevelSent` (info), `LogDirectory`; a Logs section on the options page with
  a status line.
- Tests: `LogSpoolTests` (floors, boosts, service floor, bounded batches, restart + crash detail, pruning),
  `LogShippingTests` against the real server (lines land and filter by source, `hist.levels` shows the declared
  level, a `log_level` ask from the API is honoured, a site whose agent lacks the capability gets 409),
  `ProtocolTests.LogLinesAndTheVerbosityMessageAreV8`, `NinaLogSinkTests` (source filing; Windows-only to run).

Open: the detail stream after a crash is chosen by the floor of now, not the floor at the time (a line sent under a
boost back then is sent twice; harmless). Nothing is sent while the agent is disconnected even though the HTTP
path would work: the shipper lives in `RunAsync`, which is the plugin's "connected" switch.

## Run next observation, fixed shape (2026-11-28)

The phase 1/2 block built a target container per task and added/removed it from the tree while the sequence ran.
That was the shakiest part of the design (collection changes under a live tree view, dispatcher hops, a temporary
container's cancel relay, a `Remove` racing N.I.N.A.'s own teardown). Replaced:

- The block is the target container itself (`IDeepSkyObjectContainer`: `Target`, `NighttimeData`). Per task it sets
  the target's name, coordinates and position angle and calls `AfterParentChanged()` so children re-read context.
- Fixed children: Before target, **Observation** (the block's own Slew, Switch Filter, Take Exposure from the factory,
  rebuilt on load, never trusted from a file), After target, When idle. Recognised by name on load; by position for
  phase-2 files. Only properties change at run time.
- Steps run through `RunStepAsync`: reset, run the triggers of every container up the parent chain
  (`ITriggerable.RunTriggers`), `item.Run`, `RunTriggersAfter` up the chain, fail on FAILED. This is what
  `SequentialStrategy` does per item, so the loop's meridian flip, dither and autofocus triggers fire between frames.
- Programs (`nina.template`, `nina.target`): their items are detached from the deserialised container, attached to
  Observation as parent (not added to the tree) and run through the same loop; `MarkCounting` numbers their frames.
- Seeding: a freshly dropped block (Clone of the sidebar prototype, `Seeded` false) gets Center + Start Guiding before
  and Stop Guiding after on its first `AfterParentChanged`; `Seeded` is saved, and set on load, so edits stick.
- Task knobs (protocol v8, all optional): `target.rotation_deg` → `Target.PositionAngle`; `exposure.binning/gain/
  offset/readout_mode` → Take Exposure (readout not applied yet: no property on the item); `task.dither_every` →
  the nearest `DitherAfterExposures.AfterExposures` for the task's duration; `task.guide` and free `parameters`
  → `TaskPlan.Parameters` (typed knobs under fixed names) → `RunNextObservation.Active` → `IfTaskParameter`.
- New: `IfTaskParameter` (conditional container, Key/Value/Invert, children SKIPPED when it does not match),
  `ServiceConnectedCondition` (loop while the plugin is connected; optional idle minutes), `SequenceTemplates`
  (writes "Telescope Control observe" via `ISequenceMediator.SaveContainer` into the profile's template folder;
  button on the options page).
- Not done: publishing task parameters as N.I.N.A. 3.3 expression symbols (`ISymbolBroker` is MEF-importable and
  `ExternalScript` shows the pattern); skipped because the nina-3.2 branch has no symbol system. Slot conditions are
  ignored (triggers on slots run, since the walk starts at the item's parent). Agent mode ignores the new knobs.
- Service side to add: `rotation_deg` on the target; `binning`, `gain`, `offset`, `readout_mode` on an exposure;
  `guide`, `dither_every`, `parameters` on the task. The plugin parses them today and treats absence as "site policy".

Follow-up (2026-11-28, later): on the rig every task began with a slew-and-solve, because the seeded Center in
"Before target" ran per task however the mount stood. The general shape the user asked for: the plugin never moves the
mount; it names the moments and the user fills them. Slots are now **Acquire target** (runs when the task's target is
more than `SameTargetArcmin` 1′ from the held one, or the mount no longer tracks within 1′ of it; seeded Slew to
target + Center + Start Guiding), **Before exposures** / **After exposures** (every task), **Release target** (runs
before acquiring a different target and after an empty wait; seeded Stop Guiding), **When idle**. Observation is
filter + exposure only. The held target is cleared by `ResetProgress` (sequence restart) and shown in the header.
Legacy files map "Before target" → Acquire and "After target" → Release. Park/roof/safe/stop from the service remain
the phase-3 slots in the same style.

Follow-up (2026-11-28, night): on the rig Acquire target still ran before every task at any threshold. Cause: the
block cleared its held target in `ResetProgress`, and N.I.N.A.'s `SequentialStrategy` resets every item at the start
of each loop iteration, so no task ever found a held target. The held target now survives resets and is dropped in
`SequenceBlockInitialize`/`SequenceBlockTeardown` (once per run of the enclosing loop). `TaskPlan` carries
`MountState`, `MountOffArcmin` and `SlewReason`, and the block logs "acquiring (…)" / "already on target (…)" with
the reason and the threshold, so the next unexpected acquire explains itself in the log.


## Binning modes and regions of interest (protocol v9, planned 2026-11-30, done 2026-12-03)

What the service added (telescope_control working tree, `PROTOCOL_VERSION = 9`): `Exposure.binning` (`n` for n×n,
1–16) and `Exposure.roi` (`{x, y, width, height}` in the sensor's own pixels before binning, from the top left as the
camera reads out, at least 16 a side). Absent = the camera is left as it is. The camera entity's `binning` property
lists the modes the camera has as its `values` (`1x1`, `2x2`; the library's four until the agent declares its own,
non-square entries ignored), and its `roi` property is `full` or `x,y,width,height`, with `free` among its values when
the camera reads out any part asked for (an agent whose camera does not lists only `full`). A request asking a mode
the camera lacks, or a part when the camera lists no `free`, or a part off the train's sensor, is refused when
queued. A declaration replaces the earlier one entirely, so binning and roi are declared together. A frame whose
XBINNING differs from what its slot asked is **refused** by attribution, so a plugin that ignores the mode loses the
frame. Frames do not say their region yet. There is still no gain, offset or readout mode in the protocol.

N.I.N.A. facts that shape the design: `CaptureSequence.Binning / EnableSubSample / SubSambleRectangle`; the camera
VM applies `SetBinning` then `SetSubSampleArea(x, y, w, h)` per capture, and clears the sub-sample when a sequence
does not enable one, so a stock Take Exposure always reads the whole frame. Sub-sample coordinates are unbinned
sensor pixels (the ASCOM driver divides by BinX/BinY), the same convention as the service. `CameraInfo` has
`BinningModes`, `CanSubSample`, `XSize/YSize`, current `BinX/BinY`, `IsSubSampleEnabled` and `SubSampleX/Y/Width/
Height`. The stock `TakeSubframeExposure` takes an explicit rectangle only on 3.3 (`SubframeType.DIMENSIONS`,
expression-backed); 3.2's takes a centred percentage. So the block needs an exposure step of its own.

Plan, in order:

1. **Protocol** (`ObsServices.Core/Protocol`): `Version = 9`; `Roi { X, Y, Width, Height }` with `Text()`
   (`x,y,width,height`), `Check(sensor?)` and `MinSide = 16`; `Exposure.Roi`; `Binning` stays `int?`; drop nothing.
   `Channels.CameraBinning = "binning"`, `CameraRoi = "roi"`, `RoiFull = "full"`, `RoiFree = "free"`,
   `BinningMode(n) => $"{n}x{n}"`, `BinningOf(text)` (square only, 1–16). Tests: round trip, absent stays absent,
   `BinningOf("2×2") == 2`, `Check` against a sensor.
2. **Camera device** (`Devices.cs`): `CameraReading` gains `BinX, BinY, Roi?` (what the camera is set to now);
   `ICameraDevice` gains `CameraCapabilities Capabilities { get; }` = `(IReadOnlyList<(int X, int Y)> BinningModes,
   bool CanSubSample, int SensorWidth, int SensorHeight)`, empty while disconnected. `ExposureRequest` gains
   `int? Binning, Roi? Roi` (and `int? Gain, int? Offset` so agent mode honours v8 knobs it already parses).
3. **Agent** (`ObservatoryAgent`): `DeclaredEntities` declares the bound camera component (not only the fallback
   device) with `binning` values from the capabilities (`1x1`, `2x2`, …, non-square as `2x1` which the service
   skips) and `roi` values `full` + `free` when `CanSubSample`, else `full`; both always together. Since modes are
   known only once the camera connects, keep the last declared snapshot and **re-declare from `StateAsync` when it
   changes** (also fixes the wheel's filter list arriving after connect). Telemetry: `binning` = `{BinX}x{BinY}`,
   `roi` = `full` or the rectangle. `PlannedExposure` gains `Roi`; `PlanTask` copies it; agent mode passes
   binning/roi/gain/offset into `ExposureRequest`. An asked mode the camera lacks, or a part with `CanSubSample`
   false, is reported as an event and the frame taken as the camera stands (the service already refuses such
   requests at the door, so this is belt and braces, never a silent substitution: the frame will be refused by
   attribution if binning differs, which is correct).
4. **N.I.N.A. camera** (`NinaCamera`): `Capabilities` from `camera.GetInfo()`; `Read()` fills BinX/BinY/Roi;
   `ExposeAsync` builds the `CaptureSequence` with `Binning = asked ?? current (BinX,BinY)`, `Gain/Offset` (−1 when
   unasked), `EnableSubSample + SubSambleRectangle` when a part is asked. FakeCamera in the core tests gets the same
   (modes 1,2; sub-sample on; records what each exposure asked) and the integration test runs a task at 2×2 with a
   part and checks the frame's XBINNING and size on the service.
5. **Sequencer block**: a plugin-owned step `TaskExposure : SequenceItem, IExposureItem, IValidatable` (category
   Telescope Control, hidden from the sidebar or harmless if shown) replaces the factory `TakeExposure` in the
   Observation slot. It mirrors `TakeExposure.Execute` (capture, image history, `ToImageData`, `PrepareImage`,
   target name/coordinates/position angle from the nearest `IDeepSkyObjectContainer`, sequence title, `Enqueue`)
   and adds `Binning` (asked, else the camera's current), `Gain/Offset`, `Roi?` → `EnableSubSample` +
   `SubSambleRectangle`. `RunExposuresAsync` sets `te.Roi = slot.Roi` and `te.Binning = slot.Binning` (null = as the
   camera stands, so a 2×2 task does not leak into the next). Its DataTemplate shows time, filter, binning, part and
   progress like the stock one. Old files holding a `TakeExposure` in Observation are rebuilt anyway (never trusted
   from a file). Parameters: `binning` and `roi` join `TaskPlan.ParametersOf` under fixed names so If task parameter
   can branch on them (`roi` as `x,y,width,height`, absent when whole).
6. **Status and docs**: block header says `2×2` / `800×600 at 100,50` while exposing; README "What a request can
   ask for" and GUIDE §5 rows for `binning` and `roi`; the camera's modes and `free` show in the service's
   instrument view once declared. Memory/PLAN notes updated.

Checks before shipping: the nina-3.2 branch builds (`CaptureSequence.EnableSubSample`, `CameraInfo.CanSubSample`
and `BinningModes` have been in N.I.N.A. since 1.x, but confirm on the merge); a camera whose driver reports
`CanSubSample` but fails on a part (N.I.N.A. logs "Invalid subsample dimensions" and reads the whole frame): the
plugin should then event "camera read out the whole frame" rather than claim the part. Not planned: readout_mode
(no protocol field), frames announcing their region (no protocol field), non-square modes.

Done 2026-12-03 as planned, with these differences: the capability check lives in `ObservatoryAgent.CheckCameraAsksAsync`
and is shared by the agent loop and the block; the declaration is re-sent from `StateAsync` whenever it changes
(`DeclareIfChangedAsync`), which also fixes the wheel's filter list arriving after connect; the block's step is
`TaskExposure` ("Take task exposure", exported, so it can also be used by hand with a `Part` text field); the fake
camera reads out the part binned, and the integration test `ABinnedPartOfTheSensorIsDeclaredAskedAndFilled` runs on
the `edgehd_imaging` assembly (the observatory assembly's train ends on no camera, so the instrument there carries no
modes). `IImageFileSettings.IsFilePathValid` is not in the 3.3 package the plugin builds against, so the step checks
the folder exists. Not done: readout mode (no protocol field), frames announcing their region, non-square modes.

## Enclosures (protocol v10, 2026-12-03)

Until now a roof was a component with a joint whose name began `roof`, found by that prefix; domes said
`shutter_state` and bound to nothing; the open position was a number in the plugin's settings and published as the
joint. Protocol v10 makes an enclosure one thing: the manifest's `enclosures` list names each with the joints that
open it (`opening: [{joint, closed, open}]`) and, for a dome, the property that is its bearing. Done here:

- `Manifest.Enclosures` / `EnclosureInfo` / `OpeningInfo`; `SiteBinding` binds the first enclosure by role
  (`RoofEntity`, `RoofAzimuthProperty`), falling back to the `roof…` joint search for an older server. `RoofJoints`
  is gone.
- `IRoofDevice.Read()` returns a `RoofReading` (activity incl. `Error`, azimuth, slewing, following, at park, at
  home, and what the driver can set) and gained `SlewToAzimuthAsync` and `SetFollowingAsync`. `NinaRoof` fills it
  from `DomeInfo` and `IDomeMediator`; `FakeRoof` can be a dome (`AzimuthDeg`), fault, and refuse abilities.
- The agent reports `state` (a fault or unknown shutter is `error`, not `closed`) and, for a dome, the bearing and
  the four flags; never the joints. It declares `state`, the bearing and `following` writable only where the driver
  can. Sets: `state` open/closed, the bearing (stops following first), `following`.
- `RoofOpenJointValue` removed from options, settings and the options page. `Channels.RoofError/RoofStates/
  Enclosure*` added; version 10.
- Tests: binding by role and by fallback, a dome's declaration/telemetry/sets through `OnSetAsync`, the integration
  test sets the shed's `state` and sees the service pose its `roof` joint at the manifest's open value. 78 pass.
- Not done: N.I.N.A.'s dome mediator offers park and find home; nothing in the protocol asks for them yet. The
  dropout shutter has no driver counterpart and is the service's to pose.
- Follow-up (same day): the agent used to open the roof before every task. The user: a closed dome is often
  deliberate (testing). Now `ObservatoryAgentOptions.OpenEnclosureForTasks` (plugin setting *Open the dome for
  tasks*, default off); off, the task runs under the closed enclosure and says so once as a warn event.

## Command records and the camera's cooler (2026-12-04; protocol stays 10)

Two things from the service (`8527749` commands have a record and a status; `9193b43` the cooler is set from the
service). Proposed, agreed and done the same day.

**Commands.** The service now keeps a `CommandRequest` per command and times it out when nothing is heard in 10 s
(`SET_ACK_TIMEOUT`) or it is accepted and not done in 180 s. The plugin used to wait for the whole park or roof move
and then send a bare `ok`, so anything slower than 10 s read `timeout` although it was carried out.

- `SiteAgent.OnCommandAsync` returns a `CommandReply`: `Done(message)` or `Accepted(message, until)`, as Python's
  `Accepted(message, until)`. `HandleCommandAsync` sends acks with a status (`accepted`, `done`, `rejected`,
  `unsupported`, `superseded` for a `CommandSupersededException`) and publishes the state ahead of every `done`
  (`PublishStateNowAsync`; also ahead of a set's `done`, `SetEndAsync`).
- `ObservatoryAgent`: `stop` done at once; `park`, `unpark`, `open_roof`, `close_roof`, `safe` through `Take`, done
  when the device reads so (`UntilAsync`, 15 s for a driver's state to catch up, else rejected with what it reports).
  Open commands are kept; `Supersede` cancels those a later one contradicts, with the virtual agent's table (stop
  cuts park and safe; open cuts close and safe; close cuts open; safe cuts all; park and unpark cut each other).
- Sets that move something go through `SettleAsync`: done when the move ends within `SetGrace` (2 s), else accepted
  and the move's own answer when it ends. Filter, focus, enclosure state and bearing, mode parked/tracking.
- Chosen: `safe` with close-on-safe off is `done` with "parked; the enclosure is left as it is", not a refusal.
- Not fixable here: the service's 180 s limit on accepted-and-not-done.

**Cooler.** `Channels.CameraCooler` (`off`/`on`/`warming`), `CameraCoolerSetpointC`, `CameraCoolerPowerPct`;
`CoolerReading` on `CameraReading`, `CameraCapabilities.CanSetCooler`, `ICameraDevice.SetCoolerSetpointAsync` and
`SetCoolerAsync`. The agent declares `cooler` and the setpoint writable or not as the driver can, reports the three,
and takes the sets in `SetCameraAsync` beside any task (sets never went through the task path). It also declares
`exposure_s` not writable: the library lets a one-off exposure be set and this agent has none.

- `NinaCamera`: the mediator has `CoolCamera`/`WarmCamera` and no plain switch, so on, off and the setpoint are
  written to the driver (`GetDevice()` as `ICamera`). Chosen: `on` is straight on, no ramp (N.I.N.A.'s ramp steps
  the reported setpoint). `warming` is `WarmCamera` over the profile's `WarmingDuration` (`DefaultWarming`, 10 min,
  when it is 0), answered `done` at once with `warming` observed since it outlasts the service's 180 s; the setpoint
  held before is reported while it runs and written back when it ends.
- Limits: a warm-up started in N.I.N.A.'s panel is invisible (`TempChangeRunning` is on the view model); a camera
  with a cooler switch and no settable temperature reports no cooler.
- Tests: `ACoolerIsReportedDeclaredAndSet`, `ASlowSetIsAcceptedRatherThanWaitedOn`,
  `CommandsAreDoneWhenCarriedOutAndCutShortByALaterOne`; against the server `ACoolerIsSetBesideARunningTask` (not
  busy during a 600 s exposure, out-of-range setpoint refused at the door) and command records in
  `AgentJoinsSiteRunsTasksAndAnswersCommands` (done, unsupported, superseded, safe). 82 pass. Plugin side:
  `NinaCameraTests` (`CoolerState`), which runs on Windows only.


## Hardware on the service: endpoints, bindings, power switches (protocol v11 and v12, 2026-12-05)

The service now owns which part is which device. Decided with the user:

1. **The plugin's own mapping is dropped**, with no fallback for an older server: the *Instrument* and *Sequencer*
   settings, "first instrument" and "first enclosure" are gone. A part is driven only when the manifest binds it to
   one of this agent's endpoints.
2. **`cycle` is allowed on a critical outlet**; only `off` is refused, as the protocol requires. Access and
   permissions are the site's concern.
3. **No web-power-switch driver in the plugin.** Power goes through N.I.N.A.'s switch hub only.

- Protocol: `ProtocolJson.Version = 12`; `Endpoint`, `Identity`, `BindingInfo`, `PowerInfo`, `OutletInfo`,
  `Manifest.Bindings`/`Power`, `Welcome.Agent`, `Up` `endpoints`, `Down` `identify`; capability `endpoints`.
- `SiteBinding.FromManifest(manifest, agent, keysByRole)`: the parts bound to this agent's endpoints, nothing else.
- `SiteAgent`: endpoints sent raw right after hello, ahead of the backlog (state keyed by an endpoint cannot be
  placed before the service has the list); `IsMine` leaves a task for another agent unanswered.
- `ObservatoryAgent`: one endpoint per device, key `{role}:{device id}`; state under endpoint keys; declarations for
  bound parts only; commands `unsupported` when nothing of that kind is bound; `SiteNamedWheel` translates between
  the site's slot names and the driver's; identify (wheel a slot on and back, focuser 50 steps and back);
  `SetPowerAsync` (on/off settle, critical off rejected, cycle accepted then done; `CycleOff` 5 s). Outlets are
  declared with `on`, `off`, `cycle`: the service checks a set against the declared values.
- Plugin: `NinaEndpoint` (driver identity; network identity for Alpaca; absent when chosen and not connected),
  `NinaSwitch` (on/off writable switches of the hub), every `Nina*` device exposes `Endpoint`; options show a
  read-only **Hardware** line.
- Tests: `HardwareTests` against the server (`ThePartsOfASiteAreBoundToWhatTheAgentReaches`: undriven and
  `unbound` before binding, site slot names in state, task and set, identify, outlet off and cycle, a changed
  driver reads `missing`; `TwoAgentsServeOneSite`: sets and tasks to the right agent, commands to both), unit tests
  in `ObservatoryAgentTests`, `ProtocolTests`; plugin side `NinaEndpointTests` (Windows only).
- Later: endpoints for rotator, weather, safety and guider (the service cannot bind the last three yet).
- Untested on real hardware: N.I.N.A.'s device ids across driver kinds, the switch hub's ordering of writable
  switches, and identify on a real wheel and focuser.

## A task's last frame carried the next task's target (2026-12-06)

In sequence mode `TaskExposure` processed a frame in the background after its step returned and read the target
(name, coordinates, position angle) only then. Run next observation holds one `InputTarget` and points it at each
task in turn, so the last frame of a task could be stamped with the next task's target; the file name and the spool
copy's name followed. Separately, `SlotRegistry.Resolve` takes a mark made up to 2 s after the exposure's start, so
with exposures under about 2 s on an unchanged target the next task's first mark could claim that frame's slot.

- `TaskExposure.SubjectOf` copies the target and the slot by value when the exposure starts; `Stamp` writes them
  into the metadata, the slot as `OBSTASK`/`OBSFRAME`/`OBSTRY`, so the frame hook reads the slot from the frame and
  does not consult the registry for it. Run next observation sets `TaskExposure.Slot` per exposure.
- The registry mark stays for frames other instructions take during a task, and for program-run tasks.
- Tests: `TaskExposureTests` (Windows only). Not reproduced on a rig; found by reading the code.

## Protocol v13: sent again until answered (2026-12-10)

telescope_control's `section-7` (not merged at the time; worktree `../telescope_control-s7`) is at protocol v13, and
the service keeps no path for older agents: every site gets this plugin with the switch.

- **Acks**: `Ack.Ok` is gone and `Status` is required (`SetStatus` gained `unknown`, `expired`, `stale`; `Seen` for
  `stale`). `ProtocolJson.Version = 13`.
- **Commands** carry `Envelope` (`Command.Env`: lane, seq, good_for_ms, age_ms, session, class, safer, earlier).
  `Agent/Journal.cs` ports `observatory/journal.py` rule for rule (same file format): `Take` before anything is
  carried out (written first), `Done` with every last word (`SiteAgent.AnswerAsync`), `Release` when the agent stops
  mid-command. A command's work now runs on the agent's own token, not the session's, so the link dropping does not
  cut it short; its answer waits in the journal for the next copy.
- **Tasks**: every copy of `task_assign` is answered with where the task stands (`accepted` queued, `running`, or
  how it ended); a new one is written begun (`TakeTask`). `task_cancel` is answered with how the task ended; one never
  had is `cancelled` and written, so a later hand-over is not run. How a task ended replaces the in-memory finished
  table. The answer and a task's end are one step under the agent's lock (`EndTask`), so a copy is never answered
  `running` after the task's end. An agent stopping (`StopAsync`, `CancelAllAsync`) leaves tasks begun.
- **Plugin**: the journal is `%LOCALAPPDATA%\NINA\ObsServices\journal\<site>-<sha256(url)[..8]>.jsonl`
  (`Plugin.JournalPath`), one per service and site since sessions and lanes mean nothing elsewhere.
- **Frames**: the service releases a frame once both remote stores hold it (hours). `FrameSpool.Trim` (eviction of
  uploaded frames over the cap) is gone; the cap is a warning (`OverCap`). A grant for an uploaded frame still held
  sends it again (`MarkWantedAgain`); a grant that crossed the upload costs one HEAD.
- **Colour frames**: the service's pixel-hash vectors now include `NAXIS3 = 3` (every plane hashed in file order);
  `Fits.Parse` takes it (`Planes`, `FirstPlane` for stats and preview). The plugin itself only writes 2-D frames.
- Tests: `JournalTests` (the Python journal's cases, agent-level repeats, task copies, cancels, restart from disk),
  `ResendTests` against the section-7 server (first copy of a command, a set, a hand-over and a cancel dropped:
  each sent again and carried out once), `ProtocolTests.ACommandCarriesAnEnvelopeV13`. 108 pass against section-7.
- **Telemetry's record** (done the same day, below).

### The switch (2026-12-11): section-7 at 9120034, protocol 13

Fixes from the review of the above, and from the service's overnight burn-in of its Python agent:

- **A journal that cannot be written** (a full disk) no longer refuses everything: what is safe to repeat, and what is
  `safer` (stop, park, close), is carried out all the same; only a command not safe to repeat is refused (`rejected`,
  and a copy is told the same). The journal never throws for a write; it tells `Journal.Failed` (logged once a minute).
- **The frame spool's floor**: `FrameSpool.MinFreeBytes` (2 GB). A frame that would take the spool's disk under it is
  not spooled and so not shared (`SpoolFullException`), said in the log for each frame, to the service once in ten
  minutes, and in the options page (*DISK NEARLY FULL*). A frame leaves the site only once both raw stores hold it, and
  they are new.
- **Stopping**: `StopAsync` says the running and queued tasks `cancelled` ("agent stopped"), as the Python agent does,
  and the service ends them there; README and GUIDE no longer say a task carries on after a restart (only one whose
  cancel never reached the service, and that it hands over again).
- **Uploads**, checked against the Python agent's fixes (34e53f5): already bounded for the whole site
  (`UploadConcurrency`), streamed from disk a chunk at a time, a 401 retried with the newest grant's token (the lane's
  grant is updated in place), and an upload that ends after its frame's release writes nothing back (`MarkUploaded`
  touches only what the spool still holds, under the lock `Release` takes).
- **Telemetry sealed from columns** (as 1b1f681 did for the Python agent): an hour is handed over as its channels' own
  series (`ChannelColumns`), never a row a sample, and written a column at a time. A 720,000-sample hour (20 channels at
  10 Hz): 42 MB allocated where rows took 271 MB, the same file byte for byte
  (`TelemetryTests.ABusyHourIsSealedFromItsColumns`, `ABlockOfColumnsIsTheSameBytesAsItsRows`). Rows are still written
  as before.
- **One journal a file** for the life of N.I.N.A. (`Plugin.journals`, as `records`): an agent still finishing a command
  and the next share it.
- `ImageTests.ACoolerIsSetBesideARunningTask` aims at the meridian (it depended on where Vega was).
- 119 of 119 core tests pass against the switch build (`telescope-server-20261211d`, `/api/health` build 9120034).

Left for soon after: no fsync while holding the agent's `gate`; the `earlier` rule only when the journal was wiped or
failed to load (with the Python agent); answering hand-overs for instruments the plugin does not drive (re-sent every
2 s); a corrupt journal set aside, starting `lost: true`.

### Protocol 14 (2026-12-11): agents that reach any node

section-7 at d857dcd; section A of the service's `docs/concepts/no-primary.md`, following its Python agent (`_run_loop`,
`_round`, `_attempt`, `_session`, `accepted_address`).

- **Wire**: `ProtocolJson.Version` 14; `welcome.node` (null from a service before v14) and `welcome.nodes`; `beat`;
  `go_to {nodes}`. `hello` was already the first message.
- **Addresses** (`Protocol/NodeAddress.cs`): `Origin` (an origin or nothing), `Accepted` (at or under a configured host,
  never http for https, nothing under an IP), `Parse` (the setting: one address or several). `SiteAgent.Addresses`,
  `Nodes`, `Node`, `NodesFile` (written beside and moved into place); `BaseUrl` is where the agent is.
- **Rounds** (`SiteAgent.RunLoopAsync`, `Round`, `AttemptAsync`, `SessionAsync`): the first starts where the agent is, a
  later one after it; go_to addresses first; served-then-lost goes on at once; only a round that wholly failed waits
  (1 s doubling to 60 s, jittered; a refused token at every address waits the longest). More than `GoToMost` (4) go_tos
  in a row with no welcome waits as a failed round does, as the Python agent does.
- **Silence** (`SilenceTimeout` 4 s, `ConnectTimeout` 5 s): frames are read by their own loop (`ReadAsync`) into an
  inbox the session handles in order, arrival noted before handling; a watchdog aborts the socket. Held to before the
  welcome always, after it only once the service is seen to beat (its welcome names a node, or a beat came), so the
  plugin also stays connected to a v13 service, which sends no beat (it accepts a v14 hello and notes the difference).
- **After the welcome only**: endpoints, then the outbox (backlog included); the grant scope opens. A grant's uploads
  stop with their connection (`DropGrants`: a token per connection, `inFlight` remembers which), grants not begun are
  let go, and one still stopping is taken up under the next connection's grant once it has.
- **HTTP follows the node**: `TelemetryRecord.Moved` and `LogShipper.Moved`; requests are given up after 20 s with no
  progress (`Protocol/Stall.cs`), not after a total. **Segments are kept until their hour's block** (`held`) and, after
  a move, asked about by `HEAD` and `PUT` where missing.
- **Plugin**: the Service URL may list several addresses; the journal, record and nodes file are named by the first, so
  adding addresses keeps them. The status line names the node.
- Tests: `NodesTests` (the rules; three servers on one sqlite store, a standby sending the agent on, the serving node
  frozen with SIGSTOP and the agent on the next 4.5 s later, a park through it, staying put when the first thaws, a new
  agent going by the kept list; a slow manifest handler not taken for silence), `TelemetryTests` (segments kept; offered
  again after a move; a stalled request given up and sent where the agent is).

## Telemetry's record: hourly blocks and five-minute segments (2026-12-10)

The service keeps telemetry for ever and **the site computer is the record's only writer**: once the service reads
history from blocks (`TELESCOPE_SERIES_STORE=blocks`), a site whose agent writes none has no history of its channels.
`ObsServices.Core/Telemetry` ports `observatory/telemetry.py` (the reference; the format is the Rust crate
`telescope-telemetry`, format "1").

- **`TelemetryRecord`**: every value the agent reports goes into an hour journal on disk
  (`hours/<from_us>.ndjson`, the Python journal's lines, flushed every beat), so a process that dies loses nothing
  written and the hour is sealed from it at the next start. Each hour is a **block**, and every five minutes a
  **segment** of the hour so far; each opens with every channel's value carried in, but only one measured since
  recording last began (nothing is carried across a gap; the stretches really recorded are `telemetry.covers`). A beat
  a minute late is a gap (the host slept). Sent by content, `PUT /agent/{site}/telemetry/{blocks|segments}/{sha256}`
  with the agent token; **a block is kept until the service says `stored`** (asked by `HEAD`, further apart each
  time), a segment until `received`; a 422 is said and put aside in `refused/`, never sent again; anything else is
  tried again further apart for as long as it takes.
- **`TelemetrySpool`**: 512 MiB at most and 256 MiB of the disk left to the frames. When a block does not fit,
  segments go first, then blocks the service holds, then refused ones, then the oldest blocks not sent, each said as a
  gap in the record.
- **`BlockFormat`**: the Parquet file, written by our own few hundred lines for the one fixed schema (one row group,
  one data page a column, `t_us` DELTA_BINARY_PACKED, zstd 9, no statistics; the same block is always the same
  bytes). The one dependency is **ZstdSharp.Port 0.8.8** (managed zstd, MIT, pinned exactly; the service reads no
  other codec), shipped as `ZstdSharp.dll` in the package (`build/Plugin.targets`).
- **The agent** (`SiteAgent.Record`): every state the publish loop and `PublishAsync` send is recorded at its moment,
  link or no link, under the part a bound endpoint is (as the service records it); **what is said of a task is not**
  (`StateMsg.OfTask`: the service records it as its instrument's slot). `RecordSample` records beside the state, never
  over the socket. `RunAsync` starts the record and closes it (the hour so far as a segment, 5 s to send it). What a
  person must hear (a block lost, a file refused) is a log line and a site event.
- **Plugin**: `%LOCALAPPDATA%\NINA\ObsServices\telemetry\<site>-<sha256(url)[..8]>\` (`Plugin.TelemetryDirectory`),
  **one record a directory for the life of N.I.N.A.**: an agent still closing and the next one share it (starts are
  counted, only the last close ends the run), where two would write one hour's journal at once.
- Tests: `TelemetryTests` (the Python tests' cases: an hour, segments, carried values, a stop as a gap, a crash sealed
  the same way twice, what is not a sample, kept until stored, sent again when the service lost it, retries and a
  refusal, a full spool, the room frames need, the agent's recording), two of them against the section-7 server (an
  hour's segments and block taken and stored, a segment of no rows, another site's block refused; with
  `TELESCOPE_SERIES_STORE=blocks` every sample comes back through the series route, numbers, bools and text). A
  C#-written block was read by pyarrow with the schema and rows the Python test asks of its own. All 16 pass
  against section-7.
- Not yet: the record's state on the options page (blocks waiting, last stored, gaps); a setting for its directory or
  limits; the record of a host that changes the agent token while a block is on its way (the next try takes the new
  token).

## Satellites, geostationary first (2026-12-14)

The aim is imaging satellites in orbit, with closed-loop tracking later. The first step is geostationary targets,
done properly rather than as an alt/az special case. Phases as proposed:
1. Re-point between exposures on any mount whose tracking can be stopped (this round).
2. Custom rates.
3. Mounts that take element lines.
4. Closed loop.

The owner's decisions:
- **A**: declare `target:tle` and propagate with the plugin's own SGP4.
- **B**: a satellite is just another target, followed in sequence mode too.
- **C**: no new setting. The re-point threshold is the existing *Same target within* (1′). Smear is never refused,
  only reported.

- **SGP4** (`Sky/Sgp4.cs`, `Sky/Tle.cs`): a port of the `sgp4` crate 2.4.0 (MIT, notice in the file), covering
  near-earth, deep-space, resonance and the AFSPC mode.
  - Verified against the crate's `test_cases.toml` (`tests/.../Fixtures/sgp4`, its MIT licence beside it): 33 cases
    within 1e-5 km and 2e-9 km/s, with error states matched by kind and time.
  - Case 23333 (e = 0.97) is 4e-6 km off. Every other case is within about 5e-9.
- **Frames** (`Sky/Frames.cs`):
  - ΔT (Espenak–Meeus) and the IAU mean obliquity;
  - the 63-term nutation (Meeus 22.A), the equation of the equinoxes and GAST;
  - the J2000 ↔ of-date rotation (IAU 1976 precession, then nutation).
- **The place** (`Sky/SkyPath.cs`, `SatellitePath`):
  - TEME, the observer turned by GMST, topocentric;
  - right ascension of date = TEME's plus the equation of the equinoxes;
  - J2000 by the rotation; alt/az; sunlit by a low-precision Sun and a cylinder shadow.
  - Against the service's ephemeris tables (v14 test server, 600 points each for a geostationary and a low orbit),
    computed the service's way: within 0.001″.
- **The follower** (`Agent/Follower.cs`): picks the drive with the least drift and readies each frame (mid-exposure
  prediction, re-point within tolerance, aim ahead by the learned settle and slew rate, at most four tries). It also
  finds when a target rises. `FollowedFrame.Cards` holds the frame's cards.
- **The mount interface** (`Devices.cs`): `MountDrive` and `MountDrives`, plus defaults on `IMountDevice`:
  `Location`, `Drives`, `SetDriveAsync`, `SlewOfDateAsync`. `ExposureRequest.Cards`.
- **The agent**:
  - declares `target:tle`;
  - `AcceptTask` refuses a satellite it cannot place, saying why: no location, no lines, lines that do not read, or
    a decayed orbit;
  - `BeginFollowingAsync` (waits for the rise, keeps the follower for the same NORAD), `ReadyFrameAsync` (events,
    the setting check), `EndFollowing`;
  - `TaskPlan.Path` for sequence mode; the reticle follows `FollowedPath`.
- **Plugin**:
  - `NinaMount`:
    - `Location` from the profile;
    - `Drives` from `TrackingModes`, with Stopped only when `CanSetTrackingEnabled`;
    - `SetDriveAsync` through `SetTrackingMode`/`SetTrackingEnabled`;
    - `SlewOfDateAsync` as JNOW `Coordinates`;
    - sidereal put back after a non-sidereal rate.
    - A J2000 mount's reading of date is now N.I.N.A.'s JNOW of it, the same frame its slews of date are given in.
      It used to be the J2000 value, about 0.36° off now.
  - `NinaCamera.AddCards`; `TaskExposure.Followed`.
  - `RunNextObservation`: no Acquire, no triggers and no dither override for a followed task; same target by NORAD.
- **Tests**:
  - `Sgp4Tests`;
  - `SatellitePathTests` (a geostationary hangs, J2000 ↔ date, a low orbit crosses);
  - `FollowerTests` (a simulated mount on the test's clock: stopped for geostationary, re-points for 5° inclined,
    sidereal for a star, a mount that cannot stop, learning the costs, rising);
  - `SatelliteServiceTests`: the service's places; a geostationary task end to end in agent mode (stopped, on it,
    frames with the place and cards, the header at the service); one that never rises fails with the reason.
  - `NinaMountTests` gained JNOW readings and drives (Windows only).
  - A side fix: `FrameSpoolTests` used a 1 TiB floor, and this disk has more free than that.

First things to run on Windows:
1. N.I.N.A.'s simulator mount with a real geostationary satellite's lines. Check that `Drives` lists Stopped, that it
   stops after the slew, and that the frame cards look right.
2. A real mount, geostationary, in agent mode, then from the sequencer. Check whether `AIMOFF` matches where the
   satellite lands in the frame.
3. A J2000-system mount: whether the round trip through N.I.N.A.'s conversion lands on the satellite.

N.I.N.A. bug, noted and harmless here: in `TelescopeSlewCoordinates.cs:19`, `EquatorialSlewCoordinates` converts to
`EquatorialSystem` before the property is set, so every slew is converted to JNOW first. `AscomTelescope` converts again
to the mount's own system, so nothing is lost.

Known gaps:
- **Re-pointing.** It is learned only from slews the follower makes. The lead from "ready" to the shutter opening is
  a guessed 1 s.
- **Long exposures.** These smear by the drive's residual. Rates (phase 2) remove it.
- **The reticle in sequence mode** follows only while the plugin's own steps run.

For the service's owner (section-7; not changed here):
1. `tle_place` takes TEME's right ascension for the true one. The comment says about 1″, but it is the equation of
   the equinoxes: up to about 16″, and 8.9″ now. Confirmed against the service in `ThePluginPlacesASatelliteWhereTheServiceDoes`.
2. The `astro` crate's mean obliquity uses T/100 with coefficients meant for T, about 12″ off. Negligible for
   satellites; the Sun's and Moon's places may be several arcseconds off.
3. A satellite task with `earliest` and `latest` set is assigned even when the satellite never clears its minimum
   altitude in the window (a geostationary one over the far side was handed over; the agent failed it).
4. Whether being sunlit counts in scheduling (it is computed but not used); the 48 h window for geostationary
   satellites.
5. `requests.rs:396` places bodies at elevation 0: confirm that is never used for pointing.

## What a mount can do, said to the service (2026-12-15)

Proposed here, built on the service by the agent that manages it (telescope_control `61dff66`, protocol still v14:
these are properties, not messages); the plugin's side done here.

- **The contract** (`telescope_protocol::mount`, `observatory.channels.MOUNT_*`; `Channels.Mount*` here), on the mount's
  entity, which is its instrument's:
  - declared as values: `drives` (sidereal, lunar, solar, king, stopped, rates) and `follow` (repoint, rates, native);
  - reported: `follow_max_rate_deg_s` (on the sky, in alt/az, as the service measures a pass), `slew_rate_deg_s`,
    `settle_s`;
  - what is not said is not known. Nothing is refused on these: a pass faster than the limit is queued with a
    warning ("will trail"). Repoint alone with no rate reported is taken as 0.
  - `target:tle` in `hello` is still the gate for being handed a satellite. A repeated `hello` widens a session;
    narrowing one is untested at the service.
- **The agent** (`ObservatoryAgent`):
  - `FollowWays()`: `repoint` while the mount is connected, can stop, and has a location. Nothing more until
    phase 2 (rates).
  - `MoreCapabilities()` adds `target:tle` while it can follow. `SiteAgent.CapabilitiesNow()` is what a hello says
    and what `AcceptTask` checks. `HelloAgainIfGrown()` sends the whole list again within a session when it grew (the
    declaration follows it); one that only shrank waits for the next session.
  - The mount's declaration: `drives` (`DriveWords`, `rates` when `IMountDevice.CanSetRates`) and `follow`, once
    connected; `mode` without `stopped` for a mount that cannot stop.
  - State: `follow_max_rate_deg_s` 0 while the only way is repoint; slew and settle once measured (`SlewCosts`, one
    per mount driver, shared by its followers: `MeasuredSlewDegPerSec`, `MeasuredSettleSeconds`).
  - A satellite is refused when the mount cannot stop, or is not connected.
- **Plugin**: `NinaMount.CanSetRates` (both `CanSetRightAscensionRate` and `CanSetDeclinationRate`); the driver's
  own flags logged once a connection (tracking modes, turning tracking off, both rates, axis rates, park, home, pulse
  guiding, pier side, actions). N.I.N.A.'s panel hides Custom for every mount (`TelescopeVM.cs:523`).
- **Tests**: `AMountSaysWhatItCanDoAndIsHandedSatellitesOnceItCanFollowOne` against the `61dff66` server:
  - the satellite held back while the mount is not connected, and handed over by the repeated hello once it is;
  - the declaration and the reported limit;
  - the service's warning for a low pass;
  - the modes said again for a mount that cannot stop.
  
  Also `FollowerTests` (costs carried to the next target; guesses not measurements) and `PluginTests` (`CanSetRates`,
  Windows).
- **For the service** (found while testing):
  - The `/entities` view, and the check on `set` requests, merge every declaration into the session's hello entities
    (`merge_hello_entities`, `narrow`). That merge never drops a property, nor empties values. So a mount that stops
    declaring `follow` mid-session still shows it there until the next hello. `site.declared`, which the trail
    warning reads, is right.
  - A reported value cannot be withdrawn: `follow_max_rate_deg_s` stays at its last value when the mount stops being
    able to follow.
- Not yet: `rates` as a way to follow (phase 2: `SetCustomTrackingRate`, a real limit); the current drive as a value
  of `drives`; `native`.

## OTA_pilot: putting the telescope where it is wanted (planned 2026-12-15; the journal done)

**One problem, not several features.** Satellite acquisition, centring, the follower, solving frames taken at the end
of a slew or of trailed stars, and mount modelling are all one question: where to send the mount so that the target
lands where it is wanted, and how to know it did. OTA_pilot is the module that owns that question
(`ObsServices.Core.Pilot`). It is platform-neutral and tested on Linux. It reaches the mount, the camera and a solver
through narrow host interfaces (as `IMountDevice` does now). Its real-time loops run in the plugin, next to the
hardware. Learning from the record may run anywhere, the service included.

**Why now.** In testing, satellite slews landed about 14′ off, consistently: the target sat in a corner of the frame
or off it. Centring by plate solve is skipped for satellites (the target moves), so their pointing rests on the
mount's own model alone. Two explanations fit and the record will tell them apart:
- the mount's raw pointing error, which N.I.N.A.'s centring hides on ordinary targets;
- a clock or longitude mismatch between APCC and N.I.N.A.: 14′ is 56 s of time or 0.23° of longitude. A geostationary
  satellite sits at a fixed hour angle and takes the whole of such an error.

### Four layers

1. **Measurement: where the OTA really points.** Each of these says "the true pointing at time t":
   - an ordinary solve;
   - a solve of trailed stars (all stars share one motion; collapse each trail to a point);
   - a solve of a frame exposed through the end of a slew (each star a trail with a bright head where it came to rest);
   - finding the satellite itself in its frame, which corrects the elements' error as well as the mount's.
2. **The journal.** Every slew and every measurement, with its context. Done; see below.
3. **The model.** It predicts where a command will really land, and how sure it is. It is learned from the journal.
4. **Control.**
   - Acquire: aim by the model, measure, correct, until within tolerance.
   - Follow: the follower moves in here.
   - Closed loop: correct from each frame.

### The model: physics first, then learned on top

- **A classical pointing model** has the terms TPoint fits (about 6 to 20): axis zero points, collimation, the axes
  not square, polar misalignment, tube flexure. It fits from 20 to 50 solves and is sensible across the sky.
- **What it leaves** is learned: a Gaussian process while measurements are few (its uncertainty tells the pilot when
  to solve rather than trust its aim), a small neural network once the journal holds enough.
- **The odd cases depend on history, not only on where the mount points**:
  - backlash depends on the direction of approach;
  - a loose OTA shifts with the poses before;
  - flexure and focus move with temperature.

  So the inputs include the approach, the previous pose, the time since a flip and the temperature. What is truly
  random (an OTA that slips) no model predicts. It can learn how large it usually is, and a measurement catches it.
  The model is the first guess; fast measurement does the rest. That is why measurement is the layer that matters most.
- **The mount's own model.** APCC's (APPM) already corrects. Ours learns what is left after it, and must notice when
  what it learned goes stale: APPM rebuilt, the OTA collimated or remounted (the residuals jump). The other way,
  turning the mount's model off and owning the whole of it, is a later choice.

### Solvers

- **N.I.N.A.'s solver, for ordinary solves.**
  - N.I.N.A. does not bundle ASTAP; ASTAP is its default solver, found at `%programfiles%\astap\astap.exe` or the path
    under Options › Plate Solving.
  - The plugin can take `IPlateSolverFactory` in its constructor. `GetPlateSolver(profile.ActiveProfile.PlateSolveSettings)`
    gives whichever solver the person set up, with their settings. Set `DisableNotifications`.
  - Each solve writes a FITS file and starts a process: fine for acquisition, too slow for a real-time loop.
- **ASTAP run directly**: from the profile's `ASTAPLocation`, when its own options are wanted (`-extract` writes the
  stars it found). It has a Linux build (`astap-cli`), so this could be tested here.
- **Trails**: ASTAP expects round stars and, as far as found, takes no star list. So trails are collapsed here first.
  Then either a synthetic point-star picture is solved by any solver, or the points are matched against a catalogue
  directly. The pointing is known to within a degree, so the match is small: milliseconds, in-process, no file. The
  catalogue: ASTAP's own database if its format proves practical to read, or a small one shipped with the plugin.
- **The service solves too** (telescope_control `solving.rs`: every light, by its workers, with its own solver). The
  solution is kept on the frame's record, `/api/sites/{site}/images/{hash}` → `solve`: centre, scale, rotation, WCS,
  matched stars, rms. A satellite's frame is solved there from its stars' trails, told where the mount said it
  pointed as the shutter opened and closed. The pointing error goes to the instrument as `pointing_error_arcmin`
  (`_ra_`, `_dec_`, east and north positive), but only for a frame solved soon after it was taken, and never for one
  solved from its trails. That is minutes after the fact, and only for frames that are shared; the pilot's own
  measurements are for acting on now.

### Order

1. **The journal** (done, below).
2. **The acquisition solve plus a learned offset**: satellites are its first user. Solve a frame on arrival, through
   N.I.N.A.'s solver; keep the offset by region of the sky and pier side; aim by it.
3. **Trails to points**: frames at the end of a slew, and of satellites.
4. **The physical model with a learned residual.**
5. **A neural network**, once the journal holds enough for it to beat step 4.

### The pointing journal (done 2026-12-15)

- **What** (`PointingJournal`, `OtaPilot`; `src/ObsServices.Core/Pilot/`): a JSON line for each slew and each frame,
  in a file a night. `pointing-2026-12-15.jsonl` holds the night that began on the evening of the 15th, local time,
  noon to noon. Appended as it happens, never rewritten; kinds and fields are only ever added, and a reader skips what
  it does not know.
- **Where**: `%LOCALAPPDATA%\NINA\ObsServices\pointing\` (`Plugin.PointingDirectory`). One for the machine, since it is
  the record of this mount and telescope whichever service or site they are connected to. Never sent anywhere.
  There is no cap: about a kilobyte a slew or frame, a megabyte or so a night.
- **Slews** (`"kind":"slew"`):
  - `by`: `task`, `goto` or `follow` (the agent's, through `OtaPilot.SlewAsync`), or `host`;
  - `task_id`, `target`;
  - `asked` and `asked_frame` (`j2000`, or `date` for a follower's);
  - `then_drive` (the follower's: `stopped`…);
  - `started_at`, `at` (settled or failed), `distance_deg`;
  - `before` and `after`: the whole mount reading (both places, alt/az, sidereal time, pier side, state);
  - `error` (`cancelled`, or the message) for a slew that did not get there. It is still kept, and still thrown.
- **The host's slews**: N.I.N.A.'s `ITelescopeMediator.Slewed`, for every slew that was not asked for through
  `NinaMount`: its centring, its sequencer, a person at its screen. Kept with `from` and `asked` (J2000) and `after`;
  N.I.N.A. says nothing until a slew has settled, so they have no `started_at` and no `before`. Kept whether or not
  the agent is connected.
- **Frames** (`"kind":"frame"`), through `ObservatoryAgent.AnnounceFrameAsync`:
  - `hash`, the service's name for the frame: its solve joins here;
  - `image_kind`, `exposure_s`, `task_id`, `frame_index`, `filter`;
  - `slew_id` and `since_slew_s`: the last slew that had settled when the shutter opened. Sixteen slews are
    remembered, since N.I.N.A. may save a frame after the next slew has begun;
  - `header`: the cards that bear on pointing (`PointingJournal.HeaderKeys`):
    - the mount's and target's places (`RA`/`DEC`, `OBJCTRA`/`OBJCTDEC`);
    - `PIERSIDE`, `CENTALT`/`CENTAZ`;
    - the optics, focus and temperatures (`FOCPOS`, `FOCTEMP`, `AMBTEMP`…);
    - the site;
    - a WCS when the host solved the frame;
    - a followed target's cards.

  Bias, dark and flat frames point nowhere and are passed over. A frame is kept whether or not the spool takes it.
  Only frames the agent announces are kept, so frames are not kept while sharing is off or the agent is not connected.
- **A journal that cannot write** says so once in N.I.N.A.'s log and the options page, and again only after it has
  written since. The slews and frames go on.
- **Tests**:
  - `PilotTests`: slews kept and read back as written, failed and cancelled ones, the host's, frames matched to the
    slew before their shutter opened, nights from noon to noon in any zone, a journal that cannot write, lines that
    are not entries.
  - `FollowerTests.AFollowersSlewsGoThroughThePilotAndAreKeptAsItsOwn`.
  - `ImageTests.FramesAreAnnouncedUploadedVerifiedAndReleased`: the task's slew and its two frames, end to end.
  - `PluginTests.SlewsNinaMakesOnItsOwnAreSaidAndOursAreNot` (Windows).
- **Not yet**:
  - N.I.N.A.'s syncs. They change what the mount says without a slew, and N.I.N.A. raises no event for them. They
    could be seen as a jump in the reading while tracking and not slewing.
  - Meridian flips as their own entries (the pier side in each reading shows them).
  - The plugin's own solves (step 2).
  - Joining the service's solves to the journal, which needs a reader that asks the service for `/images/{hash}`.
  - A setting to turn the journal off.

## Rates: custom tracking for the follower (2026-12-15)

The second way to follow (`follow: rates`), on a mount whose driver takes a right ascension and a declination rate.
Built and tested against simulated mounts; not yet run on a real one.

- **Through N.I.N.A.** (`NinaMount.SetRatesAsync`): `ITelescopeMediator.SetCustomTrackingRate(SiderealShiftTrackingRate.Create(raDegPerHour, decDegPerHour))`,
  which N.I.N.A.'s panel never offers. Read in N.I.N.A.'s source (`AscomTelescope.SetCustomTrackingRate`,
  `TelescopeVM.SetCustomTrackingRate`):
  - it takes degrees an hour of the coordinates (arcseconds a second; right ascension's is not narrowed by
    cos dec) and gives the driver ASCOM's units: `RightAscensionRate` in seconds of right ascension a sidereal second
    (÷ 15 × 1.0027379), `DeclinationRate` in arcseconds a second;
  - rates other than none put the driver at `driveSidereal` and turn tracking on first;
  - N.I.N.A.'s "disabled" rate, like its `SetTrackingMode(Sidereal)`, leaves the driver's rates as they were. Rates
    are cleared only by setting none (0, 0);
  - a driver without both rates makes it throw `NotSupportedException`.
- **Cleared before anything else**: a slew (either frame), a drive, tracking on or off, park and stop each clear
  rates set before. Drivers differ on whether a slew keeps them; none are kept, and the follower sets them again.
- **The core**: `IMountDevice.SetRatesAsync(raDegPerSec, decDegPerSec)`, rates of right ascension of date and of
  declination against the stars; `MountDrive.Rates`, never among `Drives`.
- **The follower** (`Follower.Choose`, `HoldAsync`, `Judge`, `ReleaseAsync`):
  - Rates are chosen when the best of the mount's own drives would smear the target by more than `RatesWorthArcsec`
    (1″) over the frame.
  - They are the target's mean motion from the shutter opening to its closing, set again before every frame (rates
    go stale as the target moves).
  - A re-point aims ahead by the rates, as it does by a drive's rate.
  - The frame's `SMEAR` under rates is the widest the target wanders against the mount over the frame (nine
    samples): only how its motion bends. `RATERA`/`RATEDEC` record the rates.
  - **Checked**: the follower dead-reckons where the rates would have taken the mount, across every time they were
    set again (frames are often shorter than it takes to judge one), and compares its reading with that 3 s or more
    on, or 1 s or more on when it is off and about to be pointed again (a re-point starts afresh, so it is judged
    first). It may be off by 30″, plus 2 s at the rates (a reading may be a polling interval old), plus 30% of the
    way they took it. More, and
    the rates are given up, with what it did said as a task warning: `asked RA +14.98″/s, Dec +1.48″/s, it moved
    RA -14.98″/s, Dec -1.48″/s over 33 s` is a sign taken the wrong way.
  - Rates the driver refused, or the mount did not keep to, set a limit (`SlewCosts.RatesLimitDegPerSec`, across the
    sky, per mount driver like the slew costs). Rates within 80% of it are not set again; the follower points again
    instead, in the best of the mount's own drives.
  - `ObservatoryAgent.EndFollowingAsync` (was `EndFollowing`) releases rates when a followed task ends, also from
    the sequencer's "Run next observation": the mount tracks the stars from where it stands rather than wandering off
    along the satellite's last motion.
- **To the service**: `follow` gains `rates` while the driver takes them (`FollowWays`); `target:tle` is said for a
  mount that can stop or take rates. `follow_max_rate_deg_s` is not said with rates: unknown, as the contract has it.
- **Tests**:
  - `FollowerTests`:
    - an inclined geostationary satellite held to under 0.5″ of smear (stopped: over 20″ in 30 s);
    - rates only when the mount's own drives would smear;
    - a mount that cannot stop holding one by rates;
    - a driver that refuses (asked once, remembered for the next satellite);
    - a driver that takes the sign the wrong way (caught after one frame, said, followed by pointing again);
    - release.
  - `SatelliteServiceTests.AMountThatCannotStopHoldsASatelliteWithRatesAndIsLeftTrackingTheStars`: end to end
    against the server, with the frames' cards, the event and the rates cleared after. The abilities test now
    goes repoint → repoint and rates → rates alone → nothing.
  - `PluginTests.RatesGoToNinaAsItsCustomTrackingAndAreClearedBeforeAnythingElse` (Windows).
- **On the mount, next time out** (this is what cannot be done here):
  1. Connect, and read the `[ObsServices] mount …` line in N.I.N.A.'s log: both rates must say `True`.
  2. An inclined geostationary satellite (a few degrees: old communications satellites drift off station) on each
     side of the pier: frames say `MNTDRIVE = rates`, the satellite is a point and the stars trail. Watch for the
     "did not keep to the rates" warning, which gives the signs.
  3. A GPS satellite (about 30″/s): the same, faster.
  4. Whether APCC applies the driver's rates or its own (it shows custom rates of its own).
- **Not yet**:
  - how fast the mount keeps to rates, measured and reported as `follow_max_rate_deg_s`;
  - changing rates during a long exposure, for a target whose motion bends within one;
  - low orbits (0.5–1°/s), faster than offset rates are likely to go: by the axes (`ITelescopeMediator.MoveAxis`), a
    later phase;
  - the journal does not record rate changes as entries of their own; frames carry them in their cards.
