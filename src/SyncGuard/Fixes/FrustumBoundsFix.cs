using System;
using HarmonyLib;
using Kingmaker.Mechanics.Entities;
using Kingmaker.View.Mechanics.Entities;
using SyncGuard.Core;
using UnityEngine;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// EntitiesInCameraFrustumController runs in the simulation tick and decides, from the
    /// synchronized cameras of all players, whether each unit is on someone's screen. The
    /// result (Entity.IsInCameraFrustum) feeds the simulation: SleepingUnitsController puts
    /// units outside the frustum to sleep, which removes them from the set of units that are
    /// simulated at all, and it is written into PartLifeState.IsDeathRevealed, a field of the
    /// state hash.
    ///
    /// The cameras are synchronized, but the box tested against them is not. For a unit it is
    /// AbstractUnitEntityView.RenderersBounds: the bounds of the model's active skinned
    /// meshes, cached, and re-read in DoLateUpdate whenever the model's parts change. That
    /// depends on which parts of the model have finished loading and on frame timing, so two
    /// machines can test different boxes on the same tick. Near the edge of the screen, and
    /// above all right after a level load while models are still being assembled, they then
    /// disagree about which units are awake.
    ///
    /// This fix replaces the box with one computed only from simulation data: the unit's
    /// footprint in grid cells plus a margin. For an ordinary humanoid that is larger than the
    /// model's own box, so such a unit is not put to sleep earlier than before; a model much
    /// wider than its footprint could be.
    /// </summary>
    internal static class FrustumBoundsFix
    {
        public const string Id = "sim.frustum-bounds/1";

        private const float CellMeters = 1.35f;
        private const float MarginMeters = 2f;
        private const float HeightMeters = 4f;

        private static bool _active;

        public static bool Install()
        {
            // private Bounds AbstractUnitEntityView.m_LocalBounds { get; } - the only source of RenderersBounds.
            // Patched instead of the one-line RenderersBounds getter, which the JIT may inline.
            return SafePatcher.Postfix(
                Id,
                AccessTools.PropertyGetter(typeof(AbstractUnitEntityView), "m_LocalBounds"),
                AccessTools.Method(typeof(FrustumBoundsFix), nameof(AfterGetLocalBounds)));
        }

        public static void SetActive(bool active)
        {
            _active = active;
        }

        private static void AfterGetLocalBounds(AbstractUnitEntityView __instance, ref Bounds __result)
        {
            if (!_active)
            {
                return;
            }

            try
            {
                AbstractUnitEntity unit = __instance.EntityData;
                if (unit == null)
                {
                    return;
                }

                Pathfinding.IntRect footprint = unit.SizeRect;
                float side = Math.Max(footprint.Width, footprint.Height) * CellMeters + MarginMeters;
                // The caller overwrites the centre with the unit's position; only the size matters.
                __result = new Bounds(Vector3.zero, new Vector3(side, HeightMeters, side));
            }
            catch (Exception)
            {
                // Leave the game's own value: a unit without a footprint is not something to guess about.
            }
        }
    }
}
