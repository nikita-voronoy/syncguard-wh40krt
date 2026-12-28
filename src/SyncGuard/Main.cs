using System;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using SyncGuard.Compat;
using SyncGuard.Core;
using SyncGuard.Diagnostics;
using SyncGuard.Fixes;
using SyncGuard.Logic;
using SyncGuard.Net;
using SyncGuard.Recovery;
using UnityEngine;
using UnityModManagerNet;

namespace SyncGuard
{
    /// <summary>
    /// Entry point for the game's built-in Unity Mod Manager (Info.json: EntryMethod).
    /// Load only wires callbacks; the mod starts and stops in OnToggle, so it can be
    /// switched off in the mod manager window and leaves nothing behind when it is.
    /// </summary>
    [EnableReloading]
    public static class Main
    {
        public const string HarmonyId = "syncguard";

        /// <summary>
        /// The version that was running before a reload without a restart, or null. The mod manager
        /// copies fields marked like this one from the replaced assembly into the new one; it looks
        /// for them by name among the public fields, hence public.
        /// </summary>
        [SaveOnReload]
        public static string? ReloadedFrom;

        private const float PollIntervalSeconds = 0.5f;

        private static bool _active;
        private static float _lastPoll;

        internal static Settings Settings { get; private set; } = new Settings();

        internal static string Version { get; private set; } = "0.0.0";

#if !NEXUS
        /// <summary>The mod's own folder.</summary>
        internal static string ModPath { get; private set; } = string.Empty;
#endif

        public static bool Load(UnityModManager.ModEntry modEntry)
        {
            // The mod manager read Info.json when the game started; after a reload the file on disk is newer.
#if !NEXUS
            ModPath = modEntry.Path;
#endif
            Version = ReadInfoVersion(modEntry.Path) ?? modEntry.Info.Version ?? Version;
            modEntry.Info.Version = Version;
            RefreshGameModVersion(modEntry.Info.Id, Version);
            Log.Init(modEntry.Logger);
            SettingsMenu.Bind(modEntry);
            try
            {
                Settings = Settings.Read(modEntry);
            }
            catch (Exception e)
            {
                Settings = new Settings();
                SettingsMenu.ReadOnly(modEntry);
                Log.Error("Cannot read Settings.xml. Keeping the file unchanged and using defaults until restart", e);
            }

            Log.Verbose = Settings.Verbose;
            if (!SettingsMenu.ReadFailed && Settings.Upgrade())
            {
                SettingsMenu.SaveChanges(modEntry);
            }

            modEntry.OnToggle = OnToggle;
            modEntry.OnUpdate = OnUpdate;
            modEntry.OnUnload = OnUnload;
            HotReload.Init(modEntry);
            return true;
        }

        /// <summary>The "Version" of the Info.json in the mod's folder, or null.</summary>
        internal static string? ReadInfoVersion(string modPath)
        {
            try
            {
                Match match = Regex.Match(File.ReadAllText(Path.Combine(modPath, "Info.json")), "\"Version\"\\s*:\\s*\"([^\"]*)\"");
                return match.Success && match.Groups[1].Value.Length > 0 ? match.Groups[1].Value : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // The mod manager asks before it replaces this assembly with a new one. By then it has switched
        // the mod off, which removed everything the mod had put into the game.
        private static bool OnUnload(UnityModManager.ModEntry modEntry)
        {
            return !_active;
        }

        private static bool OnToggle(UnityModManager.ModEntry modEntry, bool enable)
        {
            if (enable == _active)
            {
                return true;
            }

            // UMM may reload the mod in the lobby. During play or reconnecting, removing
            // negotiated patches on just this machine would change the simulation.
            if (!enable && (Rejoin.Reconnecting || (GameApi.InRoom
                && GameApi.NetState != Kingmaker.Networking.NetGameFsm.NetGame.State.InLobby)))
            {
                Log.Warn("Leave the co-op session before disabling SyncGuard.");
                return false;
            }

            _active = enable;
            if (enable)
            {
                // Patches go in now, at start-up, before the game compiles the code that calls the
                // patched methods. They do nothing until a session activates a fix.
                FixRegistry.InstallAll();
#if !NEXUS
                if (!SettingsMenu.ReadFailed)
                {
                    GitHubUpdates.Start();
                }
#endif
                if (Settings.Trace)
                {
                    try
                    {
                        RecorderHooks.Install();
                    }
                    catch (Exception e)
                    {
                        Log.Error("The event recorder could not be set up; everything else works without it", e);
                    }
                }

                try
                {
                    SaveTransfer.Install();
                }
                catch (Exception e)
                {
                    Log.Error("The faster save transfer could not be set up; saves travel the game's own way", e);
                }
            }
            else
            {
                Stop();
            }

            return true;
        }

        // Called by the mod manager every frame, on the main thread.
        private static void OnUpdate(UnityModManager.ModEntry modEntry, float deltaTime)
        {
            if (!_active)
            {
                return;
            }

            long started = Stopwatch.GetTimestamp();
            try
            {
                // Run frame & room-exit checks before HotReload so leaving a broken session always saves
                // its break evidence before a waiting update replaces the assembly.
                SessionWatcher.EveryFrame();
                SessionWatcher.FlushRoomExitIfNeeded();
                SpaceCombatSkipFix.EveryFrame();

                if (HotReload.Check())
                {
                    // A new version has taken over; this code belongs to the replaced one.
                    return;
                }

                if (ReloadedFrom != null)
                {
                    string from = ReloadedFrom;
                    ReloadedFrom = null;
                    Log.Info("SyncGuard " + Version + " was loaded without restarting the game (it replaced " + from + ").");
                    HotReload.Notice(L10n.Current.Format(HotReloadText.Updated, from, Version));
                    RefreshLobbyModList();
                }

                // Real time, not deltaTime: the game sets the time scale to zero while paused.
                float now = Time.realtimeSinceStartup;
                if (now - _lastPoll < PollIntervalSeconds)
                {
                    return;
                }

                _lastPoll = now;
                long pollStarted = Stopwatch.GetTimestamp();
                SessionWatcher.Poll();
#if !NEXUS
                if (GitHubUpdates.Poll())
                {
                    return; // UMM has replaced this instance.
                }
#endif
                Perf.Poll(Stopwatch.GetTimestamp() - pollStarted);
            }
            catch (Exception e)
            {
                Log.Error("Session watch failed", e);
            }
            finally
            {
                Perf.Frame(Stopwatch.GetTimestamp() - started);
            }
        }

        private static void Stop()
        {
            try
            {
#if !NEXUS
                GitHubUpdates.Stop();
#endif
                PeerRegistry.Withdraw();
                Recorder.SetEnabled(false);
                Recorder.Reset();
                RecorderHooks.Uninstall();
                CauseFinder.Pump();
                CauseFinder.Reset();
                SessionEnd.Reset();
                SaveTransfer.Uninstall();
                SharedSave.Uninstall();
                RoleMemory.Uninstall();
#if !NEXUS
                Updater.Reset();
#endif
                Rejoin.Reset();
                TickResend.Reset();
                ResyncDialog.Reset();
                FixCoordinator.Uninstall();
                FixRegistry.UninstallAll();
                Collector.Uninstall();
                DesyncObserver.Uninstall();
                SessionWatcher.Reset();
                ModChannel.Uninstall();
                SafePatcher.UnpatchAll();
                Preflight.Reset();
                Resync.Reset();
                Log.Info("SyncGuard is off: its listeners and patches are removed.");
            }
            catch (Exception e)
            {
                Log.Error("Stopping failed", e);
            }
        }

        private static void RefreshGameModVersion(string? modId, string version)
        {
            if (string.IsNullOrEmpty(modId))
            {
                return;
            }

            try
            {
                var used = Kingmaker.Utility.ModsInfo.UserModsData.Instance?.UsedMods;
                if (used == null)
                {
                    return;
                }

                for (int i = 0; i < used.Count; i++)
                {
                    if (used[i] != null && string.Equals(used[i].Id, modId, StringComparison.Ordinal))
                    {
                        used[i].Version = version;
                    }
                }
            }
            catch (Exception e)
            {
                Log.Debug("Could not refresh game mod version: " + e.Message);
            }
        }

        private static void RefreshLobbyModList()
        {
            try
            {
                if (GameApi.InRoom)
                {
                    Kingmaker.Networking.PhotonManager.Mods.OnJoinedLobby();
                }
            }
            catch (Exception e)
            {
                Log.Debug("Could not refresh lobby mod list: " + e.Message);
            }
        }
    }
}
