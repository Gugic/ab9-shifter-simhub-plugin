# Linux Virtual Controller (UDP)

This output sends the plugin's existing gear decisions from SimHub under Wine to an independent
Linux process. The process exposes **AB9 Virtual Shifter**, an input-only HID joystick with
14 buttons and a handbrake Z axis. It needs neither a Windows vJoy driver, Control Mapper nor
Arduino. It does not open the AB9, write forces, change calibration or alter force limits.
The existing [safety and preparation requirements](safety.md) still apply to the physical base.

## Architecture and choice of kernel interface

```text
AB9 -> existing detection/state machines -> IGearOutput / IHandbrakeOutput
    -> LinuxUdpGearOutput -> UDP 127.0.0.1:29709 -> ab9_bridge.py -> /dev/uhid
    -> HID joystick (hidraw + evdev, optionally joydev) -> Wine/Proton -> game bindings
```

The bridge uses Python 3.9+ and only the standard library; it runs natively on Linux, outside
every Wine prefix. There is no bridge compilation or pip dependency. The sender compiles into
the existing .NET Framework 4.8 plugin. The bridge never advertises force-feedback capability.
The name, physical path, serial and local virtual identity `0006:0001:AB09` are fixed. The
VID/PID are a local virtual identity, not an allocated USB product or a manufacturer's device.
Device node numbers and game enumeration order can still change after restart.
The optional `--forza-alias` adds a second input-only identity; it never replaces this one.

Both kernel interfaces are viable. [uinput](https://docs.kernel.org/input/uinput.html) produces
evdev devices directly and is simpler for applications consuming Linux input events. It does
not itself provide a HID report descriptor or a hidraw node.
[UHID](https://docs.kernel.org/hid/uhid.html) registers a HID device with a real joystick
descriptor, giving Wine a hidraw path as well as Linux input events. This is why this
implementation chooses UHID. The [Wine bus implementation](https://github.com/wine-mirror/wine/blob/master/dlls/winebus.sys/bus_udev.c)
has both hidraw and Linux-input paths. Better compatibility is an engineering inference from
those paths, **not a claim that the four target games were tested**.

## Build the plugin

From the repository root, with .NET SDK 8:

```bash
dotnet build AB9ActiveShifter.sln -c Release -p:UseSimHubStubs=true -p:EnableWindowsTargeting=true
```

This cross-compiles the complete plugin, including WPF XAML. On Windows with SimHub installed,
omit `UseSimHubStubs` to compile against the real SDK. Stop SimHub before replacing
`AB9ActiveShifter.dll` in its installation inside the SimHub Wine prefix. The built DLL is
`src/AB9ActiveShifter/bin/Release/AB9ActiveShifter.dll` (no `net48` path component).
Do not copy `build/refs` DLLs into SimHub: they are build references only.

## Grant permissions once, run as your user

The bridge needs read/write access to `/dev/uhid`. Wine/Steam also need access to the generated
hidraw and input nodes. The sample rules grant UHID creation to a dedicated group and attach
desktop `uaccess` ACLs to this joystick's nodes. UHID access permits creating arbitrary virtual
HID devices, so keep that group limited to trusted local users.

**The following are optional manual administrator steps. The program installs no rules,
services or modules.** Review [the sample rules](../linux-bridge/70-ab9-virtual-shifter.rules.example)
before running them:

```bash
sudo modprobe uhid
sudo groupadd -f ab9-shifter
sudo usermod -aG ab9-shifter "$USER"
sudo install -m 0644 linux-bridge/70-ab9-virtual-shifter.rules.example /etc/udev/rules.d/70-ab9-virtual-shifter.rules
sudo udevadm control --reload-rules
sudo udevadm trigger --subsystem-match=misc --sysname-match=uhid
```

Log out and back in so group membership takes effect. Then check `id`,
`ls -l /dev/uhid`, `test -r /dev/uhid` and `test -w /dev/uhid`. Start the bridge **without sudo**.
If UHID is a module and not loaded at boot, your administrator can optionally add `uhid` to a
modules-load configuration; nothing in this project does that automatically.

Restart the bridge after installing the rules so its new hidraw/input nodes receive the ACLs.
Use `getfacl /dev/hidrawN /dev/input/eventN` on the actual nodes if Steam cannot open them.
`uaccess` is for the active local desktop seat. A headless service needs a separately reviewed
group rule for this device's nodes. No systemd service is installed or required. Flatpak Steam,
containers, SELinux and other confinement may impose additional device or network permissions;
host ACLs alone do not bypass those policies.

## Start and configure

In one terminal on Linux:

```bash
python3 linux-bridge/ab9_bridge.py --port 29709
```

Leave it running while playing. Ctrl+C or SIGTERM releases output and destroys the joystick.
Closing the UHID descriptor also removes it after an abrupt process exit. A second bridge on
the same port fails with a clear bind error rather than sharing packets.

In SimHub, select **Options → Base and output → Output → Linux Virtual Controller (UDP)**
(on first run, the controls are on Setup). **Address** is localhost `127.0.0.1`;
**UDP port** is editable, default `29709`, range `1–65535`. Commit a port edit by leaving
the text field. Match it to the bridge's `--port`. Endpoint and output choice are rig settings:
they survive SimHub restarts and profile switches and are excluded from exported profiles.

Finish setup after the existing polarity requirements are satisfied, then enable **Shifter
enabled**. Setup checks endpoint configuration; runtime **Linux UDP: connected** requires a
recent bridge acknowledgement. That acknowledgement proves the receiver accepted packets,
not that a game has bound the device. The diagnostic `--dry-run` receiver also acknowledges.
Firmware **Moza AB9 native H-Pattern** does not run any plugin output.

## Button and axis mapping

| Logical input | Joystick button, one based | Behavior |
| --- | --- | --- |
| Gears 1–7 | 1–7 | Held until a different gear or neutral |
| H-pattern Reverse | 8 | Held; independent of gate mirroring |
| H-pattern Neutral | No button | Releases the held gear |
| Sequential up / down | 9 / 10 | Existing engine pulse length, default 120 ms |
| PRND P / R / N / D | 11 / 12 / 13 / 14 | Exactly one held, including N |
| Handbrake | Z axis, `0–32767` | Released = zero, full pull = maximum |

H patterns with fewer gears use their existing subset. Neutral has no separate H button.
The two fixed X/Y axes stay at `16384`; they aid generic joystick classification and should
not be bound to steering or pedals. Some tools number buttons from zero: button 1 is then
button 0, and sequential up/down are 8/9. Handbrake uses the existing `0–10000` logical scale
internally, converted to the HID range. Its travel, curves and release-to-arm model are unchanged.
Control Mapper remains button-only. Direct vJoy still uses its existing driver/axis mapping.

## Hardware-free demonstration and diagnostics

Keep SimHub output disabled while running the demo; the receiver allows one live sender.
With the bridge running, in another terminal:

```bash
python3 linux-bridge/ab9_bridge.py --demo --port 29709
```

The demo runs 1 → Neutral → 2 → 3 → Reverse → Neutral, sequential up/down, all PRND positions
and graduated braking, then releases everything. It never opens a physical controller.
To test just networking without UHID permissions or creating any device:

```bash
python3 linux-bridge/ab9_bridge.py --dry-run --port 29709
# In another terminal:
python3 linux-bridge/ab9_bridge.py --demo --step 0.2 --port 29709
```

`--verbose` adds changed button/axis reports for the real joystick. For localhost traffic,
`ss -lun` should show `127.0.0.1:29709`; `tcpdump -i lo udp port 29709` can distinguish absent
sender packets from absent ACKs. No DNS, remote bind or vJoy driver call is used by this backend.

With the real bridge, locate its nodes by name rather than assuming `js0`:

```bash
rg -n -A 8 -B 2 'AB9 Virtual Shifter' /proc/bus/input/devices
ls /dev/input/by-id/
evtest /dev/input/eventN
jstest /dev/input/jsN
udevadm info --query=property --name=/dev/input/eventN
```

Replace `N` with the discovered number. `evtest` and `jstest` are optional distro packages.
`jstest` additionally needs the kernel's `joydev` interface; lack of a `jsN` node does not mean
hidraw/evdev failed. Do not use `evtest --grab` while testing a game. During the demo, expect
one press and release per stroke, all zero on neutral/exit, and Z reaching its full range.

## Wine, Proton, SDL and Steam Input

1. Start the bridge before Steam/game startup; many games enumerate controllers only once.
2. Verify the device and demo on Linux first. Test `wine control joy.cpl` using the **SimHub
   prefix** to distinguish Wine enumeration from plugin logic.
3. Test separately in the **game's prefix with its selected Proton version**, ideally through
   Steam's launch environment. Seeing it in SimHub's prefix does not prove the Proton runtime
   has the same permissions or device paths. Do not start a Steam-managed game prefix using
   a different system Wine while the game runs.
4. Set the game's Steam **Properties → Controller** override to **Disable Steam Input** as a
   controlled first test; restart the game. The intended path is a generic HID/DirectInput
   joystick, not an emulated Xbox controller. Steam Input may filter, remap or consume generic
   devices. Valve's [developer guidance](https://partner.steamgames.com/doc/features/steam_controller/steam_input_gamepad_emulation_bestpractices)
   treats racing wheels/flight sticks differently from generic gamepad remapping.
5. If Linux sees input but Proton does not, check hidraw/event-node ACLs and the Steam sandbox,
   then collect a per-game log with `PROTON_LOG=1 %command%`. Record Proton version and whether
   enumeration uses hidraw or SDL/evdev; compare one setting at a time. Prefix-specific Wine
   bus registry overrides can hide a working path, so record and review existing overrides.

### Forza controller order

Some Horizon configurations send wheel FFB only when the wheel is **Device 1**; see
[MOZA's Forza guidance](https://support.mozaracing.com/en/support/solutions/articles/70000683812-forza-horizon-6-telemetry-settings-control-mapping-setup-guide).
The tested Wine runtime enumerates the original local virtual VID `0001` before MOZA `346E`.
Legacy joystick IDs do not establish that enumeration order. If this puts the wheel second,
you can keep the existing controller for other games and add a mirror for Forza:

```bash
python3 linux-bridge/ab9_bridge.py --port 29709 --forza-alias
```

This adds **AB9 Virtual Shifter (Forza)**, local virtual identity `0006:7F09:AB09`, which sorts
after MOZA in Wine's VID/PID ordering. It has the same fourteen buttons and Z axis, and no
FFB capability. Both outputs share the same UDP lease, release and reconnect policy.
The original controller's identity and existing bindings are preserved. Without the option,
only the original controller is created.

Close the game before changing its prefix configuration. In **only the Forza Wine prefix**,
hide the original **AB9 Virtual Shifter** and physical **Gudsen MOZA AB9 FFB Base** through
Wine's joystick control panel (the equivalent settings are those two `REG_SZ=disabled` values
under `HKCU\Software\Wine\DirectInput\Joysticks`). Keep **AB9 Virtual Shifter (Forza)** visible.
Do not hide the physical base in SimHub's prefix: SimHub still needs it for the gate forces.
Bind the Forza mirror's buttons instead of the original virtual device's buttons. The wheel
continues to provide steering and FFB. Restart the game with its steering-wheel rim already
fitted and verify the wheel is first and both FFB and shifter input work together.

Use the sample udev rules for both identities, or verify the mirror's actual event/hidraw
node ACLs in your setup. Its name and identity are fixed across receiver restarts, so ordinary
use does not require toggling devices at game startup. This targets the observed Wine ordering;
another runtime, input API or additional controllers may require a separate order check.

Validation on 2026-11-22 with a MOZA R9 wheel base confirmed **R9 as Device 1 with wheel FFB
and AB9 sequential shifting working together**, with the wheel's rim fitted before startup.
The Xodus Nexus runtime was `11.0-experimental-g86b2e622`. Order and instance GUIDs also survived
a receiver restart in metadata checks. See the [measured record](hardware.md#forza-controller-ordering-observed-on-linux-2026-11-22).
H-pattern, analog handbrake and other game/runtime combinations need their own acceptance checks.

The same runtime loses FFB when saving input bindings live, even if the bound input
is unchanged and R9 remains Device 1 with correct saved FFB routing. A full **Forza-only
restart** restored forces while retaining the bindings and leaving SimHub running. Complete
all binding edits and save before that restart. The mirror solves the measured ordering issue;
a no-restart correction for this separate live-edit symptom has not been verified.

The [SDL joystick API](https://wiki.libsdl.org/SDL2/CategoryJoystick) can enumerate general
joysticks; the [GameController API](https://wiki.libsdl.org/SDL2/CategoryGameController) requires
gamepad mappings and is not proof of DirectInput compatibility. An unmapped shifter need not
appear as an Xbox gamepad. Avoid adding a gamepad mapping just to make a controller tester
happy: it can change button semantics or introduce a second virtual controller. Driver filters,
Steam Input and different Proton versions can expose either one device, no device or duplicate
paths. Compare Linux device names with `joy.cpl`, remove only this shifter's duplicate game
bindings, then retest. Stable HID identity does not guarantee a stable device index.

## Per-game binding and acceptance procedure

These are manual test procedures; the specific Forza sequential/FFB validation is recorded
above, and does not certify other configurations. Menus and capabilities can change by game
version. Save a separate custom control profile before testing.

| Game | Binding procedure | Acceptance and limits |
| --- | --- | --- |
| Assetto Corsa | In Controls, choose wheel/custom input, enable H-shifter use for an H-pattern car, and bind gear 1–7 and Reverse to buttons 1–8. For a sequential car/profile bind shift up/down to 9/10. Bind Z only if using the analog handbrake profile. | Test a car that uses the selected gearbox. Check 1 → Neutral → 2 and Reverse while stationary, then direct 2 → 3. Paddle/sequential cars may ignore direct H bindings. |
| Assetto Corsa Competizione | In Controls create a custom wheel profile and bind gear up/down to 9/10. Use the plugin's Sequential profile. | Verify one shift per stroke and re-arm before a second stroke. Direct H gears and PRND are not promised: bind them only if the installed game exposes those actions. The bridge cannot add a gearbox/input action absent from the game. |
| Assetto Corsa EVO | In Settings → Controls select the virtual shifter device, where available, and bind individual shifter gears/Reverse for an H car or up/down for a sequential car; bind handbrake Z where exposed. | Restart after creating the bridge, check the selected device tab and verify both a held gear and released neutral. [Kunos describes DirectInput controller support](https://assettocorsa.gg/assetto-corsa-evo/), but this does not certify a custom UHID device under Proton. |
| Forza Horizon 6 | Create a custom wheel profile; use manual transmission/H-shifter controls only where available, binding gears 1–7/Reverse to 1–8. Otherwise test sequential 9/10. Check wheel/pedals and shifter bindings together before driving. | Multi-device profiles need manual bindings and device-order verification. PRND support is not assumed. A virtual shifter recognized in Windows controller settings may still be ignored by the game's device filtering. |

For every game, repeat with Steam Input disabled, record Proton/game versions, restart SimHub
and the bridge, and verify bindings survived. Test master-off and AB9 loss while stationary:
the virtual button display must clear. Kill the sender/demo and check release after 500 ms.
Restart the bridge: the device disappears/reappears; restart a game that cannot hotplug it.
Do not run physical force or calibration tests automatically.

### FH6, multiple USB devices and Device 1

[Forza's official device guidance](https://support.forza.net/hc/en-us/articles/51674028831251-FH6-Supported-Wheels-and-Devices)
states that FH6 sends force feedback to the device registered as **Device 1**, and requires a
custom wheel profile for separately connected devices. A shifter enumerated first can therefore
take that slot from the steering wheel, even though this virtual device has no FFB capability.

With the game closed, stop the bridge and temporarily disconnect other nonessential controllers.
Connect the steering wheel directly, establish its steering binding, then start the bridge and
add shifter bindings. Reopen the game as necessary and verify which device the steering action
uses. Reconnect pedals/other devices one at a time and recheck. This is a diagnostic procedure,
not a guaranteed way to force enumeration order under Proton. `js0`, SDL index 0 and FH6
Device 1 are different concepts. This backend neither combines devices nor redirects wheel FFB.
[Forza's Steam input-mapping guide](https://support.forza.net/hc/en-us/articles/51642975681427-Forza-Horizon-6-on-Wheel-Wheel-Input-on-Steam)
also documents zero-based mapping indices; do not mistake an index offset for an extra press.

## Protocol v1 and failure behavior

Every datagram is exactly **32 bytes**, integers little endian. No native-struct serialization.

| Offset | Size | Meaning |
| --- | --- | --- |
| 0 | 4 | ASCII `AB9V` |
| 4 | 1 | Version `1` |
| 5 | 1 | Kind: state `1`, acknowledgement `2` |
| 6 | 1 | Flags: `0`, or orderly close `1` with zero input |
| 7 | 1 | Reserved, zero |
| 8 | 8 | Nonzero random sender session |
| 16 | 8 | Nonzero increasing sequence, starts at 1; no wrap |
| 24 | 2 | Complete buttons, bits 0–13 = buttons 1–14 |
| 26 | 2 | Handbrake `0–32767` |
| 28 | 4 | Reserved, zero |

At most one button may be held. ACKs echo accepted input with kind 2. Unknown versions,
reserved bits, truncated/oversize packets, invalid axes, multiple simultaneous buttons and
wrong endpoints are ignored. This is trusted-localhost transport, not an authenticated remote
control protocol. Keep both processes in the same network namespace.

The sender sends changed buttons/releases immediately and complete state every **20 ms** while
the engine services the backend. Analog motion is coalesced to the same rate, with immediate
zero. There is no background heartbeat thread that can keep a stalled engine's gear alive.
Network operations are nonblocking; receive work is bounded. Socket failures use the existing
output reconnect backoff. A recent ACK is required before any input is published; stale or
replayed ACKs do not renew health. ACK age uses the original send timestamp.

The receiver clears buttons and Z after **500 ms** without newer valid state (timer resolution
10 ms plus OS scheduling). Duplicate or reordered packets cannot renew that lease. The bridge
also refreshes the current HID report every 20 ms, including idle neutral, so a newly opened
Wine/hidraw reader receives released Z even when no sender is connected. This HID refresh
never renews the UDP lease. Startup,
timeout recovery and receiver restart require a neutral handshake before input. Only one live
session owns the controller; after an unclean SimHub exit a new session waits for the old lease
to expire. An orderly close frees it immediately. Recently retired sessions are rejected;
the history is bounded to 64 entries. Sender restart creates a new random session.

After handshake, the existing connection manager republishes the **current usable** H/PRND
state; no gear is restored while the base is missing, paused or calibrating. Handbrake has to
be released again. Sequential pulses are not replayed after restart. Full snapshots repair a
lost press/release while the state is still current and cannot duplicate a held press. If an
entire short sequential pulse **or its entire released re-fire gap** is lost, a shift may be
missed/merged; UDP snapshots do not guarantee exactly-once events. No stale shift queue is
replayed later. A lost final release is repaired by the next heartbeat or the timeout.

AB9 loss, calibration, native pauses and free-stick handbrake clearing use the existing
`ReleaseAll`/axis-zero paths. Master-off, output replacement and finalization additionally
close the sender. The bridge stays enumerated while only the sender is disconnected. Bridge
shutdown sends zero then UHID_DESTROY; even on an I/O exception its file descriptor is closed.

## Automated verification

```bash
# Existing regression tests plus UDP tests; no Windows UI or hardware required:
dotnet test tests/AB9ActiveShifter.Portable.Tests -c Release
# Real production sender used by the optional cross-language integration tests:
dotnet build tools/LinuxUdpSmoke -c Release
AB9_DOTNET=dotnet python3 -m unittest discover -s linux-bridge/tests -v
```

The portable project compiles the actual pure production sources and all existing test files
on .NET 8. It does not load SimHub, WPF, vJoy or SharpDX. Windows still runs the original net48
test project. A preset JSON hash has distinct pinned expectations for each runtime's double
serialization; its source data and force settings are unchanged.

Python tests cover receiver policy with a fake clock, the UHID binary layout/control requests
with fake file descriptors, real UDP, timeout, demo shutdown, the production C# socket/codec
and a real bridge process restart. The latter tests use `--dry-run`, so **they do not prove
kernel joystick creation or game compatibility**. Checks on a physical AB9 under Wine are
recorded in [hardware.md](hardware.md#wine-cdc-discovery-2026-11-09).
