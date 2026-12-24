using System;
using System.Collections.Generic;
using HarmonyLib;
using Kingmaker.Mechanics.Entities;
using Kingmaker.UnitLogic.Parts;
using Kingmaker.Utility.Random;
using Kingmaker.Utility.StatefulRandom;
using Kingmaker.Visual.CharacterSystem.Dismemberment;
using SyncGuard.Core;
using SyncGuard.Diagnostics;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// How a killed unit goes down (death animation, ragdoll or dismemberment) is decided by
    /// presentation code: UnitAnimationActionProne.OnStart and AbstractUnitEntityView.
    /// PlayDeathEffect, through DismembermentHandler. That code touches synchronized state in
    /// three ways. In game 1.6.1.514:
    ///
    ///   - DismembermentHandler.GetDeathType draws from the unit's own random stream
    ///     (AbstractUnitEntity.Random, part of the unit's hash) every time it is asked, and it
    ///     is asked once, twice or three times depending on which presentation paths run;
    ///   - UnitDismembermentManager.StartDismemberment draws more from the same stream, per
    ///     piece of the model, but only if the player's own "dismember characters" setting
    ///     is on, and it writes LifeState.ForceDismember = ForcedNone (a hashed field) when
    ///     the killing hit is more than 0.2 seconds of real time old;
    ///   - DismembermentHandler.GetDismemberType draws from PFStatefulRandom.View, which also
    ///     places units at area entrances, behind the same real-time test.
    ///
    /// Real time and a personal setting differ between players, so after a kill the two
    /// machines can hold a different dead unit and a different View stream: a desync during
    /// an attack.
    ///
    /// This fix lets the presentation code run and then puts back what it touched: the unit's
    /// stream, the View stream and LifeState.ForceDismember. What was decided stays on
    /// screen; nothing of it reaches the synchronized state. The one decision the game kept
    /// in that state ("dismemberment was called off for this unit") is remembered here, per
    /// machine, so that the rest of the presentation still follows it.
    ///
    /// The same numbers are drawn as before whenever the streams agree, so players with the
    /// same setting still see the same kind of death.
    /// </summary>
    internal static class DeathVisualsFix
    {
        public const string Id = "sim.death-visuals/1";

        private const int RememberedLimit = 2048;

        private static readonly HashSet<string> CalledOff = new HashSet<string>(StringComparer.Ordinal);

        private static bool _active;

        private struct Touched
        {
            public bool Taken;
            public RandState Stream;
            public UnitDismemberType Forced;
        }

        private struct DismemberTouched
        {
            public bool Taken;
            public RandState ViewStream;
            public bool ForcedChanged;
            public UnitDismemberType Forced;
        }

        public static bool Install()
        {
            // public static DeathType GetDeathType(AbstractUnitEntity unit)
            bool deathType = SafePatcher.PrefixAndFinalizer(
                Id,
                AccessTools.Method(typeof(DismembermentHandler), nameof(DismembermentHandler.GetDeathType)),
                AccessTools.Method(typeof(DeathVisualsFix), nameof(BeforeUnitCall)),
                AccessTools.Method(typeof(DeathVisualsFix), nameof(AfterGetDeathType)));

            // public static void UseWithoutAnimationDeath(AbstractUnitEntity unit)
            bool show = deathType && SafePatcher.PrefixAndFinalizer(
                Id,
                AccessTools.Method(typeof(DismembermentHandler), nameof(DismembermentHandler.UseWithoutAnimationDeath)),
                AccessTools.Method(typeof(DeathVisualsFix), nameof(BeforeUnitCall)),
                AccessTools.Method(typeof(DeathVisualsFix), nameof(AfterShowDeath)));

            // public static UnitDismemberType GetDismemberType(AbstractUnitEntity unit)
            bool kind = show && SafePatcher.PrefixAndFinalizer(
                Id,
                AccessTools.Method(typeof(DismembermentHandler), nameof(DismembermentHandler.GetDismemberType)),
                AccessTools.Method(typeof(DeathVisualsFix), nameof(BeforeDismemberType)),
                AccessTools.Method(typeof(DeathVisualsFix), nameof(AfterDismemberType)));

            // public static bool ShouldDismember(AbstractUnitEntity unit)
            return kind && SafePatcher.Postfix(
                Id,
                AccessTools.Method(typeof(DismembermentHandler), nameof(DismembermentHandler.ShouldDismember)),
                AccessTools.Method(typeof(DeathVisualsFix), nameof(AfterShouldDismember)));
        }

        public static void SetActive(bool active)
        {
            _active = active;
            CalledOff.Clear();
        }

        private static void BeforeUnitCall(AbstractUnitEntity __0, out Touched __state)
        {
            __state = default;
            if (!_active)
            {
                return;
            }

            try
            {
                StatefulRandom? stream = __0?.Random;
                if (stream != null)
                {
                    __state.Stream = stream.State;
                    __state.Forced = __0!.LifeState.ForceDismember;
                    if (CalledOff.Contains(__0.UniqueId))
                    {
                        __0.LifeState.ForceDismember = UnitDismemberType.ForcedNone;
                    }

                    __state.Taken = true;

                    // What is drawn until the finalizer is put back, so it is no event of the shared game.
                    Recorder.Quiet++;
                }
            }
            catch (Exception)
            {
                __state = default;
            }
        }

        private static Exception? AfterGetDeathType(Exception? __exception, AbstractUnitEntity __0, Touched __state)
        {
            if (__state.Taken && Recorder.Quiet > 0)
            {
                Recorder.Quiet--;
            }

            if (__state.Taken)
            {
                try
                {
                    __0.Random.State = __state.Stream;
                    __0.LifeState.ForceDismember = __state.Forced;
                }
                catch (Exception e)
                {
                    Log.Error("[" + Id + "] could not put back a unit's state after death type check", e);
                }
            }

            return __exception;
        }

        private static Exception? AfterShowDeath(Exception? __exception, AbstractUnitEntity __0, Touched __state)
        {
            if (__state.Taken && Recorder.Quiet > 0)
            {
                Recorder.Quiet--;
            }

            if (!__state.Taken)
            {
                return __exception;
            }

            try
            {
                __0.Random.State = __state.Stream;
                PartLifeState life = __0.LifeState;
                if (life.ForceDismember != __state.Forced)
                {
                    if (life.ForceDismember == UnitDismemberType.ForcedNone)
                    {
                        Remember(__0.UniqueId);
                    }

                    life.ForceDismember = __state.Forced;
                }
            }
            catch (Exception e)
            {
                Log.Error("[" + Id + "] could not put back a unit's state after its death was shown", e);
            }

            return __exception;
        }

        private static void BeforeDismemberType(AbstractUnitEntity __0, out DismemberTouched __state)
        {
            __state = default;
            if (!_active)
            {
                return;
            }

            __state.ViewStream = PFStatefulRandom.View.State;
            __state.Taken = true;
            if (__0 != null && CalledOff.Contains(__0.UniqueId))
            {
                __state.Forced = __0.LifeState.ForceDismember;
                __state.ForcedChanged = true;
                __0.LifeState.ForceDismember = UnitDismemberType.ForcedNone;
            }

            Recorder.Quiet++;
        }

        private static Exception? AfterDismemberType(Exception? __exception, AbstractUnitEntity __0, DismemberTouched __state)
        {
            if (__state.Taken)
            {
                if (Recorder.Quiet > 0)
                {
                    Recorder.Quiet--;
                }

                PFStatefulRandom.View.State = __state.ViewStream;
                if (__state.ForcedChanged && __0 != null)
                {
                    __0.LifeState.ForceDismember = __state.Forced;
                }
            }

            return __exception;
        }

        // The game's own rule: a unit whose dismemberment was called off is not dismembered.
        private static void AfterShouldDismember(AbstractUnitEntity __0, ref bool __result)
        {
            if (_active && __result && __0 != null && CalledOff.Contains(__0.UniqueId))
            {
                __result = false;
            }
        }

        private static void Remember(string? unitId)
        {
            if (unitId == null)
            {
                return;
            }

            if (CalledOff.Count >= RememberedLimit)
            {
                CalledOff.Clear();
            }

            CalledOff.Add(unitId);
        }
    }
}
