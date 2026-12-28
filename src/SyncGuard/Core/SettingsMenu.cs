using System;
using Kingmaker;
using SyncGuard.Diagnostics;
using SyncGuard.Logic;
using SyncGuard.Net;
using UnityEngine;
using UnityModManagerNet;
using Warhammer.SpaceCombat.Blueprints;

namespace SyncGuard.Core
{
    /// <summary>Drawn inside UMM's own scroll view. Only edit settings between sessions.</summary>
    internal static partial class SettingsMenu
    {
        // Keep the order in sync with TabLabels. Nexus shows Reload in the last slot.
        private enum Tab
        {
            Play,
            Coop,
            Reports,
            Fixes,
            Updates,
        }

        private static Translations? _tabLanguage;
        private static string[] _tabs = Array.Empty<string>();
        private static Tab _tab;
        private static bool _changed;
        private static bool _saveFailed;

        public static bool SaveFailed => _saveFailed;
        public static bool ReadFailed { get; private set; }

        public static void Bind(UnityModManager.ModEntry entry)
        {
            ReadFailed = false;
            _saveFailed = false;
            entry.OnGUI = Draw;
            // UMM calls this before replacing the DLL. A clean panel must not undo
            // changes made on disk by the installer while the game was running.
            entry.OnSaveGUI = mod =>
            {
                if (_saveFailed)
                {
                    SaveChanges(mod);
                }
            };
        }

        public static void ReadOnly(UnityModManager.ModEntry entry)
        {
            ReadFailed = true;
            entry.OnSaveGUI = null;
            entry.OnGUI = _ => GUILayout.Label(L10n.Current.Get(MenuText.ReadFailed));
        }

        public static void SaveChanges(UnityModManager.ModEntry entry)
        {
            try
            {
                Main.Settings.Save(entry);
                _saveFailed = false;
            }
            catch (Exception e)
            {
                _saveFailed = true;
                Log.Error("Could not save Settings.xml", e);
            }
        }

        // UMM calls Draw multiple times per frame. Only build the array on a locale change.
        private static string[] TabLabels(Translations strings)
        {
            if (_tabLanguage != strings)
            {
                _tabs = new[]
                {
                    strings.Get(MenuText.TabPlay), strings.Get(MenuText.TabCoop), strings.Get(MenuText.TabReports),
                    strings.Get(MenuText.TabFixes),
#if NEXUS
                    strings.Get(MenuText.TabReload)
#else
                    strings.Get(MenuText.TabUpdates)
#endif
                };
                _tabLanguage = strings;
            }
            return _tabs;
        }

        private static void Draw(UnityModManager.ModEntry entry)
        {
            Settings settings = Main.Settings;
            bool locked = GameApi.InRoom || Rejoin.Reconnecting
                || (Game.HasInstance && Game.Instance?.CurrentlyLoadedArea is BlueprintSpaceCombatArea);
            bool enabled = GUI.enabled;
            _changed = false;
            var strings = L10n.Current;
            _tab = (Tab)GUILayout.SelectionGrid((int)_tab, TabLabels(strings), 3);
            GUILayout.Space(6);
            GUILayout.Label(strings.Get(locked ? MenuText.Locked : MenuText.Autosave));

            try
            {
                GUI.enabled = enabled && !locked;
                switch (_tab)
                {
                    case Tab.Play:
                        DrawPlay(settings, strings);
                        break;
                    case Tab.Coop:
                        DrawCoop(settings, strings);
                        break;
                    case Tab.Reports:
                        DrawReports(settings, strings);
                        break;
                    case Tab.Fixes:
                        DrawFixes(settings, strings);
                        break;
                    case Tab.Updates:
                        DrawReloadSettings(settings, strings);
                        break;
                }
            }
            finally
            {
                GUI.enabled = enabled;
            }

            if (_changed)
            {
                SaveChanges(entry);
                Log.Verbose = settings.Verbose;
                if (settings.Trace && RecorderHooks.Installed == 0)
                {
                    EnableRecorder();
                }
            }

            if (_saveFailed)
            {
                GUILayout.Label(strings.Get(MenuText.SaveFailed));
            }
        }

        private static void EnableRecorder()
        {
            try
            {
                RecorderHooks.Install();
            }
            catch (Exception e)
            {
                Log.Error("Could not enable event recording", e);
            }
        }

        private static void DrawPlay(Settings settings, Translations strings)
        {
            Toggle(ref settings.Fixes, strings.Get(MenuText.Fixes));
            GUILayout.Space(6);
            GUILayout.BeginVertical(GUI.skin.box);
            Toggle(ref settings.AskSkipSpaceCombat, strings.Get(MenuText.AskSkipSpaceCombat));
            var wrap = new GUIStyle(GUI.skin.label) { wordWrap = true };
            GUILayout.Label(strings.Get(MenuText.SpaceBattleHelp), wrap);
            GUILayout.Label(strings.Get(MenuText.SpaceBattleCoop), wrap);
            if (!settings.Fixes)
            {
                GUILayout.Label(strings.Get(MenuText.RequiresFixes));
            }
            GUILayout.EndVertical();
        }

        private static void DrawCoop(Settings settings, Translations strings)
        {
            Toggle(ref settings.AutoResync, strings.Get(MenuText.AutoResync));
            Toggle(ref settings.Rejoin, strings.Get(MenuText.Rejoin));
            Number(ref settings.RejoinWaitSeconds, 0, 60, strings.Get(MenuText.RejoinWaitSeconds));
            Toggle(ref settings.RememberRoles, strings.Get(MenuText.RememberRoles));
            Toggle(ref settings.FastSaveTransfer, strings.Get(MenuText.FastSaveTransfer));
            Toggle(ref settings.ShareSaves, strings.Get(MenuText.ShareSaves));
            Toggle(ref settings.Preflight, strings.Get(MenuText.Preflight));
#if NEXUS
            GUILayout.Label(strings.Get(MenuText.SharingHelp));
#endif
        }

        private static void DrawReports(Settings settings, Translations strings)
        {
            Toggle(ref settings.DesyncReports, strings.Get(MenuText.DesyncReports));
            Number(ref settings.KeepReports, 1, 100, strings.Get(MenuText.KeepReports));
            Toggle(ref settings.StateDump, strings.Get(MenuText.StateDump));
            Toggle(ref settings.Trace, strings.Get(MenuText.Trace));
            Toggle(ref settings.TraceStacks, strings.Get(MenuText.TraceStacks));
            Toggle(ref settings.SessionEndReports, strings.Get(MenuText.SessionEndReports));
            Toggle(ref settings.Verbose, strings.Get(MenuText.Verbose));
            GUILayout.Space(6);
            Toggle(ref settings.ShareDigests, strings.Get(MenuText.ShareDigests));
            Toggle(ref settings.SendToHost, strings.Get(MenuText.SendToHost));
            GUILayout.Label(strings.Get(MenuText.LogPrivacy));
#if NEXUS
            GUILayout.Label(strings.Get(MenuText.SessionLogSharing));
#endif
            Toggle(ref settings.CollectOnHost, strings.Get(MenuText.CollectOnHost));
        }

        private static void DrawReloadSettings(Settings settings, Translations strings)
        {
#if !NEXUS
            DrawUpdates(settings, strings);
            GUILayout.Space(10);
#else
            GUILayout.Label(strings.Get(MenuText.ManualReload));
#endif
            Toggle(ref settings.HotReload, strings.Get(MenuText.HotReload));
            Toggle(ref settings.HotReloadNotice, strings.Get(MenuText.HotReloadNotice));
#if !NEXUS
            Toggle(ref settings.ShareUpdates, strings.Get(MenuText.ShareUpdates));
            bool enabled = GUI.enabled;
            GUI.enabled = enabled && GitHubUpdates.AllowPeers;
            Toggle(ref settings.AcceptUpdates, strings.Get(MenuText.AcceptUpdates));
            GUI.enabled = enabled;
            GUILayout.Label(strings.Get(MenuText.UpdatesRequireReload));
#endif
        }

        private static void Toggle(ref bool value, string label)
        {
            bool next = GUILayout.Toggle(value, label);
            if (GUI.enabled && next != value)
            {
                value = next;
                _changed = true;
            }
        }

        private static void Number(ref int value, int min, int max, string label)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(label);
            GUILayout.FlexibleSpace();
            if (GUILayout.Button("−", GUILayout.Width(36)) && value > min)
            {
                value--;
                _changed = true;
            }
            GUILayout.Label(value.ToString(), GUILayout.Width(45));
            if (GUILayout.Button("+", GUILayout.Width(36)) && value < max)
            {
                value++;
                _changed = true;
            }
            GUILayout.EndHorizontal();
        }

        private static void DrawFixes(Settings settings, Translations strings)
        {
            GUILayout.Label(strings.Get(MenuText.SharedFixes));
            Toggle(ref settings.FixFrameIsolation, strings.Get(MenuText.FixFrameIsolation));
            Toggle(ref settings.FixLoadingScreen, strings.Get(MenuText.FixLoadingScreen));
            Toggle(ref settings.FixVisualStreams, strings.Get(MenuText.FixVisualStreams));
            Toggle(ref settings.FixMapHighlightHash, strings.Get(MenuText.FixMapHighlightHash));
            Toggle(ref settings.FixProjectiles, strings.Get(MenuText.FixProjectiles));
            Toggle(ref settings.FixFrustumBounds, strings.Get(MenuText.FixFrustumBounds));
            Toggle(ref settings.FixDeathVisuals, strings.Get(MenuText.FixDeathVisuals));
            Toggle(ref settings.FixAnimationStart, strings.Get(MenuText.FixAnimationStart));
            Toggle(ref settings.FixPauseScreen, strings.Get(MenuText.FixPauseScreen));
            Toggle(ref settings.FixIdleVariants, strings.Get(MenuText.FixIdleVariants));
            Toggle(ref settings.FixWeatherFade, strings.Get(MenuText.FixWeatherFade));
            Toggle(ref settings.FixErrorPath, strings.Get(MenuText.FixErrorPath));
            Toggle(ref settings.FixVirtualPosition, strings.Get(MenuText.FixVirtualPosition));
            Toggle(ref settings.FixAreaTransition, strings.Get(MenuText.FixAreaTransition));
            Toggle(ref settings.FixEntityReveal, strings.Get(MenuText.FixEntityReveal));
            Toggle(ref settings.FixAreaEffectPattern, strings.Get(MenuText.FixAreaEffectPattern));
            GUILayout.Space(6);
            GUILayout.Label(strings.Get(MenuText.LocalFixes));
            Toggle(ref settings.FixBundleRace, strings.Get(MenuText.FixBundleRace));
            Toggle(ref settings.FixRespec, strings.Get(MenuText.FixRespec));
            Toggle(ref settings.FixHostAreaLoad, strings.Get(MenuText.FixHostAreaLoad));
            Toggle(ref settings.FixPreviewLeak, strings.Get(MenuText.FixPreviewLeak));
            Toggle(ref settings.FixHitPolicy, strings.Get(MenuText.FixHitPolicy));
            Toggle(ref settings.FixStatOverride, strings.Get(MenuText.FixStatOverride));
            Toggle(ref settings.FixShipWeaponSlot, strings.Get(MenuText.FixShipWeaponSlot));
            Toggle(ref settings.FixPauseRotate, strings.Get(MenuText.FixPauseRotate));
            Toggle(ref settings.FixConditionOverride, strings.Get(MenuText.FixConditionOverride));
            Toggle(ref settings.FixMovementOverride, strings.Get(MenuText.FixMovementOverride));
            Toggle(ref settings.FixAnimationExit, strings.Get(MenuText.FixAnimationExit));
            Toggle(ref settings.FixVendorStart, strings.Get(MenuText.FixVendorStart));
        }
    }
}
