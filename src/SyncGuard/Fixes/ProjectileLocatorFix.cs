using System;
using HarmonyLib;
using Kingmaker.Controllers.Projectiles;
using Kingmaker.ElementsSystem.ContextData;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.Utility.Random;
using Kingmaker.Utility.StatefulRandom;
using SyncGuard.Core;
using SyncGuard.Diagnostics;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// In 1.7.2.2549 BeforeLaunch uses Controllers.Projectiles for speed and Visuals.Fx
    /// for the unit locator (AimEntity ?? Target.Entity). Keep both native. Only the
    /// starship branch of GetViewTargetPoint still draws from Projectiles for visuals.
    /// The view may appear after launch, or provide only one hull point. Isolate that
    /// conditional draw and reserve its slot once per successful starship launch.
    /// </summary>
    internal static class ProjectileLocatorFix
    {
        public const string Id = "rng.projectile-launch/2";

        // The overloads alone do not tell us which streams the game consumes.
        private static readonly Guid ReviewedModule = new Guid("fbec8826-6309-47cd-b032-e97bcf69ae4a");
        private static bool _active;

        public static bool Install()
        {
            Guid module = typeof(Projectile).Module.ModuleVersionId;
            if (module != ReviewedModule)
            {
                Log.Warn("[" + Id + "] unreviewed projectile logic (Code.dll " + module
                    + "); leaving this feature off. Reviewed game: 1.7.2.2549.");
                return false;
            }

            // Both hooks are necessary. A failed second patch rolls the first one back.
            return SafePatcher.PrefixAndFinalizer(
                Id,
                AccessTools.DeclaredMethod(typeof(Projectile), "GetTargetPointForStarship", new[] { typeof(StarshipEntity) }),
                AccessTools.Method(typeof(ProjectileLocatorFix), nameof(BeforeStarshipTarget)),
                AccessTools.Method(typeof(ProjectileLocatorFix), nameof(AfterStarshipTarget)))
                && SafePatcher.Postfix(
                    Id,
                    AccessTools.DeclaredMethod(typeof(Projectile), nameof(Projectile.BeforeLaunch), Type.EmptyTypes),
                    AccessTools.Method(typeof(ProjectileLocatorFix), nameof(AfterLaunch)));
        }

        public static void SetActive(bool active)
        {
            _active = active;
        }

        private static void AfterLaunch(Projectile __instance, bool __runOriginal)
        {
            // GetViewTargetPoint uses the actual target even when a separate aim unit is set.
            if (_active && __runOriginal && __instance.Target?.Entity is StarshipEntity
                && ContextData<DisableStatefulRandomContext>.Current == null)
            {
                _ = PFStatefulRandom.Controllers.Projectiles.uintValue;
            }
        }

        // Keep the game's choice of hull point. Undo only the visual helper's use of
        // Projectiles, even if it throws or the view becomes available on a later tick.
        private static void BeforeStarshipTarget(UnityEngine.Vector3? ___m_HullHitPos, out RandState? __state)
        {
            __state = null;
            if (!_active || ___m_HullHitPos.HasValue || ContextData<DisableStatefulRandomContext>.Current != null)
            {
                return;
            }

            __state = PFStatefulRandom.Controllers.Projectiles.State;
            Recorder.Quiet++;
        }

        private static Exception? AfterStarshipTarget(Exception? __exception, RandState? __state)
        {
            if (__state.HasValue)
            {
                PFStatefulRandom.Controllers.Projectiles.State = __state.Value;
                if (Recorder.Quiet > 0)
                {
                    Recorder.Quiet--;
                }
            }

            return __exception;
        }
    }
}
