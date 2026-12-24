using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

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

        public static byte[] Make(byte[] old, byte[] fresh)
        {
            var ops = new MemoryStream();
            var literals = new MemoryStream();
            int length = fresh.Length;
            int literalStart = 0;

            if (old.Length >= Block && length >= Block)
            {
                int blocks = old.Length / Block;
                int slots = 16;
                while (slots < blocks * 2)
                {
                    slots <<= 1;
                }

                int mask = slots - 1;
                var offsets = new int[slots]; // offset + 1; zero is an empty slot
                var keys = new uint[slots];
                for (int block = 0; block < blocks; block++)
                {
                    int offset = block * Block;
                    uint hash = Hash(old, offset);
                    int slot = (int)(hash * 2654435761u >> 7) & mask;
                    while (offsets[slot] != 0 && keys[slot] != hash)
                    {
                        slot = (slot + 1) & mask;
                    }

                    // The first block with a given content is as good as any other with the same content.
                    if (offsets[slot] == 0)
                    {
                        offsets[slot] = offset + 1;
                        keys[slot] = hash;
                    }
                }

                uint power = 1;
                for (int i = 1; i < Block; i++)
                {
                    power *= Prime;
                }

                int at = 0;
                uint rolling = Hash(fresh, 0);
                while (true)
                {
                    int slot = (int)(rolling * 2654435761u >> 7) & mask;
                    while (offsets[slot] != 0 && keys[slot] != rolling)
                    {
                        slot = (slot + 1) & mask;
                    }

                    int candidate = offsets[slot] - 1;
                    if (candidate >= 0 && Equal(old, candidate, fresh, at))
                    {
                        int freshStart = at;
                        int oldStart = candidate;
                        while (freshStart > literalStart && oldStart > 0 && fresh[freshStart - 1] == old[oldStart - 1])
                        {
                            freshStart--;
                            oldStart--;
                        }

                        int freshEnd = at + Block;
                        int oldEnd = candidate + Block;
                        while (freshEnd < length && oldEnd < old.Length && fresh[freshEnd] == old[oldEnd])
                        {
                            freshEnd++;
                            oldEnd++;
                        }

                        if (freshStart > literalStart)
                        {
                            ops.WriteByte(0);
                            Varint.Write(ops, freshStart - literalStart);
                            literals.Write(fresh, literalStart, freshStart - literalStart);
                        }

                        ops.WriteByte(1);
                        Varint.Write(ops, oldStart);
                        Varint.Write(ops, freshEnd - freshStart);
                        at = freshEnd;
                        literalStart = freshEnd;
                        if (at + Block > length)
                        {
                            break;
                        }

                        rolling = Hash(fresh, at);
                        continue;
                    }

                    if (at + Block >= length)
                    {
                        break;
                    }

                    rolling = (rolling - fresh[at] * power) * Prime + fresh[at + Block];
                    at++;
                }
            }

            if (length > literalStart)
            {
                ops.WriteByte(0);
                Varint.Write(ops, length - literalStart);
                literals.Write(fresh, literalStart, length - literalStart);
            }

            var result = new MemoryStream();
            Varint.Write(result, (int)ops.Length);
            ops.WriteTo(result);
            literals.WriteTo(result);
            return result.ToArray();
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
                if (kind == 0)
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
                else if (kind == 1)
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
