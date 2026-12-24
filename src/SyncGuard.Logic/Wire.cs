using System;

namespace SyncGuard.Logic
{
    public enum WireMessage : byte
    {
        /// <summary>Free-form UTF-8 text describing the sender's setup. Sent once per session.</summary>
        Hello = 1,

        /// <summary>One part of a state digest table for a tick.</summary>
        Digest = 2,

        /// <summary>One part of a file (a report or a log tail) sent to the host.</summary>
        File = 3,

        /// <summary>The save sender's decision about which fixes are active for the session being loaded.</summary>
        FixSet = 4,

        /// <summary>Was the list of kept saves in 0.6.6; nothing sends or reads it any more.</summary>
        SaveBases = 5,

        /// <summary>Which saves and which of their files the sender keeps, so that the next save can be sent as a difference.</summary>
        SaveHoldings = 6,

        /// <summary>How deep the talent reset is to go that the sender is about to order for one character.</summary>
        RespecPlan = 7,

        /// <summary>The receiver of a reset plan knows it.</summary>
        RespecConfirm = 8,

        /// <summary>The sender of a reset plan calls it off: no command will follow.</summary>
        RespecCancel = 9,

        /// <summary>A copy of a tick message the game sent before a connection broke: a tick number, then the game's own packet.</summary>
        TickCopy = 10,
    }

    /// <summary>
    /// Framing shared by every message this mod sends to another copy of itself.
    /// Layout: 'S' 'G' protocol(1) type(1) payload. A receiver that does not recognise
    /// the magic or the protocol leaves the message alone, so two unrelated mods that
    /// happen to pick the same Photon event code do not corrupt each other.
    /// </summary>
    public static class Wire
    {
        public const byte Magic0 = (byte)'S';
        public const byte Magic1 = (byte)'G';
        public const byte Protocol = 1;
        public const int HeaderSize = 4;

        public static byte[] Frame(WireMessage type, byte[] payload)
        {
            var data = new byte[HeaderSize + payload.Length];
            data[0] = Magic0;
            data[1] = Magic1;
            data[2] = Protocol;
            data[3] = (byte)type;
            Buffer.BlockCopy(payload, 0, data, HeaderSize, payload.Length);
            return data;
        }

        /// <summary>True when the data is one of ours, in a protocol version we understand.</summary>
        public static bool TryReadHeader(byte[] data, int length, out WireMessage type)
        {
            type = default;
            if (length < HeaderSize || data[0] != Magic0 || data[1] != Magic1 || data[2] != Protocol)
            {
                return false;
            }

            type = (WireMessage)data[3];
            return true;
        }

        public static void WriteInt32(byte[] buffer, int offset, int value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
            buffer[offset + 2] = (byte)(value >> 16);
            buffer[offset + 3] = (byte)(value >> 24);
        }

        public static int ReadInt32(byte[] buffer, int offset)
        {
            return buffer[offset] | (buffer[offset + 1] << 8) | (buffer[offset + 2] << 16) | (buffer[offset + 3] << 24);
        }

        public static void WriteUInt16(byte[] buffer, int offset, int value)
        {
            buffer[offset] = (byte)value;
            buffer[offset + 1] = (byte)(value >> 8);
        }

        public static int ReadUInt16(byte[] buffer, int offset)
        {
            return buffer[offset] | (buffer[offset + 1] << 8);
        }

        public static void WriteUInt64(byte[] buffer, int offset, ulong value)
        {
            for (int i = 0; i < 8; i++)
            {
                buffer[offset + i] = (byte)(value >> (8 * i));
            }
        }

        public static ulong ReadUInt64(byte[] buffer, int offset)
        {
            ulong value = 0;
            for (int i = 0; i < 8; i++)
            {
                value |= (ulong)buffer[offset + i] << (8 * i);
            }

            return value;
        }
    }
}
