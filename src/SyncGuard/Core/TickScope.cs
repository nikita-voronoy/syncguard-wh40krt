using System;
using HarmonyLib;
using Kingmaker;
using SyncGuard.Diagnostics;
using SyncGuard.Fixes;

namespace SyncGuard.Core
{
    /// <summary>
    /// Tells whether the code running right now was called from Game.Tick(), the game's own
    /// update: the simulation, its controllers and the commands it executes. Whatever runs
    /// while this is false (another mod's window, a Unity callback) is not part of the run
    /// that all players execute alike.
    /// </summary>
    internal static class TickScope
    {
        public static bool Installed { get; private set; }

        public static bool Inside { get; private set; }

        public static bool Install()
        {
            if (!Installed)
            {
                Installed = SafePatcher.PrefixAndFinalizer(
                    "tick-scope",
                    AccessTools.Method(typeof(Game), nameof(Game.Tick)),
                    AccessTools.Method(typeof(TickScope), nameof(Enter)),
                    AccessTools.Method(typeof(TickScope), nameof(Leave)));
            }

            return Installed;
        }

        public static void Reset()
        {
            Installed = false;
            Inside = false;
        }

        private static void Enter()
        {
            Inside = true;
            PreviewLeakFix.NewFrame();
            if (Recorder.Enabled)
            {
                Recorder.BeginTick();
            }
        }

        private static Exception? Leave(Exception? __exception)
        {
            Inside = false;
            return __exception;
        }
    }
}
