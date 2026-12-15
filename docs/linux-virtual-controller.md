# Linux Virtual Controller (UDP)

SimHub can run on Linux under Wine, but vJoy and Control Mapper cannot reach a game outside
SimHub's prefix. This output sends the plugin's gear decisions over loopback UDP to
`linux-bridge/ab9_bridge.py`, a native Linux program that creates **AB9 Virtual Shifter**: an
input-only HID joystick with 14 buttons and a handbrake Z axis. Every Wine/Proton prefix and
native game sees it as an ordinary controller. The bridge never opens the AB9, writes forces
or changes calibration; the [safety requirements](safety.md) still apply to the base.

```text
AB9 -> plugin in SimHub (Wine) -> UDP 127.0.0.1:29709 -> ab9_bridge.py -> /dev/uhid
    -> HID joystick (hidraw + evdev) -> game's Wine/Proton prefix -> game bindings
```

The bridge needs Python 3.9+ and only the standard library. It uses
[UHID](https://docs.kernel.org/hid/uhid.html) rather than uinput because UHID gives Wine a real
HID descriptor and a hidraw node as well as evdev. Its identity `0006:0001:AB09` is fixed and
local, not an allocated USB product.

## Prepare SimHub's Wine prefix for the AB9

Over Wine's raw-HID path the AB9 reports no force feedback, so **Measure polarity** fails with
`0x80004001`. Route the AB9 through Wine's evdev backend instead. With SimHub closed and the
prefix's Wine processes stopped, back up `HKLM\System\CurrentControlSet\Services\winebus` and set
these DWORDs in **SimHub's prefix only**:

| Location under `…\Services\winebus` | Value |
| --- | --- |
| Root key | `DisableInput=0` (enable Linux input; SDL stays disabled) |
| `Devices\346E/1000` | `Hidraw=0` (AB9 through evdev) |
| `Devices\346E` | `Hidraw=1` (keep raw HID for other MOZA devices) |
| `Devices\0001/AB09` | `Hidraw=1` (keep the virtual shifter's raw HID descriptor) |

`346E/1000` is one subkey name. If SimHub was installed by
[linux-simracing-utils](https://github.com/srounce/linux-simracing-utils), its `install.sh`
writes `DisableInput=1` again on every run, updates included; re-apply the table afterwards.

Nothing else needs configuring for the base. Under Wine the plugin finds the AB9's CDC port
through sysfs (`346E:1000`, `cdc_acm`, interface `00`) and matches it to the prefix's
`dosdevices/com*` alias, so **Prepare base** works as on Windows; R9 and AB6 are excluded.
Force effects use explicit X/Y axes under Wine, which its evdev path needs to keep the two axes
apart. Polarity still has to be measured on the rig, all four probes.

## Build and install the plugin

Use a release that includes this output, or build from the repository root with .NET SDK 8:

```bash
dotnet build AB9ActiveShifter.sln -c Release -p:UseSimHubStubs=true -p:EnableWindowsTargeting=true
```

With SimHub stopped, copy `src/AB9ActiveShifter/bin/Release/AB9ActiveShifter.dll` into the
SimHub folder inside its prefix. Never copy the `build/refs` DLLs.

## Permissions

The bridge needs read/write access to `/dev/uhid`; Wine and Steam need access to the joystick's
hidraw and input nodes. Nothing in this project installs rules. Review
[the sample rules](../linux-bridge/70-ab9-virtual-shifter.rules.example) first:

```bash
sudo modprobe uhid
sudo groupadd -f ab9-shifter
sudo usermod -aG ab9-shifter "$USER"
sudo install -m 0644 linux-bridge/70-ab9-virtual-shifter.rules.example /etc/udev/rules.d/70-ab9-virtual-shifter.rules
sudo udevadm control --reload-rules
sudo udevadm trigger --subsystem-match=misc --sysname-match=uhid
```

Log out and back in, then start the bridge **without sudo**. UHID access can create arbitrary
HID devices, so keep the group to trusted users. If your distribution already grants `uaccess`
on `/dev/uhid`, skip the group and keep only the node rules. Flatpak Steam and other sandboxes
can need their own device permissions.

## Run the bridge and select the output

```bash
python3 linux-bridge/ab9_bridge.py --port 29709
```

Keep it running while playing; Ctrl+C or SIGTERM releases everything and removes the joystick.
Start it before the game, since many games enumerate controllers once.

In SimHub select **Options → Base and output → Output → Linux Virtual Controller (UDP)** (on
Setup during first run). **Address** is `127.0.0.1`; **UDP port** defaults to `29709` and must
match `--port`. Both are rig settings and never travel in an exported profile. **Linux UDP:
connected** means the bridge acknowledged recent packets, not that a game has bound the device.

| Input | Button (one-based) | Behaviour |
| --- | --- | --- |
| Gears 1–7 | 1–7 | Held until another gear or neutral |
| Reverse | 8 | Held |
| Sequential up / down | 9 / 10 | Pulsed |
| PRND P / R / N / D | 11–14 | Exactly one held |
| Handbrake | Z axis `0–32767` | Released = 0 |

This is the same layout as vJoy. Tools that count from zero show sequential up/down as 8/9. The
X/Y axes stay centred and should not be bound.

## Check it without a game

With SimHub's output disabled and the bridge running, play every button and the full Z range,
then release everything:

```bash
python3 linux-bridge/ab9_bridge.py --demo --port 29709
```

`--dry-run` instead of a real bridge tests networking alone and creates no device. Find the
joystick by name rather than assuming `js0`, for example with `evtest` or
`grep -A8 'AB9 Virtual Shifter' /proc/bus/input/devices`, and check `wine control joy.cpl` in the
game's prefix.

## Games

Known to work with Assetto Corsa, Assetto Corsa Competizione, Assetto Corsa EVO and Forza
Horizon 6. Bind the buttons in each game as you would vJoy's. If the game does not see the
device, disable Steam Input for it first, then check the node ACLs and the game's own Proton
prefix; seeing the device in SimHub's prefix proves nothing about another prefix.

**Forza Horizon 6** sends wheel FFB only to **Device 1**, and Wine lists the virtual shifter's
VID `0001` before MOZA's `346E`, so the wheel can lose its FFB. Start the bridge with
`--forza-alias` to add **AB9 Virtual Shifter (Forza)** at `0006:7F09:AB09`, which sorts after the
wheel. In the Forza prefix only, hide **AB9 Virtual Shifter** and the physical AB9 in Wine's
joystick control panel, and bind the mirror. Do not hide the AB9 in SimHub's prefix. If Forza
later loses wheel FFB, check that its saved FFB destination is still the wheel; saving bindings
inside the game can also drop FFB until Forza alone is restarted.

## Protocol v1 and failure behaviour

Every datagram is **32 bytes**, little endian:

| Offset | Size | Meaning |
| --- | --- | --- |
| 0 | 4 | ASCII `AB9V` |
| 4 | 1 | Version `1` |
| 5 | 1 | Kind: state `1`, acknowledgement `2` |
| 6 | 1 | Flags: `0`, or orderly close `1` with zero input |
| 7 | 1 | Reserved, zero |
| 8 | 8 | Nonzero random sender session |
| 16 | 8 | Increasing sequence, from 1 |
| 24 | 2 | Buttons, bits 0–13 = buttons 1–14, at most one set |
| 26 | 2 | Handbrake `0–32767` |
| 28 | 4 | Reserved, zero |

It is trusted-localhost transport, not an authenticated remote protocol. The sender sends
changes at once and the full state every 20 ms from the engine's own tick, so a stalled engine
cannot keep a gear alive. The bridge ACKs each accepted snapshot, ignores malformed, duplicate
or reordered packets, and clears every button and Z after **500 ms** without a newer one. A new
session starts neutral; after reconnecting, the plugin republishes a usable held gear but never
replays a sequential pulse. A whole lost sequential pulse can miss a shift; UDP snapshots are
not exactly-once events.

## Tests

```bash
dotnet test tests/AB9ActiveShifter.Portable.Tests -c Release
dotnet build tools/LinuxUdpSmoke -c Release
AB9_DOTNET=dotnet python3 -m unittest discover -s linux-bridge/tests -v
```

The portable project runs the pure production sources and every existing test on .NET 8. The
bridge tests drive the real C# sender against the real receiver in `--dry-run`, so they do not
prove kernel device creation or game recognition. On other systems the three tests that start
the bridge process or open UHID are skipped. Measurements on a physical AB9 are in
[hardware.md](hardware.md#linux-under-wine-2026-11).
