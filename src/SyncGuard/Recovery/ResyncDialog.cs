using System;
using HarmonyLib;
using Kingmaker.Networking.Desync;
using SyncGuard.Core;
using SyncGuard.Net;

namespace SyncGuard.Recovery
{
    /// <summary>
    /// On a serious desync the game shows "desync detected" and, if a player says yes, takes
    /// everyone back to the lobby, where the host starts the session again. When the host
    /// resyncs by itself (Resync, AutoResync) that dialog only gets in the way: a click on it
    /// in the middle of the reload sends everyone to the lobby. So it is not shown while the
    /// host will resync: on the host when it will do so itself, on a client when its host
    /// says it does (feature resync.auto/1). When automatic resync has given up after
    /// repeated desyncs, the host sees the dialog again.
    /// </summary>
    internal static class ResyncDialog
    {
        private static bool _installed;

        public static void Install()
        {
            if (_installed)
            {
                return;
            }

            // public void UIDesyncHandler.RaiseDesync(HashableState data, DesyncMeta meta)
            _installed = SafePatcher.Prefix(
                Features.ResyncAuto,
                AccessTools.Method(typeof(UIDesyncHandler), nameof(UIDesyncHandler.RaiseDesync)),
                AccessTools.Method(typeof(ResyncDialog), nameof(BeforeDialog)));
        }

        public static void Reset()
        {
            _installed = false;
        }

        private static bool _showing;

        /// <summary>The automatic resync did not happen after all: the players get the game's own dialog after all.</summary>
        public static void ShowAfterAll()
        {
            try
            {
                _showing = true;
                new UIDesyncHandler().RaiseDesync(default(Kingmaker.Networking.Hash.HashableState), default(DesyncMeta));
            }
            catch (Exception e)
            {
                Log.Error("[Resync] the game's desync dialog could not be shown", e);
            }
            finally
            {
                _showing = false;
            }
        }

        // Returns false to leave the dialog out.
        private static bool BeforeDialog()
        {
            if (_showing || GameApi.OnlyOneSave)
            {
                return true;
            }

            try
            {
                bool handled = GameApi.IsHost
                    ? Resync.WillResyncAutomatically
                    : PeerRegistry.Has(GameApi.HostActor, Features.ResyncAuto);
                if (handled)
                {
                    Log.Info("[Resync] the game's desync dialog is left out: the host loads its own state for everyone in a moment.");
                }

                return !handled;
            }
            catch (Exception)
            {
                return true;
            }
        }
    }
}
