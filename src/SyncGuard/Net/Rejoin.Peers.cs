using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Kingmaker.Controllers;
using Kingmaker.EntitySystem.Persistence;
using Kingmaker.Networking;
using Kingmaker.Networking.NetGameFsm;
using Kingmaker.UI.Common;
using Photon.Realtime;
using SyncGuard.Core;
using SyncGuard.Diagnostics;
using SyncGuard.Logic;
using SyncGuard.Recovery;
using UnityEngine;

namespace SyncGuard.Net
{
    internal static partial class Rejoin
    {
        // =====================================================================================

        /// <summary>Players the game still counts on, other than this machine and <paramref name="except"/>.</summary>
        private static int OtherActivePlayers(int except)
        {
            int count = 0;
            int local = PhotonManager.Instance.LocalClientId;
            foreach (var info in PhotonManager.Instance.ActivePlayers)
            {
                int actor = info.Player.ActorNumber;
                count += actor != local && actor != except ? 1 : 0;
            }

            return count;
        }

        private static bool IsActivePlayer(int actor)
        {
            int local = PhotonManager.Instance.LocalClientId;
            if (actor <= 0 || actor == local)
            {
                return false;
            }

            foreach (var info in PhotonManager.Instance.ActivePlayers)
            {
                if (info.Player.ActorNumber == actor)
                {
                    return true;
                }
            }

            return false;
        }

        private static void AcceptFromActivePeers(float seconds)
        {
            if (_hostActor > 0)
            {
                TickResend.Accept(_hostActor, seconds);
            }

            int local = PhotonManager.Instance.LocalClientId;
            foreach (var info in PhotonManager.Instance.ActivePlayers)
            {
                int actor = info.Player.ActorNumber;
                if (actor > 0 && actor != local && actor != _hostActor)
                {
                    TickResend.Accept(actor, seconds);
                }
            }
        }

        private static int SendCopiesToActivePeers()
        {
            int sent = _hostActor > 0 ? TickResend.SendCopies(_hostActor) : 0;
            int local = PhotonManager.Instance.LocalClientId;
            foreach (var info in PhotonManager.Instance.ActivePlayers)
            {
                int actor = info.Player.ActorNumber;
                if (actor > 0 && actor != local && actor != _hostActor && PeerRegistry.Has(actor, Feature))
                {
                    sent += TickResend.SendCopies(actor);
                }
            }

            return sent;
        }

        /// <summary>Players in the room, other than this machine, whose connection is there.</summary>
        private static int OtherConnectedPlayers()
        {
            Room? room = Client()?.CurrentRoom;
            if (room == null)
            {
                return 0;
            }

            int count = 0;
            foreach (Player player in room.Players.Values)
            {
                count += !player.IsLocal && !player.IsInactive ? 1 : 0;
            }

            return count;
        }

        // Not tied to the notice setting of updates: this is the only word the player gets about a game that stands still.
        private static void Tell(string english, string russian)
        {
            try
            {
                UIUtility.SendWarning(L10n.T(english, russian));
            }
            catch (Exception)
            {
                // No UI to show it on right now.
            }
        }

        private static LoadBalancingClient? Client()
        {
            try
            {
                PhotonManager manager = PhotonManager.Instance;
                return manager != null && _client != null ? _client(manager) : null;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }
}
