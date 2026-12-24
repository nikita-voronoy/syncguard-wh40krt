using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;

namespace SyncGuard.Logic
{
    // Sending a co-op save as a difference.
    //
    // The game sends the whole save every time a session starts or a save is loaded: a zip of
    // about two hundred files (one per visited area and a few for the party), nine megabytes
    // through a relay that passes a quarter of a megabyte a second. From one transfer to the
    // next only a few of those files change, and inside them only a little.
    //
    // Here the save is treated as an ordered list of named files, a "payload". Whoever sends a
    // payload and whoever receives it both keep it afterwards, packed, as a "base"; a machine
    // may also keep a base made of a save of its own. Every file is known by the SHA-256 of
    // its content, and each machine tells the others which content it holds. The next payload,
    // in either direction, is then described file by file: the receiver has that very content
    // already (in whatever base, under whatever name); or it has an earlier version that the
    // sender has too, and gets copy/insert instructions against it; or the file is sent whole.
    // The receiver checks every file it puts together against the hash the sender gave, so the
    // result is either exactly what the sender had or an error; never something in between.
    //
    // Nothing here knows about the game: files go in and out as names and bytes.

    /// <summary>How bytes are packed inside a package and inside a stored base.</summary>
    public interface ISaveCodec
    {
        /// <summary>Written next to everything this codec packs, so that the reader knows what to unpack it with.</summary>
        byte Id { get; }

        byte[] Pack(byte[] data, int offset, int count);

        /// <summary>Throws <see cref="InvalidDataException"/> unless exactly <paramref name="rawSize"/> bytes come out.</summary>
        byte[] Unpack(byte[] packed, int offset, int count, int rawSize);
    }

    /// <summary>Deflate from the base class library: always there, on every runtime.</summary>
    public sealed class DeflateCodec : ISaveCodec
    {
        public const byte CodecId = 1;

        public byte Id => CodecId;

        public byte[] Pack(byte[] data, int offset, int count)
        {
            if (data == null || offset < 0 || count < 0 || offset > data.Length - count)
            {
                throw new InvalidDataException("data range is out of bounds");
            }

            using (var memory = new MemoryStream())
            {
                using (var deflate = new DeflateStream(memory, CompressionLevel.Optimal, true))
                {
                    deflate.Write(data, offset, count);
                }

                return memory.ToArray();
            }
        }

        public byte[] Unpack(byte[] packed, int offset, int count, int rawSize)
        {
            if (packed == null || offset < 0 || count < 0 || offset > packed.Length - count || rawSize < 0 || rawSize > SaveFormat.MaxEntryBytes)
            {
                throw new InvalidDataException("negative or excessive size");
            }

            var raw = new byte[rawSize];
            try
            {
                using (var inflate = new DeflateStream(new MemoryStream(packed, offset, count, false), CompressionMode.Decompress))
                {
                    int at = 0;
                    while (at < rawSize)
                    {
                        int read = inflate.Read(raw, at, rawSize - at);
                        if (read <= 0)
                        {
                            break;
                        }

                        at += read;
                    }

                    if (at != rawSize || inflate.ReadByte() >= 0)
                    {
                        throw new InvalidDataException("packed data does not have the size it claims");
                    }
                }
            }
            catch (InvalidDataException)
            {
                throw;
            }
            catch (Exception e)
            {
                throw new InvalidDataException("packed data could not be unpacked: " + e.Message);
            }

            return raw;
        }
    }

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

    /// <summary>One file of a stored base: what it is, and where its packed bytes lie.</summary>
    public sealed class SaveEntryInfo
    {
        public SaveEntryInfo(string name, int rawSize, byte[] hash, byte codec, int offset, int packedSize)
        {
            Name = name;
            RawSize = rawSize;
            Hash = hash;
            Codec = codec;
            Offset = offset;
            PackedSize = packedSize;
        }

        public string Name { get; }

        public int RawSize { get; }

        /// <summary>SHA-256 of the file's content.</summary>
        public byte[] Hash { get; }

        public byte Codec { get; }

        public int Offset { get; }

        public int PackedSize { get; }
    }

    /// <summary>
    /// A payload kept for later, with every file packed on its own so that one can be read without
    /// the others. Its id is the SHA-256 over the names, sizes and hashes of its files in order:
    /// two machines that hold a base with the same id hold the same files.
    /// </summary>
    public sealed class SaveBase
    {
        private static readonly byte[] Magic = { (byte)'S', (byte)'G', (byte)'S', (byte)'B', 1 };

        private readonly byte[] _file;
        private readonly Dictionary<string, SaveEntryInfo> _byName;
        private readonly Dictionary<byte[], SaveEntryInfo> _byHash;

        private SaveBase(byte[] file, byte[] id, List<SaveEntryInfo> entries)
        {
            _file = file;
            Id = id;
            Entries = entries;
            _byName = new Dictionary<string, SaveEntryInfo>(StringComparer.Ordinal);
            _byHash = new Dictionary<byte[], SaveEntryInfo>(HashComparer.Instance);
            foreach (SaveEntryInfo entry in entries)
            {
                // A zip may hold a name twice; the first one stands for the name, on every machine.
                if (!_byName.ContainsKey(entry.Name))
                {
                    _byName[entry.Name] = entry;
                }

                if (!_byHash.ContainsKey(entry.Hash))
                {
                    _byHash[entry.Hash] = entry;
                }
            }
        }

        public byte[] Id { get; }

        public IReadOnlyList<SaveEntryInfo> Entries { get; }

        /// <summary>Throws <see cref="InvalidDataException"/> for anything that is not a whole, consistent base file.</summary>
        public static SaveBase Open(byte[] file)
        {
            if (file.Length < Magic.Length + 32)
            {
                throw new InvalidDataException("not a stored save");
            }

            for (int i = 0; i < Magic.Length; i++)
            {
                if (file[i] != Magic[i])
                {
                    throw new InvalidDataException("not a stored save");
                }
            }

            int position = Magic.Length;
            var id = new byte[32];
            Buffer.BlockCopy(file, position, id, 0, 32);
            position += 32;
            int count = Varint.Read(file, ref position);
            if (count < 0 || count > SaveFormat.MaxFiles)
            {
                throw new InvalidDataException("the stored save lists too many files");
            }

            var shapes = new List<SaveEntryInfo>(Math.Min(count, 4096));
            long packedTotal = 0;
            for (int i = 0; i < count; i++)
            {
                string name = SaveFormat.ReadName(file, ref position);
                int rawSize = Varint.Read(file, ref position);
                if (rawSize < 0 || rawSize > SaveFormat.MaxEntryBytes)
                {
                    throw new InvalidDataException("a stored file names an excessive size");
                }

                if (position > file.Length - 33)
                {
                    throw new InvalidDataException("the list of files is cut short");
                }

                var hash = new byte[32];
                Buffer.BlockCopy(file, position, hash, 0, 32);
                position += 32;
                byte codec = file[position++];
                int packedSize = Varint.Read(file, ref position);
                shapes.Add(new SaveEntryInfo(name, rawSize, hash, codec, 0, packedSize));
                packedTotal += packedSize;
            }

            if (packedTotal != file.Length - position)
            {
                throw new InvalidDataException("the stored save is not as long as its list of files says");
            }

            var entries = new List<SaveEntryInfo>(shapes.Count);
            int offset = position;
            foreach (SaveEntryInfo shape in shapes)
            {
                entries.Add(new SaveEntryInfo(shape.Name, shape.RawSize, shape.Hash, shape.Codec, offset, shape.PackedSize));
                offset += shape.PackedSize;
            }

            if (!SaveFormat.Same(id, SaveFormat.ManifestId(entries)))
            {
                throw new InvalidDataException("the stored save does not match its own id");
            }

            return new SaveBase(file, id, entries);
        }

        /// <summary>Reads only the id from the head of a base file; null if it is not one.</summary>
        public static byte[]? PeekId(byte[] head)
        {
            if (head.Length < Magic.Length + 32)
            {
                return null;
            }

            for (int i = 0; i < Magic.Length; i++)
            {
                if (head[i] != Magic[i])
                {
                    return null;
                }
            }

            var id = new byte[32];
            Buffer.BlockCopy(head, Magic.Length, id, 0, 32);
            return id;
        }

        public bool TryFind(string name, out SaveEntryInfo? entry)
        {
            return _byName.TryGetValue(name, out entry);
        }

        /// <summary>A file with this content, whatever its name.</summary>
        public bool TryFindContent(byte[] hash, out SaveEntryInfo? entry)
        {
            return _byHash.TryGetValue(hash, out entry);
        }

        public ArraySegment<byte> Packed(SaveEntryInfo entry)
        {
            return new ArraySegment<byte>(_file, entry.Offset, entry.PackedSize);
        }

        /// <summary>
        /// The file's content, checked against its hash: a base that went bad on disk is found out
        /// here, before anything built on it leaves this method.
        /// </summary>
        public byte[] ReadRaw(SaveEntryInfo entry, Func<byte, ISaveCodec> codecs)
        {
            byte[] raw = codecs(entry.Codec).Unpack(_file, entry.Offset, entry.PackedSize, entry.RawSize);
            if (!SaveFormat.Same(entry.Hash, SaveFormat.Sha256(raw)))
            {
                throw new InvalidDataException("the stored copy of '" + entry.Name + "' is damaged");
            }

            return raw;
        }

        internal static byte[] Write(List<SaveEntryInfo> entries, List<ArraySegment<byte>> packed, out byte[] id)
        {
            id = SaveFormat.ManifestId(entries);
            var file = new MemoryStream();
            file.Write(Magic, 0, Magic.Length);
            file.Write(id, 0, 32);
            Varint.Write(file, entries.Count);
            foreach (SaveEntryInfo entry in entries)
            {
                SaveFormat.WriteName(file, entry.Name);
                Varint.Write(file, entry.RawSize);
                file.Write(entry.Hash, 0, 32);
                file.WriteByte(entry.Codec);
                Varint.Write(file, entry.PackedSize);
            }

            foreach (ArraySegment<byte> part in packed)
            {
                file.Write(part.Array!, part.Offset, part.Count);
            }

            return file.ToArray();
        }
    }

    /// <summary>Where a piece of content lies on this machine.</summary>
    public sealed class SaveLocation
    {
        public SaveLocation(SaveBase stored, SaveEntryInfo entry)
        {
            Base = stored;
            Entry = entry;
        }

        public SaveBase Base { get; }

        public SaveEntryInfo Entry { get; }
    }

    /// <summary>What one machine tells another it holds: the hashes of all the files in everything it keeps.</summary>
    public sealed class SaveHoldings
    {
        public HashSet<byte[]> Files { get; } = new HashSet<byte[]>(HashComparer.Instance);
    }

    /// <summary>What a transfer consisted of, for the log.</summary>
    public sealed class SaveExchangeStats
    {
        public int Files;

        /// <summary>Files the receiver has already, which this machine keeps too (they travelled between the two before).</summary>
        public int Same;

        /// <summary>Files the receiver has already and this machine did not keep: they come from a save of the receiver's own.</summary>
        public int SameElsewhere;

        public int Patched;

        public int Whole;

        /// <summary>The content of all files, unpacked.</summary>
        public long RawBytes;

        public int PackageBytes;
    }

    public sealed class SavePackResult
    {
        public SavePackResult(byte[] package, byte[] baseFile, byte[] payloadId, SaveExchangeStats stats)
        {
            Package = package;
            BaseFile = baseFile;
            PayloadId = payloadId;
            Stats = stats;
        }

        /// <summary>What goes over the wire.</summary>
        public byte[] Package { get; }

        /// <summary>The payload as a base, to be kept by the sender.</summary>
        public byte[] BaseFile { get; }

        public byte[] PayloadId { get; }

        public SaveExchangeStats Stats { get; }
    }

    public sealed class SaveUnpackResult
    {
        public SaveUnpackResult(byte[] baseFile, byte[] payloadId, SaveExchangeStats stats)
        {
            BaseFile = baseFile;
            PayloadId = payloadId;
            Stats = stats;
        }

        /// <summary>The payload as a base, to be kept by the receiver: the same files the sender keeps.</summary>
        public byte[] BaseFile { get; }

        public byte[] PayloadId { get; }

        public SaveExchangeStats Stats { get; }
    }

    /// <summary>Builds a package from a payload and takes a payload out of a package.</summary>
    public static class SaveExchange
    {
        private const byte KindWhole = 0;
        private const byte KindHave = 1;
        private const byte KindPatch = 2;

        // The fifth byte is the format's version. 1 was the format of 0.6.6, which named one base.
        private static readonly byte[] Magic = { (byte)'S', (byte)'G', (byte)'S', (byte)'P', 2 };

        /// <summary>True for data that starts as a package does. The game's own payload is a zip and starts with "PK".</summary>
        public static bool IsPackage(byte[] data, int offset, int count)
        {
            if (count < Magic.Length + 33)
            {
                return false;
            }

            for (int i = 0; i < Magic.Length; i++)
            {
                if (data[offset + i] != Magic[i])
                {
                    return false;
                }
            }

            return true;
        }

        /// <summary>Looks content up in a list of bases, the first that has it.</summary>
        public static Func<byte[], SaveLocation?> Finder(IList<SaveBase> bases)
        {
            return hash =>
            {
                foreach (SaveBase stored in bases)
                {
                    if (stored.TryFindContent(hash, out SaveEntryInfo? entry))
                    {
                        return new SaveLocation(stored, entry!);
                    }
                }

                return null;
            };
        }

        /// <summary>
        /// Describes <paramref name="files"/> (in their order) for a receiver that holds the content
        /// named in <paramref name="there"/>. <paramref name="here"/> is what this machine keeps, the
        /// base most like the payload first.
        ///
        /// A file whose content the receiver holds is not sent. A file the receiver holds an earlier
        /// version of, one that this machine keeps too, goes as changes against that version. The rest
        /// goes whole.
        /// </summary>
        public static SavePackResult Pack(
            IEnumerable<KeyValuePair<string, byte[]>> files, IList<SaveBase> here, ICollection<byte[]>? there, ISaveCodec codec, Func<byte, ISaveCodec> codecs)
        {
            var stats = new SaveExchangeStats();
            Func<byte[], SaveLocation?> find = Finder(here);
            var body = new MemoryStream();
            var entries = new List<SaveEntryInfo>();
            var packed = new List<ArraySegment<byte>>();
            foreach (KeyValuePair<string, byte[]> file in files)
            {
                string name = file.Key;
                byte[] raw = file.Value;
                byte[] hash = SaveFormat.Sha256(raw);
                stats.Files++;
                stats.RawBytes += raw.Length;

                // What this machine keeps of the payload: the packed bytes it already has, or new ones.
                SaveLocation? kept = find(hash);
                byte[]? whole = null;
                if (kept != null && kept.Entry.RawSize == raw.Length)
                {
                    entries.Add(new SaveEntryInfo(name, raw.Length, hash, kept.Entry.Codec, 0, kept.Entry.PackedSize));
                    packed.Add(kept.Base.Packed(kept.Entry));
                }
                else
                {
                    kept = null;
                    whole = codec.Pack(raw, 0, raw.Length);
                    entries.Add(new SaveEntryInfo(name, raw.Length, hash, codec.Id, 0, whole.Length));
                    packed.Add(new ArraySegment<byte>(whole));
                }

                if (there != null && there.Contains(hash))
                {
                    if (kept != null)
                    {
                        stats.Same++;
                    }
                    else
                    {
                        stats.SameElsewhere++;
                    }

                    WriteEntryHead(body, KindHave, 0, name, raw.Length, hash);
                    continue;
                }

                whole ??= codec.Pack(raw, 0, raw.Length);

                // An earlier version of the file that both sides hold: the file of the same name, in the
                // base most like this payload that has one the receiver holds too.
                byte[]? patch = null;
                int patchRawSize = 0;
                byte[]? source = null;
                if (there != null)
                {
                    foreach (SaveBase stored in here)
                    {
                        if (!stored.TryFind(name, out SaveEntryInfo? old) || !there.Contains(old!.Hash))
                        {
                            continue;
                        }

                        byte[] delta = BlockDelta.Make(stored.ReadRaw(old, codecs), raw);
                        if (delta.Length < raw.Length)
                        {
                            byte[] candidate = codec.Pack(delta, 0, delta.Length);
                            if (candidate.Length < whole.Length)
                            {
                                patch = candidate;
                                patchRawSize = delta.Length;
                                source = old.Hash;
                            }
                        }

                        break;
                    }
                }

                if (patch != null)
                {
                    stats.Patched++;
                    WriteEntryHead(body, KindPatch, codec.Id, name, raw.Length, hash);
                    body.Write(source!, 0, 32);
                    Varint.Write(body, patchRawSize);
                    Varint.Write(body, patch.Length);
                    body.Write(patch, 0, patch.Length);
                }
                else
                {
                    stats.Whole++;
                    WriteEntryHead(body, KindWhole, codec.Id, name, raw.Length, hash);
                    Varint.Write(body, whole.Length);
                    body.Write(whole, 0, whole.Length);
                }
            }

            byte[] baseFile = SaveBase.Write(entries, packed, out byte[] payloadId);
            var package = new MemoryStream();
            package.Write(Magic, 0, Magic.Length);
            package.Write(payloadId, 0, 32);
            Varint.Write(package, stats.Files);
            body.WriteTo(package);
            byte[] result = package.ToArray();
            stats.PackageBytes = result.Length;
            return new SavePackResult(result, baseFile, payloadId, stats);
        }

        /// <summary>
        /// A payload as a base file, without anything to send: how a machine takes in a save of its own.
        /// </summary>
        public static byte[] Describe(IEnumerable<KeyValuePair<string, byte[]>> files, ISaveCodec codec, out byte[] id, out int count)
        {
            var entries = new List<SaveEntryInfo>();
            var packed = new List<ArraySegment<byte>>();
            foreach (KeyValuePair<string, byte[]> file in files)
            {
                byte[] whole = codec.Pack(file.Value, 0, file.Value.Length);
                entries.Add(new SaveEntryInfo(file.Key, file.Value.Length, SaveFormat.Sha256(file.Value), codec.Id, 0, whole.Length));
                packed.Add(new ArraySegment<byte>(whole));
            }

            count = entries.Count;
            return SaveBase.Write(entries, packed, out id);
        }

        /// <summary>
        /// Rebuilds the payload a package describes and hands its files, in order, to
        /// <paramref name="emit"/>. <paramref name="find"/> looks content up by hash on this machine.
        /// Throws <see cref="InvalidDataException"/> if the package is damaged, counts on content that is
        /// not here, or yields a file whose hash is not the one it names. Files handed over before such
        /// an error must be thrown away by the caller.
        /// </summary>
        public static SaveUnpackResult Unpack(byte[] package, Func<byte[], SaveLocation?> find, ISaveCodec codec, Func<byte, ISaveCodec> codecs, Action<string, byte[]> emit)
        {
            if (!IsPackage(package, 0, package.Length))
            {
                throw new InvalidDataException("not a save package");
            }

            int position = Magic.Length;
            var payloadId = new byte[32];
            Buffer.BlockCopy(package, position, payloadId, 0, 32);
            position += 32;
            int count = Varint.Read(package, ref position);
            if (count < 0 || count > SaveFormat.MaxFiles)
            {
                throw new InvalidDataException("the package lists too many files");
            }

            var stats = new SaveExchangeStats { PackageBytes = package.Length };
            var entries = new List<SaveEntryInfo>(Math.Min(count, 4096));
            var packed = new List<ArraySegment<byte>>(Math.Min(count, 4096));
            for (int i = 0; i < count; i++)
            {
                if (position > package.Length - 2)
                {
                    throw new InvalidDataException("the package is cut short");
                }

                byte kind = package[position++];
                byte codecId = package[position++];
                string name = SaveFormat.ReadName(package, ref position);
                int rawSize = Varint.Read(package, ref position);
                if (rawSize < 0 || rawSize > SaveFormat.MaxEntryBytes)
                {
                    throw new InvalidDataException("a file in the package names an excessive size");
                }

                byte[] hash = ReadHash(package, ref position);

                byte[] raw;
                if (kind == KindHave)
                {
                    // Nothing is packed in such a part, so nothing may be named as its packing: a package
                    // has no byte that could change without being noticed.
                    if (codecId != 0)
                    {
                        throw new InvalidDataException("the package is damaged");
                    }

                    SaveLocation? held = find(hash);
                    if (held == null || held.Entry.RawSize != rawSize)
                    {
                        throw new InvalidDataException("'" + name + "' is not on this machine as the sender was told it is");
                    }

                    raw = held.Base.ReadRaw(held.Entry, codecs);
                    entries.Add(new SaveEntryInfo(name, rawSize, hash, held.Entry.Codec, 0, held.Entry.PackedSize));
                    packed.Add(held.Base.Packed(held.Entry));
                    stats.Same++;
                }
                else if (kind == KindWhole)
                {
                    int size = Varint.Read(package, ref position);
                    if (size > package.Length - position)
                    {
                        throw new InvalidDataException("the package is cut short");
                    }

                    raw = codecs(codecId).Unpack(package, position, size, rawSize);
                    Check(name, raw, hash);
                    entries.Add(new SaveEntryInfo(name, rawSize, hash, codecId, 0, size));
                    packed.Add(new ArraySegment<byte>(package, position, size));
                    position += size;
                    stats.Whole++;
                }
                else if (kind == KindPatch)
                {
                    byte[] source = ReadHash(package, ref position);
                    int deltaSize = Varint.Read(package, ref position);
                    if (deltaSize < 0 || deltaSize > SaveFormat.MaxEntryBytes)
                    {
                        throw new InvalidDataException("a patch in the package names an excessive size");
                    }

                    int size = Varint.Read(package, ref position);
                    if (size > package.Length - position)
                    {
                        throw new InvalidDataException("the package is cut short");
                    }

                    SaveLocation? old = find(source);
                    if (old == null)
                    {
                        throw new InvalidDataException("the earlier version of '" + name + "' that the package carries changes to is not on this machine");
                    }

                    byte[] delta = codecs(codecId).Unpack(package, position, size, deltaSize);
                    position += size;
                    raw = BlockDelta.Apply(old.Base.ReadRaw(old.Entry, codecs), delta, rawSize);
                    Check(name, raw, hash);
                    byte[] again = codec.Pack(raw, 0, raw.Length);
                    entries.Add(new SaveEntryInfo(name, rawSize, hash, codec.Id, 0, again.Length));
                    packed.Add(new ArraySegment<byte>(again));
                    stats.Patched++;
                }
                else
                {
                    throw new InvalidDataException("the package has a part of an unknown kind");
                }

                stats.Files++;
                stats.RawBytes += raw.Length;
                emit(name, raw);
            }

            if (position != package.Length)
            {
                throw new InvalidDataException("the package is longer than its list of files");
            }

            byte[] baseFile = SaveBase.Write(entries, packed, out byte[] id);
            if (!SaveFormat.Same(id, payloadId))
            {
                throw new InvalidDataException("the rebuilt save is not the one the package names");
            }

            return new SaveUnpackResult(baseFile, payloadId, stats);
        }

        /// <summary>
        /// The bases ordered by how like the payload about to be sent they are: most files of the same
        /// name and size first. Among equals the given order stays.
        /// </summary>
        public static List<SaveBase> ByLikeness(IList<SaveBase> bases, IList<KeyValuePair<string, long>> namesAndSizes)
        {
            var scored = new List<KeyValuePair<int, SaveBase>>();
            for (int i = 0; i < bases.Count; i++)
            {
                int score = 0;
                foreach (KeyValuePair<string, long> file in namesAndSizes)
                {
                    if (bases[i].TryFind(file.Key, out SaveEntryInfo? entry) && entry!.RawSize == file.Value)
                    {
                        score++;
                    }
                }

                // Negative index as a tie-breaker keeps the given order under a descending sort.
                scored.Add(new KeyValuePair<int, SaveBase>(score * 1024 - i, bases[i]));
            }

            scored.Sort((a, b) => b.Key.CompareTo(a.Key));
            var ordered = new List<SaveBase>(scored.Count);
            foreach (KeyValuePair<int, SaveBase> item in scored)
            {
                ordered.Add(item.Value);
            }

            return ordered;
        }

        private static void WriteEntryHead(Stream body, byte kind, byte codec, string name, int rawSize, byte[] hash)
        {
            body.WriteByte(kind);
            body.WriteByte(codec);
            SaveFormat.WriteName(body, name);
            Varint.Write(body, rawSize);
            body.Write(hash, 0, 32);
        }

        private static byte[] ReadHash(byte[] package, ref int position)
        {
            if (position > package.Length - 32)
            {
                throw new InvalidDataException("the package is cut short");
            }

            var hash = new byte[32];
            Buffer.BlockCopy(package, position, hash, 0, 32);
            position += 32;
            return hash;
        }

        private static void Check(string name, byte[] raw, byte[] hash)
        {
            if (!SaveFormat.Same(hash, SaveFormat.Sha256(raw)))
            {
                throw new InvalidDataException("'" + name + "' did not come out as the sender had it");
            }
        }
    }

    /// <summary>What one copy of the mod tells another it holds: the hashes of the files it keeps.</summary>
    public static class SaveHoldingsMessage
    {
        /// <summary>A save has about two hundred files; five are kept. More than this is cut, which only means some files are sent that need not have been.</summary>
        public const int MaxFiles = 2048;

        public static byte[] Encode(SaveHoldings holdings)
        {
            var files = new List<byte[]>(holdings.Files);
            if (files.Count > MaxFiles)
            {
                files.RemoveRange(MaxFiles, files.Count - MaxFiles);
            }

            var payload = new byte[2 + files.Count * 32];
            Wire.WriteUInt16(payload, 0, files.Count);
            int at = 2;
            foreach (byte[] file in files)
            {
                Buffer.BlockCopy(file, 0, payload, at, 32);
                at += 32;
            }

            return Wire.Frame(WireMessage.SaveHoldings, payload);
        }

        public static bool TryDecode(byte[] framed, int length, out SaveHoldings holdings)
        {
            holdings = new SaveHoldings();
            if (!Wire.TryReadHeader(framed, length, out WireMessage type) || type != WireMessage.SaveHoldings || length < Wire.HeaderSize + 2)
            {
                return false;
            }

            int at = Wire.HeaderSize;
            int files = Wire.ReadUInt16(framed, at);
            at += 2;
            if (files > MaxFiles || length != at + files * 32)
            {
                return false;
            }

            for (int i = 0; i < files; i++)
            {
                var hash = new byte[32];
                Buffer.BlockCopy(framed, at, hash, 0, 32);
                holdings.Files.Add(hash);
                at += 32;
            }

            return true;
        }
    }

    /// <summary>Hashes as keys: equal when their bytes are.</summary>
    public sealed class HashComparer : IEqualityComparer<byte[]>
    {
        public static readonly HashComparer Instance = new HashComparer();

        public bool Equals(byte[]? a, byte[]? b)
        {
            return a != null && b != null ? SaveFormat.Same(a, b) : ReferenceEquals(a, b);
        }

        public int GetHashCode(byte[] hash)
        {
            // The bytes of a SHA-256 are as good a hash code as any.
            return hash.Length >= 4 ? hash[0] | (hash[1] << 8) | (hash[2] << 16) | (hash[3] << 24) : hash.Length;
        }
    }

    /// <summary>Small things the save formats share.</summary>
    public static class SaveFormat
    {
        /// <summary>Upper bound on one unpacked file or delta inside a save (256 MB).</summary>
        public const int MaxEntryBytes = 256 * 1024 * 1024;

        /// <summary>Upper bound on the number of entries in one save archive.</summary>
        public const int MaxFiles = 16384;

        private const int MaxNameBytes = 1024;

        public static byte[] Sha256(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                return sha.ComputeHash(data);
            }
        }

        public static bool Same(byte[] a, byte[] b)
        {
            if (a.Length != b.Length)
            {
                return false;
            }

            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i])
                {
                    return false;
                }
            }

            return true;
        }

        public static string Hex(byte[] id)
        {
            var text = new StringBuilder(id.Length * 2);
            foreach (byte part in id)
            {
                text.Append(part.ToString("x2"));
            }

            return text.ToString();
        }

        /// <summary>The identity of a list of files: their names, sizes and hashes, in order.</summary>
        public static byte[] ManifestId(IList<SaveEntryInfo> entries)
        {
            using (SHA256 sha = SHA256.Create())
            {
                var number = new byte[4];
                foreach (SaveEntryInfo entry in entries)
                {
                    byte[] name = Encoding.UTF8.GetBytes(entry.Name);
                    Wire.WriteInt32(number, 0, name.Length);
                    sha.TransformBlock(number, 0, 4, null, 0);
                    sha.TransformBlock(name, 0, name.Length, null, 0);
                    Wire.WriteInt32(number, 0, entry.RawSize);
                    sha.TransformBlock(number, 0, 4, null, 0);
                    sha.TransformBlock(entry.Hash, 0, entry.Hash.Length, null, 0);
                }

                sha.TransformFinalBlock(number, 0, 0);
                return sha.Hash!;
            }
        }

        internal static void WriteName(Stream stream, string name)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(name);
            if (bytes.Length > MaxNameBytes)
            {
                throw new InvalidDataException("a file name is too long");
            }

            Varint.Write(stream, bytes.Length);
            stream.Write(bytes, 0, bytes.Length);
        }

        internal static string ReadName(byte[] data, ref int position)
        {
            int size = Varint.Read(data, ref position);
            if (size > MaxNameBytes || size > data.Length - position)
            {
                throw new InvalidDataException("a file name is cut short or too long");
            }

            string name = Encoding.UTF8.GetString(data, position, size);
            position += size;
            return name;
        }
    }
}
