import dataclasses
import errno
import os
import pathlib
import select
import shutil
import socket
import struct
import subprocess
import sys
import tempfile
import time
import unittest
from unittest import mock

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
import ab9_bridge as ab9

# The bridge is a Linux program. The protocol and policy tests run anywhere; these need Linux.
LINUX = sys.platform.startswith("linux")


class Sink:
    def __init__(self):
        self.state = (0, 0)
        self.changes = []

    def update(self, buttons, brake):
        if (buttons, brake) != self.state:
            self.state = (buttons, brake)
            self.changes.append(self.state)


class ReceiverTests(unittest.TestCase):
    def setUp(self):
        self.sink = Sink()
        self.bridge = ab9.BridgeState(self.sink)
        self.peer = ("127.0.0.1", 45678)
        self.sequence = 0
        self.send()

    def send(self, button=0, brake=0, now=0.0, session=1, flags=0, peer=None):
        self.sequence += 1
        return self.bridge.receive(ab9.Packet(session, self.sequence, (1 << (button - 1)) if button else 0,
                                             brake, flags=flags).encode(), peer or self.peer, now)

    def test_golden_vector_matches_csharp(self):
        packet = ab9.Packet(0x0102030405060708, 9, 128, 0x1234)
        self.assertEqual(packet.encode().hex(), "4142395601010000080706050403020109000000000000008000341200000000")
        self.assertEqual(ab9.Packet.decode(packet.encode()), packet)

    def test_one_neutral_two_and_direct_two_three_reverse(self):
        for button in (1, 0, 2, 3, 8):
            self.send(button)
            self.assertEqual(self.sink.state, ((1 << (button - 1)) if button else 0, 0))
        self.assertEqual(self.sink.changes, [(1, 0), (0, 0), (2, 0), (4, 0), (128, 0)])

    def test_prnd_including_n_is_held(self):
        for button in range(11, 15):
            self.send(button)
            self.assertEqual(self.sink.state, (1 << (button - 1), 0))

    def test_sequential_up_down_and_refire_with_release_gap(self):
        for button in (9, 10, 9, 9):
            self.send(button, now=0.1)
            count = len(self.sink.changes)
            self.send(button, now=0.12)
            self.assertEqual(len(self.sink.changes), count)
            self.send(now=0.14)
        self.assertEqual(self.sink.changes, [(256, 0), (0, 0), (512, 0), (0, 0),
                                            (256, 0), (0, 0), (256, 0), (0, 0)])

    def test_packet_loss_of_press_or_release_recovers_from_next_snapshot(self):
        self.sequence += 1  # Lost gear-one press.
        self.send(1, now=0.02)
        self.assertEqual(self.sink.state, (1, 0))
        self.sequence += 1  # Lost neutral release.
        self.send(now=0.04)
        self.assertEqual(self.sink.state, (0, 0))

    def test_duplicate_heartbeat_never_double_presses(self):
        self.send(1)
        self.send(1, now=0.1)
        self.assertEqual(self.sink.changes, [(1, 0)])
        self.assertEqual(ab9.Packet.decode(self.send(1, now=0.2)).kind, ab9.ACK)

    def test_reordered_and_duplicate_packets_do_not_change_state_or_extend_lease(self):
        self.send(2, now=0.1)
        old = ab9.Packet(1, self.sequence, 2).encode()
        self.send(3, now=0.2)
        self.assertIsNone(self.bridge.receive(old, self.peer, 0.69))
        self.assertEqual(self.sink.state, (4, 0))
        self.assertTrue(self.bridge.expire(0.701))
        self.assertEqual(self.sink.state, (0, 0))

    def test_timeout_releases_all_buttons_and_axis(self):
        self.send(8, brake=32767, now=0.1)
        self.assertFalse(self.bridge.expire(0.599))
        self.assertTrue(self.bridge.expire(0.601))
        self.assertEqual(self.sink.state, (0, 0))
        self.assertFalse(self.bridge.expire(1.0))

    def test_delayed_newer_gear_cannot_rearm_after_timeout_without_neutral_handshake(self):
        self.send(1)
        self.bridge.expire(0.501)
        self.assertIsNone(self.send(2, now=0.6))
        self.assertEqual(self.sink.state, (0, 0))
        self.assertIsNotNone(self.send(now=0.61))
        self.send(2, now=0.62)
        self.assertEqual(self.sink.state, (2, 0))

    def test_restart_bridge_requires_neutral_before_restoring_full_state(self):
        self.send(3)
        self.bridge.release()
        self.bridge = ab9.BridgeState(self.sink)
        self.assertIsNone(self.send(3, now=0.1))
        self.assertIsNotNone(self.send(now=0.11))
        self.send(3, now=0.12)
        self.assertEqual(self.sink.changes, [(4, 0), (0, 0), (4, 0)])

    def test_restart_simhub_retires_old_session_and_waits_out_crash_lease(self):
        self.send(1)
        self.assertIsNone(self.send(session=2, now=0.1))
        self.assertIsNotNone(self.send(session=2, now=0.501))
        self.send(2, session=2, now=0.51)
        self.assertIsNone(self.send(1, session=1, now=0.52))
        self.assertIsNone(self.send(session=1, now=1.1))
        self.assertEqual(self.sink.state, (0, 0))

    def test_clean_disable_releases_and_new_session_can_start_immediately(self):
        self.send(1)
        self.send(flags=ab9.CLOSED, now=0.1)
        self.assertEqual(self.sink.state, (0, 0))
        self.assertIsNotNone(self.send(session=2, now=0.101))

    def test_lost_disable_packet_still_releases_on_timeout(self):
        self.send(9)
        self.bridge.expire(0.501)
        self.assertEqual(self.sink.state, (0, 0))

    def test_base_loss_and_calibration_pause_clear_everything(self):
        self.send(8, brake=32767)
        self.send(now=0.1)  # ReleaseAll snapshot sent by the existing engine lifecycle.
        self.send(now=0.2)
        self.assertEqual(self.sink.state, (0, 0))

    def test_another_sender_or_ack_cannot_change_input(self):
        self.send(1)
        self.assertIsNone(self.send(2, peer=("127.0.0.1", 45679)))
        self.assertIsNone(self.send(2, peer=("192.0.2.1", 45678)))
        self.assertIsNone(self.bridge.receive(ab9.Packet(1, 100, 128, kind=ab9.ACK).encode(), self.peer, 0.1))
        self.assertEqual(self.sink.state, (1, 0))

    def test_invalid_packets_do_not_extend_lease(self):
        self.send(1)
        valid = ab9.Packet(1, 100).encode()
        invalid = [b"", valid[:-1], valid + b"\0", ab9.Packet(1, 0).encode(), ab9.Packet(0, 10).encode(),
                   ab9.Packet(1, 10, 3).encode(), ab9.Packet(1, 10, 0x4000).encode(),
                   ab9.Packet(1, 10, brake=32768).encode(), ab9.Packet(1, 10, 1, flags=ab9.CLOSED).encode()]
        for index, value in ((0, 0), (4, 2), (5, 3), (6, 2), (7, 1), (28, 1)):
            data = bytearray(valid)
            data[index] = value
            invalid.append(data)
        for data in invalid:
            self.assertIsNone(self.bridge.receive(data, self.peer, 0.49), data)
        self.assertTrue(self.bridge.expire(0.501))


class UhidTests(unittest.TestCase):
    def device(self):
        device = object.__new__(ab9.UhidDevice)
        device.fd, device.state, device.started = 123, (0, 0), True
        device._write = mock.Mock()
        return device

    def test_linux_uapi_sizes_and_report_layout(self):
        self.assertEqual(ab9.CREATE.size, 4372)
        self.assertIn(ab9.EVENT_SIZE, (4376, 4380))  # Native uint64 union alignment differs by ABI.
        self.assertEqual(ab9.UhidDevice.report(128, 32767), bytes.fromhex("800000400040ff7f"))
        self.assertIn(bytes.fromhex("29 0e"), ab9.DESCRIPTOR)  # Fourteen button usages.
        self.assertIn(bytes.fromhex("09 30 09 31 09 32"), ab9.DESCRIPTOR)

    @unittest.skipUnless(LINUX, "Opening a UHID device uses Linux-only os.open flags")
    def test_forza_alias_preserves_descriptor_and_original_identity(self):
        creations = []
        for alias in (False, True):
            with mock.patch.object(ab9.os, "open", return_value=123), \
                    mock.patch.object(ab9.os, "write", return_value=ab9.EVENT_SIZE) as write, \
                    mock.patch.object(ab9.select, "select", return_value=([123], [], [])), \
                    mock.patch.object(ab9.os, "read", side_effect=[struct.pack("=I", ab9.UHID_START),
                                                                  BlockingIOError()]):
                device = ab9.UhidDevice(forza_alias=alias)
                event = write.call_args_list[0].args[1]
                self.assertEqual(struct.unpack_from("=I", event)[0], ab9.UHID_CREATE2)
                creations.append(ab9.CREATE.unpack_from(event, 4))
                self.assertTrue(device.started)
        original, alias = creations
        self.assertEqual(original[:3], (ab9.NAME.encode().ljust(128, b"\0"),
                                       b"ab9-virtual-shifter/0".ljust(64, b"\0"),
                                       b"ab9-virtual-shifter-1".ljust(64, b"\0")))
        self.assertEqual(original[4:7], (6, ab9.VENDOR, ab9.PRODUCT))
        self.assertEqual(alias[0].rstrip(b"\0"), ab9.FORZA_NAME.encode())
        self.assertGreater(alias[5], 0x346E)
        self.assertLess(alias[5], 0x8000)  # Packed Forza VID/PID also fits a signed 32-bit field.
        self.assertEqual(alias[3:5], original[3:5])
        self.assertEqual(alias[6:], original[6:])  # Same product, version and input-only descriptor.
        self.assertNotEqual(alias[1:3], original[1:3])

    @unittest.skipUnless(shutil.which("cc"), "C compiler is optional; used only to verify the installed Linux UAPI")
    def test_binary_layout_matches_the_actual_linux_headers(self):
        source = """#include <linux/uhid.h>
#include <stddef.h>
#include <stdio.h>
int main(void) {
    printf("%zu %zu %zu %d %d", sizeof(struct uhid_event), sizeof(struct uhid_create2_req),
           offsetof(struct uhid_event, u), UHID_CREATE2, UHID_INPUT2);
    return 0;
}
"""
        with tempfile.TemporaryDirectory(prefix="ab9-uapi-") as temporary:
            path = pathlib.Path(temporary)
            (path / "abi.c").write_text(source)
            subprocess.run(["cc", "-Wall", "-Werror", str(path / "abi.c"), "-o", str(path / "abi")],
                           check=True, capture_output=True)
            result = subprocess.run([str(path / "abi")], check=True, capture_output=True, text=True)
        self.assertEqual(result.stdout, f"{ab9.EVENT_SIZE} {ab9.CREATE.size} 4 {ab9.UHID_CREATE2} {ab9.UHID_INPUT2}")

    def test_heartbeats_repeat_held_hid_state_without_inserting_release_press_edges(self):
        device = self.device()
        device.update(1, 123)
        device.update(1, 123)
        self.assertEqual(device._write.call_count, 2)
        self.assertEqual(device._write.call_args_list[0], device._write.call_args_list[1])
        device.update(0, 0)
        self.assertEqual(device._write.call_count, 3)

    def test_idle_hid_refresh_never_renews_the_udp_lease(self):
        device = self.device()
        bridge = ab9.BridgeState(device)
        peer = ("127.0.0.1", 12345)
        bridge.receive(ab9.Packet(1, 1).encode(), peer, 0)
        bridge.receive(ab9.Packet(1, 2, 1).encode(), peer, 0.1)
        for _ in range(10):
            device.refresh()
        self.assertEqual(bridge.last_received, 0.1)
        self.assertTrue(bridge.expire(0.601))
        self.assertEqual(device.state, (0, 0))
        device.refresh()
        device._write.assert_called_with(ab9.UHID_INPUT2, struct.pack("=H", 8) + device.report(0, 0))

    def test_get_report_answers_current_input_without_ffb(self):
        device = self.device()
        device.state = (128, 1234)
        request = struct.pack("=IIBB", ab9.UHID_GET_REPORT, 99, 0, 2)
        with mock.patch.object(ab9.os, "read", side_effect=[request, BlockingIOError()]):
            device.service()
        device._write.assert_called_once_with(ab9.UHID_GET_REPORT_REPLY,
                                             struct.pack("=IHH", 99, 0, 8) + device.report(128, 1234))

    def test_unsupported_feature_or_set_report_is_replied_with_an_error(self):
        device = self.device()
        requests = [struct.pack("=IIBB", ab9.UHID_GET_REPORT, 99, 1, 0),
                    struct.pack("=II", ab9.UHID_SET_REPORT, 100), BlockingIOError()]
        with mock.patch.object(ab9.os, "read", side_effect=requests):
            device.service()
        self.assertEqual(device._write.call_args_list, [
            mock.call(ab9.UHID_GET_REPORT_REPLY, struct.pack("=IHH", 99, errno.EOPNOTSUPP, 0)),
            mock.call(ab9.UHID_SET_REPORT_REPLY, struct.pack("=IH", 100, errno.EOPNOTSUPP))])

    def test_open_resends_held_report_for_new_game_client(self):
        device = self.device()
        device.state = (128, 0)
        with mock.patch.object(ab9.os, "read", side_effect=[struct.pack("=I", ab9.UHID_OPEN), BlockingIOError()]):
            device.service()
        device._write.assert_called_once_with(ab9.UHID_INPUT2, struct.pack("=H", 8) + device.report(128, 0))

    def test_shutdown_releases_then_destroys_and_closes_even_if_destroy_fails(self):
        device = self.device()
        device.state = (128, 100)
        with mock.patch.object(ab9.os, "close") as close:
            device.close()
        self.assertEqual([c.args[0] for c in device._write.call_args_list], [ab9.UHID_INPUT2, ab9.UHID_DESTROY])
        close.assert_called_once_with(123)
        self.assertIsNone(device.fd)

    def test_partial_kernel_write_is_fatal(self):
        device = self.device()
        with mock.patch.object(ab9.os, "write", return_value=1):
            with self.assertRaises(OSError):
                ab9.UhidDevice._write(device, ab9.UHID_INPUT2, b"\0")


class MirroredOutputTests(unittest.TestCase):
    def outputs(self):
        first, alias = mock.Mock(fd=123), mock.Mock(fd=456)
        with mock.patch.object(ab9, "UhidDevice", side_effect=[first, alias]):
            outputs = ab9.UhidOutputs(forza_alias=True)
        return outputs, first, alias

    def test_default_creates_only_the_existing_controller(self):
        with mock.patch.object(ab9, "UhidDevice") as factory:
            outputs = ab9.UhidOutputs()
        factory.assert_called_once_with()
        self.assertEqual(len(outputs.devices), 1)

    def test_both_devices_share_handshake_held_state_and_timeout_clear(self):
        outputs, first, alias = self.outputs()
        state = ab9.BridgeState(outputs)
        peer = ("127.0.0.1", 12345)
        state.receive(ab9.Packet(1, 1).encode(), peer, 0)
        state.receive(ab9.Packet(1, 2, 256, 123).encode(), peer, 0.1)
        outputs.refresh()
        self.assertEqual(state.last_received, 0.1)
        self.assertTrue(state.expire(0.601))
        for device in (first, alias):
            self.assertEqual(device.update.call_args_list,
                             [mock.call(0, 0), mock.call(256, 123), mock.call(0, 0)])
            device.refresh.assert_called_once_with()

    def test_each_hid_descriptor_is_serviced_only_when_ready(self):
        outputs, first, alias = self.outputs()
        self.assertEqual(outputs.fds, [123, 456])
        outputs.service([456])
        first.service.assert_not_called()
        alias.service.assert_called_once_with()

    def test_failed_output_is_not_acknowledged_and_other_output_is_closed(self):
        outputs, first, alias = self.outputs()
        alias.update.side_effect = OSError("mirror lost")
        state = ab9.BridgeState(outputs)
        with self.assertRaisesRegex(OSError, "mirror lost"):
            state.receive(ab9.Packet(1, 1).encode(), ("127.0.0.1", 12345), 0)
        first.close.side_effect = OSError("first cleanup failed")
        with self.assertRaisesRegex(OSError, "first cleanup failed"):
            outputs.close()
        alias.close.assert_called_once_with()

    def test_partial_creation_closes_the_already_created_controller(self):
        first = mock.Mock()
        with mock.patch.object(ab9, "UhidDevice", side_effect=[first, OSError("UHID denied")]):
            with self.assertRaisesRegex(OSError, "UHID denied"):
                ab9.UhidOutputs(forza_alias=True)
        first.close.assert_called_once_with()


class SocketTests(unittest.TestCase):
    @unittest.skipUnless(LINUX, "Runs the bridge as a process and expects a clean exit on SIGTERM")
    def test_real_udp_ack_demo_timeout_and_clean_sigterm(self):
        script = pathlib.Path(ab9.__file__)
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as probe:
            probe.bind(("127.0.0.1", 0))
            port = probe.getsockname()[1]
        receiver = subprocess.Popen([sys.executable, str(script), "--dry-run", "--port", str(port)],
                                    stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        try:
            with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
                sock.bind(("127.0.0.1", 0))
                sock.settimeout(0.05)
                for sequence in range(1, 61):
                    sock.sendto(ab9.Packet(42, sequence).encode(), ("127.0.0.1", port))
                    try:
                        data, _ = sock.recvfrom(100)
                        self.assertEqual(ab9.Packet.decode(data).kind, ab9.ACK)
                        break
                    except socket.timeout:
                        if receiver.poll() is not None:
                            self.fail(receiver.communicate()[0])
                else:
                    self.fail("No UDP handshake")
                for index in (1, 1, 1, 2, 3):
                    sequence += 1
                    sock.sendto(ab9.Packet(42, sequence, 1 << (index - 1)).encode(), ("127.0.0.1", port))
                time.sleep(0.6)  # Check the real receiver timer, not just a fake clock.
                demo = subprocess.run([sys.executable, str(script), "--demo", "--step", "0.1", "--port", str(port)],
                                      capture_output=True, text=True, timeout=10)
                self.assertEqual(demo.returncode, 0, demo.stderr)
            receiver.terminate()
            output, _ = receiver.communicate(timeout=3)
            self.assertEqual(receiver.returncode, 0, output)
            self.assertIn("Sender timed out", output)
            self.assertIn("Sender disabled/disconnected", output)
            self.assertIn("buttons=0080", output)
            self.assertIn("brake=32767", output)
        finally:
            if receiver.poll() is None:
                receiver.kill()
                receiver.communicate()


@unittest.skipUnless(os.environ.get("AB9_DOTNET"), "Set AB9_DOTNET and build tools/LinuxUdpSmoke to test the production C# sender")
class CSharpIntegrationTests(unittest.TestCase):
    def setUp(self):
        self.script = pathlib.Path(ab9.__file__)
        root = self.script.parent.parent
        self.smoke = root / "tools/LinuxUdpSmoke/bin/Release/net8.0/LinuxUdpSmoke.dll"
        self.assertTrue(self.smoke.is_file(), "Build tools/LinuxUdpSmoke -c Release first")
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as sock:
            sock.bind(("127.0.0.1", 0))
            self.port = sock.getsockname()[1]
        self.receiver = self.start_receiver()

    def start_receiver(self):
        return subprocess.Popen([sys.executable, str(self.script), "--dry-run", "--port", str(self.port)],
                                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)

    def tearDown(self):
        if self.receiver.poll() is None:
            self.receiver.terminate()
        self.receiver.communicate(timeout=3)

    def test_production_csharp_transport_and_codec_against_native_receiver(self):
        result = subprocess.run([os.environ["AB9_DOTNET"], str(self.smoke), str(self.port)],
                                capture_output=True, text=True, timeout=10)
        self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        self.receiver.terminate()
        output, _ = self.receiver.communicate(timeout=3)
        for button in (1, 2, 3, 8, 9, 10, 11, 12, 13, 14):
            self.assertIn(f"buttons={1 << (button - 1):04x}", output)
        self.assertIn("brake=32767", output)
        self.assertIn("Sender disabled/disconnected", output)

    @unittest.skipUnless(LINUX, "Waits on the sender's stdout pipe with select(), which Windows supports only for sockets")
    def test_actual_bridge_process_restart_recovers_production_sender(self):
        sender = subprocess.Popen([os.environ["AB9_DOTNET"], str(self.smoke), str(self.port), "--restart"],
                                  stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True)
        try:
            self.assertTrue(select.select([sender.stdout], [], [], 7)[0], "Sender did not finish its handshake")
            marker = sender.stdout.readline().strip()
            self.assertEqual(marker, "RESTART_NOW")
            self.receiver.terminate()
            old, _ = self.receiver.communicate(timeout=3)
            self.assertIn("buttons=0004", old)
            self.receiver = self.start_receiver()
            output, error = sender.communicate(timeout=8)
            self.assertEqual(sender.returncode, 0, output + error)
            self.assertIn("LOST", output)
            self.assertIn("RESTORED", output)
            self.receiver.terminate()
            new, _ = self.receiver.communicate(timeout=3)
            self.assertIn("buttons=0004", new)
            self.assertIn("buttons=0000", new)
        finally:
            if sender.poll() is None:
                sender.kill()
            sender.communicate()


if __name__ == "__main__":
    unittest.main()
