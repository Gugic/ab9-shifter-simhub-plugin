using System;

namespace AB9ActiveShifter.Core
{
    /// <summary>Version 1 full-state datagrams. All integers are little endian; no native layout.</summary>
    public static class LinuxUdpProtocol
    {
        public const int DefaultPort = 29709;
        public const int PacketSize = 32;
        public const int HeartbeatMs = 20;
        public const int TimeoutMs = 500;
        public const byte State = 1;
        public const byte Ack = 2;
        public const byte Closed = 1;
        public const ushort ButtonMask = 0x3fff;

        public static void Write(byte[] data, byte kind, byte flags, ulong session, ulong sequence, ushort buttons, ushort brake)
        {
            if (data == null || data.Length != PacketSize) throw new ArgumentException("A datagram is exactly 32 bytes.");
            Array.Clear(data, 0, data.Length);
            data[0] = (byte)'A'; data[1] = (byte)'B'; data[2] = (byte)'9'; data[3] = (byte)'V';
            data[4] = 1; data[5] = kind; data[6] = flags;
            WriteNumber(data, 8, session, 8);
            WriteNumber(data, 16, sequence, 8);
            WriteNumber(data, 24, buttons, 2);
            WriteNumber(data, 26, brake, 2);
        }

        public static bool TryRead(byte[] data, int count, out byte kind, out byte flags,
            out ulong session, out ulong sequence, out ushort buttons, out ushort brake)
        {
            kind = flags = 0; session = sequence = 0; buttons = brake = 0;
            if (data == null || count != PacketSize || data.Length < count
                || data[0] != 'A' || data[1] != 'B' || data[2] != '9' || data[3] != 'V'
                || data[4] != 1 || (data[5] != State && data[5] != Ack)
                || data[6] > Closed || data[7] != 0 || ReadNumber(data, 28, 4) != 0) return false;
            kind = data[5]; flags = data[6];
            session = ReadNumber(data, 8, 8); sequence = ReadNumber(data, 16, 8);
            buttons = (ushort)ReadNumber(data, 24, 2); brake = (ushort)ReadNumber(data, 26, 2);
            return session != 0 && sequence != 0 && (buttons & ~ButtonMask) == 0 && brake <= 32767
                && (buttons == 0 || (buttons & (buttons - 1)) == 0)
                && (flags != Closed || (buttons == 0 && brake == 0));
        }

        private static void WriteNumber(byte[] data, int offset, ulong value, int count)
        {
            for (int i = 0; i < count; i++) data[offset + i] = (byte)(value >> (8 * i));
        }

        private static ulong ReadNumber(byte[] data, int offset, int count)
        {
            ulong value = 0;
            for (int i = 0; i < count; i++) value |= (ulong)data[offset + i] << (8 * i);
            return value;
        }
    }
}
