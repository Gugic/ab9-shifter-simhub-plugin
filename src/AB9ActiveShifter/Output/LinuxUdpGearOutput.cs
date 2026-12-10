using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using AB9ActiveShifter.Core;

namespace AB9ActiveShifter.Output
{
    /// <summary>Optional engine-clock service. No worker may keep a stalled engine's state alive.</summary>
    public interface IServicedGearOutput
    {
        void Service();
    }

    /// <summary>Nonblocking datagrams, also faked by the hardware-free output tests.</summary>
    public interface ILinuxUdpTransport
    {
        void Open(string address, int port);
        void Send(byte[] packet);
        int Receive(byte[] buffer);
        void Close();
    }

    public sealed class LinuxUdpTransport : ILinuxUdpTransport
    {
        private Socket _socket;
        private IPEndPoint _target;
        private EndPoint _source = new IPEndPoint(IPAddress.Any, 0);

        public void Open(string address, int port)
        {
            if (address != "127.0.0.1" || port < 1 || port > 65535)
                throw new ArgumentException("Linux UDP output requires 127.0.0.1 and a port from 1 to 65535.");
            Close();
            _target = new IPEndPoint(IPAddress.Loopback, port);
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                socket.Blocking = false;
                socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                _socket = socket;
            }
            catch { socket.Dispose(); throw; }
        }

        public void Send(byte[] packet)
        {
            if (_socket.SendTo(packet, _target) != packet.Length) throw new SocketException();
        }

        public int Receive(byte[] buffer)
        {
            if (!_socket.Poll(0, SelectMode.SelectRead)) return 0;
            try
            {
                int count = _socket.ReceiveFrom(buffer, ref _source);
                return _target.Equals(_source) ? count : 0;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.WouldBlock) { return 0; }
            // Oversize datagrams are rejected, including on Windows/Wine where recvfrom throws.
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.MessageSize) { return 0; }
        }

        public void Close() { if (_socket != null) _socket.Dispose(); _socket = null; }
    }

    /// <summary>
    /// Full snapshots on changes and every 20 ms, serviced by the existing engine only.
    /// A recent bridge acknowledgement is required before publishing input. A reconnect starts
    /// neutral; GearOutputConnection then restores only a currently valid held gear. Sequential
    /// pulses are never queued for replay. The bridge has its own independent 500 ms failsafe.
    /// </summary>
    public sealed class LinuxUdpGearOutput : IGearOutput, IHandbrakeOutput, IServicedGearOutput
    {
        private readonly object _sync = new object();
        private readonly string _address;
        private readonly int _port;
        private readonly ILinuxUdpTransport _transport;
        private readonly Func<long> _now;
        private readonly byte[] _send = new byte[LinuxUdpProtocol.PacketSize];
        private readonly byte[] _receive = new byte[LinuxUdpProtocol.PacketSize + 1];
        private readonly ulong[] _sentSequences = new ulong[64];
        private readonly long[] _sentTimes = new long[64];
        private ulong _session, _sequence, _lastAck;
        private long _ackSentAt, _nextSend;
        private ushort _buttons, _brake;
        private bool _open, _connected;

        public LinuxUdpGearOutput(string address, int port, ILinuxUdpTransport transport = null, Func<long> now = null)
        {
            _address = address; _port = port;
            _transport = transport ?? new LinuxUdpTransport();
            var clock = Stopwatch.StartNew();
            _now = now ?? (() => clock.ElapsedMilliseconds);
        }

        public bool IsConnected { get { lock (_sync) { return _connected; } } }
        public bool HandbrakeAvailable { get { return IsConnected; } }
        public string LastError { get; private set; } = "Waiting for the Linux UDP bridge.";

        public bool Connect()
        {
            lock (_sync)
            {
                if (_connected) return true;
                if (_open) return false; // Service continues the neutral handshake, without reopening.
                try
                {
                    _transport.Open(_address, _port);
                    _open = true;
                    _session = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0) | 1UL;
                    _sequence = _lastAck = 0;
                    _buttons = _brake = 0;
                    Array.Clear(_sentSequences, 0, _sentSequences.Length);
                    LastError = "Waiting for a reply from Linux UDP bridge at " + _address + ":" + _port + ".";
                    SendState();
                }
                catch (Exception ex) { Fail(ex); }
                return false;
            }
        }

        public void Service()
        {
            lock (_sync)
            {
                if (!_open) return;
                long now = _now();
                try
                {
                    // Bound receive work even if another local process floods the socket.
                    for (int i = 0; i < 16; i++)
                    {
                        int count = _transport.Receive(_receive);
                        if (count == 0) break;
                        byte kind, flags; ulong session, sequence; ushort buttons, brake;
                        if (!LinuxUdpProtocol.TryRead(_receive, count, out kind, out flags, out session, out sequence, out buttons, out brake)
                            || kind != LinuxUdpProtocol.Ack || flags != 0 || session != _session || sequence <= _lastAck) continue;
                        int slot = (int)(sequence % 64);
                        if (_sentSequences[slot] != sequence || now - _sentTimes[slot] >= LinuxUdpProtocol.TimeoutMs) continue;
                        _lastAck = sequence;
                        _ackSentAt = _sentTimes[slot]; // A delayed/buffered ACK cannot renew a stale lease.
                        _connected = true;
                        LastError = null;
                    }
                    if (_connected && now - _ackSentAt >= LinuxUdpProtocol.TimeoutMs)
                    {
                        _connected = false;
                        _buttons = _brake = 0;
                        LastError = "Linux UDP bridge reply timed out; output cleared. Reconnecting.";
                    }
                    if (now >= _nextSend) SendState();
                }
                catch (Exception ex) { Fail(ex); }
            }
        }

        public bool CheckConnection() { Service(); return IsConnected; }

        public void SetGear(int gear)
        {
            lock (_sync)
            {
                if (!_connected) return;
                ushort next = (ushort)((gear >= 1 && gear <= 8) || (gear >= 11 && gear <= 14) ? 1 << (gear - 1) : 0);
                if (_buttons == next) return;
                _buttons = next;
                TrySend();
            }
        }

        public void SetButton(int button, bool down)
        {
            lock (_sync)
            {
                if (!_connected || (button != 9 && button != 10)) return;
                ushort bit = (ushort)(1 << (button - 1));
                ushort next = down ? bit : (ushort)(_buttons & ~bit);
                if (next == _buttons) return;
                _buttons = next;
                TrySend();
            }
        }

        public void SetHandbrake(int value)
        {
            lock (_sync)
            {
                if (!_connected) return;
                ushort next = (ushort)HandbrakeModel.AxisValue(value, 0, 32767);
                if (_brake == next) return;
                _brake = next;
                // Coalesce analog motion to 50 Hz; releases and all button edges go immediately.
                if (next == 0 || _now() >= _nextSend) TrySend();
            }
        }

        private void SendState(byte flags = 0)
        {
            if (_sequence == ulong.MaxValue) throw new InvalidOperationException("UDP sequence exhausted; reconnect output.");
            LinuxUdpProtocol.Write(_send, LinuxUdpProtocol.State, flags, _session, ++_sequence, _buttons, _brake);
            _transport.Send(_send);
            long now = _now();
            int slot = (int)(_sequence % 64);
            _sentSequences[slot] = _sequence;
            _sentTimes[slot] = now;
            _nextSend = now + LinuxUdpProtocol.HeartbeatMs;
        }

        private void TrySend() { try { SendState(); } catch (Exception ex) { Fail(ex); } }

        private void Fail(Exception ex)
        {
            _connected = false;
            _buttons = _brake = 0;
            LastError = "Linux UDP output: " + ex.Message;
            _transport.Close();
            _open = false; // GearOutputConnection owns the bounded retry schedule.
        }

        public void ReleaseAll()
        {
            lock (_sync)
            {
                _buttons = _brake = 0;
                if (_open) TrySend(); // Works from the watchdog, including before the first ACK.
            }
        }

        public void Disconnect()
        {
            lock (_sync)
            {
                _buttons = _brake = 0;
                if (_open)
                {
                    try { SendState(LinuxUdpProtocol.Closed); } catch { }
                    _transport.Close();
                }
                _open = _connected = false;
                LastError = "Linux UDP output is disabled.";
            }
        }
    }
}
