using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using Kingmaker.Networking.Tools;
using SyncGuard.Logic;

namespace SyncGuard.Net
{
    /// <summary>Seeds the transfer cache with files the receiver already has on disk.</summary>
    internal static class LocalSaveImport
    {
        public static void ImportNewest(
            string savesFolder, string cacheFolder, SaveStore store, ISaveCodec codec, Action<string> log)
        {
            FileInfo? save = FindNewest(savesFolder);
            if (save == null)
            {
                return;
            }

            try
            {
                string mark = save.FullName + "|" + save.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture)
                    + "|" + save.Length.ToString(CultureInfo.InvariantCulture);
                string note = Path.Combine(cacheFolder, "own-save.txt");
                if (IsCached(store, note, mark))
                {
                    return;
                }

                var watch = Stopwatch.StartNew();
                int files;
                byte[] kept;
                using (var archive = new ZipArchive(save.OpenRead(), ZipArchiveMode.Read))
                {
                    files = SavePipeline.Import(AsSent(archive), store, codec, out kept);
                }

                Directory.CreateDirectory(cacheFolder);
                File.WriteAllLines(note, new[] { mark, SaveFormat.Hex(kept) });
                string seconds = watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture);
                log($"[Save] Cached {files} files from {save.Name} in {seconds} s for the next transfer.");
            }
            catch (Exception e)
            {
                // A local save is optional. The host can still send every file.
                log($"[Save] Skipping {save.Name} ({e.GetType().Name}: {e.Message}).");
            }
        }

        private static FileInfo? FindNewest(string folder)
        {
            if (!Directory.Exists(folder))
            {
                return null;
            }

            FileInfo? newest = null;
            foreach (string path in Directory.GetFiles(folder, "*.zks"))
            {
                var file = new FileInfo(path);
                if (file.Length > 0 && (newest == null || file.LastWriteTimeUtc > newest.LastWriteTimeUtc))
                {
                    newest = file;
                }
            }

            return newest;
        }

        private static bool IsCached(SaveStore store, string note, string mark)
        {
            if (!File.Exists(note))
            {
                return false;
            }

            string[] lines = File.ReadAllLines(note);
            if (lines.Length != 2 || lines[0] != mark)
            {
                return false;
            }

            // A matching marker may outlive the cache entry it refers to.
            foreach (byte[] id in store.Ids())
            {
                if (SaveFormat.Hex(id) == lines[1])
                {
                    return true;
                }
            }

            return false;
        }

        // Match the sender's fog compression. It strips both images and rewrites the header.
        private static IEnumerable<KeyValuePair<string, byte[]>> AsSent(ZipArchive archive)
        {
            long largestFog = 0;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (IsFog(entry.Name) && entry.Length > largestFog)
                {
                    largestFog = entry.Length;
                }
            }

            FogOfWarAreaCompressor? fog = largestFog > 0 ? new FogOfWarAreaCompressor(largestFog) : null;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string name = entry.Name;
                if (name == "header.png" || name == "highres.png" || name == "header.json")
                {
                    continue;
                }

                byte[] raw = SavePipeline.Read(entry);
                if (fog != null && IsFog(name))
                {
                    using (var input = new MemoryStream(raw, false))
                    using (var output = new MemoryStream())
                    {
                        fog.Compress(input, output);
                        raw = output.ToArray();
                    }
                }

                yield return new KeyValuePair<string, byte[]>(entry.FullName, raw);
            }
        }

        private static bool IsFog(string name)
        {
            return name.EndsWith(".fog", StringComparison.Ordinal);
        }
    }
}
