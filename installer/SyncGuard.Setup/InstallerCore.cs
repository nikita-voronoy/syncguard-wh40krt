using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;

namespace SyncGuard.Setup
{
    /// <summary>
    /// Everything the installer does to the disk, with no user interface and no knowledge of
    /// Windows, so that it can be tested anywhere.
    ///
    /// It runs on whatever .NET Framework 4.x the user's Windows has, so it sticks to members
    /// that have been in the framework since version 4.0.
    /// </summary>
    public static class InstallerCore
    {
        public const string ModFolderName = "SyncGuard";

        /// <summary>The files the installer writes. SyncGuard.dll goes last so hot-reload sees Info.json and .pdb ready.</summary>
        public static readonly string[] PayloadFiles = { "Info.json", "SyncGuard.pdb", "SyncGuard.dll" };

        /// <summary>
        /// Files that belong to the mod but that not every build has: the signed package a copy of the mod
        /// can hand to another player. One left over from another build is removed.
        /// </summary>
        public static readonly string[] OptionalPayloadFiles = { "SyncGuard.update" };

        private const string SettingsFile = "Settings.xml";
        private const string NewSuffix = ".new";
        private const string OldSuffix = ".old";

        // The mod manager does not load SyncGuard.dll itself but a copy it keeps next to it,
        // SyncGuard.dll.<number>.cache (plus .cache.pdb).
        private const string CachePattern = "SyncGuard.dll.*.cache*";

        /// <summary>The first version of the mod that loads a newer one by itself, without the game being restarted.</summary>
        public static readonly Version FirstSelfReloadingVersion = new Version(0, 6, 3);

        /// <summary>
        /// Whether the mod with this version, if it is the one running in the game, picks up new files on its
        /// own. Then the game need not be closed to update it.
        /// </summary>
        public static bool ReloadsItself(string? installedVersion)
        {
            Version? version;
            return installedVersion != null && Version.TryParse(installedVersion, out version) && version != null
                && version >= FirstSelfReloadingVersion;
        }

        /// <summary>The game's per-user data folder, given the user's AppData\LocalLow.</summary>
        public static string GameDataDir(string localLowDir)
        {
            return Path.Combine(localLowDir, "Owlcat Games", "Warhammer 40000 Rogue Trader");
        }

        /// <summary>Where the mod lives: the game's built-in mod manager loads every folder under UnityModManager.</summary>
        public static string TargetDir(string gameDataDir)
        {
            return Path.Combine(gameDataDir, "UnityModManager", ModFolderName);
        }

        /// <summary>The "Version" value of an Info.json text, or null.</summary>
        public static string? ReadVersion(string? infoJson)
        {
            if (infoJson == null)
            {
                return null;
            }

            Match match = Regex.Match(infoJson, "\"Version\"\\s*:\\s*\"([^\"]*)\"");
            return match.Success ? match.Groups[1].Value : null;
        }

        /// <summary>The version installed in a mod folder, or null if the mod is not there.</summary>
        public static string? InstalledVersion(string targetDir)
        {
            string info = Path.Combine(targetDir, "Info.json");
            if (!File.Exists(info))
            {
                return null;
            }

            return ReadVersion(File.ReadAllText(info)) ?? "?";
        }

        /// <summary>
        /// Writes the payload so that the folder ends up holding either the complete new version or
        /// exactly what it held before: new files are first written under temporary names, then
        /// swapped in one by one, and if anything fails on the way every swap is undone.
        /// Files the installer does not own, such as Settings.xml, are left alone.
        /// </summary>
        public static void Install(string targetDir, IList<KeyValuePair<string, byte[]>> files)
        {
            Directory.CreateDirectory(targetDir);

            // SyncGuard.dll is what a running mod watches for hot-reload, so it is swapped into place last,
            // after Info.json, SyncGuard.pdb and any optional update package are already there.
            var ordered = new List<KeyValuePair<string, byte[]>>(files.Count);
            for (int i = 0; i < files.Count; i++)
            {
                if (!string.Equals(files[i].Key, "SyncGuard.dll", StringComparison.OrdinalIgnoreCase))
                {
                    ordered.Add(files[i]);
                }
            }

            for (int i = 0; i < files.Count; i++)
            {
                if (string.Equals(files[i].Key, "SyncGuard.dll", StringComparison.OrdinalIgnoreCase))
                {
                    ordered.Add(files[i]);
                }
            }

            int count = ordered.Count;
            var movedAside = new bool[count];
            var placed = new bool[count];
            try
            {
                for (int i = 0; i < count; i++)
                {
                    File.WriteAllBytes(Path.Combine(targetDir, ordered[i].Key + NewSuffix), ordered[i].Value);
                }

                for (int i = 0; i < count; i++)
                {
                    string final = Path.Combine(targetDir, ordered[i].Key);
                    DeleteIfExists(final + OldSuffix);
                    if (File.Exists(final))
                    {
                        File.Move(final, final + OldSuffix);
                        movedAside[i] = true;
                    }

                    File.Move(final + NewSuffix, final);
                    placed[i] = true;
                }
            }
            catch (Exception)
            {
                for (int i = count - 1; i >= 0; i--)
                {
                    string final = Path.Combine(targetDir, ordered[i].Key);
                    try
                    {
                        if (placed[i])
                        {
                            File.Delete(final);
                        }

                        if (movedAside[i])
                        {
                            File.Move(final + OldSuffix, final);
                        }
                    }
                    catch (Exception)
                    {
                        // Nothing more can be done for this file; the error that started this is the one reported.
                    }

                    TryDelete(final + NewSuffix);
                }

                throw;
            }

            for (int i = 0; i < count; i++)
            {
                TryDelete(Path.Combine(targetDir, ordered[i].Key + OldSuffix));
            }

            // A local recovery copy can also come from a manual DLL-only install without symbols.
            if (!ordered.Exists(file => file.Key == "SyncGuard.pdb"))
            {
                TryDelete(Path.Combine(targetDir, "SyncGuard.pdb"));
            }

            // An optional file that this version did not bring belonged to the version it replaced.
            foreach (string optional in OptionalPayloadFiles)
            {
                bool brought = false;
                for (int i = 0; i < count; i++)
                {
                    brought |= ordered[i].Key == optional;
                }

                if (!brought)
                {
                    TryDelete(Path.Combine(targetDir, optional));
                }
            }

            // The mod manager recognises its cached copy of the DLL by a 16-bit number made from the
            // DLL's timestamp and the mod's version. Removing the copies rules out the chance that
            // an old one is taken for the new DLL; the manager makes a fresh copy at the next start.
            foreach (string cache in Directory.GetFiles(targetDir, CachePattern))
            {
                TryDelete(cache);
            }
        }

        /// <summary>
        /// Removes the mod: the payload, its settings and the mod manager's cached copies. The folder
        /// itself is removed only if nothing else is left in it. Returns the names of whatever was
        /// left because the installer does not own it.
        /// </summary>
        public static List<string> Uninstall(string targetDir)
        {
            var leftover = new List<string>();
            if (!Directory.Exists(targetDir))
            {
                return leftover;
            }

            for (int i = 0; i < PayloadFiles.Length; i++)
            {
                string file = Path.Combine(targetDir, PayloadFiles[i]);
                DeleteIfExists(file);
                DeleteIfExists(file + NewSuffix);
                DeleteIfExists(file + OldSuffix);
            }

            foreach (string optional in OptionalPayloadFiles)
            {
                DeleteIfExists(Path.Combine(targetDir, optional));
                DeleteIfExists(Path.Combine(targetDir, optional + NewSuffix));
                DeleteIfExists(Path.Combine(targetDir, optional + OldSuffix));
            }

            UpdateBackup.Remove(targetDir);
            DeleteIfExists(Path.Combine(targetDir, SettingsFile));
            foreach (string cache in Directory.GetFiles(targetDir, CachePattern))
            {
                DeleteIfExists(cache);
            }

            foreach (string entry in Directory.GetFileSystemEntries(targetDir))
            {
                leftover.Add(Path.GetFileName(entry));
            }

            if (leftover.Count == 0)
            {
                Directory.Delete(targetDir);
            }

            return leftover;
        }

        /// <summary>
        /// Whether the mod in this folder is set to take newer versions from other players: true, false,
        /// or null if its settings do not say (which the mod reads as "no").
        /// </summary>
        public static bool? AcceptsUpdates(string targetDir)
        {
            string path = Path.Combine(targetDir, SettingsFile);
            if (!File.Exists(path))
            {
                return null;
            }

            Match match = AcceptUpdatesElement.Match(File.ReadAllText(path));
            return match.Success ? match.Groups[1].Value == "true" : (bool?)null;
        }

        /// <summary>
        /// Writes that choice into the mod's settings file, touching nothing else in it. The file is the
        /// mod manager's XML; the mod fills in whatever is not written there.
        /// </summary>
        public static void SetAcceptUpdates(string targetDir, bool accept)
        {
            Directory.CreateDirectory(targetDir);
            string path = Path.Combine(targetDir, SettingsFile);
            string element = "<AcceptUpdates>" + (accept ? "true" : "false") + "</AcceptUpdates>";
            if (!File.Exists(path))
            {
                File.WriteAllText(
                    path,
                    "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n"
                        + "<Settings xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" xmlns:xsi=\"http://www.w3.org/2001/XMLSchema-instance\">\r\n"
                        + "  " + element + "\r\n</Settings>");
                return;
            }

            string text = File.ReadAllText(path);
            if (AcceptUpdatesElement.IsMatch(text))
            {
                text = AcceptUpdatesElement.Replace(text, element, 1);
            }
            else
            {
                int end = text.LastIndexOf("</Settings>", StringComparison.Ordinal);
                if (end >= 0)
                {
                    text = text.Insert(end, "  " + element + "\r\n");
                }
                else if (SelfClosingSettings.IsMatch(text))
                {
                    text = SelfClosingSettings.Replace(text, "$1>\r\n  " + element + "\r\n</Settings>", 1);
                }
                else
                {
                    throw new InvalidDataException("The mod's settings file is not what the mod writes: " + path);
                }
            }

            File.WriteAllText(path, text);
        }

        private static readonly Regex AcceptUpdatesElement = new Regex("<AcceptUpdates>\\s*(true|false)\\s*</AcceptUpdates>");
        private static readonly Regex SelfClosingSettings = new Regex("(<Settings\\b[^>]*?)\\s*/>");

        private static void DeleteIfExists(string path)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }

        private static void TryDelete(string path)
        {
            try
            {
                DeleteIfExists(path);
            }
            catch (Exception)
            {
                // Only ever used for leftovers that do no harm if they stay.
            }
        }
    }
}
