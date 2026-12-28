using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace SyncGuard.Logic
{
    /// <summary>Builds a package from a payload and takes a payload out of a package.</summary>
    public static class SaveExchange
    {
        // Wire values in version 2 of the save package.
        private enum EntryKind : byte
        {
            Whole = 0,
            Have = 1,
            Patch = 2,
        }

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
            IEnumerable<KeyValuePair<string, byte[]>> files, IList<SaveBase> here, ICollection<byte[]>? there,
            ISaveCodec codec, Func<byte, ISaveCodec> codecs)
        {
            var stats = new SaveExchangeStats();
            Func<byte[], SaveLocation?> find = Finder(here);
            using var body = new MemoryStream();
            var cache = new SaveBase.Builder();
            foreach (KeyValuePair<string, byte[]> file in files)
            {
                string name = file.Key;
                byte[] raw = file.Value;
                byte[] hash = SaveFormat.Sha256(raw);
                stats.Files++;
                stats.RawBytes += raw.Length;

                // Store the whole file locally, even when the receiver needs only a reference.
                SaveLocation? kept = find(hash);
                bool cached = kept != null && kept.Entry.RawSize == raw.Length;
                byte[]? whole = null;
                if (cached)
                {
                    cache.Reuse(name, hash, kept!);
                }
                else
                {
                    whole = cache.Compress(name, raw, hash, codec);
                }

                if (there != null && there.Contains(hash))
                {
                    if (cached)
                    {
                        stats.Same++;
                    }
                    else
                    {
                        stats.SameElsewhere++;
                    }

                    WriteEntryHead(body, EntryKind.Have, 0, name, raw.Length, hash);
                    continue;
                }

                // The local cache may use a codec that this receiver cannot read.
                whole ??= codec.Pack(raw, 0, raw.Length);
                SaveLocation? previous = SharedVersion(name, here, there);
                if (SmallerPatch(previous, raw, whole.Length, codec, codecs) is { } patch)
                {
                    stats.Patched++;
                    WriteEntryHead(body, EntryKind.Patch, codec.Id, name, raw.Length, hash);
                    body.Write(patch.Source, 0, 32);
                    Varint.Write(body, patch.RawSize);
                    WritePacked(body, patch.Bytes);
                }
                else
                {
                    stats.Whole++;
                    WriteEntryHead(body, EntryKind.Whole, codec.Id, name, raw.Length, hash);
                    WritePacked(body, whole);
                }
            }

            byte[] baseFile = cache.Write(out byte[] payloadId);
            using var package = new MemoryStream();
            package.Write(Magic, 0, Magic.Length);
            package.Write(payloadId, 0, 32);
            Varint.Write(package, stats.Files);
            body.WriteTo(package);
            byte[] result = package.ToArray();
            stats.PackageBytes = result.Length;
            return new SavePackResult(result, baseFile, payloadId, stats);
        }

        // Bases are already ordered by likeness. Only the first shared version is tried.
        private static SaveLocation? SharedVersion(string name, IList<SaveBase> here, ICollection<byte[]>? there)
        {
            if (there == null)
            {
                return null;
            }

            foreach (SaveBase stored in here)
            {
                if (stored.TryFind(name, out SaveEntryInfo? old) && old != null && there.Contains(old.Hash))
                {
                    return new SaveLocation(stored, old);
                }
            }

            return null;
        }

        private static (byte[] Source, int RawSize, byte[] Bytes)? SmallerPatch(
            SaveLocation? previous, byte[] raw, int wholeSize, ISaveCodec codec, Func<byte, ISaveCodec> codecs)
        {
            if (previous == null)
            {
                return null;
            }

            byte[] old = previous.Base.ReadRaw(previous.Entry, codecs);
            byte[] delta = BlockDelta.Make(old, raw);
            if (delta.Length >= raw.Length)
            {
                return null;
            }

            byte[] packed = codec.Pack(delta, 0, delta.Length);
            return packed.Length < wholeSize ? (previous.Entry.Hash, delta.Length, packed) : null;
        }

        private static void WritePacked(Stream body, byte[] bytes)
        {
            Varint.Write(body, bytes.Length);
            body.Write(bytes, 0, bytes.Length);
        }

        /// <summary>
        /// A payload as a base file, without anything to send: how a machine takes in a save of its own.
        /// </summary>
        public static byte[] Describe(IEnumerable<KeyValuePair<string, byte[]>> files, ISaveCodec codec, out byte[] id, out int count)
        {
            var cache = new SaveBase.Builder();
            foreach (KeyValuePair<string, byte[]> file in files)
            {
                cache.Compress(file.Key, file.Value, SaveFormat.Sha256(file.Value), codec);
            }

            count = cache.Count;
            return cache.Write(out id);
        }

        /// <summary>
        /// Rebuilds the payload a package describes and hands its files, in order, to
        /// <paramref name="emit"/>. <paramref name="find"/> looks content up by hash on this machine.
        /// Throws <see cref="InvalidDataException"/> if the package is damaged, counts on content that is
        /// not here, or yields a file whose hash is not the one it names. Files handed over before such
        /// an error must be thrown away by the caller.
        /// </summary>
        public static SaveUnpackResult Unpack(
            byte[] package, Func<byte[], SaveLocation?> find, ISaveCodec codec,
            Func<byte, ISaveCodec> codecs, Action<string, byte[]> emit)
        {
            if (!IsPackage(package, 0, package.Length))
            {
                throw new InvalidDataException("not a save package");
            }

            int position = Magic.Length;
            byte[] payloadId = ReadHash(package, ref position);
            int count = Varint.Read(package, ref position);
            if (count > SaveFormat.MaxFiles)
            {
                throw new InvalidDataException("the package lists too many files");
            }

            var stats = new SaveExchangeStats { PackageBytes = package.Length };
            var cache = new SaveBase.Builder(Math.Min(count, 4096));
            for (int i = 0; i < count; i++)
            {
                var entry = new EntryHeader(package, ref position);
                byte[] raw;
                switch (entry.Kind)
                {
                    case EntryKind.Have:
                        SaveLocation held = FindHeld(entry, find);
                        raw = held.Base.ReadRaw(held.Entry, codecs);
                        cache.Reuse(entry.Name, entry.Hash, held);
                        stats.Same++;
                        break;

                    case EntryKind.Whole:
                        ArraySegment<byte> packed = ReadPacked(package, ref position);
                        raw = codecs(entry.Codec).Unpack(package, packed.Offset, packed.Count, entry.RawSize);
                        Check(entry.Name, raw, entry.Hash);
                        cache.Add(entry.Name, entry.RawSize, entry.Hash, entry.Codec, packed);
                        stats.Whole++;
                        break;

                    case EntryKind.Patch:
                        raw = ApplyPatch(entry, package, ref position, find, codecs);
                        Check(entry.Name, raw, entry.Hash);
                        cache.Compress(entry.Name, raw, entry.Hash, codec);
                        stats.Patched++;
                        break;

                    default:
                        throw new InvalidDataException("the package has a part of an unknown kind");
                }

                stats.Files++;
                stats.RawBytes += raw.Length;
                emit(entry.Name, raw);
            }

            if (position != package.Length)
            {
                throw new InvalidDataException("the package is longer than its list of files");
            }

            byte[] baseFile = cache.Write(out byte[] id);
            if (!SaveFormat.Same(id, payloadId))
            {
                throw new InvalidDataException("the rebuilt save is not the one the package names");
            }

            return new SaveUnpackResult(baseFile, payloadId, stats);
        }

        private readonly struct EntryHeader
        {
            public EntryHeader(byte[] package, ref int position)
            {
                if (position > package.Length - 2)
                {
                    throw new InvalidDataException("the package is cut short");
                }

                Kind = (EntryKind)package[position++];
                Codec = package[position++];
                Name = SaveFormat.ReadName(package, ref position);
                RawSize = Varint.Read(package, ref position);
                if (RawSize > SaveFormat.MaxEntryBytes)
                {
                    throw new InvalidDataException("a file in the package names an excessive size");
                }

                Hash = ReadHash(package, ref position);
            }

            public EntryKind Kind { get; }
            public byte Codec { get; }
            public string Name { get; }
            public int RawSize { get; }
            public byte[] Hash { get; }
        }

        private static SaveLocation FindHeld(EntryHeader entry, Func<byte[], SaveLocation?> find)
        {
            // References carry no compressed data. Their reserved codec byte must be zero.
            if (entry.Codec != 0)
            {
                throw new InvalidDataException("the package is damaged");
            }

            SaveLocation? held = find(entry.Hash);
            if (held == null || held.Entry.RawSize != entry.RawSize)
            {
                throw new InvalidDataException("'" + entry.Name + "' is not on this machine as the sender was told it is");
            }

            return held;
        }

        private static byte[] ApplyPatch(
            EntryHeader entry, byte[] package, ref int position, Func<byte[], SaveLocation?> find, Func<byte, ISaveCodec> codecs)
        {
            byte[] source = ReadHash(package, ref position);
            int deltaSize = Varint.Read(package, ref position);
            if (deltaSize > SaveFormat.MaxEntryBytes)
            {
                throw new InvalidDataException("a patch in the package names an excessive size");
            }

            ArraySegment<byte> packed = ReadPacked(package, ref position);
            SaveLocation? old = find(source);
            if (old == null)
            {
                throw new InvalidDataException(
                    "the earlier version of '" + entry.Name + "' that the package carries changes to is not on this machine");
            }

            byte[] delta = codecs(entry.Codec).Unpack(package, packed.Offset, packed.Count, deltaSize);
            return BlockDelta.Apply(old.Base.ReadRaw(old.Entry, codecs), delta, entry.RawSize);
        }

        private static ArraySegment<byte> ReadPacked(byte[] package, ref int position)
        {
            int size = Varint.Read(package, ref position);
            if (size > package.Length - position)
            {
                throw new InvalidDataException("the package is cut short");
            }

            var bytes = new ArraySegment<byte>(package, position, size);
            position += size;
            return bytes;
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

        private static void WriteEntryHead(Stream body, EntryKind kind, byte codec, string name, int rawSize, byte[] hash)
        {
            body.WriteByte((byte)kind);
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
