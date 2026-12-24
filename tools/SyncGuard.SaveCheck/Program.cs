using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using SyncGuard.Core;
using SyncGuard.Logic;

namespace SyncGuard.SaveCheck
{
    internal static class Program
    {
        private const double RelayKilobytesPerSecond = 233;

        private static readonly ISaveCodec Deflate = new DeflateCodec();
        private static NativeBrotli? _brotli;

        private static int Main(string[] args)
        {
            bool onlyDeflate = false;
            var names = new List<string>();
            foreach (string arg in args)
            {
                if (arg == "--deflate")
                {
                    onlyDeflate = true;
                }
                else
                {
                    names.Add(arg);
                }
            }

            if (names.Count < 2)
            {
                Console.WriteLine("usage: SaveCheck <folder with saves> <step> [<step> ...] [--deflate]");
                Console.WriteLine("  a step is a save file to send (the direction alternates), or own:<save file>:");
                Console.WriteLine("  the machine that receives next first reads that file as a save of its own.");
                return 2;
            }

            Console.WriteLine("runtime: " + (Type.GetType("Mono.Runtime") != null ? "Mono" : "not Mono"));
            string? brotliProblem = null;
            _brotli = onlyDeflate ? null : NativeBrotli.TryCreate(out brotliProblem);
            Console.WriteLine(_brotli != null ? "Brotli from the game's runtime library: works" : "Brotli: not used (" + (onlyDeflate ? "switched off" : brotliProblem ?? "unavailable") + ")");
            ISaveCodec codec = _brotli != null ? (ISaveCodec)_brotli : Deflate;

            string folder = names[0];
            string work = Path.Combine(Directory.GetCurrentDirectory(), "savecheck-work");
            if (Directory.Exists(work))
            {
                Directory.Delete(work, true);
            }

            Console.WriteLine("the mod's own check of itself on this runtime: " + (SavePipeline.SelfTest(work, codec, Codecs) ?? "passed"));
            var first = new SaveStore(Path.Combine(work, "first-machine"));
            var second = new SaveStore(Path.Combine(work, "second-machine"));
            Console.WriteLine();
            Console.WriteLine(string.Format("{0,-34} {1,-9} {2,9} {3,9} {4,8} {5,8}  {6,-34} {7,7} {8,7}  {9}",
                "save", "direction", "game KB", "sent KB", "game s", "sent s", "files: has (own) / changes / whole", "prep s", "take s", "check"));
            bool allGood = true;
            int transfer = 0;
            for (int i = 1; i < names.Count; i++)
            {
                // The second transfer goes back the other way, the third forth again.
                bool forth = transfer % 2 == 0;
                SaveStore from = forth ? first : second;
                SaveStore to = forth ? second : first;

                if (names[i].StartsWith("own:", StringComparison.Ordinal))
                {
                    string own = names[i].Substring(4);
                    var reading = Stopwatch.StartNew();
                    int count = SavePipeline.Import(OwnFiles(Path.Combine(folder, own)), to, codec, out _);
                    Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0,-34} machine {1} reads it as a save of its own: {2} files in {3:0.0} s",
                        Short(own), forth ? 2 : 1, count, reading.Elapsed.TotalSeconds));
                    continue;
                }

                transfer++;
                ArraySegment<byte> payload = GamePayload(Path.Combine(folder, names[i]));
                var watch = Stopwatch.StartNew();
                SavePackResult? packed = SavePipeline.Prepare(payload, from, new List<SaveHoldings> { Told(to) }, codec, Codecs);
                double prepare = watch.Elapsed.TotalSeconds;
                if (packed == null)
                {
                    Console.WriteLine(names[i] + ": no package (it would be larger than the game's payload)");
                    continue;
                }

                watch.Restart();
                byte[] restored = SavePipeline.Restore(packed.Package, to, codec, Codecs, out _);
                double take = watch.Elapsed.TotalSeconds;
                string verdict = SameFiles(payload, restored);
                allGood &= verdict == "identical";
                SaveExchangeStats stats = packed.Stats;
                Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0,-34} {1,-9} {2,9:0} {3,9:0} {4,8:0.0} {5,8:0.0}  {6,-34} {7,7:0.0} {8,7:0.0}  {9}",
                    Short(names[i]), forth ? "1 -> 2" : "2 -> 1", payload.Count / 1024.0, packed.Package.Length / 1024.0,
                    payload.Count / 1024.0 / RelayKilobytesPerSecond, packed.Package.Length / 1024.0 / RelayKilobytesPerSecond,
                    (stats.Same + stats.SameElsewhere) + " (" + stats.SameElsewhere + ") / " + stats.Patched + " / " + stats.Whole, prepare, take, verdict));
            }

            Console.WriteLine();
            Console.WriteLine("kept on the first machine:  " + Kept(first) + "; on the second: " + Kept(second));
            Directory.Delete(work, true);
            Console.WriteLine(allGood ? "every save arrived identical" : "SOMETHING DID NOT ARRIVE AS IT WAS SENT");
            return allGood ? 0 : 1;
        }

        // What one machine tells the other it holds, through the same message the mod sends.
        private static SaveHoldings Told(SaveStore store)
        {
            byte[] framed = SaveHoldingsMessage.Encode(SavePipeline.Holdings(store));
            if (!SaveHoldingsMessage.TryDecode(framed, framed.Length, out SaveHoldings told))
            {
                throw new InvalidDataException("the message about what is held did not decode");
            }

            return told;
        }

        private static ISaveCodec Codecs(byte id)
        {
            if (id == DeflateCodec.CodecId)
            {
                return Deflate;
            }

            if (id == NativeBrotli.CodecId && _brotli != null)
            {
                return _brotli;
            }

            throw new InvalidDataException("unknown codec " + id);
        }

        private static string Short(string name)
        {
            return name.Length > 34 ? name.Substring(0, 31) + "..." : name;
        }

        private static string Kept(SaveStore store)
        {
            var parts = new List<string>();
            foreach (byte[] id in store.Ids())
            {
                parts.Add(SaveFormat.Hex(id).Substring(0, 8));
            }

            return parts.Count + " (" + string.Join(", ", parts.ToArray()) + ")";
        }

        // What the game's SavePacker.RepackSaveToSend makes of a save file: the same zip without the two
        // screenshots, each *.fog reduced to four bits of one colour channel per pixel, two pixels a byte.
        private static ArraySegment<byte> GamePayload(string path)
        {
            var memory = new MemoryStream();
            using (var input = new ZipArchive(File.OpenRead(path), ZipArchiveMode.Read))
            using (var output = new ZipArchive(memory, ZipArchiveMode.Create, true))
            {
                foreach (ZipArchiveEntry entry in input.Entries)
                {
                    if (entry.Name == "header.png" || entry.Name == "highres.png")
                    {
                        continue;
                    }

                    byte[] raw = ReadAll(entry);
                    using (Stream stream = output.CreateEntry(entry.FullName).Open())
                    {
                        if (entry.Name.EndsWith(".fog", StringComparison.Ordinal))
                        {
                            int pairs = raw.Length / 3 / 2;
                            var packed = new byte[4 + pairs];
                            packed[0] = (byte)(raw.Length >> 24);
                            packed[1] = (byte)(raw.Length >> 16);
                            packed[2] = (byte)(raw.Length >> 8);
                            packed[3] = (byte)raw.Length;
                            for (int i = 0; i < pairs; i++)
                            {
                                int a = raw[i * 2 * 3 + 1] / 16;
                                int b = raw[(i * 2 + 1) * 3 + 1] / 16;
                                packed[4 + i] = (byte)((a << 4) | b);
                            }

                            stream.Write(packed, 0, packed.Length);
                        }
                        else
                        {
                            stream.Write(raw, 0, raw.Length);
                        }
                    }
                }
            }

            return new ArraySegment<byte>(memory.GetBuffer(), 0, (int)memory.Length);
        }

        // A machine's own save as the mod reads it: the files a sender's game would put into its payload,
        // without the header (a sender rewrites it, so it never matches).
        private static IEnumerable<KeyValuePair<string, byte[]>> OwnFiles(string path)
        {
            ArraySegment<byte> payload = GamePayload(path);
            using (var archive = new ZipArchive(new MemoryStream(payload.Array!, payload.Offset, payload.Count, false), ZipArchiveMode.Read))
            {
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    if (entry.Name != "header.json")
                    {
                        yield return new KeyValuePair<string, byte[]>(entry.FullName, ReadAll(entry));
                    }
                }
            }
        }

        private static byte[] ReadAll(ZipArchiveEntry entry)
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
                        throw new InvalidDataException("short read");
                    }

                    at += read;
                }
            }

            return raw;
        }

        // Same names in the same order with the same content.
        private static string SameFiles(ArraySegment<byte> payload, byte[] restored)
        {
            using (var expected = new ZipArchive(new MemoryStream(payload.Array!, payload.Offset, payload.Count, false), ZipArchiveMode.Read))
            using (var actual = new ZipArchive(new MemoryStream(restored), ZipArchiveMode.Read))
            {
                if (expected.Entries.Count != actual.Entries.Count)
                {
                    return "DIFFERENT NUMBER OF FILES";
                }

                for (int i = 0; i < expected.Entries.Count; i++)
                {
                    if (expected.Entries[i].FullName != actual.Entries[i].FullName)
                    {
                        return "DIFFERENT NAME AT " + i;
                    }

                    byte[] a = ReadAll(expected.Entries[i]);
                    byte[] b = ReadAll(actual.Entries[i]);
                    if (!SaveFormat.Same(a, b))
                    {
                        return "DIFFERENT CONTENT IN " + expected.Entries[i].FullName;
                    }
                }
            }

            return "identical";
        }
    }
}
