using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace SyncGuard.Logic
{
    /// <summary>
    /// The steps the mod takes around the game's own transfer of a save.
    ///
    /// Sending: the game has made its payload, a zip of the save's files. <see cref="Prepare"/> turns
    /// it into a package that leaves out what every receiver said it holds, and keeps the payload
    /// here. Receiving: <see cref="Restore"/> turns a package back into a zip with the same files in
    /// the same order, which the game then reads as if it had arrived that way, and keeps the
    /// payload there. After both, the two machines hold the same base for the next transfer,
    /// whichever of them sends it.
    ///
    /// A machine can also take in a save of its own (<see cref="Import"/>): both players' games
    /// write saves of the same campaign, and a file the receiver already has in one of its own need
    /// not be sent, whoever wrote it.
    /// </summary>
    public static class SavePipeline
    {
        /// <summary>
        /// <paramref name="others"/> has, for every receiver, what that receiver said it holds.
        ///
        /// A package is made even when it comes out no smaller than the game's own payload (a first
        /// transfer packed with deflate is the same size): it is what leaves both sides with a base
        /// for the next one. Nothing is kept if it would be noticeably larger or exceed the
        /// caller's wire budget (a shared save can retry with fewer pictures).
        /// </summary>
        public static SavePackResult? Prepare(ArraySegment<byte> payload, SaveStore store, IList<SaveHoldings> others, ISaveCodec codec, Func<byte, ISaveCodec> codecs, int maxPackageBytes = int.MaxValue)
        {
            SavePackResult packed;
            using (var archive = new ZipArchive(new MemoryStream(payload.Array!, payload.Offset, payload.Count, false), ZipArchiveMode.Read))
            {
                packed = SaveExchange.Pack(Files(archive), KeptHere(store, archive), HeldByAll(others), codec, codecs);
            }

            if (packed.Package.Length > maxPackageBytes || packed.Package.Length > payload.Count + payload.Count / 100 + 512)
            {
                return null;
            }

            // Kept before it is sent: if the transfer breaks off, an extra copy here costs nothing, and
            // the other side simply never names it.
            store.Save(packed.PayloadId, packed.BaseFile);
            return packed;
        }

        /// <summary>
        /// The payload a package describes, as a zip. Throws <see cref="InvalidDataException"/> if it
        /// cannot be rebuilt exactly; everything kept here is then dropped, so that nothing of it is
        /// named as held any more and the next save comes whole.
        /// </summary>
        public static byte[] Restore(byte[] package, SaveStore store, ISaveCodec codec, Func<byte, ISaveCodec> codecs, out SaveExchangeStats stats)
        {
            try
            {
                SaveUnpackResult rebuilt;
                byte[] payload;
                using (var memory = new MemoryStream())
                {
                    // Read again a moment later by the game and then thrown away: packed lightly, so that
                    // it takes neither time nor a hundred megabytes of memory.
                    using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, true))
                    {
                        rebuilt = SaveExchange.Unpack(package, SaveExchange.Finder(store.OpenAllForRebuilding()), codec, codecs, (name, raw) =>
                        {
                            ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.Fastest);
                            using (Stream stream = entry.Open())
                            {
                                stream.Write(raw, 0, raw.Length);
                            }
                        });
                    }

                    payload = memory.ToArray();
                }

                store.Save(rebuilt.PayloadId, rebuilt.BaseFile);
                stats = rebuilt.Stats;
                return payload;
            }
            catch (Exception e)
            {
                store.Clear();
                if (e is InvalidDataException)
                {
                    throw;
                }

                throw new InvalidDataException(e.GetType().Name + ": " + e.Message);
            }
        }

        /// <summary>
        /// Takes in a save of this machine's own, given as the files a sender's game would put into its
        /// payload. Returns the number of files.
        /// </summary>
        public static int Import(IEnumerable<KeyValuePair<string, byte[]>> files, SaveStore store, ISaveCodec codec, out byte[] id)
        {
            byte[] baseFile = SaveExchange.Describe(files, codec, out id, out int count);
            store.SaveOwn(id, baseFile);
            return count;
        }

        /// <summary>What this machine holds, to tell the others.</summary>
        public static SaveHoldings Holdings(SaveStore store)
        {
            var holdings = new SaveHoldings();
            foreach (SaveBase stored in store.OpenAll())
            {
                foreach (SaveEntryInfo entry in stored.Entries)
                {
                    holdings.Files.Add(entry.Hash);
                }
            }

            return holdings;
        }

        /// <summary>
        /// Sends a small made-up save through every step, twice, between two folders under
        /// <paramref name="folder"/>, and compares what comes out with what went in. Null if all is
        /// well, otherwise what is wrong. This is how a copy of the mod finds out, on the runtime it
        /// actually runs on, that zip, hashing, packing and the folder it keeps saves in all work.
        /// </summary>
        public static string? SelfTest(string folder, ISaveCodec codec, Func<byte, ISaveCodec> codecs)
        {
            string first = Path.Combine(folder, "selftest-1");
            string second = Path.Combine(folder, "selftest-2");
            try
            {
                Wipe(first);
                Wipe(second);
                var sender = new SaveStore(first);
                var receiver = new SaveStore(second);

                var text = new StringBuilder();
                for (int i = 0; i < 4000; i++)
                {
                    text.Append("{\"$id\":\"").Append(i * 7919 % 1000).Append("\",\"m_Blueprint\":\"0a1b2c3d\",\"Value\":").Append(i % 13).Append("},");
                }

                byte[] area = Encoding.ASCII.GetBytes(text.ToString());
                byte[] party = Encoding.ASCII.GetBytes(text.ToString(0, 30000));
                var save = new List<KeyValuePair<string, byte[]>>
                {
                    new KeyValuePair<string, byte[]>("area.json", area),
                    new KeyValuePair<string, byte[]>("party.json", party),
                    new KeyValuePair<string, byte[]>("empty", new byte[0]),
                };

                string? problem = SendThrough(save, sender, receiver, codec, codecs, out _);
                if (problem != null)
                {
                    return "first transfer: " + problem;
                }

                // The other way, with one file changed a little: it must go as changes, the rest not at all.
                var changed = (byte[])party.Clone();
                changed[12345] ^= 1;
                save[1] = new KeyValuePair<string, byte[]>("party.json", changed);
                problem = SendThrough(save, receiver, sender, codec, codecs, out SaveExchangeStats stats);
                if (problem != null)
                {
                    return "second transfer: " + problem;
                }

                if (stats.Same != 2 || stats.Patched != 1 || stats.Whole != 0)
                {
                    return "the second transfer did not build on the first (" + stats.Same + " kept, " + stats.Patched + " changed, " + stats.Whole + " whole)";
                }

                return null;
            }
            catch (Exception e)
            {
                return e.GetType().Name + ": " + e.Message;
            }
            finally
            {
                Wipe(first);
                Wipe(second);
            }
        }

        private static string? SendThrough(
            List<KeyValuePair<string, byte[]>> save, SaveStore from, SaveStore to, ISaveCodec codec, Func<byte, ISaveCodec> codecs, out SaveExchangeStats stats)
        {
            stats = new SaveExchangeStats();
            ArraySegment<byte> payload;
            using (var memory = new MemoryStream())
            {
                using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, true))
                {
                    foreach (KeyValuePair<string, byte[]> file in save)
                    {
                        using (Stream stream = archive.CreateEntry(file.Key).Open())
                        {
                            stream.Write(file.Value, 0, file.Value.Length);
                        }
                    }
                }

                payload = new ArraySegment<byte>(memory.ToArray());
            }

            SavePackResult? packed = Prepare(payload, from, new List<SaveHoldings> { Holdings(to) }, codec, codecs);
            if (packed == null)
            {
                return "no package was made";
            }

            stats = packed.Stats;
            byte[] restored = Restore(packed.Package, to, codec, codecs, out _);
            using (var archive = new ZipArchive(new MemoryStream(restored), ZipArchiveMode.Read))
            {
                if (archive.Entries.Count != save.Count)
                {
                    return "the number of files differs";
                }

                for (int i = 0; i < save.Count; i++)
                {
                    ZipArchiveEntry entry = archive.Entries[i];
                    if (entry.FullName != save[i].Key || !SaveFormat.Same(Read(entry), save[i].Value))
                    {
                        return "'" + save[i].Key + "' did not come back as it went in";
                    }
                }
            }

            return null;
        }

        // What this machine keeps, the base most like the payload first.
        private static List<SaveBase> KeptHere(SaveStore store, ZipArchive archive)
        {
            List<SaveBase> kept = store.OpenAll();
            if (kept.Count < 2)
            {
                return kept;
            }

            var shape = new List<KeyValuePair<string, long>>();
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                shape.Add(new KeyValuePair<string, long>(entry.FullName, entry.Length));
            }

            return SaveExchange.ByLikeness(kept, shape);
        }

        // Content that every receiver said it holds.
        private static ICollection<byte[]>? HeldByAll(IList<SaveHoldings> others)
        {
            if (others.Count == 0)
            {
                return null;
            }

            if (others.Count == 1)
            {
                return others[0].Files;
            }

            var all = new HashSet<byte[]>(others[0].Files, HashComparer.Instance);
            for (int i = 1; i < others.Count; i++)
            {
                all.IntersectWith(others[i].Files);
            }

            return all;
        }

        // One file in memory at a time.
        private static IEnumerable<KeyValuePair<string, byte[]>> Files(ZipArchive archive)
        {
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                yield return new KeyValuePair<string, byte[]>(entry.FullName, Read(entry));
            }
        }

        /// <summary>The whole content of a zip entry.</summary>
        public static byte[] Read(ZipArchiveEntry entry)
        {
            var raw = new byte[entry.Length];
            using (Stream stream = entry.Open())
            {
                int at = 0;
                while (at < raw.Length)
                {
                    int read = stream.Read(raw, at, raw.Length - at);
                    if (read <= 0)
                    {
                        throw new InvalidDataException("'" + entry.FullName + "' is shorter than the zip says");
                    }

                    at += read;
                }
            }

            return raw;
        }

        private static void Wipe(string folder)
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, true);
            }
        }
    }
}
