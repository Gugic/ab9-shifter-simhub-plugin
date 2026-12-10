# Troubleshooting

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

## Linux and Wine

For **Linux Virtual Controller (UDP)**, check the bridge log and port first, then the
permissions, the game's Proton prefix, Steam Input and the bindings; see the
[Linux guide](linux-virtual-controller.md). `Linux UDP: connected` proves the bridge answers,
not that a game sees the device.

**Native setup cannot find the AB9 under Wine** — confirm `lsusb -d 346e:1000` and an AB9 entry
under `/dev/serial/by-id`, then a `com*` alias for it in the prefix's `dosdevices`. Connect the
base before starting SimHub, and close AZOM's AB9 connection if the port is busy. A successful
match logs `AB9 discovery: Wine sysfs /dev/ttyACM… -> COM…`. Never substitute another port.

**Measure polarity fails to open the base, with `0x80004001`** — Wine is exposing the AB9
through raw HID, which reports no force feedback. Apply the WineBus table in the
[Linux guide](linux-virtual-controller.md#prepare-simhubs-wine-prefix-for-the-ab9) and restart the
prefix. linux-simracing-utils undoes it on every `install.sh` run. Never mark polarity confirmed
to get past this error.

**Under Wine, the forward/back probes move the lever left/right** — an axis-routing problem, not
a weak probe; more strength does not help. Builds with the Linux output send explicit X/Y axes
under Wine. Repeat the measurement and leave polarity unconfirmed until all four probes succeed.
[Measured case](hardware.md#linux-under-wine-2026-11).
