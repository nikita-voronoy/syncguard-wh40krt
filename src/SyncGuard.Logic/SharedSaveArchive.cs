using System;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace SyncGuard.Logic
{
    /// <summary>
    /// The game's session payload omits the two pictures the load menu reads. Only a copy
    /// kept on disk needs them. Keep the game's processing of every other entry intact.
    /// </summary>
    internal sealed class SharedSaveArchive
    {
        private const string Thumbnail = "header.png";
        private const string HighRes = "highres.png";
        private const int MaxPreviewBytes = 8 * 1024 * 1024;
        private readonly byte[]? _thumbnail;
        private readonly byte[]? _highRes;

        private SharedSaveArchive(ZipArchive source)
        {
            _thumbnail = ReadPicture(source.GetEntry(Thumbnail));
            _highRes = ReadPicture(source.GetEntry(HighRes));
        }

        // Read under the same save lock as the game packer. No disk handles escape the lock.
        public static SharedSaveArchive Read(ZipArchive source) => new SharedSaveArchive(source);

        private static byte[]? ReadPicture(ZipArchiveEntry? entry)
        {
            if (entry == null || entry.Length == 0 || entry.Length > MaxPreviewBytes)
            {
                return null;
            }

            try
            {
                return SavePipeline.Read(entry);
            }
            catch (InvalidDataException)
            {
                return null;
            }
            catch (IOException)
            {
                return null;
            }
        }

        /// <summary>
        /// Fit the actual wire file, including its UTF-8 description. A large save can still
        /// have a tiny delta. Drop pictures only if neither the package nor the zip fits.
        /// </summary>
        public byte[] Prepare(ArraySegment<byte> payload, string meta, int maxBytes,
            Func<ArraySegment<byte>, int, SavePackResult?> pack, out string previews)
        {
            byte[] head = Encoding.UTF8.GetBytes(meta + "\n");
            int budget = maxBytes - head.Length;
            bool high = _highRes != null;
            bool small = _thumbnail != null;
            while (true)
            {
                ArraySegment<byte> zip = high || small ? Attach(payload, high) : payload;
                SavePackResult? packed = pack(zip, budget);
                ArraySegment<byte> data = packed != null && packed.Package.Length <= budget
                    ? new ArraySegment<byte>(packed.Package) : zip;
                if (data.Count <= budget)
                {
                    previews = high ? (small ? "both previews" : "large preview only") : (small ? "thumbnail only" : "no previews");
                    var content = new byte[head.Length + data.Count];
                    Buffer.BlockCopy(head, 0, content, 0, head.Length);
                    Buffer.BlockCopy(data.Array!, data.Offset, content, head.Length, data.Count);
                    return content;
                }

                if (high)
                {
                    high = false;
                }
                else if (small)
                {
                    small = false;
                }
                else
                {
                    throw new InvalidDataException("the shared save exceeds the transfer limit even without previews");
                }
            }
        }

        /// <summary>Only replace a local slot once its entire new copy is on the same volume.</summary>
        public static void Publish(string path, byte[] save)
        {
            string temp = path + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".part";
            try
            {
                File.WriteAllBytes(temp, save);
                if (File.Exists(path))
                {
                    File.Replace(temp, path, null);
                }
                else
                {
                    File.Move(temp, path);
                }
            }
            finally
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
        }

        private ArraySegment<byte> Attach(ArraySegment<byte> payload, bool includeHighRes)
        {
            byte[]? large = includeHighRes ? _highRes : null;
            using var stream = new MemoryStream(payload.Count + (_thumbnail?.Length ?? 0) + (large?.Length ?? 0) + 512);
            stream.Write(payload.Array!, payload.Offset, payload.Count);
            stream.Position = 0;
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
            {
                Add(zip, Thumbnail, _thumbnail);
                Add(zip, HighRes, large);
            }

            return new ArraySegment<byte>(stream.GetBuffer(), 0, checked((int)stream.Length));
        }

        private static void Add(ZipArchive zip, string name, byte[]? bytes)
        {
            if (bytes == null || zip.GetEntry(name) != null)
            {
                return;
            }

            using Stream file = zip.CreateEntry(name, CompressionLevel.NoCompression).Open();
            file.Write(bytes, 0, bytes.Length);
        }
    }
}
