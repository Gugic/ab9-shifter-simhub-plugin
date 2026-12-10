# Measured hardware facts

Everything here was measured on the actual hardware, not read from a datasheet. The unit is a
**MOZA AB9 force feedback flight base**, 12 Nm, in **flight mode**, where it enumerates as an
ordinary two-axis DirectInput force feedback joystick: **VID `0x346E`, PID `0x1000`**.

Numbers from a different base or firmware may differ. What should not differ is the *method* —
if you doubt one of these, re-measure it with a scratchpad probe while SimHub is stopped, and
update this file with what you find.

## Timing — the constraint the whole design bends around

| Quantity | Measured | Notes |
| --- | --- | --- |
| One `SetParameters` force write | **1.0 ms** (p50), up to ~2 ms | Hard-quantised to the USB frame clock. Not reducible. |
| Two writes back to back (X then Y) | **2.0 ms** | They serialise on the pipe; there is no batching. |
| `Poll` + `GetCurrentState` | ~1 µs | Effectively free, served from the driver's cache. |
| Fresh input reports | **~940 Hz** | The stick already reports about every millisecond — *when the write pipe is idle*. See the next row. |
| Distinct positions under write contention | **~500 Hz** | Measured from trace-20260726-034848: with force writes in flight every tick, alternate 1 kHz polls return an unchanged snapshot on **both** axes — a smooth ~17 000 count/s sweep polls as deltas of −34, −1, −36, −2, … |
| Position → torque round trip | **3–4 ms floor** | ~1 ms report age + 1.0 ms write + ~1 ms firmware application. |
| Hand speeds at the lever | lean ≤ **~3 700** counts/s; deliberate strokes **15 000–430 000** | From the 2026-07-27 traces, via `VelocityEstimator`: a hand holding steadily against force micro-reverses at up to ~3 700 counts/s (p99 2 889); ordinary slides run 15–45 k, full shift strokes 100 k+. This gap is what the yield's deadband (10 000) sits inside — see force-model.md. |
| Opening a DirectInput device that is not there | **~12 ms** to fail | Inferred 2026-08-11 from the loop rate itself: with the bound clutch pedals unplugged, the engine ran at **81 Hz** against the 990 the same rig reports otherwise, and the only per-tick work added was one failing `PedalDevice.Open` (`DIERR_DEVICENOTREG`). A device that is *present* opens in well under a millisecond. Nothing the tick can attempt and fail may go unthrottled — see `Core/RetryBackoff.cs`. |

Consequences, all of which are baked into the current design:

- The loop runs at **1 kHz** and issues **at most one constant-force write per tick**. When both
  axes want the pipe they alternate, so each gets ~500 Hz; a single hot axis — which is what
  contact with one wall looks like — gets the full 1 kHz.
- Raising the loop rate further buys nothing: reads are already fresh every millisecond and the
  write pipe is the bound.
- **Never difference adjacent polls for velocity.** Under write contention half of them repeat,
  so the per-tick difference alternates ~2:1 at 250–500 Hz. Anything that keys force on that
  estimate renders the alternation as force texture — the rebound absorber at 59% produced a
  25–50% wall-force ripple felt as grinding. `Core/VelocityEstimator.cs` differences positions
  across a 4 ms window, an exact null for a 2 ms report clock.
- **The 3–4 ms round trip cannot be engineered away.** It is why stability comes from force
  *shape* rather than from rate or damping, and why a fast flick covers 1500–2000 axis counts
  inside the latency window no matter how fast the loop runs.
- **Vibration carriers render cleanly up to roughly 100–130 Hz.** One force write per tick at
  1 kHz gives ≈10 samples per cycle at 100 Hz; under two-axis contention each axis gets ~500 Hz,
  still ≈8 samples at 60 Hz. The telemetry effects' frequency dials stop at 120 Hz for this
  reason — above that the carrier degrades into aliasing rather than pitch.
- Pacing a 1 ms tick needs a high-resolution waitable timer
  (`CREATE_WAITABLE_TIMER_HIGH_RESOLUTION`). `Thread.Sleep(1)` overshoots the entire budget;
  spinning burns a core. Both fallbacks remain for Windows builds without the flag.

## Effect strength — why the gate is built from constant forces

A DirectInput **spring** produces coefficient × displacement ÷ 10000. At the *maximum* coefficient
of 10000 that is about **0.305 DI units per axis count**:

- 500 counts past a wall → ~1.5% of full force. Felt as nothing.
- Reaching 70% force needs roughly **23000 counts** — a third of full travel.

So a spring cannot make a wall on this hardware at any setting. BonusFFB works around this by
reflecting the spring's anchor past the target each tick (`offset = target + (pos − target) ×
−1.3`), multiplying delivered force ~2.3× → ~0.7 DI/count. Better, still nowhere near a wall.
That trick's real virtue is different and worth understanding: it keeps the fast loop *inside the
firmware*, where a spring is a genuine zero-latency passive element and cannot ring. It buys
stability by construction and pays for it with a hard ceiling on stiffness.

This project takes the other trade: **every wall is a shaped constant force**, which reaches its
plateau in a few hundred counts and can be made properly firm, at the cost of having to solve
stability in software. See [force-model.md](force-model.md) for how.

The other condition effects — **damper, friction, inertia** — are similarly weak here. They are
close to decorative; the device damper is still set (`DamperCoeff`) but does no real work.
Velocity damping is computed in software from the axis readings instead.

## Effect polarity — four independent facts

Some AB9 firmware applies DirectInput effects backwards. On this unit it is **not** a single
global inversion — it differs by axis *and* by effect family:

| | X (left/right) | Y (fore/aft) |
| --- | --- | --- |
| Constant force | **inverted** | correct |
| Spring | correct | **inverted** |

Hence four flags (`InvertConstantX/Y`, `InvertSpringX/Y`) and a calibration that measures all
four. Until they are confirmed, overall gain is capped at 10%.

Polarity is **measured, never asked.** A human cannot report it: the base holds itself centred,
so a correct centring spring and the base's own centring feel identical, while an inverted one
just feels like a weaker hold. The calibrator pushes each way on each axis for each family and
scores whether the stick moved the commanded direction. Three details were needed to make it work:

- **Measure deflection from a per-probe origin**, not from a single resting baseline. With
  centring effectively off the stick does not return between probes, so a fixed baseline reports
  "inconclusive" on a correctly configured base.
- **Score each probe against its expected direction, then sum.** Subtracting the two probes
  cancels out for an inverted spring, which accelerates away from its anchor and therefore drives
  both probes the same way — it scored as "correct" or as zero.
- **Probe the springs first, from a centred stick.** With centring off, the stick stays wherever
  the user or the previous probe left it, the fore/aft stops included. Both stops lie beyond the
  two probe anchors, so an inverted Y spring there presses the stick into the stop in both
  halves. Measured on firmware 1.1.5.2 in Moza AB9 mode on 2026-12-15: with the constant-force
  probes first, three runs scored 288, 0 and 955 counts at 10%, 10% and 20% calibration force
  against the 2000 needed, and a build that logged each probe's origin found Y = 0 with zero
  deflection in both halves. With the springs first, at 10% on 2026-12-16: left fully back,
  spring Y logged origins 65535 and 65535 with no deflection and reported the stop. Released at
  centre, it measured inverted at −14253 from Y = 29137, and all four probes were conclusive.
  Constant force on Y read correctly from that stop (12012 counts), because one of its halves
  pushes away from it. No motion at a stop is also what a dead spring shows, so it is reported
  as a stop, never read as inverted. A stick resting near centre repeatedly logged an origin of
  exactly 32767; read that value as "near centre", not as a precise position.

Tried and rejected: pushing the stick back toward centre with the constant force measured in
the same run before each spring half, releasing it within 1500 counts of centre and starting
the half 45 ms later. With onboard damping cleared for calibration a 10% probe crosses 12000
counts in about 100 ms, and the stick coasted on to 22814 on X and 42737 on Y, about 10000
counts past centre. That turned a spring X that had passed in every earlier run into a
failure. Parking the stick needs a closed-loop stop, not a timed release.

A probe aborts as soon as its direction is certain (12000 counts of deflection), so an inverted
spring never reaches the stops.

## Self-centring — and the MOZA Cockpit settings that actually control it

**The AB9 self-centres in firmware, and `DIPROP_AUTOCENTER` is ignored.** Verified across five
configurations. The plugin still asks (harmless, logged on failure), but the request does nothing.

The centring is non-linear and strong:

- Near centre: ~1100 force units per 1000 counts.
- Far out: ~300 per 1000 counts.
- At full deflection the base drags the stick home with roughly **90% of its available force.**

That last number is why `DetentHoldPct` defaults to 55 and why a light seated hold simply loses
the argument and the gear falls back out.

The real control is the onboard **Spring** setting — exposed by **MOZA Cockpit**, and now by the
plugin's **Prepare base** action in AB9-native mode on supported AB9 firmware. Pit House has no Spring setting in
flight mode. Required, once:

**Firmware 1.1.5.2 or newer can be configured directly in the plugin.** The two-app procedure
below is the manual fallback for older firmware. See [native-ab9.md](native-ab9.md).

The firmware mode switch is in **Pit House**, under **AB9 Mode**: set it to **Flight Simulation
Base** rather than *Shifter*. That is what makes the base enumerate as the two-axis DirectInput
FFB joystick this plugin opens — in *Shifter* mode it runs its own gate in firmware and does not
present the axes at all. (The *Shifter Mode* dropdown below it, greyed out in flight mode, is the
stock 7+R this project exists to replace: fixed layouts, and no lockout.)

**The stock shifter mode is not effect-less**, contrary to what this project's documentation said
for a while. It plays engine-rpm vibration and a gear-shift effect of its own — reported by the
user of this rig, who runs it. What it does not have is a lockout, selectable patterns, or
anything keyed on the rest of a game's telemetry: no rev limiter, ABS, traction control, curbs,
clutch grind, or arbitrary SimHub property. State the difference that way round. "It has no
effects" is both wrong and easy for any owner to disprove.

**Its 6+R is a 7-gear gate with an inert slot.** Selecting 6+R in the stock mode does not close
the seventh position — the gate is still rendered with it there, it simply does nothing when the
lever goes in. Reported from the same rig. That matters because misshift protection is the whole
point of dropping to six gears: a slot you can still enter is no guard at all. This plugin's 6+R
closes it properly — the missing slot is a fact of the gear map, `SlotExists` follows the map, and
the wall over the hole never opens (see the invariants in AGENTS.md). It is the clearest
behavioural difference between the two implementations after the lockout itself, and worth leading
with when explaining the project to another owner.

Everything else is **Cockpit's** *Basic Settings* page, named exactly as that page names them:

| Setting | Value |
| --- | --- |
| Force Feedback Mode | **DirectInput** |
| Spring | **0%** |
| Damper | **15%** (recommended — see below) |
| Maximum Torque Output | 100% |
| Overall Force Feedback Intensity | 100% |
| Game Force Feedback Gain | 100% |
| Inertia, Friction | 0% |
| Firmware | 1.1.3.4 or newer; developed and tested against **1.1.5.2** |

The damping control on this page is called **Damper**, not "Natural Damping" — this file said the
latter until a screenshot of the actual page settled it (2026-07-28).

Then **fully exit Cockpit** — it holds the device exclusively while open, and the plugin cannot
acquire it. This was the fix for what looked for a long time like a plugin bug: the base fighting
the gate everywhere with its own centring spring.

**Damper** in Cockpit is zero-latency physical damping, applied at the servo loop —
ahead of the USB round trip, which is what makes it categorically different from anything this
plugin can render. Two verdicts from hardware, and both stand:

- It does **not** fix the wall-face buzz (the steep-gradient oscillation): tried early, the
  lever stiffened and the buzz stayed — damping cannot rescue a gradient that steep through any
  path.
- It **does** settle the lean-hunt (the residual 10–20 Hz hand-coupled hunt on faces, left over
  once the yield relay was fixed): **~15% is the user-verified setting** (2026-07-28). Software
  dissipation for that mode was tried the same night — wall friction at 15% of engaged force,
  ~17× the delay's negative damping on paper — and did not help, because everything the plugin
  renders arrives 3–4 ms late, a large fraction of a 17 Hz cycle. The firmware damper acts with
  no delay at all. Recommend ~15% Damper as part of setup for anyone chasing the last
  bit of lean calm.

## Exclusive access

The plugin takes the device `Exclusive | Background` — exclusive is required to create FFB
effects, background so forces stay live while the *game* has focus rather than SimHub.

MOZA Cockpit, a Pit House live-tuning page, or a game requesting exclusive FFB access can
interrupt the connection. This was observed with Forza Motorsport, Wreckfest 2 and Assetto Corsa.
Enumeration alone is not proof of an exclusive acquisition.
[Microsoft documents](https://learn.microsoft.com/en-us/previous-versions/windows/desktop/ee417921(v=vs.85))
that a background-exclusive application is not guaranteed to retain access and can recover by
unacquiring/reacquiring. There is no stronger DirectInput cooperative flag.
`DIERR_NOTEXCLUSIVEACQUIRED` says our exclusive acquisition is absent, not that a particular
process still owns the base; `DIERR_OTHERAPPHASPRIO` is an acquisition refusal.

**The regression was recovery policy, with different outcomes in different games.** In 0.13,
the same `Exclusive | Background` initialization retried device loss. Version 0.14 introduced a
wait until no game was running for both exclusive-access codes. On 2026-10-28, the SimHub log
shows Assetto Corsa launching, `DIERR_NOTEXCLUSIVEACQUIRED` at 12:31:32.169, then the wait; a
manual restart acquired the base at 12:31:42.607 while AC stayed running. No onboard writes
occurred near that event. That supports a recovery regression rather than a game-launch mode
rewrite. Conversely, the 2026-08-20 log shows a revoked acquisition followed by a successful
reopen shortly afterwards, and the user reported Forza crashing when the plugin was re-armed.
Neither observation proves that reacquisition always crashes, or that it is harmless in all games.

**Automatically retake the base** therefore defaults on, with a one-second delay after a loss
and 1/2/5 s backoff on failed opens. Opting out retains the wait for no game, with 5/15/30 s
between checks. A master off/on or changed device identity explicitly restarts acquisition;
profile and tuning edits preserve the chosen wait. Ordinary device disappearance retries with
either preference. Retaking recovers the connection; it does not prevent another takeover.

**Live recovery with build `09bc212`, 2026-10-28:** after installing the new DLL and restarting
SimHub, a fresh AC launch produced `DIERR_NOTEXCLUSIVEACQUIRED` at 21:07:37.028 and the automatic
retry status at 21:07:37.076. AC connected at 21:07:37.619. The pre-open check read flight mode
at 21:07:38.156, then the base opened exclusive/background at 21:07:38.400, about 1.3 s after
the loss, with no engine restart or manual re-enable between them. The intervening native
operation was a read, not a configuration write. This verifies game-launch acquisition recovery
on this rig; the log alone does not establish restored subjective feel or a long-session result.

### Lower-level ownership probe, 2026-10-28

A scratch x86 .NET Framework probe used the installed SharpDX 4.2 assemblies and the exact AB9
`MI_02` device path. SimHub and AC were stopped. It opened/closed handles and polled position;
it created no effects, sent no actuator/reset commands and wrote no HID or configuration reports.
A separate fresh process tested raw handles before creating or enumerating DirectInput, to rule
out the probe's own DirectInput cache as the only cause.

| Probe | Result |
| --- | --- |
| Raw HID read/write, share read/write | Opened |
| Raw HID read/write, share mode 0, before DirectInput | Failed, Win32 32 (`ERROR_SHARING_VIOLATION`) |
| Metadata-only HID handle, share mode 0, before DirectInput | Failed, Win32 32 |
| DirectInput exclusive/background acquisition and position poll | Succeeded |
| Raw HID read/write, share mode 0, while DirectInput held the base | Failed, Win32 32 |

The existing conflicting handle owner was not identified. These results do not establish that
exclusive raw HID is impossible on every installation. They do establish that it cannot simply
be assumed available at plugin startup on this rig. Further,
[CreateFile sharing restrictions](https://learn.microsoft.com/en-us/windows/win32/api/fileapi/nf-fileapi-createfilew)
apply to subsequent I/O opens even within the same process: a separate exclusive reservation
would also restrict handles DirectInput opens. DirectInput has no public API to adopt our HID
handle. A direct HID/PID effect transport would be a different backend to prototype and verify,
not an extra flag on the existing one. WinUSB similarly requires an appropriate driver binding,
not just opening the existing HID controller differently. Neither alternative was implemented
or verified by this handle-only probe.

**Hiding remains an optional way to prevent games from opening the physical controller.** Hide its HID interface
(`HID\VID_346E&PID_1000&MI_02`, *not* the `MI_00` serial port that Cockpit and Pit House need)
with [HidHide](https://github.com/nefarius/HidHide) and whitelist `SimHubWPF.exe`. Games are meant
to receive the selected gear output; the base is the plugin's alone. Ownership contention is
still worth investigating separately from silent freezes: the Wreckfest run went game-detected
00:30:29 → exclusivity revoked 00:31:38 → device off the bus 00:32:06. That sequence alone does
not establish causation.

**Steam Input is not one of them, on this rig.** It was listed as a required setup step from the
start, inherited from BonusFFB's issue tracker rather than measured here, and in use with Steam
running normally it has never taken the device or disturbed the gate. It is off the setup
instructions and out of the checklist: an instruction that costs a user a step and buys nothing is
worse than no instruction. If it turns out to matter it will be for one game's controller
configuration rather than as a global setting, which is where to look before restoring it here.

A useful safety property falls out of this: if SimHub exits or crashes, dropping the exclusive
handle makes the driver discard the effects, so forces cannot outlive the process.

## Host environment

| | |
| --- | --- |
| SimHub | 9.11.21, `C:\Program Files (x86)\SimHub\` |
| Host process | `SimHubWPF.exe` — **32-bit x86**, .NET Framework 4.8 |
| Plugins | net48 DLLs dropped in the SimHub install root |
| Settings | `PluginsData\Common\AB9ShifterPlugin.GeneralSettings.json` (rewritten on exit) |
| Logs | `Logs\SimHub.txt` |

Assemblies referenced from the SimHub root with `Private=false` (never NuGet, never copied):
`SimHub.Plugins`, `GameReaderCommon`, `SimHub.Logging`, `log4net`, `SharpDX`,
`SharpDX.DirectInput` 4.2.0, `vJoyInterfaceWrap` 2.2.2, `MahApps.Metro`.

vJoy 2.2.2, device 1 — needs **10 buttons** (8 for the gears, 9/10 for the sequential
up/down pulses, kept above the gear range so no game binding can mean two things; this rig's
device exposes 32). Gear *i* holds button *i*, reverse
is gear 8. The bundled `vJoyInterface.dll` is 32-bit, matching the host; this is why `Output/` is
behind an interface and never touched by tests.

Note that SimHub **rebuilds plugins at game change**, so the engine must survive it — hence
`IReusable`, with real teardown only in `FinalizePlugin()`.

## MOZA's serial protocol (AZOM), for reference

[AZOM](https://github.com/giantorth/AZOM) reverse-engineered MOZA's wire protocol. Facts only —
it is GPL-3.0, so **no code may be copied into this MIT project**; a clean-room reimplementation
from the protocol facts is fine.

Frames on the base's serial port (COM12 on this machine): `7E len group dev cmd val chk`, with the
checksum seeded at `0x0D`. Commands seen: `0x5D` input mode, `0xAF00` spring, `0xA900` max torque.
AZOM also presence-spoofs Pit House via a CoAP stub.

The plugin now implements these protocol facts independently, with exact AB9 identification,
firmware gating, and verified readback. AZOM's newer notes document flight `0` / native shifter
`1` on command `5D`. The installed Cockpit database and SDK additionally identify DirectInput
`1` on `85`, overall intensity `AE`, inertia `B1`, and game gain `99`.

Read-only measurement on 2026-10-03: the plugin's own CDC worker found COM11 and read all
seven Cockpit basic dials, native layout and mechanical resistance. Group `04`
returned `01 01 02 05`, while Cockpit displayed **1.1.5.2**: the last two version components are
build/patch on the wire. The decoder uses Cockpit's order for comparison. Full query evidence,
values and verification limits are recorded in [native-ab9.md](native-ab9.md).

Keep AZOM's AB9 connection disabled when using these controls: competing profile applications
can overwrite mode and Spring mid-session, and only one program can open the CDC port.

## Disproven — do not rebuild these

Assumptions that looked reasonable, cost real time, and are false:

- ~~Pit House flight mode has a Spring setting~~ → it does not; **MOZA Cockpit** is the control.
  Pit House still matters, though — it owns the **AB9 Mode** switch that puts the base into
  flight mode in the first place. The split is: Pit House sets the mode, Cockpit sets the forces.
- ~~`DIPROP_AUTOCENTER` disables the base's centring~~ → ignored by firmware.
- ~~A DirectInput request disables the base's autocentring~~ → it does not. The plugin now uses
  the separately verified serial Spring register for optional AB9 setup; other sticks still
  require their own hardware configuration.
- ~~Spring effects can make the gate walls firm~~ → capped at ~0.3 DI/count, arithmetically
  impossible.
- ~~The device damper/friction can settle an oscillating wall~~ → far too weak; software velocity
  damping replaced it.
- ~~The loop rate limits wall stability~~ → 400 Hz → 1 kHz raised the buzz's *pitch* and nothing
  else.
- ~~Software could compensate for the firmware centring curve~~ → abandoned; the measurement it
  depended on was contaminated by too short a settle time, and configuring Cockpit made it moot.
- ~~The base drops off USB because it is being sent too much torque~~ → tested by raising overall
  gain to 80%, which killed it *sooner* — and the gate has since run a full race at **100% gain**
  with every telemetry effect on and no fault at all. Magnitude is not the variable.
- ~~The base drops off USB because the write pipe is saturated~~ → measured from the trace
  archive. A session that ran the pipe at **85%** utilisation was fine; the sessions that died
  were idling at **11–29%**, with 65–73% of ticks commanding exactly zero force. Backwards.
- ~~The base drops off USB because the force stream is violent~~ → same archive. The traces from
  the night of three failures have the **lowest** slew on record (mean 12–54 DI/tick, zero
  half-scale jumps, zero sign reversals); trouble-free days ran mean slew up to 318.
- ~~The failures have been getting steadily worse for nine days~~ → an artifact of counting
  `Device lost` log lines. A **deliberate power-off logs the identical `0x8007048F`**, and the
  later sessions were debugging sessions full of power-cycles. Measure time-from-open-to-loss
  instead: the early "failures" all sat 14–74 minutes in, which is a human switching off.

The two useful discriminators, since this will be diagnosed again:

- **`0x8007048F` is `ERROR_DEVICE_NOT_CONNECTED`** — the device leaving the bus, not a rejected
  write. No `SetParameters` can produce it directly.
- **The base is a composite device**: `MI_00` is a USB serial port and `MI_02` is the HID
  game controller. **Pit House and MOZA Cockpit talk to `MI_00`; our virtual engine uses `MI_02`**
  (the optional AB9 configuration worker now also uses `MI_00`). So "it works
  fine in Pit House gearbox mode" is not evidence that the base is healthy — that mode never
  touches the interface the plugin uses, nor the DirectInput force feedback path at all.

## Replacement base restarts observed on 2026-10-03

The user reported two unexpected losses of force, followed by a USB sound and the base's
startup calibration, equivalent to switching its power off and on. This is a different
reported symptom from the previous unit's motor shutdowns.

At **03:46:06 and 04:11:59 Pacific**, Windows Kernel-PnP Device Management event **1010**
reported the AB9 composite device missing from the bus, with four interfaces removed.
SimHub independently logged the serial failure, DirectInput `0x8007048F`, and enumeration
without the AB9 while the other controllers remained present. The plugin stopped its engine
after each loss; neither was immediately preceded by the normal settings-apply stop.

The UI was capable of reading native settings every five seconds while its page was open.
Those periodic reads have been removed; Feel now requests one read when opened. This removes
unnecessary concurrent configuration traffic, but **does not establish the reboot's cause**.
No device reset reason, voltage or temperature was captured, and a drive without recurring
polling has not yet been tested. A separate 03:33:50 force-loop watchdog stop must not be
conflated with the two later USB removals.

## Replacement base freezes observed on 2026-10-25

A different symptom from the restarts above: the base stays on USB, but stops moving the lever
and stops updating its position. The user reports it appears soon after first use after
switching the base on, survives further power cycles and Cockpit setting changes, and clears
after a firmware re-flash plus recalibration — until the next power cycle.

`trace-20261025-142231.csv` (build `0.16.0+a976347`, Moza AB9 mode) caught one. At **8.696 s** X
goes from about −89,500 counts/s to still at 33169 within one report, which no hand-driven
lever can do. Y then cycles through five values (35887, 35885, 35883, 35886, 35884) every 5 ms,
and from 10.95 s holds 35885, their mean. The report task is still sending filtered copies of the
last samples after the sensor and motor loop stopped. The plugin went on commanding about
2100 / −2500 DI with no effect, and logged its 30-second freeze warning.

Nothing at the moment of the freeze stands out. The stroke into it peaked at 207k counts/s with
forces under 5,000 DI. Eleven earlier strokes in the same trace were faster (up to 328k). The
2026-10-05 trace ran 1.4M counts/s and the 2026-10-08 trace a full 10,000 DI without a freeze.
Tick timing was normal until the freeze, and its jitter only doubled afterwards. The base
reports exactly 32767 for several ticks at each centre crossing, but every trace back to August
does the same, so that is the base's centre dead zone and not a symptom.

**Not established: the cause.** In Moza AB9 mode, the startup check writes the active
profile's onboard values on every SimHub start. One 2026-10-03 read found overall intensity 70%,
spring 50%, damper 30%, friction 10%. This profile writes intensity 100%, damper 35% and
friction 35%. Until 2026-10-25 a successful write was not logged. So whether the base starts
in a different stored state after a re-flash than after a power cycle is unmeasured. Each
read and write is logged now (see [native-ab9.md](native-ab9.md)); compare the first `reads`
line of a good session with a bad one.

**Measured the same day: the base can power up in native H-pattern mode.** The first logged
startup read, at 15:06:55, found firmware **1.1.6.1** (re-flashed since the 1.1.5.2 reads of
2026-10-03) and `InputMode 1`, with
Spring 10, Damper 30, Inertia 10, Friction 0 and MechanicalResistance 100. The startup
transaction then wrote it to flight mode. That startup check ran once per SimHub start. The
base was switched off at 14:21:29 with SimHub running and reopened at 14:21:42 without a read,
and the freeze above followed at 14:22:29. So the gate's DirectInput forces may have been
driving a base running its own firmware gate. Whether the AB9 always returns to native mode
after a power cycle, or this one came from the re-flash, is not yet measured. Either way the
engine now reads the mode before every open in Moza AB9 mode (`BaseCheckGate`).

## `GetForceFeedbackState` is not a witness on this base

Two of DirectInput's status flags are set by this base as a matter of course, so neither is
evidence of anything on its own. Both were believed once and both produced a false alarm.

| Flag | What DirectInput says it means | What this base does |
| --- | --- | --- |
| `DIGFFS_STOPPED` | No effect is playing | Set whenever the gate is demanding nothing, which in neutral is most of the time. Treating it as a fault put a warning in the log **96 ms after every startup**. |
| `DIGFFS_EMPTY` | The device holds no effects | Measured 2026-08-07: set at 18:21:55 and **held for over forty minutes**, no other fault flag, while the base produced force perfectly and the effects were demonstrably still downloaded. |

`Stopped` is classified as `ForceOutputHealth.Idle`, which is deliberately not a fault. `Empty` is
only believed when the effects themselves agree — `EffectSet.AnyStillDownloaded` queries each
effect and reads `DIERR_NOTDOWNLOADED` (`0x80040203`) as the only proof, because that is the
question DirectInput answers directly rather than in a summary. This matters more than it looks:
the repair for a genuinely emptied device is to throw the effects away and rebuild them, so a
detector keyed on the flag alone would have destroyed working force once a second for as long as
the base felt like setting it.

The rule generalises: **do not act on this driver's summary flags without a second source.** Ask
the object whose state you actually care about.

One coding hazard worth remembering because it produced a completely silent failure: the constant
force rate limiter once seeded its "last write" timestamp to `long.MinValue`, so `now - last`
overflowed negative, the first write never fired, and **every constant force in the gate was
dead** while looking perfectly healthy in logs and UI. Explicit `primed` booleans replaced the
sentinel. Symptom to recognise: walls and detents feel absent while calibration still visibly
moves the stick.
## Wine CDC discovery, 2026-11-09

Read-only checks on the local AB9 found Linux USB `346e:1000`, CDC `ttyACM0`, `cdc_acm`,
interface `00` with `INTERFACE=2/2/0`, and a valid matching MODALIAS. Wine exposed `COM33` but
only the HID `MI_02` USB registry entry, not the Windows `MI_00` + `usbser` record searched by
the original native-configuration discovery. AZOM's log separately reported sysfs discovery.
An earlier USB disconnect was real; after reconnection, the remaining failure was the plugin's
Windows-only discovery assumption.

The new path matched the actual CDC node to `prefix/dosdevices/com33` using zero-access
`GetFileInformationByHandle` metadata. This was first verified on a pseudoterminal without
serial reads/writes, then on the exact AB9. A standalone production `RefreshAsync` read returned
**COM33, firmware 1.1.5.2, native shifter input mode 1, CanManage=True**. No parameter write,
force effect, preparation or polarity calibration was invoked. This verifies discovery and
reads, not physical force behavior.

## Wine Force Feedback discovery, 2026-11-09

After the user started the installed build, CDC reads/preparation succeeded, but the user's
polarity action failed at device opening. SimHub logged DirectInput `0x80004001` (`E_NOTIMPL` /
unsupported). With SimHub stopped, an x86 SharpDX metadata-only probe found the physical AB9
at VID/PID `346E:1000`, eight axes, 128 buttons, flags Attached/Emulated, **no ForceFeedback flag
and zero effects**. Wine's raw-HID parser trace reported unexpected parents for several PID
subcollections and no usable device-control report. No acquire, reset, effect creation, force
playback or parameter write was used in these probes.

Linux's input node advertised FF capabilities and was readable/writable by the desktop user.
An isolated Btrfs copy of the prefix tested Wine's evdev backend while preserving raw HID for
the virtual shifter. It exposed a second AB9 interface with eight axes, 79 buttons, the
ForceFeedback capability and **eleven effects**: constant, ramp, square, sine, triangle,
sawtooth up/down, spring, damper, inertia and friction. The first matching interface had no
axes/buttons or FFB, so first-VID/PID-match selection still failed.

The same configuration was then installed in the SimHub prefix. The production query-only
selector skipped the non-FFB interface and selected the eleven-effect interface. The virtual
shifter remained enumerated. This is metadata evidence, not verification of rendered forces,
timing, physical polarity or Linux condition-effect behavior.

## Wine calibration axis mismatch, 2026-11-09

The user's next supervised calibration opened the evdev-backed AB9 and ran the effects.
At both 10% and 20% probe force, X constant/spring measurements produced scores around
24000–25000 counts, while both Y measurements scored exactly zero. The user confirmed that
the **forward/back probes physically moved the lever left/right**. This establishes an axis
routing problem in this setup; a zero calibration score by itself would not establish no
motion, because it is the sum of two signed probe agreements.

Before the transport correction, the plugin expressed each X/Y constant and spring as a separate one-axis DirectInput
effect. Wine 11.17's evdev transport uses the first polar direction and condition-array slots
in Linux's fixed X/Y frame. This is a concrete compatibility suspect for the observed Y-to-X
behavior, not a confirmed hardware-tested correction. The generic `inconclusive` message can
also occur on Windows; no corresponding Windows trace was supplied to establish its cause.

The subsequent software correction encodes Wine forces with explicit X/Y vectors and puts Y
spring data in the second physical condition slot. Twenty new pure regressions reproduce the
old Y-to-X failure and exercise all four probes through an independent Wine/evdev routing
model. A no-device x86 .NET Framework probe exercised the actual production parameter builders
and `EffectSet.Apply` with a **null joystick**: Windows retained its original single-axis
parameters, Wine used axes `[0,4]` and directions `[1,0]` / `[0,1]`, signed magnitudes and every
condition field were preserved, unused slots stayed zero, and a free frame cleared both axes.
No device could be acquired or commanded by that probe. The corrected DLL was installed;
the later supervised calibration is recorded below.

## Linux calibration confirmation and COM inventory recovery, 2026-11-09

The user's subsequent SimHub log at 04:22 recorded all four conclusive measurements with the
paired Wine transport: constant X **-24123**, constant Y **-24034**, spring X **18927**, spring Y
**12247** counts. It logged `Calibration complete; force cap lifted.` The saved rig facts agree:
both constant signs inverted, both spring signs correct, setup complete. These are this Wine/
evdev transport's measurements; they differ from the original Windows path above and must not
be copied between installations as universal device signs. This verifies the supervised probes,
not game acceptance, timing or a force soak.

Later, USB and DirectInput still saw the base, but the running host reported no matching COM
alias. The existing detector worked again after stopping SimHub. Its Wine path still depended
on Windows' serial inventory. A controlled regression temporarily omitted COM33 from that
inventory without changing its filesystem alias: the preceding DLL reproduced the exact error,
and the corrected DLL selected COM33. The inventory entry was restored in `finally` in both
checks. Wine discovery now enumerates current prefix aliases directly, retaining exact AB9
sysfs and target-identity checks; the connected R9 variant `346E:0012` is excluded.

A synchronous call to the production read-only transaction returned **COM33, firmware 1.1.5.2,
flight mode 0, CanManage=True**. An earlier threaded standalone helper exceeded its 12-second
wait; no production transaction timing was changed. The host was left stopped with its master
off, retaining completed setup and the measured signs. No force, calibration or parameter write
was run for this check.

## Forza controller ordering observed on Linux, 2026-11-22

Forza Horizon 6 ran under Wine (Xodus Nexus runtime `11.0-experimental-g86b2e622`) with a MOZA
R9 wheel base, the physical AB9 and the original virtual shifter connected. It steered on R9
but had **no wheel FFB**, with R9 shown as Device 2. A metadata-only DirectInput helper in the
game's own runtime, which neither acquired a device nor created an effect, enumerated
**virtual shifter 0, R9 1, physical AB9 2**: Wine orders by VID/PID, and the virtual shifter's
local VID `0001` sorts before MOZA's `346E`. The game's saved joystick IDs did not match that
order, so they are not evidence of enumeration order.

After a combined run with the original virtual shifter, the active profile's saved primary and
FFB destination had changed from R9 to `0001:AB09`, the input-only shifter. That is a saved
routing fault in the game; the virtual device advertises no FFB and produced no force.

The bridge's optional mirror, **AB9 Virtual Shifter (Forza)** at `0006:7F09:AB09`, sorts after
MOZA. With the original virtual shifter and the physical AB9 hidden in the Forza prefix only,
a query-only check in the same runtime found **R9 index 0 with FFB and the mirror index 1
without FFB**, with order and instance GUIDs unchanged across a receiver restart. In game, R9
was Device 1 with **wheel FFB and AB9 sequential shifting working together**. SimHub's own
prefix still exposed the original virtual device and the physical AB9 for the gate forces.

Two later observations in the same runtime remain unexplained:

- Saving input bindings inside Forza lost wheel FFB even when the bound input was unchanged
  and R9 stayed Device 1 with correct saved routing. A Forza-only restart, with SimHub left
  running, restored it. This repeated in that setup.
- In a later session the saved primary/FFB destination again pointed at the input-only mirror
  without any binding edit, and the active raw-controller profile had returned to one that
  shifts on the wheel's paddles. Both were corrected in the saved profile with the game closed;
  the cause was not established.

R9 USB removals seen in some of these sessions were the wheel base's own (kernel, its USB path);
several coincided with a rim swap, the rest were not assigned a cause. The AB9 showed no
disconnect and the bridge no lease loss in those windows.
