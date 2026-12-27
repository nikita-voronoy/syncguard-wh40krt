using System;
using System.Collections.Generic;

namespace SyncGuard.Logic
{
    /// <summary>What a transferred file is, so the receiver can name it without trusting a path from the network.</summary>
    public enum FileKind : byte
    {
        /// <summary>The sender's desync report.</summary>
        Report = 1,

        /// <summary>The tail of the sender's game log.</summary>
        GameLog = 2,

        /// <summary>The sender's event journal (flight recorder), compressed.</summary>
        Trace = 3,

        /// <summary>The tail of the sender's game log from the moment a session ended. The part's tick is the tick the session started at.</summary>
        SessionLog = 4,

        /// <summary>The sender's event journal from the moment a session ended, compressed.</summary>
        SessionTrace = 5,

#if !NEXUS
        /// <summary>A signed package with a newer version of the mod.</summary>
        Update = 6,
#endif

        /// <summary>A save that the sender's player has just made, for the other players to keep (SharedSave).</summary>
        SharedSave = 7,
    }

    /// <summary>One network message worth of a file.</summary>
    public sealed class FilePart
    {
        public int Tick;
        public FileKind Kind;
        public int TransferId;
        public int PartIndex;
        public int PartCount;
        public byte[] Data = Array.Empty<byte>();
    }

    /// <summary>A file that has fully arrived.</summary>
    public sealed class ReceivedFile
    {
        public ReceivedFile(int tick, FileKind kind, byte[] content)
        {
            Tick = tick;
            Kind = kind;
            Content = content;
        }

        /// <summary>The desync incident (network tick) the file belongs to.</summary>
        public int Tick { get; }

        public FileKind Kind { get; }

        public byte[] Content { get; }
    }

    /// <summary>
    /// Splits a file into messages and back. Payload layout (after the <see cref="Wire"/> header):
    /// tick(int32) kind(1) transferId(uint16) partIndex(uint16) partCount(uint16) then the bytes.
    /// The receiver never gets a file name: only a kind from a closed list.
    /// </summary>
    public static class FileCodec
    {
        public const int PartHeaderSize = 11;

        /// <summary>24 KB per message keeps the game's own traffic on the same reliable channel responsive.</summary>
        public const int DefaultPartSize = 24 * 1024;

        public static List<byte[]> Encode(int tick, FileKind kind, int transferId, byte[] content, int partSize = DefaultPartSize)
        {
            if (partSize < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(partSize));
            }

            int partCount = Math.Max(1, (content.Length + partSize - 1) / partSize);
            if (partCount > ushort.MaxValue)
            {
                throw new InvalidOperationException("File is too large to send.");
            }

            var parts = new List<byte[]>(partCount);
            for (int part = 0; part < partCount; part++)
            {
                int start = part * partSize;
                int count = Math.Min(partSize, content.Length - start);
                var payload = new byte[PartHeaderSize + count];
                Wire.WriteInt32(payload, 0, tick);
                payload[4] = (byte)kind;
                Wire.WriteUInt16(payload, 5, transferId & 0xFFFF);
                Wire.WriteUInt16(payload, 7, part);
                Wire.WriteUInt16(payload, 9, partCount);
                Buffer.BlockCopy(content, start, payload, PartHeaderSize, count);
                parts.Add(Wire.Frame(WireMessage.File, payload));
            }

            return parts;
        }

        public static bool TryDecode(byte[] framed, int length, out FilePart? part)
        {
            part = null;
            if (!Wire.TryReadHeader(framed, length, out WireMessage type) || type != WireMessage.File)
            {
                return false;
            }

            int payload = length - Wire.HeaderSize;
            if (payload < PartHeaderSize)
            {
                return false;
            }

            int offset = Wire.HeaderSize;
            byte kind = framed[offset + 4];
#if NEXUS
            // Preserve the wire numbers of reports and saves, but reject peer mod packages (kind 6).
            if (kind < (byte)FileKind.Report || (kind > (byte)FileKind.SessionTrace && kind != (byte)FileKind.SharedSave))
#else
            if (kind < (byte)FileKind.Report || kind > (byte)FileKind.SharedSave)
#endif
            {
                return false;
            }

            var result = new FilePart
            {
                Tick = Wire.ReadInt32(framed, offset),
                Kind = (FileKind)kind,
                TransferId = Wire.ReadUInt16(framed, offset + 5),
                PartIndex = Wire.ReadUInt16(framed, offset + 7),
                PartCount = Wire.ReadUInt16(framed, offset + 9),
                Data = new byte[payload - PartHeaderSize],
            };
            if (result.PartCount < 1 || result.PartIndex >= result.PartCount)
            {
                return false;
            }

            Buffer.BlockCopy(framed, offset + PartHeaderSize, result.Data, 0, result.Data.Length);
            part = result;
            return true;
        }
    }

    /// <summary>
    /// Collects file parts per (sender, transfer) until a file is complete. Bounded in both the
    /// number of unfinished transfers and the size of one file, so a misbehaving sender cannot
    /// exhaust memory or disk.
    /// </summary>
    public sealed class FileAssembler
    {
        private const int MaxPending = 16;

        private readonly int _maxFileBytes;
        private readonly List<Pending> _pending = new List<Pending>();

        private sealed class Pending
        {
            public int Sender;
            public int TransferId;
            public int Tick;
            public FileKind Kind;
            public byte[]?[] Parts = Array.Empty<byte[]?>();
            public int Received;
            public int Bytes;
        }

        public FileAssembler(int maxFileBytes = 4 * 1024 * 1024)
        {
            _maxFileBytes = maxFileBytes;
        }

        /// <summary>Adds a part; returns the file once its last part arrives, otherwise null.</summary>
        public ReceivedFile? Add(int sender, FilePart part)
        {
            Pending? pending = null;
            for (int i = 0; i < _pending.Count; i++)
            {
                if (_pending[i].Sender == sender && _pending[i].TransferId == part.TransferId)
                {
                    pending = _pending[i];
                    break;
                }
            }

            if (pending == null)
            {
                if (part.PartCount < 1 || (part.PartCount > 1 && part.Data.Length == 0) || part.PartCount > Math.Max(64, _maxFileBytes / 256))
                {
                    return null;
                }

                if (_pending.Count >= MaxPending)
                {
                    _pending.RemoveAt(0);
                }

                pending = new Pending
                {
                    Sender = sender,
                    TransferId = part.TransferId,
                    Tick = part.Tick,
                    Kind = part.Kind,
                    Parts = new byte[]?[part.PartCount],
                };
                _pending.Add(pending);
            }

            if (part.PartCount != pending.Parts.Length || part.Kind != pending.Kind || part.Tick != pending.Tick
                || pending.Parts[part.PartIndex] != null)
            {
                return null;
            }

            if (pending.Bytes + part.Data.Length > _maxFileBytes)
            {
                _pending.Remove(pending);
                return null;
            }

            pending.Parts[part.PartIndex] = part.Data;
            pending.Received++;
            pending.Bytes += part.Data.Length;
            if (pending.Received < pending.Parts.Length)
            {
                return null;
            }

            _pending.Remove(pending);
            var content = new byte[pending.Bytes];
            int offset = 0;
            for (int i = 0; i < pending.Parts.Length; i++)
            {
                byte[] data = pending.Parts[i]!;
                Buffer.BlockCopy(data, 0, content, offset, data.Length);
                offset += data.Length;
            }

            return new ReceivedFile(pending.Tick, pending.Kind, content);
        }

        public void RemoveSender(int sender)
        {
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                if (_pending[i].Sender == sender)
                {
                    _pending.RemoveAt(i);
                }
            }
        }

        public void Clear()
        {
            _pending.Clear();
        }
    }
}
