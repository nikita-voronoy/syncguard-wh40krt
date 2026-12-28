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
            entry.OnGUI = _ => GUILayout.Label(L10n.Current.Get("Menu.ReadFailed"));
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
                    strings.Get("Menu.Tab.Play"), strings.Get("Menu.Tab.Coop"), strings.Get("Menu.Tab.Reports"),
                    strings.Get("Menu.Tab.Fixes"),
#if NEXUS
                    strings.Get("Menu.Tab.Reload")
#else
                    strings.Get("Menu.Tab.Updates")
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
            GUILayout.Label(strings.Get(locked ? "Menu.Locked" : "Menu.Autosave"));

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
                GUILayout.Label(strings.Get("Menu.SaveFailed"));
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
            Toggle(ref settings.Fixes, strings.Get("Menu.Fixes"));
            GUILayout.Space(6);
            GUILayout.BeginVertical(GUI.skin.box);
            Toggle(ref settings.AskSkipSpaceCombat, strings.Get("Menu.AskSkipSpaceCombat"));
            var wrap = new GUIStyle(GUI.skin.label) { wordWrap = true };
            GUILayout.Label(strings.Get("Menu.SpaceBattleHelp"), wrap);
            GUILayout.Label(strings.Get("Menu.SpaceBattleCoop"), wrap);
            if (!settings.Fixes)
            {
                GUILayout.Label(strings.Get("Menu.RequiresFixes"));
            }
            GUILayout.EndVertical();
        }

        private static void DrawCoop(Settings settings, Translations strings)
        {
            Toggle(ref settings.AutoResync, strings.Get("Menu.AutoResync"));
            Toggle(ref settings.Rejoin, strings.Get("Menu.Rejoin"));
            Number(ref settings.RejoinWaitSeconds, 0, 60, strings.Get("Menu.RejoinWaitSeconds"));
            Toggle(ref settings.RememberRoles, strings.Get("Menu.RememberRoles"));
            Toggle(ref settings.FastSaveTransfer, strings.Get("Menu.FastSaveTransfer"));
            Toggle(ref settings.ShareSaves, strings.Get("Menu.ShareSaves"));
            Toggle(ref settings.Preflight, strings.Get("Menu.Preflight"));
#if NEXUS
            GUILayout.Label(strings.Get("Menu.SharingHelp"));
#endif
        }

        private static void DrawReports(Settings settings, Translations strings)
        {
            Toggle(ref settings.DesyncReports, strings.Get("Menu.DesyncReports"));
            Number(ref settings.KeepReports, 1, 100, strings.Get("Menu.KeepReports"));
            Toggle(ref settings.StateDump, strings.Get("Menu.StateDump"));
            Toggle(ref settings.Trace, strings.Get("Menu.Trace"));
            Toggle(ref settings.TraceStacks, strings.Get("Menu.TraceStacks"));
            Toggle(ref settings.SessionEndReports, strings.Get("Menu.SessionEndReports"));
            Toggle(ref settings.Verbose, strings.Get("Menu.Verbose"));
            GUILayout.Space(6);
            Toggle(ref settings.ShareDigests, strings.Get("Menu.ShareDigests"));
            Toggle(ref settings.SendToHost, strings.Get("Menu.SendToHost"));
            GUILayout.Label(strings.Get("Menu.LogPrivacy"));
#if NEXUS
            GUILayout.Label(strings.Get("Menu.SessionLogSharing"));
#endif
            Toggle(ref settings.CollectOnHost, strings.Get("Menu.CollectOnHost"));
        }

        private static void DrawReloadSettings(Settings settings, Translations strings)
        {
#if !NEXUS
            DrawUpdates(settings, strings);
            GUILayout.Space(10);
#else
            GUILayout.Label(strings.Get("Menu.ManualReload"));
#endif
            Toggle(ref settings.HotReload, strings.Get("Menu.HotReload"));
            Toggle(ref settings.HotReloadNotice, strings.Get("Menu.HotReloadNotice"));
#if !NEXUS
            Toggle(ref settings.ShareUpdates, strings.Get("Menu.ShareUpdates"));
            bool enabled = GUI.enabled;
            GUI.enabled = enabled && GitHubUpdates.AllowPeers;
            Toggle(ref settings.AcceptUpdates, strings.Get("Menu.AcceptUpdates"));
            GUI.enabled = enabled;
            GUILayout.Label(strings.Get("Menu.UpdatesRequireReload"));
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
            GUILayout.Label(strings.Get("Menu.SharedFixes"));
            Toggle(ref settings.FixFrameIsolation, strings.Get("Menu.FixFrameIsolation"));
            Toggle(ref settings.FixLoadingScreen, strings.Get("Menu.FixLoadingScreen"));
            Toggle(ref settings.FixVisualStreams, strings.Get("Menu.FixVisualStreams"));
            Toggle(ref settings.FixMapHighlightHash, strings.Get("Menu.FixMapHighlightHash"));
            Toggle(ref settings.FixProjectiles, strings.Get("Menu.FixProjectiles"));
            Toggle(ref settings.FixFrustumBounds, strings.Get("Menu.FixFrustumBounds"));
            Toggle(ref settings.FixDeathVisuals, strings.Get("Menu.FixDeathVisuals"));
            Toggle(ref settings.FixAnimationStart, strings.Get("Menu.FixAnimationStart"));
            Toggle(ref settings.FixPauseScreen, strings.Get("Menu.FixPauseScreen"));
            Toggle(ref settings.FixIdleVariants, strings.Get("Menu.FixIdleVariants"));
            Toggle(ref settings.FixWeatherFade, strings.Get("Menu.FixWeatherFade"));
            Toggle(ref settings.FixErrorPath, strings.Get("Menu.FixErrorPath"));
            Toggle(ref settings.FixVirtualPosition, strings.Get("Menu.FixVirtualPosition"));
            Toggle(ref settings.FixAreaTransition, strings.Get("Menu.FixAreaTransition"));
            Toggle(ref settings.FixEntityReveal, strings.Get("Menu.FixEntityReveal"));
            Toggle(ref settings.FixAreaEffectPattern, strings.Get("Menu.FixAreaEffectPattern"));
            GUILayout.Space(6);
            GUILayout.Label(strings.Get("Menu.LocalFixes"));
            Toggle(ref settings.FixBundleRace, strings.Get("Menu.FixBundleRace"));
            Toggle(ref settings.FixRespec, strings.Get("Menu.FixRespec"));
            Toggle(ref settings.FixHostAreaLoad, strings.Get("Menu.FixHostAreaLoad"));
            Toggle(ref settings.FixPreviewLeak, strings.Get("Menu.FixPreviewLeak"));
            Toggle(ref settings.FixHitPolicy, strings.Get("Menu.FixHitPolicy"));
            Toggle(ref settings.FixStatOverride, strings.Get("Menu.FixStatOverride"));
            Toggle(ref settings.FixShipWeaponSlot, strings.Get("Menu.FixShipWeaponSlot"));
            Toggle(ref settings.FixPauseRotate, strings.Get("Menu.FixPauseRotate"));
            Toggle(ref settings.FixConditionOverride, strings.Get("Menu.FixConditionOverride"));
            Toggle(ref settings.FixMovementOverride, strings.Get("Menu.FixMovementOverride"));
            Toggle(ref settings.FixAnimationExit, strings.Get("Menu.FixAnimationExit"));
            Toggle(ref settings.FixVendorStart, strings.Get("Menu.FixVendorStart"));
        }
    }
}
