using System;
using System.Collections.Generic;
using System.IO;

namespace SyncGuard.Logic
{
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

        // The file format stores all headers before all packed bytes. Append both in
        // one call so a reused entry cannot get separated from its data or reordered.
        internal sealed class Builder
        {
            private readonly List<SaveEntryInfo> _entries;
            private readonly List<ArraySegment<byte>> _packed;

            public Builder(int capacity = 0)
            {
                _entries = new List<SaveEntryInfo>(capacity);
                _packed = new List<ArraySegment<byte>>(capacity);
            }

            public int Count => _entries.Count;

            public void Reuse(string name, byte[] hash, SaveLocation stored)
            {
                SaveEntryInfo entry = stored.Entry;
                Add(name, entry.RawSize, hash, entry.Codec, stored.Base.Packed(entry));
            }

            public byte[] Compress(string name, byte[] raw, byte[] hash, ISaveCodec codec)
            {
                byte[] packed = codec.Pack(raw, 0, raw.Length);
                Add(name, raw.Length, hash, codec.Id, new ArraySegment<byte>(packed));
                return packed;
            }

            public void Add(string name, int rawSize, byte[] hash, byte codec, ArraySegment<byte> bytes)
            {
                _entries.Add(new SaveEntryInfo(name, rawSize, hash, codec, 0, bytes.Count));
                _packed.Add(bytes);
            }

            public byte[] Write(out byte[] id)
            {
                id = SaveFormat.ManifestId(_entries);
                using var file = new MemoryStream();
                file.Write(Magic, 0, Magic.Length);
                file.Write(id, 0, 32);
                Varint.Write(file, _entries.Count);
                foreach (SaveEntryInfo entry in _entries)
                {
                    SaveFormat.WriteName(file, entry.Name);
                    Varint.Write(file, entry.RawSize);
                    file.Write(entry.Hash, 0, 32);
                    file.WriteByte(entry.Codec);
                    Varint.Write(file, entry.PackedSize);
                }

                foreach (ArraySegment<byte> part in _packed)
                {
                    file.Write(part.Array!, part.Offset, part.Count);
                }

                return file.ToArray();
            }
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
}
