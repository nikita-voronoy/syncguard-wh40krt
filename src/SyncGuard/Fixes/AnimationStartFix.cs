using System;
using System.Collections.Generic;
using HarmonyLib;
using Kingmaker;
using Kingmaker.Controllers.Units;
using Kingmaker.Mechanics.Entities;
using Kingmaker.Utility.StatefulRandom;
using SyncGuard.Core;
using SyncGuard.Diagnostics;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// Each time a game mode starts, UnitAnimationController.OnStart gives every awake unit's
    /// animation a random phase:
    ///
    ///   view.AnimationManager?.CustomUpdate(unit.Random.Range(0.5f, 1.5f));
    ///
    /// The number comes from the unit's own stream, which is part of the unit's hash, and it
    /// is drawn only if the unit has a model with an animation manager on this machine. A unit
    /// whose model is missing or not ready here keeps its stream where it was; on the other
    /// machine the stream moves on, and the two units no longer match.
    ///
    /// This fix puts every unit's stream back after OnStart. The animations still get their
    /// phase; the synchronized state is as it was before.
    /// </summary>
    internal static class AnimationStartFix
    {
        public const string Id = "rng.animation-start/1";

        private static bool _active;

        public static bool Install()
        {
            // public void UnitAnimationController.OnStart()
            return SafePatcher.PrefixAndFinalizer(
                Id,
                AccessTools.Method(typeof(UnitAnimationController), nameof(UnitAnimationController.OnStart)),
                AccessTools.Method(typeof(AnimationStartFix), nameof(BeforeStart)),
                AccessTools.Method(typeof(AnimationStartFix), nameof(AfterStart)));
        }

        public static void SetActive(bool active)
        {
            _active = active;
        }

        private static void BeforeStart(out List<KeyValuePair<StatefulRandom, RandState>>? __state)
        {
            __state = null;
            if (!_active)
            {
                return;
            }

            var streams = new List<KeyValuePair<StatefulRandom, RandState>>();
            foreach (AbstractUnitEntity unit in Game.Instance.State.AllUnits)
            {
                StatefulRandom? stream = unit?.Random;
                if (stream != null)
                {
                    streams.Add(new KeyValuePair<StatefulRandom, RandState>(stream, stream.State));
                }
            }

            __state = streams;

            // What is drawn until AfterStart is put back, so it is no event of the shared game.
            Recorder.Quiet++;
        }

        private static Exception? AfterStart(Exception? __exception, List<KeyValuePair<StatefulRandom, RandState>>? __state)
        {
            if (__state == null)
            {
                return __exception;
            }

            if (Recorder.Quiet > 0)
            {
                Recorder.Quiet--;
            }

            for (int i = 0; i < __state.Count; i++)
            {
                __state[i].Key.State = __state[i].Value;
            }

            return __exception;
        }
    }
}
