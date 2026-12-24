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
}
