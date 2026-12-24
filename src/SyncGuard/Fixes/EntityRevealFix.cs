using System;
using System.Reflection;
using HarmonyLib;
using Kingmaker.Controllers;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Entities.Base;
using SyncGuard.Core;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// <see cref="EntityVisibilityForPlayerController.Tick"/> calls
    /// <see cref="Kingmaker.View.EntityViewBase.SetVisible"/> for every entity each simulation tick. When an entity
    /// becomes visible to the local player, SetVisible sets <c>m_IsRevealed = true</c> on the shared entity data.
    /// Visibility itself comes from <c>IsInFogOfWar</c>, which is produced by each machine's local GPU fog-of-war
    /// render pass (and can differ between players with different cameras, graphics mods or frame timing). As a
    /// result one machine can mark a map object revealed while the other does not. Seen live on 23.12.2026:
    /// <c>MapObjectEntity[TrashLoot14]</c> in ReavingTempestSpire_Part02 differed only by this local reveal state
    /// right after the area was loaded, even with <c>hash.map-highlight/1</c> active (that fix masks only
    /// <c>WasHighlightedOnReveal</c>, while <c>Entity.GetHash128</c> also hashes <c>m_IsRevealed</c>).
    /// <c>IsRevealed</c> also feeds game rules (MapObjectRevealed condition, MassLootHelper, click handlers), so
    /// merely hiding it from the hash would leave simulation divergence possible.
    ///
    /// While this negotiated fix is active, each per-entity visibility update temporarily replaces
    /// <c>m_IsInFogOfWar</c> with the machine-independent answer from <see cref="DeterministicFog"/> and restores
    /// the local rendering value afterwards. Both machines therefore reveal the same entities on the same tick.
    /// </summary>
    internal static class EntityRevealFix
    {
        public const string Id = "sim.entity-reveal/1";

        private struct FogState
        {
            public bool Masked;
            public bool Saved;
        }

        private static bool _active;
        private static AccessTools.FieldRef<Entity, bool>? _fogField;

        public static bool Install()
        {
            try
            {
                _fogField = AccessTools.FieldRefAccess<Entity, bool>("m_IsInFogOfWar");
            }
            catch (Exception e)
            {
                Log.Warn("[" + Id + "] m_IsInFogOfWar was not found (" + e.Message + "); the fix stays off.");
                return false;
            }

            return SafePatcher.PrefixAndFinalizer(
                Id,
                AccessTools.DeclaredMethod(
                    typeof(EntityVisibilityForPlayerController),
                    "Update",
                    new[] { typeof(MechanicEntity), typeof(bool) }),
                AccessTools.Method(typeof(EntityRevealFix), nameof(BeforeUpdate)),
                AccessTools.Method(typeof(EntityRevealFix), nameof(FinallyUpdate)));
        }

        public static void SetActive(bool active)
        {
            _active = active;
        }

        public static void Reset()
        {
            _active = false;
        }

        private static void BeforeUpdate(MechanicEntity? entity, ref FogState __state)
        {
            if (!_active || entity == null || _fogField == null)
            {
                return;
            }

            ref bool fogRef = ref _fogField(entity);
            bool saved = fogRef;
            bool deterministicInFog = DeterministicFog.IsInFog(entity);
            if (saved != deterministicInFog)
            {
                __state = new FogState { Masked = true, Saved = saved };
                fogRef = deterministicInFog;
            }
        }

        private static Exception? FinallyUpdate(MechanicEntity? entity, Exception? __exception, FogState __state)
        {
            if (__state.Masked && entity != null && _fogField != null)
            {
                _fogField(entity) = __state.Saved;
            }

            return __exception;
        }
    }
}
