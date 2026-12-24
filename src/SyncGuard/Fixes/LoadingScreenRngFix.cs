using HarmonyLib;
using Kingmaker.Code.UI.MVVM.VM.LoadingScreen;
using Kingmaker.Utility.Random;
using Kingmaker.Utility.StatefulRandom;
using SyncGuard.Core;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// The loading screen picks its picture and its hint with PFStatefulRandom.LoadingScreen,
    /// a stream that is part of the synchronized state. How many values it draws depends on
    /// things that differ between players (LoadingScreenHints.TakeHint returns early, without
    /// drawing, for a newly bought DLC, for a death-count hint, and builds its lists from the
    /// local input device). Unequal draws leave the stream different after a level load, and
    /// the next state hash reports a desync although nothing in the game world differs.
    ///
    /// The choice of picture and hint is cosmetic. While this fix is active the loading
    /// screen draws from the game's own non-synchronized stream instead
    /// (PFStatefulRandom.NonDeterministic, which the game already uses for the same screen
    /// in two special cases). Players may see different hints; the synchronized stream stays
    /// untouched.
    /// </summary>
    internal static class LoadingScreenRngFix
    {
        public const string Id = "rng.loading-screen/1";

        private static bool _active;

        public static bool Install()
        {
            // public StatefulRandom LoadingScreenVM.Random { get; }
            return SafePatcher.Postfix(
                Id,
                AccessTools.PropertyGetter(typeof(LoadingScreenVM), nameof(LoadingScreenVM.Random)),
                AccessTools.Method(typeof(LoadingScreenRngFix), nameof(AfterGetRandom)));
        }

        public static void SetActive(bool active)
        {
            _active = active;
        }

        private static void AfterGetRandom(ref StatefulRandom __result)
        {
            if (_active)
            {
                __result = PFStatefulRandom.NonDeterministic;
            }
        }
    }
}
