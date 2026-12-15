using System;
using System.Collections.Generic;
using System.IO;
using AB9ActiveShifter.Core;
using AB9ActiveShifter.Output;
using Newtonsoft.Json;
using Xunit;

namespace AB9ActiveShifter.Tests
{
    public class LinuxUdpOutputTests
    {
        private sealed class Transport : ILinuxUdpTransport
        {
            public readonly List<byte[]> Sent = new List<byte[]>();
            public readonly Queue<byte[]> Replies = new Queue<byte[]>();
            public bool AutoAck = true;
            public bool FailSend;
            public int Opens, Closes;
            public void Open(string address, int port) { Opens++; }
            public void Close() { Closes++; Replies.Clear(); }
            public void Send(byte[] packet)
            {
                if (FailSend) throw new IOException("simulated socket failure");
                byte[] copy = (byte[])packet.Clone();
                Sent.Add(copy);
                if (AutoAck && copy[6] == 0)
                {
                    copy = (byte[])copy.Clone();
                    copy[5] = LinuxUdpProtocol.Ack;
                    Replies.Enqueue(copy);
                }
            }
            public int Receive(byte[] buffer)
            {
                if (Replies.Count == 0) return 0;
                byte[] packet = Replies.Dequeue();
                Array.Copy(packet, buffer, packet.Length);
                return packet.Length;
            }
            public byte[] Last { get { return Sent[Sent.Count - 1]; } }
            public int Buttons { get { return Last[24] | Last[25] << 8; } }
            public int Brake { get { return Last[26] | Last[27] << 8; } }
        }

        private long _now;
        private LinuxUdpGearOutput Connected(Transport transport)
        {
            var output = new LinuxUdpGearOutput("127.0.0.1", 29709, transport, () => _now);
            Assert.False(output.Connect());
            output.Service();
            Assert.True(output.IsConnected);
            return output;
        }

        private const int UpBit = 1 << (GearOutputConnection.SequentialUpButton - 1);

        private GearOutputConnection Connection(LinuxUdpGearOutput output)
        {
            var connection = new GearOutputConnection(cfg => output);
            connection.Configure(new EngineConfig { OutputMode = GearOutputMode.LinuxUdp });
            return connection;
        }

        // One engine tick in the engine's own order: service the output, then step the pulse.
        private static void Tick(GearOutputConnection connection, long nowMs, int shift, bool baseOpen = true, int held = 0)
        {
            connection.Poll(nowMs, baseOpen, held);
            if (baseOpen) connection.StepPulse(nowMs, shift, 300);
        }

        // The bridge's first answer, to the newest snapshot it has been sent.
        private static void AcknowledgeLast(Transport transport)
        {
            byte[] ack = (byte[])transport.Last.Clone();
            ack[5] = LinuxUdpProtocol.Ack;
            transport.Replies.Enqueue(ack);
            transport.AutoAck = true;
        }

        [Fact]
        public void WireFormatHasAFixedGoldenVectorSharedWithTheNativeBridge()
        {
            var packet = new byte[32];
            LinuxUdpProtocol.Write(packet, 1, 0, 0x0102030405060708UL, 9, 0x80, 0x1234);
            Assert.Equal("4142395601010000080706050403020109000000000000008000341200000000",
                BitConverter.ToString(packet).Replace("-", "").ToLowerInvariant());
            byte kind, flags; ulong session, sequence; ushort buttons, brake;
            Assert.True(LinuxUdpProtocol.TryRead(packet, 32, out kind, out flags, out session, out sequence, out buttons, out brake));
            Assert.Equal(0x0102030405060708UL, session);
            Assert.Equal((ushort)128, buttons);
            Assert.Equal((ushort)0x1234, brake);
        }

        [Theory]
        [InlineData(4, 2)] // version
        [InlineData(5, 3)] // kind
        [InlineData(6, 2)] // flags
        [InlineData(7, 1)] // reserved
        [InlineData(25, 64)] // button 15
        [InlineData(27, 128)] // analog overflow
        [InlineData(28, 1)] // reserved tail
        public void MalformedDatagramsAreRejected(int index, byte value)
        {
            var packet = new byte[32];
            LinuxUdpProtocol.Write(packet, 1, 0, 1, 1, 0, 0);
            packet[index] = value;
            byte kind, flags; ulong session, sequence; ushort buttons, brake;
            Assert.False(LinuxUdpProtocol.TryRead(packet, 32, out kind, out flags, out session, out sequence, out buttons, out brake));
        }

        [Fact]
        public void GearOneNeutralTwoAndDirectTwoThreeAreCompleteSnapshots()
        {
            var transport = new Transport();
            var output = Connected(transport);
            foreach (int gear in new[] { 1, 0, 2, 3, 8, 0 })
            {
                output.SetGear(gear);
                Assert.Equal(gear == 0 ? 0 : 1 << (gear - 1), transport.Buttons);
            }
        }

        [Theory]
        [InlineData(11)]
        [InlineData(12)]
        [InlineData(13)]
        [InlineData(14)]
        public void PrndIncludingNeutralHoldsItsDedicatedButton(int gear)
        {
            var transport = new Transport();
            var output = Connected(transport);
            output.SetGear(gear);
            _now = 20;
            output.Service();
            Assert.Equal(1 << (gear - 1), transport.Buttons);
        }

        [Theory]
        [InlineData(9)]
        [InlineData(10)]
        public void SequentialPressAndReleaseAreIdempotentAndNotQueued(int button)
        {
            var transport = new Transport();
            var output = Connected(transport);
            output.SetButton(button, true);
            int count = transport.Sent.Count;
            output.SetButton(button, true);
            Assert.Equal(count, transport.Sent.Count);
            Assert.Equal(1 << (button - 1), transport.Buttons);
            output.SetButton(button, false);
            Assert.Equal(0, transport.Buttons);
            output.SetButton(button, false);
            Assert.Equal(count + 1, transport.Sent.Count);
        }

        [Fact]
        public void ADroppedSnapshotIsRepairedByACompleteHeartbeat()
        {
            var transport = new Transport();
            var output = Connected(transport);
            output.SetGear(2); // Imagine this datagram was lost; the next carries all buttons.
            int count = transport.Sent.Count;
            _now = 19; output.Service();
            Assert.Equal(count, transport.Sent.Count);
            _now = 20; output.Service();
            Assert.Equal(count + 1, transport.Sent.Count);
            Assert.Equal(2, transport.Buttons);
        }

        [Fact]
        public void NoBridgeReplyMeansNoInputAndNoReopenStorm()
        {
            var transport = new Transport { AutoAck = false };
            var output = new LinuxUdpGearOutput("127.0.0.1", 29709, transport, () => _now);
            var connection = new GearOutputConnection(cfg => output);
            connection.Configure(new EngineConfig { OutputMode = GearOutputMode.LinuxUdp });
            for (_now = 0; _now < 5000; _now++) connection.Poll(_now, true, 3);
            Assert.False(output.IsConnected);
            Assert.Equal(1, transport.Opens);
            Assert.All(transport.Sent, packet => Assert.Equal(0, packet[24] | packet[25]));
        }

        [Fact]
        public void BridgeRestartClearsAndRehandshakesThenRepublishesAFreshHeldGear()
        {
            var transport = new Transport();
            var output = new LinuxUdpGearOutput("127.0.0.1", 29709, transport, () => _now);
            var connection = new GearOutputConnection(cfg => output);
            connection.Configure(new EngineConfig { OutputMode = GearOutputMode.LinuxUdp });
            connection.Poll(0, true, 3);
            _now = 1;
            Assert.True(connection.Poll(1, true, 3));
            Assert.Equal(4, transport.Buttons);
            transport.Replies.Clear();
            transport.AutoAck = false;
            _now = 501;
            connection.Poll(_now, true, 3);
            Assert.False(output.IsConnected);
            Assert.Equal(0, transport.Buttons);
            transport.AutoAck = true;
            _now = 521; connection.Poll(_now, true, 3); // Neutral accepted by restarted receiver.
            _now = 522;
            Assert.True(connection.Poll(_now, true, 3));
            Assert.Equal(4, transport.Buttons);
        }

        [Fact]
        public void ShiftsMadeBeforeTheHandshakeStaySilentAfterItAndANewShiftStillPulses()
        {
            // The review's timeline: a 300 ms pulse, upshifts at 10 and 200 ms while the bridge has
            // not answered, and its first ACK at 210 ms. The re-press the second upshift queued used
            // to put button 9 down at 220 ms, a shift nobody made after the bridge came up.
            var transport = new Transport { AutoAck = false };
            var output = new LinuxUdpGearOutput("127.0.0.1", 29709, transport, () => _now);
            var connection = Connection(output);
            for (_now = 0; _now < 300; _now++)
            {
                if (_now == 210) AcknowledgeLast(transport);
                Tick(connection, _now, _now == 10 || _now == 200 ? 1 : 0);
                Assert.Equal(_now >= 210, output.IsConnected);
            }
            Assert.All(transport.Sent, packet => Assert.Equal(0, (packet[24] | packet[25] << 8) & UpBit));

            for (; _now < 700; _now++)
            {
                Tick(connection, _now, _now == 300 ? 1 : 0);
                Assert.Equal(_now < 600 ? UpBit : 0, transport.Buttons & UpBit);
            }
        }

        [Fact]
        public void AHeldGearIsStillRepublishedAfterTheHandshakeAndAfterALeaseLoss()
        {
            var transport = new Transport { AutoAck = false };
            var output = new LinuxUdpGearOutput("127.0.0.1", 29709, transport, () => _now);
            var connection = Connection(output);
            for (_now = 0; _now < 2500; _now++)
            {
                if (_now == 210 || _now == 2000) AcknowledgeLast(transport);
                if (_now == 600) transport.AutoAck = false; // The bridge stops answering.
                Tick(connection, _now, 0, true, 3);
                if (_now < 210 || (_now >= 1200 && _now < 2000))
                {
                    Assert.False(output.IsConnected);
                    Assert.Equal(0, transport.Buttons);
                }
                else if (_now < 1000 || _now >= 2000)
                {
                    Assert.True(output.IsConnected);
                    Assert.Equal(4, transport.Buttons);
                }
            }
        }

        [Fact]
        public void APulsePendingAtABaseLossIsNotPressedWhenTheBaseReturns()
        {
            var transport = new Transport { AutoAck = false };
            var output = new LinuxUdpGearOutput("127.0.0.1", 29709, transport, () => _now);
            var connection = Connection(output);
            for (_now = 0; _now < 1000; _now++)
            {
                if (_now == 1) AcknowledgeLast(transport);
                // Two upshifts 10 ms apart leave a re-press pending for 130 ms; the base drops at 120.
                if (_now == 120) connection.ReleaseAll();
                bool baseOpen = _now < 120 || _now >= 500;
                Tick(connection, _now, _now == 100 || _now == 110 ? 1 : 0, baseOpen);
                if (_now >= 120) Assert.Equal(0, transport.Buttons & UpBit);
            }
            Assert.True(output.IsConnected);
        }

        [Fact]
        public void DelayedOrReplayedAcknowledgementsCannotKeepOutputAlive()
        {
            var transport = new Transport();
            var output = Connected(transport);
            output.SetGear(4);
            transport.AutoAck = false;
            _now = 501; output.Service();
            Assert.False(output.IsConnected);
            Assert.Equal(0, transport.Buttons);
        }

        [Fact]
        public void AStillFreshBufferedAckDoesNotSilentlyClearAHeldGear()
        {
            var transport = new Transport();
            var output = Connected(transport);
            _now = 20;
            output.SetGear(3); // ACK is buffered while the loop is briefly delayed.
            _now = 510; // Initial ACK expired, but the buffered ACK is only 490 ms old.
            output.Service();
            Assert.True(output.IsConnected);
            Assert.Equal(4, transport.Buttons);
        }

        [Fact]
        public void BaseLossAndDisableUseUnconditionalClearIncludingAnalogAndPulses()
        {
            var transport = new Transport();
            var output = Connected(transport);
            output.SetButton(9, true);
            output.SetHandbrake(32767);
            output.ReleaseAll(); // Existing engine's AB9 loss/calibration/pause path.
            Assert.Equal(0, transport.Buttons);
            Assert.Equal(0, transport.Brake);
            _now = 20; output.Service();
            Assert.Equal(0, transport.Buttons);
            output.SetGear(8);
            output.Disconnect(); // Existing master-off/finalization path.
            Assert.False(output.IsConnected);
            Assert.Equal(LinuxUdpProtocol.Closed, transport.Last[6]);
            Assert.Equal(0, transport.Buttons);
            int count = transport.Sent.Count;
            _now = 1000; output.Service();
            Assert.Equal(count, transport.Sent.Count);
        }

        [Fact]
        public void SimHubRestartCreatesANewNeutralSession()
        {
            var first = new Transport();
            var output = Connected(first);
            output.SetGear(1);
            byte[] old = first.Last;
            output.Disconnect();
            var second = new Transport();
            Connected(second);
            Assert.NotEqual(BitConverter.ToUInt64(old, 8), BitConverter.ToUInt64(second.Last, 8));
            Assert.Equal(0, second.Buttons);
        }

        [Fact]
        public void SocketFailureUsesTheExistingConnectionBackoff()
        {
            var transport = new Transport { FailSend = true };
            var output = new LinuxUdpGearOutput("127.0.0.1", 29709, transport, () => _now);
            var connection = new GearOutputConnection(cfg => output);
            connection.Configure(new EngineConfig { OutputMode = GearOutputMode.LinuxUdp });
            for (_now = 0; _now < 1000; _now++) connection.Poll(_now, false, 0);
            Assert.Equal(1, transport.Opens);
            connection.Poll(1000, false, 0);
            Assert.Equal(2, transport.Opens);
        }

        [Fact]
        public void HandbrakeIsClampedAndItsReleaseIsImmediate()
        {
            var transport = new Transport();
            var output = Connected(transport);
            output.SetHandbrake(5000);
            _now = 20; output.Service();
            Assert.Equal(16384, transport.Brake);
            output.SetHandbrake(50000);
            _now = 40; output.Service();
            Assert.Equal(32767, transport.Brake);
            output.SetHandbrake(-1);
            Assert.Equal(0, transport.Brake);
        }

        [Fact]
        public void LinuxSettingsPersistAsMachineFactsAndDoNotTravelInSharedProfiles()
        {
            var settings = new ShifterSettings { OutputMode = GearOutputMode.LinuxUdp, LinuxUdpPort = 30000 };
            var restored = JsonConvert.DeserializeObject<ShifterSettings>(JsonConvert.SerializeObject(settings));
            Assert.Equal(GearOutputMode.LinuxUdp, restored.OutputMode);
            Assert.Equal(30000, restored.ToEngineConfig().LinuxUdpPort);
            Assert.Equal("127.0.0.1", restored.ToEngineConfig().LinuxUdpAddress);
            foreach (string name in new[] { "LinuxUdpAddress", "LinuxUdpPort" })
            {
                Assert.True(ProfileTransfer.IsMachineFact(name));
                Assert.False(ProfileTransfer.IsTuning(name));
            }
            var target = new ShifterSettings();
            ProfileTransfer.CopyMachineFacts(settings, target);
            Assert.Equal(30000, target.LinuxUdpPort);
            Assert.Equal(GearOutputMode.LinuxUdp, target.OutputMode);
        }

        [Fact]
        public void IrrelevantRoleAndVjoyEditsDoNotReconnectLinuxOutput()
        {
            var before = new EngineConfig { OutputMode = GearOutputMode.LinuxUdp };
            var after = new EngineConfig { OutputMode = GearOutputMode.LinuxUdp, VJoyDeviceId = 4, Pattern = GatePattern.Prnd };
            after.ControlMapperRoles[1] = "ignored";
            Assert.False(GearOutputConfig.OutputChanged(before, after));
            after.LinuxUdpPort++;
            Assert.True(GearOutputConfig.OutputChanged(before, after));
            Assert.True(GearOutputConfig.OutputChanged(before, new EngineConfig()));
        }
    }
}
