using System;
using System.IO;
using System.Reflection;
using HarmonyLib;
using Kingmaker.Networking.NetGameFsm;
using Kingmaker.UI.Common;
using SyncGuard.Diagnostics;
using SyncGuard.Logic;
using SyncGuard.Net;
using UnityEngine;
using UnityModManagerNet;

namespace SyncGuard.Core
{
    /// <summary>
    /// Loads a new version of the mod without restarting the game.
    ///
    /// The game's mod manager can do this for a mod that allows it (EnableReloading on its entry
    /// class): it switches the mod off, loads the DLL from disk as a new assembly and calls the
    /// entry method again. Its own button for that is in its window; this class presses it when
    /// the DLL on disk is no longer the one that is running.
    ///
    /// Two rules keep it safe:
    ///
    ///   - never in a co-op session. The fixes that are active in a session were agreed between
    ///     the players when the save started loading; a mod that starts anew in the middle of a
    ///     session has agreed to nothing and would run without them, on this machine only. A
    ///     new version found during a session waits until the session is over. The lobby is
    ///     not a session yet: there the mod reloads at once;
    ///   - everything the running version put into the game is taken out first (Main.Stop
    ///     removes every patch, listener and handler), so no code of the old assembly is
    ///     called afterwards. The old assembly itself stays in memory: this runtime cannot
    ///     unload one.
    ///
    /// The first version that allows reloading has to be loaded by starting the game, because
    /// the mod manager decides whether a mod may be reloaded when it first loads it.
    /// </summary>
    internal static class HotReload
    {
        private const float CheckSeconds = 2f;

        private static UnityModManager.ModEntry? _entry;
        private static MethodInfo? _reload;
        private static string _dll = string.Empty;
        private static DateTime _loadedStamp;
        private static long _loadedSize;
        private static DateTime _seenStamp;
        private static long _seenSize;
        private static float _nextCheck;
        private static bool _waitingNoted;
        private static bool _failed;

        /// <summary>The mod manager allows this mod to be reloaded.</summary>
        public static bool Available { get; private set; }

        public static bool Enabled => Available && !_failed && Main.Settings.HotReload;

        private static bool Busy => SessionEnd.Busy || Rejoin.Reconnecting || SaveTransfer.Busy
            || SharedSave.Busy || CauseFinder.Busy || Collector.Busy;

        // A lobby has no negotiated simulation yet. A live party must keep its current patches.
        public static bool Ready => !Busy && !Recorder.Loading
            && (!GameApi.InRoom || GameApi.NetState == NetGame.State.InLobby);

        public static void Init(UnityModManager.ModEntry entry)
        {
            _entry = entry;
            _dll = Path.Combine(entry.Path, entry.Info.AssemblyName);
            Look(out _loadedStamp, out _loadedSize);
            _seenStamp = _loadedStamp;
            _seenSize = _loadedSize;
            try
            {
                // internal void UnityModManager.ModEntry.Reload()
                _reload = AccessTools.Method(typeof(UnityModManager.ModEntry), "Reload");
                Available = _reload != null && entry.CanReload;
            }
            catch (Exception e)
            {
                Available = false;
                Log.Debug("Reloading is not available: " + e.Message);
            }
        }

        /// <summary>
        /// Looks, every couple of seconds, whether the DLL on disk has changed. Returns true if a reload
        /// was carried out: the caller is then code of the replaced version and must return at once.
        /// </summary>
        public static bool Check()
        {
            if (!Enabled)
            {
                return false;
            }

            float now = Time.realtimeSinceStartup;
            if (now < _nextCheck)
            {
                return false;
            }

            _nextCheck = now + CheckSeconds;
            try
            {
                if (!Look(out DateTime stamp, out long size))
                {
                    return false;
                }

                if (stamp == _loadedStamp && size == _loadedSize)
                {
                    _waitingNoted = false;
                    _seenStamp = stamp;
                    _seenSize = size;
                    return false;
                }

                // A file that changed since the last look may still be being written: look once more.
                if (stamp != _seenStamp || size != _seenSize || !Readable())
                {
                    _seenStamp = stamp;
                    _seenSize = size;
                    return false;
                }

                // Leaving the room is how a waiting version gets its turn, and it is also the moment the
                // session's evidence is put away: that comes first, along with any background save/report work.
                if (!Ready)
                {
                    if (!_waitingNoted && !Busy)
                    {
                        string to = Main.ReadInfoVersion(_entry!.Path) ?? "?";
                        _waitingNoted = true;
                        Log.Info("A new version of the mod is on disk (" + Main.Version + " -> " + to
                            + "). It will be loaded, without restarting the game, as soon as the co-op session is over.");
                        Notice(L10n.Current.Format(HotReloadText.Pending, to));
                    }

                    return false;
                }

                return ReloadInstalled(Main.ReadInfoVersion(_entry!.Path) ?? "?");
            }
            catch (Exception e)
            {
                _failed = true;
                Log.Error("Loading the new version failed; restart the game to load it", e);
                return false;
            }
        }

        // Both callers have checked Ready on the game thread. An install we just committed
        // can skip the two file polls, even on filesystems with coarse timestamps.
        internal static bool ReloadInstalled(string version)
        {
            try
            {
                Log.Info("A new version of the mod is on disk (" + Main.Version + " -> " + version + "): loading it without restarting the game.");
                var entry = _entry!;
                Assembly previous = entry.Assembly;
                Main.ReloadedFrom = Main.Version;
                _reload!.Invoke(entry, null);
                if (entry.Active && !ReferenceEquals(entry.Assembly, previous))
                {
                    return true;
                }

                Log.Warn("The mod manager did not start the new version. Restart the game to load it.");
            }
            catch (Exception e)
            {
                Log.Error("Loading the new version failed; restart the game to load it", e);
            }

            _failed = true;
            Main.ReloadedFrom = null;
            Notice(L10n.Current.Format(UpdatesText.Restart, version));
            return true; // The old instance may already be unloaded. End this frame here.
        }

        /// <summary>One line on the screen. The mod is otherwise silent; this is the one thing worth telling a player who just installed an update.</summary>
        public static void Notice(string text)
        {
            if (!Main.Settings.HotReloadNotice)
            {
                return;
            }

            try
            {
                UIUtility.SendWarning(text);
            }
            catch (Exception e)
            {
                Log.Debug("Could not show the notice: " + e.Message);
            }
        }

        private static bool Look(out DateTime stamp, out long size)
        {
            stamp = default;
            size = 0;
            try
            {
                var info = new FileInfo(_dll);
                if (!info.Exists)
                {
                    return false;
                }

                stamp = info.LastWriteTimeUtc;
                size = info.Length;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        // An installer that is still writing the file holds it open.
        private static bool Readable()
        {
            try
            {
                using (var stream = new FileStream(_dll, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    return stream.Length > 0;
                }
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
