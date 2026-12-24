using System;
using HarmonyLib;
using Kingmaker.Networking;
using SyncGuard.Core;
using SyncGuard.Logic;

namespace SyncGuard.Net
{
    /// <summary>
    /// Direct messages between copies of this mod, carried as a Photon event.
    ///
    /// Compatibility contract:
    ///   - a message is sent only to a player who has announced this mod (see PeerRegistry),
    ///     so a player without it never receives anything;
    ///   - the event code is one the game does not use (it uses 1-41) and differs from the
    ///     code 100 that the MultiplayerStability mod occupies;
    ///   - every message starts with a magic and a protocol version; anything else on this
    ///     code is passed on untouched to the game and to other mods.
    /// </summary>
    internal static class ModChannel
    {
        public const byte Code = 173;

        private const string Feature = "channel";

        /// <summary>Raised on the main thread: sender actor number, message type, whole framed message.</summary>
        public static event Action<int, WireMessage, byte[]>? Received;

        public static bool Installed { get; private set; }

        public static void Install()
        {
            if (Installed)
            {
                return;
            }

            // public void MessageNetManager.OnMessage(byte code, int actorNumber, ReadOnlySpan<byte> bytes)
            Installed = SafePatcher.Prefix(
                Feature,
                AccessTools.Method(typeof(MessageNetManager), nameof(MessageNetManager.OnMessage)),
                AccessTools.Method(typeof(ModChannel), nameof(OnMessagePrefix)));
        }

        public static void Uninstall()
        {
            Installed = false;
            Received = null;
        }

        public static bool Send(int actor, byte[] framed)
        {
            try
            {
                return Installed
                    && GameApi.InRoom
                    && PhotonManager.Instance.SendMessageTo(new PhotonActorNumber(actor), Code, framed, 0, framed.Length);
            }
            catch (Exception e)
            {
                Log.Debug("Send to actor " + actor + " failed: " + e.Message);
                return false;
            }
        }

        // Returns false (skip the game's handler) only for a message that is provably ours.
        // Arguments are bound by position (code, sender actor number, payload) so that a renamed
        // parameter in a game update does not break the patch.
        private static bool OnMessagePrefix(byte __0, int __1, ReadOnlySpan<byte> __2)
        {
            if (__0 != Code)
            {
                return true;
            }

            try
            {
                byte[] data = __2.ToArray();
                if (!Wire.TryReadHeader(data, data.Length, out WireMessage type))
                {
                    return true;
                }

                Received?.Invoke(__1, type, data);
            }
            catch (Exception e)
            {
                Log.Error("Handling a mod message failed", e);
            }

            return false;
        }
    }
}
