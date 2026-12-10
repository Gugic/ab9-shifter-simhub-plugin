# Troubleshooting

For **Linux Virtual Controller (UDP)**, use the [Linux diagnostics](linux-virtual-controller.md#hardware-free-demonstration-and-diagnostics)
and [Proton/device-order checklist](linux-virtual-controller.md#wine-proton-sdl-and-steam-input).
Check the bridge log and port first, then UHID/hidraw/input permissions, Linux input events,
the game's Proton prefix, Steam Input and game bindings in that order. `--dry-run` proves
transport only and creates no joystick; connected status does not prove game recognition.

**Forza loses wheel FFB after editing a binding, although the wheel is still Device 1** —
on the tested FH6/Wine setup, even rebinding throttle to the same input stopped FFB.
The saved profile still targeted the wheel correctly, and a full game-only restart restored
forces. Finish and save all input bindings, then restart **Forza only** once; keep SimHub
running. Do not undo the saved shift direction or the Forza mirror ordering to address this
symptom. The internal reload failure and a fix without restarting remain unverified. See the
[measured case](hardware.md#forza-controller-ordering-observed-on-linux-2026-11-22).

**Forza starts without wheel FFB even though no bindings were edited this session** —
check the saved primary/FFB destination as well as device order. In the tested setup the
game's saved profile later persisted the input-only Forza mirror as both destinations, with
the wheel's steering bindings unchanged and the wheel still first in DirectInput enumeration.
Close the game and point both destinations back at the wheel; the cause was not established.
A USB removal after startup can separately invalidate the game's connection. Correcting saved
routing does not establish a USB repair or recover a running game's stale FFB connection.

**AB9 has gate forces but Forza stops accepting shifts** — check the active saved mapping,
not just the plugin's enabled switch. In the tested setup the game returned to a
raw-controller profile that shifted on the wheel's paddles, after a successful test on the
profile bound to the shifter. Binding the AB9's shift buttons in every profile the game may
select avoids depending on which one is active.

[Documentation](README.md) · [Setup guide](setup.md) · [Tuning reference](tuning.md)

**"No device with VID 346E / PID 1000 found"** — the base is off, in a different mode, or another
program has it. The message lists what was detected.

**"The stick is held exclusively by another program"** — MOZA Cockpit or a Pit House tuning page,
occasionally a game. Close them; the plugin retries automatically.

**FFB disappears when a game starts, then returns when the plugin is re-enabled** — check
**Options → Base and output → Automatically retake the base**. It defaults on and retries the
connection during a game. Turning it off keeps the base released until no game is running.
The unconditional wait introduced in 0.14 could leave Assetto Corsa without gate forces for the
whole session after a temporary loss. This is separate from protection shutoff and USB freezes.
If retaking disrupts a game, turn it off; the status now states which recovery policy is active.

**"vJoy device 1 is owned by another program"** — the message names the owning process. Close it,
or pick a different device under **Options → Base and output → Device**, with **vJoy (direct)** selected, which shows every device
vJoy reports along with its button count and whether anything already holds it.

**The stick fights you everywhere, or drifts to the stops** — check polarity and background
centring. Under **Options → Polarity calibration**, use **Measure again**, then **Measure polarity**
to check whether the gate's forces are pushing the wrong way.
To isolate the plugin's forces, turn on **Release all forces (free stick)** on Main. In
**Moza AB9** mode, the **Base-driven effects** in Feel can still provide onboard resistance;
check **Base spring (%)** there. In generic mode, re-check that centring is off in the base's
own software.

**A wall buzzes, or kicks back like ABS** — see [docs/tuning.md](tuning.md). Short answer:
adjust **Wall bite distance (0–100)** first, then **Wall contact smoothing (ms)**.

**Sequential or PRND hunts sideways after a light touch** — check **Geometry → Sideways freedom
(0–100)**. Older builds forced a zero-width rail in both patterns,
ignoring the saved slot width. Onboard damping and a shorter wall attack improved the recorded
oscillation but did not cure it. Use a nonzero corridor and moderate **Gear-slot side walls
(%)**, then verify at the lever. See the [tuning reference](tuning.md#symptom--dial).

**A fast short-throw shift pulls into the wrong end-stop and reports neutral** — check the
loaded plugin build before changing the tune. Release 0.15.0 predates the tunnel-return fix
merged in [PR #48](https://github.com/Gugic/ab9-shifter-simhub-plugin/pull/48). Install a build
containing that fix and restart SimHub. Pulling newer source does not replace the installed DLL.
New traces include `build=` in the first comment line; it identifies the assembly loaded by
SimHub. Older traces need the version from **Options → About and acknowledgements**.
Retest a fast 5→6 shift while keeping the lever in the 5/6 column. The gear should hold and
rear end-stop contact should push toward neutral. A sideways move through the tunnel can
select another column, so include that motion when interpreting the requested gear.

**The base stays connected but stops moving the lever, and its position freezes** — MOZA
Cockpit shows the position frozen too, and after 30 s of the gate pushing, the log says *The base
has not moved for 30 s*. Only a power cycle brings it back. Save a trace from **Options →
Diagnostics** straight away and keep `Logs\SimHub.txt` from that session: in **Moza AB9** mode its
`AB9 on COMn … reads` lines show the onboard settings the base was running, and its `AB9 wrote`
lines show every change the plugin made to them. The cause is not yet known; see the
[hardware notes](hardware.md#replacement-base-freezes-observed-on-2026-10-25).

**"The AB9 came back in native H-pattern mode"** — the base was switched off and on, and it
started in its firmware gear-shifter mode. The plugin keeps its forces off rather than push
against the base's own gate. Use **Prepare base** under **Options** to return it to flight mode,
then switch **Shifter enabled** back on. Restarting SimHub does the same through the startup
check.

**Everything feels dead, especially the lockout and the detents** — those are constant forces.
Confirm *Measure polarity* reported a result for both push axes rather than "barely moved", and
that overall gain is not near zero.

**Control Mapper sends nothing** — check its feature status in **Base and output**. Use
**Enable Control Mapper and restart SimHub** if disabled, then **Configure Control Mapper**
to configure its output and check that each assigned role still exists. An enabled mapper
without roles needs configuration. Press **Refresh roles** after editing its configuration. For keyboard output,
check the game's keyboard bindings and neutral behavior; for controller output, inspect its
vJoy or bridge device in `joy.cpl`.

**Direct vJoy gears do not register in the game** — check `joy.cpl`: the vJoy device should light button *i*
while gear *i* is held. If it does, the binding is the problem, not the plugin.
## AB9 appears in Linux/AZOM but native setup cannot find it under Wine

Confirm `lsusb -d 346e:1000` and a matching AB9 entry under `/dev/serial/by-id`. An AB9 joystick
in DirectInput proves HID access, not CDC configuration access. Older plugin builds searched
only the Windows USB/usbser registry, which Wine may not populate for the CDC interface.
The Linux build now validates sysfs and maps the exact physical AB9 to its live COM alias.
Discovery logs `AB9 discovery: Wine sysfs /dev/ttyACM… -> COM…` when it succeeds.

Use the build that reads current `dosdevices/com*` aliases directly. Older Linux builds also
required `SerialPort.GetPortNames()` to report the alias, reintroducing a Windows inventory
dependency even when Linux and the prefix had a valid mapping. A regression with COM33 omitted
from that inventory reproduces the old error; filesystem-based discovery still finds the
verified AB9. No new preparation or polarity measurement is needed just to repair discovery.

If no matching COM alias exists, connect the base before starting SimHub and check the prefix's
`dosdevices/com*` mappings. Do not assign an arbitrary port or substitute the R9. If the exact
AB9 port is busy, stop Cockpit/Pit House/AZOM's **AB9** connection; other MOZA devices do not
need to be reconfigured. **Prepare base** and polarity calibration are separate actions that
can change hardware settings/move the lever; discovering or reading the base is not calibration.

## Wine: Measure polarity fails to open the base

Read the AB9 lines in `Logs/SimHub.txt`. `0x80004001` (`E_NOTIMPL` / DirectInput unsupported)
does not establish that another application holds the base. On the measured Wine 11.17 setup,
the AB9's raw-HID interface exposed axes/buttons but no ForceFeedback capability and zero
effect types. The plugin's reset command was consequently unsupported. A read-only capability
query, without acquiring or commanding the base, distinguished this from a busy COM port.

Using Wine's Linux evdev backend for the AB9 exposed eleven effect types, including constant
force, spring and damper. Configure only the SimHub prefix, with SimHub closed, and back up its
`HKLM\System\CurrentControlSet\Services\winebus` key first. For that measured configuration:

| Wine registry location under `…\Services\winebus` | DWORD value |
| --- | --- |
| Root key | `DisableInput=0` (enable Linux input; SDL remained disabled) |
| `Devices\346E/1000` | `Hidraw=0` (AB9 through evdev) |
| `Devices\346E` | `Hidraw=1` (retain raw HID for other MOZA models) |
| `Devices\0001/AB09` | `Hidraw=1` (retain the virtual shifter's raw HID descriptor) |

The slash inside `346E/1000` is part of one subkey name. Preserve explicit raw-HID choices for
other controllers in a shared prefix. Restart the prefix's Wine processes for bus options to
reload; stop games/apps using that prefix first. These settings are local to that prefix and
do not configure a game's separate Proton prefix.

If SimHub was installed by [linux-simracing-utils](https://github.com/srounce/linux-simracing-utils),
its `install.sh` writes `DisableInput=1` again on **every** run, updates included, so the AB9
silently loses its FFB interface after an update. Check the root value after re-running it and
set it back with SimHub closed. From Wine's winebus source (not measured), the table's
`Hidraw=0` for `346E/1000` with evdev disabled leaves Wine no path to expose the AB9 at all,
so it may vanish rather than merely lose FFB. A launcher that re-applies the table before
starting SimHub, with the prefix's Wine processes stopped, keeps it across lsu updates.

Wine may also enumerate an AB9 interface with zero axes/buttons before the usable FFB one.
The Linux build now selects a matching interface that advertises ForceFeedback. Its calibration
failure dialog includes the engine status to distinguish missing FFB from exclusive-access
errors. Finding eleven types proves advertised support only; effect creation, the four polarity
probes and force behavior still require supervised hardware verification. Never mark polarity
confirmed to work around this error. See the [measured record](hardware.md#wine-force-feedback-discovery-2026-11-09).

**Calibration runs, but forward/back probes move the lever left/right** — this is an FFB axis
routing problem, not evidence that the probe is too weak. On the measured Wine evdev setup it
persisted at 10% and 20%; increasing strength did not make Y respond. Use the build with explicit
Wine X/Y force vectors and separate spring condition slots, then repeat the supervised polarity
measurement without raising probe strength. Leave polarity unconfirmed until all four probes
succeed. The UDP gear-output bridge does not participate in calibration. A
generic `inconclusive` result alone cannot distinguish this from other causes, including
centering or probe motion that cancels in the score. See the [axis mismatch record](hardware.md#wine-calibration-axis-mismatch-2026-11-09).
