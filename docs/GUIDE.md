# Running a site from the Advanced Sequencer

This is the operator's guide to letting the observatory service drive a N.I.N.A. rig through the
Advanced Sequencer. The service decides **what** to observe. Your sequence decides **how** your rig
observes. N.I.N.A. does the mechanics. Once the sequence is built you rarely touch it again; the
request list on the service is what changes from night to night.

## 1. Two ways to run tasks

| | Agent runs tasks | Sequence runs tasks |
|---|---|---|
| Who starts a task | the plugin, as soon as its turn comes | your sequence, when it reaches *Run next observation* |
| Centering, guiding, flips, dither, focus | none; slew and expose only | whatever your sequence does |
| Good for | a bench rig, a test | a real night |
| Switch | *Tasks run by the sequence* off | *Tasks run by the sequence* on |

The rest of this guide is about the second way.

## 2. Set up the plugin once

Options › Plugins › Telescope Control.

1. **Connection**: service URL (one address, or several separated by commas), site id, agent token (minted on the
   site's *Agent tokens* page). Connect.
2. **Hardware**: on the service, open the site's *Hardware* window and bind each part (mount, camera, filter
   wheel, focuser, enclosure, power switch, sequencer) to the device N.I.N.A. lists for it. For the wheel, name
   the slots as the site calls its filters, in the wheel's order. Nothing is driven until this is done; the
   plugin's **Hardware** line shows what is bound. Connect the equipment in N.I.N.A. first so it is all listed.
3. **Control**: turn *Telemetry only* off (otherwise the site only reports and never accepts tasks).
   Turn **Tasks run by the sequence** on. Tasks are now accepted and queued, and wait for your sequence.
4. **Frames**: leave *Share saved frames* on. Every frame N.I.N.A. saves is announced and uploaded when
   the service asks; your own files are never touched.
5. **Logs**: leave *Ship logs* and *N.I.N.A.'s log too* on. Lines go to the service on their own
   connection and are kept with the night. *Level sent* at info is right for normal use.
6. Press **Install template** in the Control section. This writes *Telescope Control observe* into
   N.I.N.A.'s template folder. It appears in the sequencer's template panel (restart N.I.N.A. if it
   does not).

## 3. Build the sequence

Open the Advanced Sequencer. Build your night as you always would, then drop the template between
your start and end steps:

```
Start
  Unpark, cool camera, open roof, wait for dusk        ← yours
Target area
  Telescope Control observe                            ← the template
    condition: While connected to the service
    triggers:  Meridian Flip · Dither After Exposures ·
               Autofocus After Filter Change · Autofocus After Temperature Change
    └─ Run next observation
         Acquire target:   Slew to target · Center · Start Guiding   ← when the mount is not on it
         Before exposures: (empty)                                   ← every task
         Observation:      Switch Filter · Take task exposure        (the plugin's own, leave alone)
         After exposures:  (empty)                                   ← every task
         Release target:   Stop Guiding                              ← when leaving the target
         When idle:        (empty)                                   ← after an empty wait
End
  Stop guiding, park, warm camera, close roof          ← yours
```

The slots are named for the moment the plugin wants something from the rig. The plugin itself only
changes filters and takes exposures; it never moves the mount. **Acquire target** runs when the
task's target is not the one the rig holds, or the mount has drifted off it, "off" being the *Same
target within* setting in the plugin options (1 arcminute by default). Consecutive tasks on the
same target acquire once and keep guiding. **Release target** runs when the next task is somewhere
else, or no task came within the wait. **Before** and **After exposures** run every task.

Then make it yours:

- **No guider?** Delete Start Guiding and Stop Guiding. **Rotator?** Replace Center with Center and
  Rotate; the task's rotation flows into it. **Want a focus run per target?** Put Run Autofocus in
  Acquire target. **Want to re-center before every task?** Put a Center in Before exposures. An
  emptied slot stays empty; the plugin seeds a slot only once, when the block is first dropped in.
  Empty Acquire target and nothing moves the mount at all.
- **Triggers** belong on the loop container (where the template puts them) or any container above.
  They fire between every step the block runs, including between frames, exactly as they do between
  your own instructions. Adjust Dither's *after exposures* and the autofocus thresholds to taste.
- **Ending the night.** The loop runs while the plugin is connected. Set *End after N min idle* on the
  condition if you want the sequence to move on to your end steps after a quiet stretch, or add your
  usual conditions (sun altitude, safety monitor, time) beside it. *When idle* runs each time the
  block waited its full *Wait* (60 s by default) with no task; most people leave it empty.
- **Observation** is the block's own machinery. Its three steps show live values and progress while
  a task runs. Editing them does nothing lasting: the block overwrites them per task.

Save the sequence. Validation will complain until the plugin is connected and *Tasks run by the
sequence* is on; that is expected on a cold start.

## 4. What happens when a task runs

1. The block waits up to *Wait* seconds for the service to hand it a task. With none it runs *When
   idle* and returns, and the loop decides what to do next.
2. It points its target at the task: name, J2000 coordinates and, if given, rotation. Everything
   inside the block reads that target the way it reads a hand-made one, including the file pattern.
3. If the rig holds a different target, **Release target** runs. If it is not on this one,
   **Acquire target** runs. Then **Before exposures**.
4. One frame at a time: filter change if needed, exposure time, binning, part of the sensor, gain and
   offset from the request, then the block's own Take task exposure. Triggers above get their look before and after each step, so a flip,
   dither or refocus happens where it would in your own sequence. Each frame is stamped with the
   task and its slot number, announced to the service, and uploaded when asked.
5. **After exposures**, then the block reports the outcome and returns, still holding the target.
   The loop comes round again; the next task on the same target skips the acquire.

A task whose observing window has already closed is skipped with a note. A task handed back after a
reconnect only takes the frames the service does not hold yet. A filter the wheel lacks is reported
and the frame taken through the current filter.

A **satellite** (a task whose target is a satellite's element lines) is followed by the plugin, not acquired:
- **Acquire target** does not run. Instead the plugin waits for the satellite to clear the task's minimum
  altitude, and before every frame it points the mount where the satellite will be at mid-exposure. For a
  geostationary satellite that means turning tracking off, or, on a mount whose driver takes custom rates, tracking
  at the satellite's own rates (set again before every frame, and cleared when the task ends).
- No triggers run around its frames: a dither, a re-centre or an autofocus run would pull the mount off it.
- **Before exposures** and **After exposures** run as usual.
- Each frame records where the satellite was and how much it smeared.

Set the site's latitude, longitude and elevation in N.I.N.A.'s options: the plugin places the satellite from
them. The service hands satellites only to a plugin whose mount is connected and can turn its tracking off or take
rates; until then they wait at the service. The service also shows what the mount can do (its tracking rates, how it follows)
and warns when a pass will trail. To see what the mount's driver says it can do, look for the
`[ObsServices] mount …` line in N.I.N.A.'s log after connecting it. The README's *Satellites* section has the details.

## 5. What a request can ask for

Besides the target and the exposure list, a request may carry these. All are optional; absent means
"the site's own policy", which is whatever your sequence does.

| Field | Where it goes |
|---|---|
| `rotation_deg` on the target | the target's position angle; Center and Rotate uses it |
| `binning` on an exposure | the camera's mode for those frames; absent = as the camera stands |
| `roi` on an exposure | the part of the sensor read out (`x`, `y`, `width`, `height`, unbinned pixels from the top left); absent = the whole frame |
| `gain`, `offset` on an exposure | the exposure step for those frames (not sent by the service yet) |
| `dither_every` on the task | the nearest Dither trigger, for that task only |
| `guide` on the task | a parameter, `yes` or `no`, for your logic to branch on |
| `parameters` on the task | free names and values for your logic to branch on |

To branch, drop an **If task parameter** container (category *Telescope Control*) into any slot and
put the steps inside it. It runs them only when the running task has that parameter
with that value. Tick *not* to invert. Names available: the request's free parameters, plus `guide`,
`dither_every`, `rotation_deg`, `task` (its name), `target`, `program`, and `binning` / `roi` when every exposure
of the task asks the same. Examples:

- *when `guide` is `no` · not* around Start Guiding: guide unless the request says not to.
- *when `program` is `survey`* around a short Run Autofocus: focus only for survey requests.
- *when `depth` is `deep`* around a second Center: re-center before a long run.

Outside a task the container never runs, so it is safe anywhere.

## 6. Watching it

- **In N.I.N.A.** the block's header shows what it is doing (`M 34: exposing Ha 300s 2×2 (3/12)`), which
  target it holds, and the last outcome. The Observation steps show N.I.N.A.'s own progress.
- **On the service** the task shows running, its frame count, and the frames as they land. The
  sequencer entity's `runner` reads `sequence` while the block is waiting or running and `waiting`
  when tasks are queued but no sequence has reached the block. That second state is the one to look
  for when nothing seems to happen: the plugin is in hand-off mode and the sequence is not running.
- **Logs** for the site show your plugin's lines and N.I.N.A.'s on one timeline with the service's
  events, filterable by source (`nina.camera`, `plugin.tasks`, …), level, task and text. If something
  looked wrong, ask for more from the site's log page: a source and a level for up to an hour. The
  plugin answers from then on without changing your N.I.N.A. log settings. After a crash the last
  quarter hour is sent in full detail at the next start.
- **Where the mount went** is kept on this machine in the pointing journal,
  `%LOCALAPPDATA%\NINA\ObsServices\pointing\`, a file a night: every slew (the agent's and N.I.N.A.'s own) and
  every frame, with what the mount said. It is what the plugin will learn this mount's pointing from; nothing
  reads it yet.

## 7. Stopping and cancelling

- **Stop in N.I.N.A.** ends the current task as *cancelled by the host*. The service hands it over
  again later.
- **Cancel or edit a request on the service** cancels the running task's N.I.N.A. steps cleanly and
  the block moves on.
- **Disconnecting the plugin** lets final task statuses leave first, then drops the connection. The
  loop condition goes false and your end steps run.
- **Switching *Tasks run by the sequence* off** mid-night makes the agent take over whatever is queued,
  slew-and-expose only. Switch it back on and the block resumes.

## 8. If it does not work

| Symptom | Likely cause |
|---|---|
| Validation: *set "Tasks run by the sequence"* | the switch is off; the agent is running tasks itself |
| Validation: *not connected to the service* | connect in the plugin options, or wait for the auto-connect |
| Tasks queue on the service, `runner` reads `waiting` | the sequence is not running, or the loop never reaches the block |
| Block returns at once with *skipped* | the task's window had closed by the time it was claimed |
| Frames not on the service | *Share saved frames* off, or the site has not granted the upload yet; see *Frames* status |
| Block waits, says the plugin is not loaded | the plugin failed to load; see N.I.N.A.'s log |
| Nothing in the service's log page | *Ship logs* off, or the plugin has not connected since it was turned on |
| A request for 2×2 is refused by the service | the camera was not connected when the plugin last declared it, or N.I.N.A. lists no such mode; connect the camera and the declaration follows |
| Frames come back *refused: binned 1×1* | an older plugin ignored the mode; this one reads out in it |
| The dome or roof shows nothing on the service | N.I.N.A.'s dome is not connected, or the site's enclosure is not bound to it in the *Hardware* window |
| Nothing is driven after updating; the site lists its parts as *undriven* | parts are bound on the service now: bind each one once in the site's *Hardware* window |
| A set comes back *unbound*, or a task waits with *nobody drives its instrument* | that part is bound to nothing, or to a device N.I.N.A. no longer has chosen (its binding reads *missing*): bind it again |
| A part's binding reads *missing* after changing a driver in N.I.N.A. | another driver is another device to the service; bind the part to the new one |
| A task fails on a filter the wheel has | the wheel's binding names its slots; the request must use the site's names, in the Hardware window, not N.I.N.A.'s |
| An outlet is missing, or outlet numbers are off by some | only the hub's on/off switches are outlets, counted in the hub's order; dimmers and gauges are skipped |
| An outlet cycled from the service never came back | it feeds the computer N.I.N.A. runs on; the plugin went off with it. Cycle that one at the switch |
| A park or a roof command shows *timeout* on the service although it worked | the plugin is older than the command records (update it), or the move took over three minutes, which is the service's own limit |
| The cooler cannot be set from the service | N.I.N.A.'s camera driver takes no temperature (`CanSetTemperature`), the camera is not connected, or the plugin is in telemetry-only mode |
| The cooler reads *on* while N.I.N.A. is warming the camera | the warm-up was started in N.I.N.A.'s camera panel, which a plugin cannot see; one asked for from the service reads *warming* |
| The dome reads *error* | the shutter driver reports a fault or does not know where the shutter is |
| An open (or an outlet cycle) shows *unknown* on the service | N.I.N.A. or the computer stopped after taking it and before saying how it went, so whether it happened is not known; the plugin does not do it again on a guess. Look at the site and send it again if it is still wanted |
| A command shows *superseded*, *stale* or *expired* without anything happening | a later command for the same thing came first, the copy was out of date, or it arrived too late to mean anything; nothing was done, as intended |
| A task that was running when N.I.N.A. closed shows `cancelled`, "agent stopped" | closing N.I.N.A. (or *Disconnect*) says so of the running and queued tasks while the link is up, and the service ends them there: schedule them again. Only a task whose cancel never reached the service (the link was down) and that the service hands over again is carried on after a restart, taking only the frames the service does not hold |
| The options page says *DISK NEARLY FULL* and new frames are not shared | the spool's disk is under 2 GB free, so the plugin stops copying frames into its spool (N.I.N.A.'s own files are untouched). Make room on that disk, or move the spool; frames already held leave as the service releases them |
| N.I.N.A.'s log says *sent on to …* | a node standing by sent the plugin to the node that serves the site: normal, and it connects there at once |
| N.I.N.A.'s log says *nothing from the service for 4.0s; taken as gone* | the node stopped answering (it hung, or the network between dropped); the plugin moved to the next address at once. Once in a while is failover working; every few minutes is a link that drops |
| N.I.N.A.'s log says *… names `…`, which this agent does not take* | the service gave an address whose host is not one of the Service URL's, or under one; it is not used. If it is genuine, add it (or a domain it is under) to the Service URL |
| The status line says *via* a node's name | which of the service's machines the plugin is connected to (protocol v14); it stays there until that connection fails |
| Frames stay in the spool long after they were uploaded | the service lets go of a frame only once both of its stores hold it, which can take hours; the plugin keeps every frame until then, over the cap too |

When in doubt, read the night back from the service's log page before opening N.I.N.A.'s files.
