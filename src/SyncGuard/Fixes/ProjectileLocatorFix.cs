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
    /// Projectile.BeforeLaunch draws from PFStatefulRandom.Controllers.Projectiles, a
    /// synchronized stream that also decides projectile speed and therefore the tick on which
    /// a shot lands. The number of values it draws depends on the target's model:
    ///
    ///   Speed = Blueprint.Speed + Projectiles.Range(-SpeedDelta, SpeedDelta);     always one
    ///   m_TargetLocator = unit.View.ParticlesSnapMap?.GetLocators(group)
    ///                         .Random(Projectiles)?.Transform;                     one, or none
    ///
    /// The list overload of Random draws nothing when the list is null or empty, that is when
    /// the target's model has no effect locators loaded yet (or lacks them). A starship target
    /// has the same shape: one extra draw for a hull point if the model provides more than one.
    /// A machine where the model is not ready draws one value fewer; from then on its stream,
    /// and with it every later projectile speed, differs.
    ///
    /// This fix makes the number of values consumed depend only on what kind of entity the
    /// target is: two for a unit or a starship, one otherwise. In the normal case, where the
    /// model is ready, that is exactly what the game does already, so nothing changes; in the
    /// abnormal case the stream ends up where it would have been.
    /// </summary>
    internal static class ProjectileLocatorFix
    {
        public const string Id = "rng.projectile-launch/1";

        private static bool _active;
        private static int _insideLaunch;

        private struct LaunchState
        {
            public bool Taken;
            public RandState Stream;
        }

        public static bool Install()
        {
            // private Vector3 Projectile.GetTargetPointForStarship(StarshipEntity starshipTarget)
            SafePatcher.PrefixAndFinalizer(
                Id,
                AccessTools.Method(typeof(Projectile), "GetTargetPointForStarship", new[] { typeof(StarshipEntity) }),
                AccessTools.Method(typeof(ProjectileLocatorFix), nameof(BeforeStarshipTarget)),
                AccessTools.Method(typeof(ProjectileLocatorFix), nameof(AfterStarshipTarget)));

            // public void Projectile.BeforeLaunch()
            return SafePatcher.PrefixAndFinalizer(
                Id,
                AccessTools.Method(typeof(Projectile), nameof(Projectile.BeforeLaunch)),
                AccessTools.Method(typeof(ProjectileLocatorFix), nameof(BeforeLaunchPrefix)),
                AccessTools.Method(typeof(ProjectileLocatorFix), nameof(BeforeLaunchPostfix)));
        }

        public static void SetActive(bool active)
        {
            _active = active;
            _insideLaunch = 0;
        }

        private static void BeforeLaunchPrefix(out LaunchState __state)
        {
            __state = default;
            if (!_active)
            {
                return;
            }

            __state.Stream = PFStatefulRandom.Controllers.Projectiles.State;
            __state.Taken = true;
            _insideLaunch++;

            // The stream is put back and drawn anew below; the event journal gets those draws.
            Recorder.Quiet++;
        }

        private static Exception? BeforeLaunchPostfix(Exception? __exception, Projectile __instance, LaunchState __state)
        {
            if (!__state.Taken)
            {
                return __exception;
            }

            if (_insideLaunch > 0)
            {
                _insideLaunch--;
            }

            if (Recorder.Quiet > 0)
            {
                Recorder.Quiet--;
            }

            // Inside the game's own isolation scope nothing was drawn from the stream at all.
            if (ContextData<DisableStatefulRandomContext>.Current != null)
            {
                return __exception;
            }

            object? target = __instance.Target?.Entity;
            int values = target is UnitEntity || target is StarshipEntity ? 2 : 1;

            StatefulRandom stream = PFStatefulRandom.Controllers.Projectiles;
            stream.State = __state.Stream;
            for (int i = 0; i < values; i++)
            {
                _ = stream.uintValue; // advances the stream by exactly one value
            }

            return __exception;
        }

        // If StarshipView was not loaded during BeforeLaunch, m_HullHitPos stays null and GetTargetPointForStarship
        // would draw an extra value on whichever later tick the view finishes loading. Isolate those late draws.
        private static void BeforeStarshipTarget(out DisableStatefulRandomContext? __state)
        {
            __state = null;
            if (!_active || _insideLaunch > 0)
            {
                return;
            }

            try
            {
                __state = ContextData<DisableStatefulRandomContext>.Request();
            }
            catch (Exception)
            {
                __state = null;
            }
        }

        private static Exception? AfterStarshipTarget(Exception? __exception, DisableStatefulRandomContext? __state)
        {
            try
            {
                __state?.Dispose();
            }
            catch (Exception)
            {
            }

            return __exception;
        }
    }
}
