using System;
using System.IO;

namespace SyncGuard.Logic
{
    /// <summary>
    /// Turns one version of a file into another with copy and insert instructions.
    ///
    /// The old file is cut into blocks of 32 bytes and indexed; the new file is scanned with a
    /// rolling checksum, and wherever a block of the old file is found the match is stretched
    /// as far as it goes in both directions. What matches becomes "copy from there", the rest
    /// is carried as is. A file that only grew at its end, as the game's history log does,
    /// comes out as one copy and the new tail.
    /// </summary>
    public static class BlockDelta
    {
        private const int Block = 32;
        private const uint Prime = 16777619;

        private const byte Insert = 0;
        private const byte Copy = 1;

        // Weight of the byte leaving the rolling window.
        private static readonly uint LeadingWeight = ComputeLeadingWeight();

        public static byte[] Make(byte[] old, byte[] fresh)
        {
            using var operations = new MemoryStream();
            using var literals = new MemoryStream();
            int literalStart = 0;
            if (old.Length >= Block && fresh.Length >= Block)
            {
                literalStart = WriteMatches(old, fresh, operations, literals);
            }

            WriteInsert(operations, literals, fresh, literalStart, fresh.Length);
            using var result = new MemoryStream();
            Varint.Write(result, (int)operations.Length);
            operations.WriteTo(result);
            literals.WriteTo(result);
            return result.ToArray();
        }

        // Each match consumes the preceding literal run and one copy. Return the
        // beginning of the final run, including any tail shorter than a block.
        private static int WriteMatches(byte[] old, byte[] fresh, Stream operations, Stream literals)
        {
            var index = new BlockIndex(old);
            int literalStart = 0;
            int at = 0;
            uint rolling = Hash(fresh, at);
            while (true)
            {
                int candidate = index.Find(rolling);
                if (candidate >= 0 && Equal(old, candidate, fresh, at))
                {
                    var (source, start, end) = ExtendMatch(old, candidate, fresh, at, literalStart);
                    WriteInsert(operations, literals, fresh, literalStart, start);
                    operations.WriteByte(Copy);
                    Varint.Write(operations, source);
                    Varint.Write(operations, end - start);

                    literalStart = end;
                    if (end > fresh.Length - Block)
                    {
                        return literalStart;
                    }

                    at = end;
                    rolling = Hash(fresh, at);
                    continue;
                }

                if (at == fresh.Length - Block)
                {
                    return literalStart;
                }

                rolling = (rolling - fresh[at] * LeadingWeight) * Prime + fresh[at + Block];
                at++;
            }
        }

        private static (int Source, int Start, int End) ExtendMatch(
            byte[] old, int source, byte[] fresh, int start, int literalStart)
        {
            int end = start + Block;
            int sourceEnd = source + Block;
            while (start > literalStart && source > 0 && fresh[start - 1] == old[source - 1])
            {
                start--;
                source--;
            }

            while (end < fresh.Length && sourceEnd < old.Length && fresh[end] == old[sourceEnd])
            {
                end++;
                sourceEnd++;
            }

            return (source, start, end);
        }

        private static void WriteInsert(Stream operations, Stream literals, byte[] fresh, int start, int end)
        {
            if (start == end)
            {
                return;
            }

            operations.WriteByte(Insert);
            Varint.Write(operations, end - start);
            literals.Write(fresh, start, end - start);
        }

        private static uint ComputeLeadingWeight()
        {
            uint weight = 1;
            for (int i = 1; i < Block; i++)
            {
                weight *= Prime;
            }

            return weight;
        }

        // The first block with a given hash wins. A hash hit still needs a byte comparison.
        private readonly struct BlockIndex
        {
            private readonly int[] _offsets;
            private readonly uint[] _keys;

            public BlockIndex(byte[] old)
            {
                int blocks = old.Length / Block;
                int slots = 16;
                while (slots < blocks * 2)
                {
                    slots <<= 1;
                }

                _offsets = new int[slots];
                _keys = new uint[slots];
                for (int block = 0; block < blocks; block++)
                {
                    int offset = block * Block;
                    uint hash = Hash(old, offset);
                    int slot = FindSlot(hash);
                    if (_offsets[slot] == 0)
                    {
                        _offsets[slot] = offset + 1; // Zero marks an empty slot.
                        _keys[slot] = hash;
                    }
                }
            }

            public int Find(uint hash) => _offsets[FindSlot(hash)] - 1;

            private int FindSlot(uint hash)
            {
                int mask = _offsets.Length - 1;
                int slot = (int)(hash * 2654435761u >> 7) & mask;
                while (_offsets[slot] != 0 && _keys[slot] != hash)
                {
                    slot = (slot + 1) & mask;
                }

                return slot;
            }
        }

        /// <summary>Throws <see cref="InvalidDataException"/> if the instructions do not fit the old file or the size given.</summary>
        public static byte[] Apply(byte[] old, byte[] delta, int freshSize)
        {
            if (freshSize < 0 || freshSize > SaveFormat.MaxEntryBytes)
            {
                throw new InvalidDataException("negative or excessive size");
            }

            int position = 0;
            int opsLength = Varint.Read(delta, ref position);
            if (opsLength > delta.Length - position)
            {
                throw new InvalidDataException("instructions are cut short");
            }

            int opsEnd = position + opsLength;
            int literal = opsEnd;
            var fresh = new byte[freshSize];
            int at = 0;
            while (position < opsEnd)
            {
                byte kind = delta[position++];
                if (kind == Insert)
                {
                    int count = Varint.Read(delta, ref position, opsEnd);
                    if (count > delta.Length - literal || count > freshSize - at)
                    {
                        throw new InvalidDataException("an insert runs past the end");
                    }

                    Buffer.BlockCopy(delta, literal, fresh, at, count);
                    literal += count;
                    at += count;
                }
                else if (kind == Copy)
                {
                    int offset = Varint.Read(delta, ref position, opsEnd);
                    int count = Varint.Read(delta, ref position, opsEnd);
                    if (offset > old.Length || count > old.Length - offset || count > freshSize - at)
                    {
                        throw new InvalidDataException("a copy runs past the end");
                    }

                    Buffer.BlockCopy(old, offset, fresh, at, count);
                    at += count;
                }
                else
                {
                    throw new InvalidDataException("unknown instruction");
                }
            }

            if (at != freshSize || literal != delta.Length)
            {
                throw new InvalidDataException("instructions do not add up to the size given");
            }

            return fresh;
        }

        private static uint Hash(byte[] data, int offset)
        {
            uint hash = 0;
            for (int i = 0; i < Block; i++)
            {
                hash = hash * Prime + data[offset + i];
            }

            return hash;
        }

        private static bool Equal(byte[] old, int oldOffset, byte[] fresh, int freshOffset)
        {
            for (int i = 0; i < Block; i++)
            {
                if (old[oldOffset + i] != fresh[freshOffset + i])
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>Non-negative 32-bit numbers in one to five bytes.</summary>
    public static class Varint
    {
        public static void Write(Stream stream, int value)
        {
            if (value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            uint rest = (uint)value;
            while (rest >= 0x80)
            {
                stream.WriteByte((byte)(rest | 0x80));
                rest >>= 7;
            }

            stream.WriteByte((byte)rest);
        }

        public static int Read(byte[] data, ref int position)
        {
            return Read(data, ref position, data.Length);
        }

        /// <summary>Throws <see cref="InvalidDataException"/> if the number is cut short, too long or negative.</summary>
        public static int Read(byte[] data, ref int position, int end)
        {
            uint value = 0;
            for (int shift = 0; shift < 35; shift += 7)
            {
                if (position >= end)
                {
                    throw new InvalidDataException("a number is cut short");
                }

                byte part = data[position++];
                value |= (uint)(part & 0x7F) << shift;
                if ((part & 0x80) == 0)
                {
                    if (value > int.MaxValue || (shift == 28 && part > 0x07))
                    {
                        throw new InvalidDataException("a number is out of range");
                    }

                    return (int)value;
                }
            }

            throw new InvalidDataException("a number is too long");
        }
    }
}
