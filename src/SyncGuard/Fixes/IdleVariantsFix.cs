using System;
using System.Reflection;
using HarmonyLib;
using Kingmaker.Visual.Animation.Kingmaker.Actions;
using Kingmaker.ElementsSystem.ContextData;
using Kingmaker.Utility.StatefulRandom;
using Kingmaker.Visual.Animation.Kingmaker;
using SyncGuard.Core;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// A unit that stands about now and then plays an idle variant (looks around, shifts its
    /// weight; in combat a weapon micro-idle). UnitAnimationManager.TickIdleVariants decides
    /// when, inside the simulation step, and draws from PFStatefulRandom.Visuals.Animation3, a
    /// stream that is part of the state hash.
    ///
    /// Whether a variant may start at all depends on the animations this machine is playing at
    /// that moment (CanRunIdleAction: nothing else non-additive may be running), and those run
    /// on Unity's clock and on the loaded models: no two machines agree on it. Seen live on
    /// 2026-11-18: the host's unit started an idle variant and drew twice from the stream, the
    /// client's did not, and the game reported a desync four ticks later, then a serious one.
    ///
    /// The decision is one half. The other is the start of the idle animation itself: its
    /// OnStart picks a clip from the same stream, and it runs later, when the animation manager
    /// gets round to it (AnimationManager.UpdateActions, also in the simulation step). Revision 1
    /// covered only the decision; seen live the same evening, the host's micro-idle then drew
    /// once on its start, and the game reported a desync six ticks later.
    ///
    /// Idle variants are only looks: nothing in the simulation waits for them or reads their
    /// clip. While this fix is active, TickIdleVariants and the OnStart of both idle animation
    /// kinds (UnitAnimationActionMicroIdle, UnitAnimationActionVariantIdle) run inside the
    /// game's own random-number isolation (DisableStatefulRandomContext), the same switch the
    /// game uses for its interface: the variants still play, and the synchronized stream is
    /// not touched. Animations the simulation starts itself (attacks, casts, hits, dodges) are
    /// left as they are: those start on every machine alike. It changes the hashed state, so it is active only
    /// when every player has it.
    /// </summary>
    internal static class IdleVariantsFix
    {
        public const string Id = "rng.idle-variants/2";

        private static bool _active;

        public static bool Install()
        {
            MethodInfo before = AccessTools.Method(typeof(IdleVariantsFix), nameof(Before));
            MethodInfo after = AccessTools.Method(typeof(IdleVariantsFix), nameof(After));

            // private void UnitAnimationManager.TickIdleVariants(float deltaTime) and OnAnimationSetChanged()
            bool decision = SafePatcher.PrefixAndFinalizer(
                Id, AccessTools.Method(typeof(UnitAnimationManager), "TickIdleVariants", new[] { typeof(float) }), before, after);
            SafePatcher.PrefixAndFinalizer(
                Id, AccessTools.Method(typeof(UnitAnimationManager), nameof(UnitAnimationManager.OnAnimationSetChanged), Type.EmptyTypes), before, after);

            // public override void UnitAnimationActionMicroIdle.OnStart(UnitAnimationActionHandle handle), and the same of VariantIdle
            bool micro = SafePatcher.PrefixAndFinalizer(
                Id, AccessTools.DeclaredMethod(typeof(UnitAnimationActionMicroIdle), nameof(UnitAnimationActionMicroIdle.OnStart)), before, after);
            bool variant = SafePatcher.PrefixAndFinalizer(
                Id, AccessTools.DeclaredMethod(typeof(UnitAnimationActionVariantIdle), nameof(UnitAnimationActionVariantIdle.OnStart)), before, after);
            return decision && micro && variant;
        }

        public static void SetActive(bool active)
        {
            _active = active;
        }

        private static void Before(out DisableStatefulRandomContext? __state)
        {
            __state = null;
            if (!_active)
            {
                return;
            }

            try
            {
                __state = ContextData<DisableStatefulRandomContext>.Request();
            }
            catch (Exception e)
            {
                __state = null;
                Log.Error("[" + Id + "] could not open the isolation scope", e);
            }
        }

        // A finalizer: runs whether the method returned or threw, so the scope never stays open.
        private static Exception? After(Exception? __exception, DisableStatefulRandomContext? __state)
        {
            if (__state != null)
            {
                try
                {
                    __state.Dispose();
                }
                catch (Exception e)
                {
                    Log.Error("[" + Id + "] could not close the isolation scope", e);
                }
            }

            return __exception;
        }
    }
}
