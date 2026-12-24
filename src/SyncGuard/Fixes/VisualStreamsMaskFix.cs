using System.Collections.Generic;
using HarmonyLib;
using Kingmaker.Networking;
using Kingmaker.Utility.Random;
using Kingmaker.Utility.StatefulRandom;
using SyncGuard.Core;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// Some random streams are used only by presentation code, yet their state is part of the
    /// synchronized state hash. How often that code draws depends on the local view: whether a
    /// model and its effect locators are loaded, whether an effect plays at all. Every such
    /// difference is reported as a desync although the game world is identical.
    /// Verified users in game 1.6.1.514 (every use of these streams is listed here):
    ///
    ///   Visuals.HitSystem   HitFXPlayer: which bone a hit effect attaches to
    ///   Visuals.Rigidbody   RigidbodyCreatureController: ragdoll impulses
    ///   Visuals.Critters    Birds: ambient birds
    ///   Visuals.Starship    StarshipFxHitMask: order of hull hit effects
    ///   Visuals.Animation2  LanternKingExpressionsRandom: facial expressions
    ///   Visuals.Animation4  AnimatorControllerSpeedMultiplyer: start delay of scene animations
    ///   Swarm               SwarmBehaviour: impulses of swarm particles
    ///   LoadingScreen       LoadingScreenVM: picture and hint
    ///
    /// While this fix is active these streams contribute a constant to the hash. They keep
    /// working locally; they just can no longer cause a desync. Streams that the simulation
    /// itself reads (attack animation variants, weather, projectiles, unit placement) are not
    /// masked: for those a difference is a real one.
    /// </summary>
    internal static class VisualStreamsMaskFix
    {
        public const string Id = "hash.visual-streams/1";

        private static bool _active;
        private static int[]? _maskedIndexes;

        public static bool Install()
        {
            // public void RandomState.Refresh(): copies each stream's state hash into RandomState.v
            return SafePatcher.Postfix(
                Id,
                AccessTools.Method(typeof(RandomState), nameof(RandomState.Refresh)),
                AccessTools.Method(typeof(VisualStreamsMaskFix), nameof(AfterRefresh)));
        }

        public static void SetActive(bool active)
        {
            _active = active;
        }

        /// <summary>True while the fix is active and the stream is one it leaves out of the hash.</summary>
        public static bool IsMasked(StatefulRandom stream)
        {
            if (!_active)
            {
                return false;
            }

            StatefulRandom[] masked = Masked();
            for (int i = 0; i < masked.Length; i++)
            {
                if (ReferenceEquals(masked[i], stream))
                {
                    return true;
                }
            }

            return false;
        }

        private static StatefulRandom[] Masked()
        {
            return new[]
            {
                PFStatefulRandom.Visuals.HitSystem,
                PFStatefulRandom.Visuals.Rigidbody,
                PFStatefulRandom.Visuals.Critters,
                PFStatefulRandom.Visuals.Starship,
                PFStatefulRandom.Visuals.Animation2,
                PFStatefulRandom.Visuals.Animation4,
                PFStatefulRandom.Swarm,
                PFStatefulRandom.LoadingScreen,
            };
        }

        private static void AfterRefresh(RandomState __instance)
        {
            if (!_active)
            {
                return;
            }

            int[] indexes = _maskedIndexes ??= FindMaskedIndexes();
            int[] values = __instance.v;
            for (int i = 0; i < indexes.Length; i++)
            {
                int index = indexes[i];
                if (index < values.Length)
                {
                    values[index] = 0;
                }
            }
        }

        // RandomState.v[i] belongs to PFStatefulRandom.Serializable[i].
        private static int[] FindMaskedIndexes()
        {
            StatefulRandom[] masked = Masked();
            var indexes = new List<int>();
            StatefulRandom[] hashed = PFStatefulRandom.Serializable;
            for (int i = 0; i < hashed.Length; i++)
            {
                for (int m = 0; m < masked.Length; m++)
                {
                    if (ReferenceEquals(hashed[i], masked[m]))
                    {
                        indexes.Add(i);
                        break;
                    }
                }
            }

            Log.Debug("[" + Id + "] masking " + indexes.Count + " of " + hashed.Length + " hashed streams");
            return indexes.ToArray();
        }
    }
}
