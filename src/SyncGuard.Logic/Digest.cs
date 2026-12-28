using System;
using System.Collections.Generic;

namespace SyncGuard.Logic
{
    /// <summary>A digest table plus, for every key, a human-readable name of the thing it stands for.</summary>
    internal sealed class LocalDigest
    {
        private readonly Dictionary<ulong, string> _labels = new Dictionary<ulong, string>();

        public LocalDigest(int tick)
        {
            Table = new DigestTable(tick);
        }

        public DigestTable Table { get; }

        public void Add(string key, string label, ulong value)
        {
            ulong hashedKey = Fnv.Hash64(key);
            Table.Set(hashedKey, value);
            _labels[hashedKey] = label;
        }

        public string Label(ulong key)
        {
            return _labels.TryGetValue(key, out string? label) ? label : "?";
        }
    }

    /// <summary>
    /// A table of (thing, hash of its state) pairs taken on one tick.
    /// Two players build it the same way on the same tick; the keys whose values differ
    /// name exactly the objects whose state has diverged.
    /// </summary>
    public sealed class DigestTable
    {
        private readonly SortedDictionary<ulong, ulong> _entries = new SortedDictionary<ulong, ulong>();

        public DigestTable(int tick)
        {
            Tick = tick;
        }

        public int Tick { get; }

        public int Count => _entries.Count;

        public IEnumerable<KeyValuePair<ulong, ulong>> Entries => _entries;

        public void Set(ulong key, ulong value)
        {
            _entries[key] = value;
        }

        public bool TryGet(ulong key, out ulong value)
        {
            return _entries.TryGetValue(key, out value);
        }

        public static DigestDiff Compare(DigestTable mine, DigestTable theirs)
        {
            var diff = new DigestDiff();
            foreach (KeyValuePair<ulong, ulong> entry in mine._entries)
            {
                if (!theirs._entries.TryGetValue(entry.Key, out ulong other))
                {
                    diff.OnlyMine.Add(entry.Key);
                }
                else if (other != entry.Value)
                {
                    diff.Different.Add(entry.Key);
                }
            }

            foreach (KeyValuePair<ulong, ulong> entry in theirs._entries)
            {
                if (!mine._entries.ContainsKey(entry.Key))
                {
                    diff.OnlyTheirs.Add(entry.Key);
                }
            }

            return diff;
        }
    }

    public sealed class DigestDiff
    {
        /// <summary>Present on both sides with different state.</summary>
        public List<ulong> Different { get; } = new List<ulong>();

        /// <summary>Exists only on this machine.</summary>
        public List<ulong> OnlyMine { get; } = new List<ulong>();

        /// <summary>Exists only on the other machine.</summary>
        public List<ulong> OnlyTheirs { get; } = new List<ulong>();

        public bool IsEmpty => Different.Count == 0 && OnlyMine.Count == 0 && OnlyTheirs.Count == 0;
    }

    /// <summary>One network message worth of a digest table.</summary>
    public sealed class DigestPart
    {
        public int Tick;
        public int PartIndex;
        public int PartCount;
        public ulong[] Keys = Array.Empty<ulong>();
        public ulong[] Values = Array.Empty<ulong>();
    }

    /// <summary>
    /// Payload layout (after the <see cref="Wire"/> header):
    /// tick(int32) partIndex(uint16) partCount(uint16) entryCount(uint16) then entryCount * (key uint64, value uint64).
    /// </summary>
    public static class DigestCodec
    {
        public const int PartHeaderSize = 10;
        public const int EntrySize = 16;

        /// <summary>1500 entries is 24 KB, well under what a single reliable Photon event carries comfortably.</summary>
        public const int DefaultEntriesPerPart = 1500;

        public static List<byte[]> Encode(DigestTable table, int entriesPerPart = DefaultEntriesPerPart)
        {
            if (entriesPerPart < 1 || entriesPerPart > ushort.MaxValue)
            {
                throw new ArgumentOutOfRangeException(nameof(entriesPerPart));
            }

            var keys = new List<ulong>(table.Count);
            var values = new List<ulong>(table.Count);
            foreach (KeyValuePair<ulong, ulong> entry in table.Entries)
            {
                keys.Add(entry.Key);
                values.Add(entry.Value);
            }

            int partCount = Math.Max(1, (keys.Count + entriesPerPart - 1) / entriesPerPart);
            if (partCount > ushort.MaxValue)
            {
                throw new InvalidOperationException("Digest table is too large to send.");
            }

            var parts = new List<byte[]>(partCount);
            for (int part = 0; part < partCount; part++)
            {
                int start = part * entriesPerPart;
                int count = Math.Min(entriesPerPart, keys.Count - start);
                var payload = new byte[PartHeaderSize + count * EntrySize];
                Wire.WriteInt32(payload, 0, table.Tick);
                Wire.WriteUInt16(payload, 4, part);
                Wire.WriteUInt16(payload, 6, partCount);
                Wire.WriteUInt16(payload, 8, count);
                for (int i = 0; i < count; i++)
                {
                    int offset = PartHeaderSize + i * EntrySize;
                    Wire.WriteUInt64(payload, offset, keys[start + i]);
                    Wire.WriteUInt64(payload, offset + 8, values[start + i]);
                }

                parts.Add(Wire.Frame(WireMessage.Digest, payload));
            }

            return parts;
        }

        /// <summary>Decodes a framed message. Rejects anything truncated or inconsistent instead of throwing.</summary>
        public static bool TryDecode(byte[] framed, int length, out DigestPart? part)
        {
            part = null;
            if (!Wire.TryReadHeader(framed, length, out WireMessage type) || type != WireMessage.Digest)
            {
                return false;
            }

            int payload = length - Wire.HeaderSize;
            if (payload < PartHeaderSize)
            {
                return false;
            }

            int offset = Wire.HeaderSize;
            int count = Wire.ReadUInt16(framed, offset + 8);
            if (payload != PartHeaderSize + count * EntrySize)
            {
                return false;
            }

            var result = new DigestPart
            {
                Tick = Wire.ReadInt32(framed, offset),
                PartIndex = Wire.ReadUInt16(framed, offset + 4),
                PartCount = Wire.ReadUInt16(framed, offset + 6),
                Keys = new ulong[count],
                Values = new ulong[count],
            };
            if (result.PartCount < 1 || result.PartIndex >= result.PartCount)
            {
                return false;
            }

            for (int i = 0; i < count; i++)
            {
                int entry = offset + PartHeaderSize + i * EntrySize;
                result.Keys[i] = Wire.ReadUInt64(framed, entry);
                result.Values[i] = Wire.ReadUInt64(framed, entry + 8);
            }

            part = result;
            return true;
        }
    }

    /// <summary>
    /// Collects digest parts per (sender, tick) until a table is complete.
    /// Bounded: a sender that never finishes a table cannot grow memory without limit.
    /// </summary>
    public sealed class DigestAssembler
    {
        private const int MaxPending = 16;

        private sealed class Pending
        {
            public int Sender;
            public int Tick;
            public int PartCount;
            public bool[] Received = Array.Empty<bool>();
            public int ReceivedCount;
            public DigestTable Table = new DigestTable(0);
        }

        private readonly List<Pending> _pending = new List<Pending>();

        /// <summary>Adds a part; returns the finished table once the last part for (sender, tick) arrives.</summary>
        public DigestTable? Add(int sender, DigestPart part)
        {
            Pending? pending = null;
            for (int i = 0; i < _pending.Count; i++)
            {
                if (_pending[i].Sender == sender && _pending[i].Tick == part.Tick)
                {
                    pending = _pending[i];
                    break;
                }
            }

            if (pending == null)
            {
                if (_pending.Count >= MaxPending)
                {
                    _pending.RemoveAt(0);
                }

                pending = new Pending
                {
                    Sender = sender,
                    Tick = part.Tick,
                    PartCount = part.PartCount,
                    Received = new bool[part.PartCount],
                    Table = new DigestTable(part.Tick),
                };
                _pending.Add(pending);
            }

            if (part.PartCount != pending.PartCount || pending.Received[part.PartIndex])
            {
                return null;
            }

            pending.Received[part.PartIndex] = true;
            pending.ReceivedCount++;
            for (int i = 0; i < part.Keys.Length; i++)
            {
                pending.Table.Set(part.Keys[i], part.Values[i]);
            }

            if (pending.ReceivedCount < pending.PartCount)
            {
                return null;
            }

            _pending.Remove(pending);
            return pending.Table;
        }

        public void Clear()
        {
            _pending.Clear();
        }
    }
}
