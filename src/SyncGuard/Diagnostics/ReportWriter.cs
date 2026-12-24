using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Kingmaker.Networking.Hash;
using Kingmaker.Networking.Serialization;
using SyncGuard.Compat;
using SyncGuard.Core;
using SyncGuard.Fixes;
using SyncGuard.Logic;
using UnityEngine;

namespace SyncGuard.Diagnostics
{
    /// <summary>
    /// Keeps one folder per desync incident under "SyncGuard/Reports" next to the game's own
    /// logs. On the host that folder ends up holding everything about the incident: the
    /// host's report, log and event journal, those each client sent, and cause.txt.
    /// </summary>
    internal static class ReportWriter
    {
        private const string FolderPrefix = "desync_";

        /// <summary>Folders about a session that broke off begin with this.</summary>
        public const string SessionEndPrefix = "break_";

        private static int _lastReceivedTick = int.MinValue;
        private static string? _lastReceivedFolder;

        public static string Root => Path.Combine(Application.persistentDataPath, "SyncGuard", "Reports");

        /// <summary>Creates the incident folder, writes this machine's report into it and returns the folder.</summary>
        public static string? Write(bool serious, int tick, List<string> summary, LocalDigest? digest)
        {
            try
            {
                string folder = CreateFolder(tick, serious ? "serious" : "potential");

                var text = new StringBuilder();
                text.Append("SyncGuard ").Append(Main.Version).Append(" desync report\n");
                text.Append("time: ").Append(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append('\n');
                text.Append("game: ").Append(GameApi.GameVersionText).Append('\n');
                text.Append("this machine is the ").Append(GameApi.IsHost ? "host" : "client").Append("\n\n");

                foreach (string line in summary)
                {
                    text.Append(line).Append('\n');
                }

                text.Append("\n== Fixes active in this session ==\n").Append(FixRegistry.Describe());
                text.Append("\n== Players, mods, DLC ==\n").Append(Preflight.LastText);

                PatchAudit.Invalidate();
                text.Append("\n== Code mods on this machine (Harmony owners) ==\n");
                foreach (OwnerSummary owner in PatchAudit.Owners())
                {
                    text.Append("  ").Append(owner.Owner).Append(": ").Append(owner.Methods).Append(" methods, ")
                        .Append(owner.Gameplay).Append(" outside UI/visual code, ").Append(owner.Transpilers).Append(" rewritten\n");
                }

                List<string> netPatches = PatchAudit.NetCriticalPatchedByOthers();
                if (netPatches.Count > 0)
                {
                    text.Append("\n== Networking and hashing methods patched by other mods ==\n");
                    foreach (string line in netPatches)
                    {
                        text.Append("  ").Append(line).Append('\n');
                    }
                }

                List<string> logicPatches = PatchAudit.GameplayPatchedByOthers();
                if (logicPatches.Count > 0)
                {
                    text.Append("\n== Game logic patched by other mods on this machine (").Append(logicPatches.Count).Append(" methods) ==\n");
                    foreach (string line in logicPatches)
                    {
                        text.Append("  ").Append(line).Append('\n');
                    }
                }

                text.Append("\n== Units: stats with modifiers, and buffs (not part of the state hash) ==\n").Append(UnitSheet.Build());

                if (digest != null)
                {
                    text.Append("\n== State digest at tick ").Append(digest.Table.Tick).Append(" (").Append(digest.Table.Count)
                        .Append(" pieces) ==\n");
                    var rows = new List<string>(digest.Table.Count);
                    foreach (KeyValuePair<ulong, ulong> entry in digest.Table.Entries)
                    {
                        rows.Add(digest.Label(entry.Key) + " = " + entry.Value.ToString("x16", CultureInfo.InvariantCulture));
                    }

                    rows.Sort(StringComparer.Ordinal);
                    foreach (string row in rows)
                    {
                        text.Append("  ").Append(row).Append('\n');
                    }
                }

                File.WriteAllText(OwnReport(folder), text.ToString(), new UTF8Encoding(false));
                Prune();
                return folder;
            }
            catch (Exception e)
            {
                Log.Error("Could not write the desync report", e);
                return null;
            }
        }

        /// <summary>This machine's report inside an incident folder.</summary>
        public static string OwnReport(string folder)
        {
            return Path.Combine(folder, GameApi.IsHost ? "report_host.txt" : "report_client.txt");
        }

        public static void Append(string? folder, List<string> lines)
        {
            if (folder == null)
            {
                return;
            }

            try
            {
                var text = new StringBuilder("\n");
                foreach (string line in lines)
                {
                    text.Append(line).Append('\n');
                }

                File.AppendAllText(OwnReport(folder), text.ToString(), new UTF8Encoding(false));
            }
            catch (Exception e)
            {
                Log.Debug("Could not append to the report: " + e.Message);
            }
        }

        /// <summary>
        /// Saves the whole state as JSON with the game's own state serializer into the incident
        /// folder. Must be called from inside a desync handler: the serializer needs the context
        /// the game sets up there.
        /// </summary>
        public static string? WriteStateDump(string? folder, HashableState state)
        {
            if (folder == null)
            {
                return null;
            }

            try
            {
                string path = Path.Combine(folder, "state.json");
                using (var writer = new StreamWriter(path, false, new UTF8Encoding(false)))
                {
                    GameStateJsonSerializer.Serializer.Serialize(writer, state, typeof(HashableState));
                }

                return path;
            }
            catch (Exception e)
            {
                Log.Error("Could not write the state dump", e);
                return null;
            }
            finally
            {
                try
                {
                    Kingmaker.EntitySystem.Persistence.JsonUtility.StrictReferenceResolver.Instance.ClearContexts();
                }
                catch (Exception)
                {
                }
            }
        }

        /// <summary>Host side: stores a file a client sent. The name is built here, never taken from the network.</summary>
        public static string? SaveReceived(string? folder, string senderName, ReceivedFile file)
        {
            try
            {
                folder ??= ReceivedFolder(file.Tick);
                string name = "from_" + SafeName(senderName) + (file.Kind == FileKind.Report ? "_report.txt" : "_gamelog.txt");
                string path = Path.Combine(folder, name);
                File.WriteAllBytes(path, file.Content);
                return path;
            }
            catch (Exception e)
            {
                Log.Error("Could not store a file received from " + senderName, e);
                return null;
            }
        }

        private static string CreateFolder(int tick, string kind)
        {
            string name = FolderPrefix + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)
                + "_tick" + tick.ToString(CultureInfo.InvariantCulture) + "_" + kind;
            string folder = Path.Combine(Root, name);
            Directory.CreateDirectory(folder);
            Prune();
            return folder;
        }

        /// <summary>Creates a folder for what is kept about a co-op session that ended at <paramref name="tick"/>.</summary>
        public static string SessionEndFolder(int tick, string? suffix)
        {
            string name = SessionEndPrefix + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)
                + "_tick" + tick.ToString(CultureInfo.InvariantCulture) + (string.IsNullOrEmpty(suffix) ? string.Empty : "_" + suffix);
            string folder = Path.Combine(Root, name);
            Directory.CreateDirectory(folder);
            Prune();
            return folder;
        }

        /// <summary>The folders about sessions that broke off, newest first.</summary>
        public static List<DirectoryInfo> SessionEndFolders()
        {
            var folders = new List<DirectoryInfo>();
            try
            {
                if (Directory.Exists(Root))
                {
                    folders.AddRange(new DirectoryInfo(Root).GetDirectories(SessionEndPrefix + "*"));
                    folders.Sort((a, b) => b.CreationTimeUtc.CompareTo(a.CreationTimeUtc));
                }
            }
            catch (Exception e)
            {
                Log.Debug("Could not list the session folders: " + e.Message);
            }

            return folders;
        }

        /// <summary>A folder for what a client sent about a tick this machine wrote no report for.</summary>
        public static string ReceivedFolder(int tick)
        {
            if (_lastReceivedTick == tick && _lastReceivedFolder != null && Directory.Exists(_lastReceivedFolder))
            {
                return _lastReceivedFolder;
            }

            _lastReceivedTick = tick;
            _lastReceivedFolder = CreateFolder(tick, "received");
            return _lastReceivedFolder;
        }

        /// <summary>A player's name as part of a file name.</summary>
        public static string SafeName(string name)
        {
            var text = new StringBuilder();
            foreach (char c in name)
            {
                text.Append(char.IsLetterOrDigit(c) ? c : '_');
            }

            if (text.Length == 0)
            {
                return "player";
            }

            return text.Length > 40 ? text.ToString(0, 40) : text.ToString();
        }

        // Keeps the newest incident folders. Only folders this class created (by prefix, directly
        // under the reports root) are ever removed.
        private static void Prune()
        {
            Prune(FolderPrefix);
            Prune(SessionEndPrefix);
        }

        // Desyncs and session ends are counted apart: sessions end far more often than they desync.
        private static void Prune(string prefix)
        {
            try
            {
                int keep = Math.Max(1, Main.Settings.KeepReports);
                var folders = new List<DirectoryInfo>(new DirectoryInfo(Root).GetDirectories(prefix + "*"));
                folders.Sort((a, b) => b.CreationTimeUtc.CompareTo(a.CreationTimeUtc));
                for (int i = keep; i < folders.Count; i++)
                {
                    folders[i].Delete(true);
                }
            }
            catch (Exception e)
            {
                Log.Debug("Could not prune old reports: " + e.Message);
            }
        }
    }
}
