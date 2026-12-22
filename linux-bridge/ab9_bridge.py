#!/usr/bin/env python3
"""AB9 Virtual Shifter: localhost UDP snapshots -> Linux UHID joystick. Stdlib only."""

import argparse
import collections
import ctypes
import dataclasses
import errno
import logging
import os
import select
import signal
import socket
import struct
import sys
import time

LOG = logging.getLogger("ab9-bridge")
DEFAULT_PORT = 29709
TIMEOUT = 0.5
HEARTBEAT = 0.02
WIRE = struct.Struct("<4sBBBBQQHHI")
STATE, ACK, CLOSED = 1, 2, 1
BUTTON_MASK = 0x3FFF
NAME = "AB9 Virtual Shifter"
# Local virtual identity, not a manufacturer's device or an allocated USB VID/PID.
VENDOR, PRODUCT = 0x0001, 0xAB09
# Optional input-only mirror for Wine games which send FFB only to their first
# controller. Wine's VID/PID ordering puts this local virtual identity after MOZA
# (346e), while the original identity and all existing bindings remain intact.
FORZA_NAME, FORZA_VENDOR = "AB9 Virtual Shifter (Forza)", 0x7F09
UHID_DESTROY, UHID_START, UHID_OPEN = 1, 2, 4
UHID_GET_REPORT, UHID_GET_REPORT_REPLY = 9, 10
UHID_CREATE2, UHID_INPUT2, UHID_SET_REPORT, UHID_SET_REPORT_REPLY = 11, 12, 13, 14
CREATE = struct.Struct("=128s64s64sHHIIII4096s")
# Payload structs are packed, but the anonymous union contains uhid_start_req's native
# uint64_t. Its tail padding survives the packed outer struct (4380 bytes on x86-64).
_UNION_ALIGNMENT = ctypes.alignment(ctypes.c_uint64)
EVENT_SIZE = 4 + ((CREATE.size + _UNION_ALIGNMENT - 1) // _UNION_ALIGNMENT) * _UNION_ALIGNMENT
# Joystick, fourteen buttons plus two padding bits, X/Y/Z unsigned 16-bit axes.
# X and Y stay centred for generic joystick classification; only Z carries braking.
DESCRIPTOR = bytes.fromhex(
    "05 01 09 04 a1 01 05 09 19 01 29 0e 15 00 25 01 "
    "75 01 95 0e 81 02 75 02 95 01 81 03 "
    "05 01 09 30 09 31 09 32 15 00 26 ff 7f 75 10 95 03 81 02 c0"
)


@dataclasses.dataclass(frozen=True)
class Packet:
    session: int
    sequence: int
    buttons: int = 0
    brake: int = 0
    kind: int = STATE
    flags: int = 0

    def encode(self):
        return WIRE.pack(b"AB9V", 1, self.kind, self.flags, 0,
                         self.session, self.sequence, self.buttons, self.brake, 0)

    @classmethod
    def decode(cls, data):
        if len(data) != WIRE.size:
            return None
        magic, version, kind, flags, reserved, session, sequence, buttons, brake, tail = WIRE.unpack(data)
        if (magic != b"AB9V" or version != 1 or kind not in (STATE, ACK)
                or flags not in (0, CLOSED) or reserved or tail or not session or not sequence
                or buttons & ~BUTTON_MASK or brake > 32767
                or (flags == CLOSED and (buttons or brake))):
            return None
        # A snapshot is one H/PRND gear or one sequential pulse. Never conflicting gears.
        if buttons and buttons & (buttons - 1):
            return None
        return cls(session, sequence, buttons, brake, kind, flags)


class BridgeState:
    """Pure receiver policy. Only fresh ordered state extends the lease; ACKs are not input."""

    def __init__(self, device):
        self.device = device
        self.session = None
        self.peer = None
        self.sequence = 0
        self.last_received = 0.0
        self.active = False
        self.retired = collections.deque(maxlen=64)

    def expire(self, now):
        if self.active and now - self.last_received >= TIMEOUT:
            self.device.update(0, 0)
            self.active = False
            LOG.warning("Sender timed out after 500 ms; all buttons and handbrake released")
            return True
        return False

    def receive(self, data, peer, now):
        self.expire(now)
        packet = Packet.decode(data)
        if packet is None or packet.kind != STATE or peer[0] != "127.0.0.1":
            return None
        if packet.session in self.retired:
            return None
        same = packet.session == self.session and peer == self.peer
        if same and packet.sequence <= self.sequence:
            return None  # Neither duplicates nor reordered packets renew a stale lease.
        if not same and self.active:
            return None  # One live sender owns the joystick; a second SimHub cannot fight it.
        if not self.active:
            # Also required after timeout/restart. An old delayed gear must never re-arm output.
            if packet.buttons or packet.brake or packet.flags:
                return None
            if not same:
                if self.session is not None:
                    self.retired.append(self.session)
                self.session, self.peer = packet.session, peer
            self.active = True
            LOG.info("Sender connected: %s:%d session=%016x", *peer, packet.session)
        self.sequence = packet.sequence
        self.last_received = now
        self.device.update(packet.buttons, packet.brake)
        if packet.flags == CLOSED:
            self.retired.append(packet.session)
            self.active = False
            self.session, self.peer = None, None
            LOG.info("Sender disabled/disconnected; output released")
            return None
        return dataclasses.replace(packet, kind=ACK).encode()

    def release(self):
        self.device.update(0, 0)
        self.active = False


class DryRunDevice:
    """Diagnostic sink. Does not create or open any input or force-feedback device."""

    def __init__(self):
        self.state = (0, 0)
        LOG.info("Dry run: no kernel joystick is created")

    def update(self, buttons, brake):
        state = (buttons, brake)
        if state != self.state:
            self.state = state
            LOG.info("buttons=%04x brake=%d", buttons, brake)

    def close(self):
        self.update(0, 0)


class UhidDevice:
    """Input-only HID. No PID/FFB reports; no reference to a physical AB9 handle."""

    def __init__(self, path="/dev/uhid", *, forza_alias=False):
        self.fd = os.open(path, os.O_RDWR | os.O_NONBLOCK | os.O_CLOEXEC)
        self.state = (0, 0)
        self.started = False
        try:
            # BUS_VIRTUAL (6), stable physical path + serial and identity across restarts.
            name, vendor = (FORZA_NAME, FORZA_VENDOR) if forza_alias else (NAME, VENDOR)
            physical = b"ab9-virtual-shifter/forza" if forza_alias else b"ab9-virtual-shifter/0"
            unique = b"ab9-virtual-shifter-forza-1" if forza_alias else b"ab9-virtual-shifter-1"
            create = CREATE.pack(name.encode(), physical, unique,
                                 len(DESCRIPTOR), 6, vendor, PRODUCT, 1, 0, DESCRIPTOR)
            self._write(UHID_CREATE2, create)
            deadline = time.monotonic() + 3
            while not self.started:
                if time.monotonic() >= deadline:
                    raise OSError("Kernel did not acknowledge UHID_START within 3 seconds")
                if select.select([self.fd], [], [], 0.05)[0]:
                    self.service()
            LOG.info("Created %s (local virtual identity %04x:%04x); 14 buttons and Z axis",
                     name, vendor, PRODUCT)
        except BaseException:
            os.close(self.fd)  # Closing the descriptor also destroys a partially created device.
            self.fd = None
            raise

    @staticmethod
    def report(buttons, brake):
        return struct.pack("<HHHH", buttons, 16384, 16384, brake)

    def _write(self, kind, payload=b""):
        event = (struct.pack("=I", kind) + payload).ljust(EVENT_SIZE, b"\0")
        if len(event) != EVENT_SIZE or os.write(self.fd, event) != EVENT_SIZE:
            raise OSError("Incomplete UHID event write")

    def _report(self):
        report = self.report(*self.state)
        self._write(UHID_INPUT2, struct.pack("=H", len(report)) + report)

    def refresh(self):
        # Wine may add a hidraw reader while another reader already owns UHID_OPEN.
        # Refresh idle neutral too, without renewing the independent UDP receive lease.
        if self.started:
            self._report()

    def update(self, buttons, brake):
        changed = (buttons, brake) != self.state
        self.state = (buttons, brake)
        if self.started:
            # Repeat full HID state on heartbeat. A new hidraw reader may join while another
            # reader already holds UHID_OPEN, so that notification alone cannot resync it.
            # Identical held bits are not release/press edges; evdev filters unchanged values.
            self._report()
        if changed:
            LOG.debug("buttons=%04x brake=%d", buttons, brake)

    def service(self):
        for _ in range(64):
            try:
                event = os.read(self.fd, EVENT_SIZE)
            except BlockingIOError:
                return
            if not event:
                raise OSError("UHID descriptor closed unexpectedly")
            event = event.ljust(EVENT_SIZE, b"\0")
            kind, = struct.unpack_from("=I", event)
            if kind == UHID_START:
                self.started = True
                self._report()
            elif kind == UHID_OPEN:
                self._report()  # Newly opened hidraw clients get the current held state.
            elif kind == UHID_GET_REPORT:
                request, number, report_type = struct.unpack_from("=IBB", event, 4)
                report = self.report(*self.state) if number == 0 and report_type == 2 else b""
                error = 0 if report else errno.EOPNOTSUPP
                self._write(UHID_GET_REPORT_REPLY, struct.pack("=IHH", request, error, len(report)) + report)
            elif kind == UHID_SET_REPORT:
                request, = struct.unpack_from("=I", event, 4)
                self._write(UHID_SET_REPORT_REPLY, struct.pack("=IH", request, errno.EOPNOTSUPP))
            # No output/feature/FFB capability is advertised; discard any unsolicited output.

    def close(self):
        if self.fd is None:
            return
        try:
            self.update(0, 0)
            self._write(UHID_DESTROY)
        finally:
            os.close(self.fd)
            self.fd = None
            LOG.info("Removed virtual joystick")


class UhidOutputs:
    """One lease drives every input-only mirror, including neutral and cleanup."""

    def __init__(self, forza_alias=False):
        self.devices = []
        try:
            self.devices.append(UhidDevice())
            if forza_alias:
                self.devices.append(UhidDevice(forza_alias=True))
        except BaseException:
            for device in self.devices:
                try:
                    device.close()
                except OSError:
                    LOG.exception("Could not clean up a partially created virtual output")
            raise

    @property
    def fds(self):
        return [device.fd for device in self.devices if device.fd is not None]

    def _all(self, method, *args):
        # A failed mirror must not skip release/close of the others. Propagating
        # the error then tears down the receiver instead of ACKing partial output.
        error = None
        for device in self.devices:
            try:
                getattr(device, method)(*args)
            except OSError as exc:
                if error is None:
                    error = exc
        if error is not None:
            raise error

    def update(self, buttons, brake):
        self._all("update", buttons, brake)

    def refresh(self):
        self._all("refresh")

    def service(self, ready):
        for device in self.devices:
            if device.fd in ready:
                device.service()

    def close(self):
        self._all("close")


def run_bridge(port, dry_run=False, forza_alias=False):
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    device = None
    try:
        # No SO_REUSEADDR: two bridges must not silently split one sender's traffic.
        sock.bind(("127.0.0.1", port))
        sock.setblocking(False)
        device = DryRunDevice() if dry_run else UhidOutputs(forza_alias)
        state = BridgeState(device)
        stopping = False

        def stop(_signal, _frame):
            nonlocal stopping
            stopping = True

        previous = {sig: signal.signal(sig, stop) for sig in (signal.SIGINT, signal.SIGTERM)}
        try:
            LOG.info("Listening on 127.0.0.1:%d; failsafe=500 ms", port)
            next_report = time.monotonic()
            while not stopping:
                readers = [sock] + ([] if dry_run else device.fds)
                ready, _, _ = select.select(readers, [], [], 0.01)
                state.expire(time.monotonic())
                if not dry_run:
                    device.service(ready)
                if sock in ready:
                    for _ in range(64):
                        try:
                            data, peer = sock.recvfrom(WIRE.size + 1)
                        except BlockingIOError:
                            break
                        response = state.receive(data, peer, time.monotonic())
                        if response is not None:
                            try:
                                sock.sendto(response, peer)
                            except BlockingIOError:
                                pass  # Next complete heartbeat is acknowledged again.
                now = time.monotonic()
                if not dry_run and now >= next_report:
                    device.refresh()
                    next_report = now + HEARTBEAT
            state.release()
        finally:
            for sig, handler in previous.items():
                signal.signal(sig, handler)
    finally:
        sock.close()
        if device is not None:
            device.close()


def demo(port, step):
    """Wire-compatible sender, with neutral handshake and ACKs; no physical device access."""
    session = int.from_bytes(os.urandom(8), "little") or 1
    sequence = 0
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
        sock.bind(("127.0.0.1", 0))
        sock.settimeout(0.1)

        def send(buttons=0, brake=0, flags=0):
            nonlocal sequence
            sequence += 1
            packet = Packet(session, sequence, buttons, brake, flags=flags)
            sock.sendto(packet.encode(), ("127.0.0.1", port))
            return packet

        LOG.info("Demo: waiting for bridge on port %d", port)
        deadline = time.monotonic() + 5
        while True:
            packet = send()
            try:
                data, peer = sock.recvfrom(WIRE.size + 1)
                ack = Packet.decode(data)
                if peer == ("127.0.0.1", port) and ack == dataclasses.replace(packet, kind=ACK):
                    break
            except socket.timeout:
                pass
            if time.monotonic() >= deadline:
                raise OSError("No bridge ACK. Start the bridge first and stop other senders.")

        def hold(buttons=0, brake=0, duration=step):
            until = time.monotonic() + duration
            while time.monotonic() < until:
                send(buttons, brake)
                # Drain ACKs so this demonstration also works with long steps.
                sock.setblocking(False)
                try:
                    while True:
                        sock.recvfrom(WIRE.size + 1)
                except BlockingIOError:
                    pass
                time.sleep(HEARTBEAT)

        try:
            for label, button in (("1", 1), ("Neutral", 0), ("2", 2), ("3 (direct)", 3),
                                  ("Reverse", 8), ("Neutral", 0)):
                LOG.info("Demo gear %s", label)
                hold(1 << (button - 1) if button else 0)
            for label, button in (("Sequential up", 9), ("Sequential down", 10)):
                LOG.info("Demo %s", label)
                hold(1 << (button - 1), duration=0.12)
                hold(duration=0.2)
            for label, button in zip("PRND", range(11, 15)):
                LOG.info("Demo PRND %s", label)
                hold(1 << (button - 1))
            hold()
            for value in (0, 8192, 16384, 24576, 32767, 0):
                LOG.info("Demo brake %d", value)
                hold(brake=value)
        finally:
            send(flags=CLOSED)
    LOG.info("Demo finished; output released")


def port_number(text):
    value = int(text)
    if not 1 <= value <= 65535:
        raise argparse.ArgumentTypeError("port must be from 1 to 65535")
    return value


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--port", type=port_number, default=DEFAULT_PORT)
    parser.add_argument("--dry-run", action="store_true", help="log input without creating a joystick")
    parser.add_argument("--forza-alias", action="store_true",
                        help="also create an input-only Forza mirror that sorts after MOZA in Wine")
    parser.add_argument("--demo", action="store_true", help="send simulated gears to a running bridge")
    parser.add_argument("--step", type=float, default=1.0, help="demo step duration in seconds (>=0.1)")
    parser.add_argument("--verbose", action="store_true")
    args = parser.parse_args()
    if args.step < 0.1 or not args.step < float("inf"):
        parser.error("--step must be finite and at least 0.1 seconds")
    if args.demo and args.dry_run:
        parser.error("--demo sends to a separate bridge; --dry-run selects a receiver sink")
    if args.demo and args.forza_alias:
        parser.error("--forza-alias configures the receiver, not the demo sender")
    logging.basicConfig(level=logging.DEBUG if args.verbose else logging.INFO,
                        format="%(asctime)s %(levelname)s %(message)s")
    try:
        if args.demo:
            demo(args.port, args.step)
        else:
            run_bridge(args.port, args.dry_run, args.forza_alias)
    except KeyboardInterrupt:
        return 0
    except (OSError, ValueError) as exc:
        LOG.error("%s", exc)
        if isinstance(exc, PermissionError):
            LOG.error("Grant your user access to /dev/uhid; see docs/linux-virtual-controller.md. Run the bridge as your user.")
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
