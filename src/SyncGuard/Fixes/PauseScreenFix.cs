using System;
using HarmonyLib;
using Kingmaker;
using Kingmaker.Controllers;
using Kingmaker.GameModes;
using SyncGuard.Core;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// A pause is a synchronized command (SetPauseGameCommand): every machine executes it on the
    /// same tick, and on the next simulation step PauseController asks Game.SetIsPauseForce to
    /// enter the Pause mode. That method refuses to pause while a loading screen is shown, and
    /// PauseController does not ask again.
    ///
    /// Whether a loading screen is shown is this machine's business: writing a save shows one on
    /// the machine that saves, and the screen of a load fades out at a different moment on every
    /// machine. Seen live in game 1.6.1.514: the host pressed quick save in the very tick a
    /// cutscene began; the client paused and the host, still behind its saving screen, did not.
    /// The cutscene went on running on the host only, and a few ticks later four cutscenes, a
    /// unit, the etudes and the id stream all differed.
    ///
    /// While this fix is active, entering or leaving the Pause mode from the simulation step does
    /// not depend on the loading screen. Everything else the game's method does is kept as it is.
    /// It changes what the simulation does, so it is active only when every player has it.
    /// </summary>
    internal static class PauseScreenFix
    {
        public const string Id = "sim.pause-screen/1";

        private static bool _active;
        private static bool _inPauseStep;
        private static AccessTools.FieldRef<Game, bool>? _willBePaused;
        private static int _logged;

        public static bool Install()
        {
            _willBePaused = AccessTools.FieldRefAccess<Game, bool>("m_WillBePaused");

            // void PauseController.IControllerTick.Tick(): the simulation step that applies the pause.
            bool step = SafePatcher.PrefixAndFinalizer(
                Id,
                AccessTools.Method(typeof(PauseController), "Kingmaker.Controllers.Interfaces.IControllerTick.Tick"),
                AccessTools.Method(typeof(PauseScreenFix), nameof(BeforeStep)),
                AccessTools.Method(typeof(PauseScreenFix), nameof(AfterStep)));

            // public void Game.SetIsPauseForce(bool value)
            return step && SafePatcher.Prefix(
                Id,
                AccessTools.Method(typeof(Game), nameof(Game.SetIsPauseForce), new[] { typeof(bool) }),
                AccessTools.Method(typeof(PauseScreenFix), nameof(BeforeSetPause)));
        }

        public static void SetActive(bool active)
        {
            _active = active;
            _inPauseStep = false;
        }

        private static void BeforeStep()
        {
            _inPauseStep = true;
        }

        private static Exception? AfterStep(Exception? __exception)
        {
            _inPauseStep = false;
            return __exception;
        }

        // Returns false when it has done the switch itself.
        private static bool BeforeSetPause(Game __instance, bool value)
        {
            if (!_active || !_inPauseStep || _willBePaused == null)
            {
                return true;
            }

            try
            {
                if (value == __instance.IsPaused || _willBePaused(__instance))
                {
                    return false;
                }

                if (value && Shown() && _logged < 5)
                {
                    _logged++;
                    Log.Info("[" + Id + "] the game is paused although this machine shows a loading screen: the other players pause on this tick too.");
                }

                __instance.DefaultPointerController.SkipDeactivation = true;
                if (value)
                {
                    _willBePaused(__instance) = true;
                    __instance.StartMode(GameModeType.Pause);
                }
                else
                {
                    __instance.StopMode(GameModeType.Pause);
                }

                return false;
            }
            catch (Exception e)
            {
                Log.Error("[" + Id + "] could not switch the pause; the game does it its own way", e);
                return true;
            }
        }

        private static bool Shown()
        {
            try
            {
                var loading = Kingmaker.EntitySystem.Persistence.LoadingProcess.Instance;
                return loading.IsManualLoadingScreenActive || loading.IsLoadingScreenActive;
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
