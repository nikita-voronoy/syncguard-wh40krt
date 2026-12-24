using System;
using HarmonyLib;
using Kingmaker;
using Kingmaker.ElementsSystem.ContextData;
using Kingmaker.EntitySystem.Persistence;
using Kingmaker.Utility.StatefulRandom;
using SyncGuard.Core;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// The game's random streams are part of the synchronized state: one extra draw on one
    /// machine is a desync. The simulation runs inside Game.Tick(). Everything else in a
    /// frame (Unity Update and LateUpdate of other components, UI callbacks, coroutines)
    /// runs a different number of times on every machine, yet some of it draws from the
    /// synchronized streams. Verified cases in game 1.6.1.514:
    ///
    ///   - weather effects: WeatherMinMaxRateSpawnController.Update adds Time.deltaTime and
    ///     draws PFStatefulRandom.Weather per frame; WeatherLightningBoltController.Spawn
    ///     draws two more per lightning bolt. The same stream decides weather changes.
    ///   - per-frame components such as LanternKingExpressionsRandom.Update.
    ///
    /// The game already has a switch for exactly this: while a DisableStatefulRandomContext
    /// is open, Rand.Get() returns a Unity random number and leaves every stream untouched.
    /// The game opens it around some of its UI code. This fix opens it for the whole part of
    /// the frame that is outside Game.Tick() and closes it before the next Game.Tick(), so
    /// frame-driven code can no longer move a synchronized stream.
    ///
    /// While a loading process is running the scope is not opened: loading is left exactly as
    /// the unmodified game does it, on every machine alike.
    /// </summary>
    internal static class FrameIsolationFix
    {
        public const string Id = "rng.frame-isolation/1";

        private static bool _active;
        private static DisableStatefulRandomContext? _open;

        public static bool Install()
        {
            return SafePatcher.PrefixAndPostfix(
                Id,
                AccessTools.Method(typeof(Game), nameof(Game.Tick)),
                AccessTools.Method(typeof(FrameIsolationFix), nameof(BeforeGameTick)),
                AccessTools.Method(typeof(FrameIsolationFix), nameof(AfterGameTick)));
        }

        public static void SetActive(bool active)
        {
            _active = active;
            if (!active)
            {
                Close();
            }
        }

        // The simulation is about to run: streams must behave normally.
        private static void BeforeGameTick()
        {
            Close();
        }

        // The simulation part of this frame is over. A postfix does not run if Game.Tick threw,
        // which leaves the context closed: the safe default.
        private static void AfterGameTick()
        {
            if (!_active || _open != null)
            {
                return;
            }

            try
            {
                if (LoadingProcess.Instance.IsLoadingInProcess)
                {
                    return;
                }

                _open = ContextData<DisableStatefulRandomContext>.Request();
            }
            catch (Exception e)
            {
                _open = null;
                Log.Error("[" + Id + "] could not open the isolation scope", e);
            }
        }

        private static void Close()
        {
            if (_open == null)
            {
                return;
            }

            try
            {
                _open.Dispose();
            }
            catch (Exception e)
            {
                Log.Error("[" + Id + "] could not close the isolation scope", e);
            }

            _open = null;
        }
    }
}
