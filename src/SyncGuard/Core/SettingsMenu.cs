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
        private static Translations? _tabLanguage;
        private static string[] _tabs = Array.Empty<string>();
        private static int _tab;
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
            Settings s = Main.Settings;
            bool locked = GameApi.InRoom || Rejoin.Reconnecting
                || (Game.HasInstance && Game.Instance?.CurrentlyLoadedArea is BlueprintSpaceCombatArea);
            bool enabled = GUI.enabled;
            _changed = false;
            var strings = L10n.Current;
            _tab = GUILayout.SelectionGrid(_tab, TabLabels(strings), 3);
            GUILayout.Space(6);
            if (locked)
            {
                GUILayout.Label(strings.Get("Menu.Locked"));
            }
            else
            {
                GUILayout.Label(strings.Get("Menu.Autosave"));
            }

            try
            {
                GUI.enabled = enabled && !locked;
                switch (_tab)
                {
                    case 0:
                        Toggle(ref s.Fixes, strings.Get("Menu.Fixes"));
                        GUILayout.Space(6);
                        GUILayout.BeginVertical(GUI.skin.box);
                        Toggle(ref s.AskSkipSpaceCombat, strings.Get("Menu.AskSkipSpaceCombat"));
                        var wrap = new GUIStyle(GUI.skin.label) { wordWrap = true };
                        GUILayout.Label(strings.Get("Menu.SpaceBattleHelp"), wrap);
                        GUILayout.Label(strings.Get("Menu.SpaceBattleCoop"), wrap);
                        if (!s.Fixes)
                        {
                            GUILayout.Label(strings.Get("Menu.RequiresFixes"));
                        }
                        GUILayout.EndVertical();
                        break;
                    case 1:
                        Toggle(ref s.AutoResync, strings.Get("Menu.AutoResync"));
                        Toggle(ref s.Rejoin, strings.Get("Menu.Rejoin"));
                        Number(ref s.RejoinWaitSeconds, 0, 60, strings.Get("Menu.RejoinWaitSeconds"));
                        Toggle(ref s.RememberRoles, strings.Get("Menu.RememberRoles"));
                        Toggle(ref s.FastSaveTransfer, strings.Get("Menu.FastSaveTransfer"));
                        Toggle(ref s.ShareSaves, strings.Get("Menu.ShareSaves"));
                        Toggle(ref s.Preflight, strings.Get("Menu.Preflight"));
#if NEXUS
                        GUILayout.Label(strings.Get("Menu.SharingHelp"));
#endif
                        break;
                    case 2:
                        Toggle(ref s.DesyncReports, strings.Get("Menu.DesyncReports"));
                        Number(ref s.KeepReports, 1, 100, strings.Get("Menu.KeepReports"));
                        Toggle(ref s.StateDump, strings.Get("Menu.StateDump"));
                        Toggle(ref s.Trace, strings.Get("Menu.Trace"));
                        Toggle(ref s.TraceStacks, strings.Get("Menu.TraceStacks"));
                        Toggle(ref s.SessionEndReports, strings.Get("Menu.SessionEndReports"));
                        Toggle(ref s.Verbose, strings.Get("Menu.Verbose"));
                        GUILayout.Space(6);
                        Toggle(ref s.ShareDigests, strings.Get("Menu.ShareDigests"));
                        Toggle(ref s.SendToHost, strings.Get("Menu.SendToHost"));
                        GUILayout.Label(strings.Get("Menu.LogPrivacy"));
#if NEXUS
                        GUILayout.Label(strings.Get("Menu.SessionLogSharing"));
#endif
                        Toggle(ref s.CollectOnHost, strings.Get("Menu.CollectOnHost"));
                        break;
                    case 3:
                        DrawFixes(s, strings);
                        break;
                    case 4:
#if !NEXUS
                        DrawUpdates(s, strings);
                        GUILayout.Space(10);
#else
                        GUILayout.Label(strings.Get("Menu.ManualReload"));
#endif
                        Toggle(ref s.HotReload, strings.Get("Menu.HotReload"));
                        Toggle(ref s.HotReloadNotice, strings.Get("Menu.HotReloadNotice"));
#if !NEXUS
                        Toggle(ref s.ShareUpdates, strings.Get("Menu.ShareUpdates"));
                        GUI.enabled = enabled && !locked && GitHubUpdates.AllowPeers;
                        Toggle(ref s.AcceptUpdates, strings.Get("Menu.AcceptUpdates"));
                        GUI.enabled = enabled && !locked;
                        GUILayout.Label(strings.Get("Menu.UpdatesRequireReload"));
#endif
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
                Log.Verbose = s.Verbose;
                if (s.Trace && RecorderHooks.Installed == 0)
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
            }

            if (_saveFailed)
            {
                GUILayout.Label(strings.Get("Menu.SaveFailed"));
            }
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

        private static void DrawFixes(Settings s, Translations strings)
        {
            GUILayout.Label(strings.Get("Menu.SharedFixes"));
            Toggle(ref s.FixFrameIsolation, strings.Get("Menu.FixFrameIsolation"));
            Toggle(ref s.FixLoadingScreen, strings.Get("Menu.FixLoadingScreen"));
            Toggle(ref s.FixVisualStreams, strings.Get("Menu.FixVisualStreams"));
            Toggle(ref s.FixMapHighlightHash, strings.Get("Menu.FixMapHighlightHash"));
            Toggle(ref s.FixProjectiles, strings.Get("Menu.FixProjectiles"));
            Toggle(ref s.FixFrustumBounds, strings.Get("Menu.FixFrustumBounds"));
            Toggle(ref s.FixDeathVisuals, strings.Get("Menu.FixDeathVisuals"));
            Toggle(ref s.FixAnimationStart, strings.Get("Menu.FixAnimationStart"));
            Toggle(ref s.FixPauseScreen, strings.Get("Menu.FixPauseScreen"));
            Toggle(ref s.FixIdleVariants, strings.Get("Menu.FixIdleVariants"));
            Toggle(ref s.FixWeatherFade, strings.Get("Menu.FixWeatherFade"));
            Toggle(ref s.FixErrorPath, strings.Get("Menu.FixErrorPath"));
            Toggle(ref s.FixVirtualPosition, strings.Get("Menu.FixVirtualPosition"));
            Toggle(ref s.FixAreaTransition, strings.Get("Menu.FixAreaTransition"));
            Toggle(ref s.FixEntityReveal, strings.Get("Menu.FixEntityReveal"));
            Toggle(ref s.FixAreaEffectPattern, strings.Get("Menu.FixAreaEffectPattern"));
            GUILayout.Space(6);
            GUILayout.Label(strings.Get("Menu.LocalFixes"));
            Toggle(ref s.FixBundleRace, strings.Get("Menu.FixBundleRace"));
            Toggle(ref s.FixRespec, strings.Get("Menu.FixRespec"));
            Toggle(ref s.FixHostAreaLoad, strings.Get("Menu.FixHostAreaLoad"));
            Toggle(ref s.FixPreviewLeak, strings.Get("Menu.FixPreviewLeak"));
            Toggle(ref s.FixHitPolicy, strings.Get("Menu.FixHitPolicy"));
            Toggle(ref s.FixStatOverride, strings.Get("Menu.FixStatOverride"));
            Toggle(ref s.FixShipWeaponSlot, strings.Get("Menu.FixShipWeaponSlot"));
            Toggle(ref s.FixPauseRotate, strings.Get("Menu.FixPauseRotate"));
            Toggle(ref s.FixConditionOverride, strings.Get("Menu.FixConditionOverride"));
            Toggle(ref s.FixMovementOverride, strings.Get("Menu.FixMovementOverride"));
            Toggle(ref s.FixAnimationExit, strings.Get("Menu.FixAnimationExit"));
            Toggle(ref s.FixVendorStart, strings.Get("Menu.FixVendorStart"));
        }
    }
}
