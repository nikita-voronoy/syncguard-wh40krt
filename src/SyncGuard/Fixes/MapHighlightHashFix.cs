using System;
using HarmonyLib;
using Kingmaker.EntitySystem.Entities;
using SyncGuard.Core;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// MapObjectEntity.WasHighlightedOnReveal only remembers whether the interface has already played
    /// the three-second yellow outline flash when an interactable object comes into view
    /// (PartyAwarenessController.Tick -> MapObjectView.ForceHighlightOnReveal).
    ///
    /// PartyAwarenessController.Tick skips objects whose local fog-of-war job still reports
    /// IsInFogOfWar, and other mods (e.g. ToyBox) also patch PartyAwarenessController.Tick to
    /// highlight objects locally. Yet MapObjectEntity.GetHash128 includes WasHighlightedOnReveal in
    /// the synchronized state hash. Seen live in ReavingTempestSpire_Part02: the simulation journals
    /// matched completely, and the sole difference between the two machines was WasHighlightedOnReveal
    /// on TrashLoot14, triggering a serious desync.
    ///
    /// While this fix is active, WasHighlightedOnReveal is temporarily cleared for the duration of
    /// MapObjectEntity.GetHash128 and restored immediately afterwards, leaving the visual outline
    /// untouched while keeping it out of the state hash.
    ///
    /// Entity.GetHash128 also includes m_IsRevealed, which is set from the same local visibility
    /// pass (EntityViewBase.SetVisible) and diverged on the same TrashLoot14 again on 23.12.2026.
    /// That field feeds game rules, so it is fixed at the source by EntityRevealFix instead of masked.
    /// </summary>
    internal static class MapHighlightHashFix
    {
        public const string Id = "hash.map-highlight/1";

        private static bool _active;

        public static bool Install()
        {
            // public override Hash128 MapObjectEntity.GetHash128()
            return SafePatcher.PrefixAndFinalizer(
                Id,
                AccessTools.DeclaredMethod(typeof(MapObjectEntity), nameof(MapObjectEntity.GetHash128), Type.EmptyTypes),
                AccessTools.Method(typeof(MapHighlightHashFix), nameof(BeforeHash)),
                AccessTools.Method(typeof(MapHighlightHashFix), nameof(FinallyHash)));
        }

        public static void SetActive(bool active)
        {
            _active = active;
        }

        private static void BeforeHash(MapObjectEntity __instance, out bool __state)
        {
            __state = _active && __instance != null && __instance.WasHighlightedOnReveal;
            if (__state)
            {
                __instance!.WasHighlightedOnReveal = false;
            }
        }

        private static Exception? FinallyHash(MapObjectEntity __instance, bool __state, Exception? __exception)
        {
            if (__state && __instance != null)
            {
                __instance.WasHighlightedOnReveal = true;
            }

            return __exception;
        }
    }
}
