using System.Collections.Generic;
using Kingmaker.Networking.NetGameFsm;
using SyncGuard.Core;
using SyncGuard.Diagnostics;
using SyncGuard.Logic;
using SyncGuard.Net;
using UnityEngine;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// Makes every machine in a session run the same set of fixes.
    ///
    /// The host decides. When a load is announced the host takes the fixes that every player
    /// has announced and sends the list to the clients that run the mod. A client activates
    /// exactly the list it was sent and nothing on its own judgement. If no list ever arrives
    /// (the host has no mod) a client stays as it entered the room: without negotiated fixes,
    /// as the unmodified game. If a player joined without the mod, or his announcement has not
    /// reached the host yet, the list is empty for everyone.
    ///
    /// Nobody switches at the announcement itself: the machine that starts a load is still
    /// simulating then, and the others have not been told. Each machine switches once it is
    /// inside the game's loading process (FixSchedule has the reasons and the rules).
    /// </summary>
    internal static class FixCoordinator
    {
        private static readonly FixSchedule Schedule = new FixSchedule();
        private static readonly Dictionary<int, string> VersionTold = new Dictionary<int, string>();
        private static int _epoch;
        private static int _acceptedEpoch;
        private static byte[]? _lastDecision;

        public static void Install()
        {
            ModChannel.Received -= OnMessage;
            ModChannel.Received += OnMessage;
        }

        public static void Uninstall()
        {
            ModChannel.Received -= OnMessage;
            Reset();
        }

        /// <summary>
        /// As the host, twice a second: a client whose copy of the mod has been replaced since it was told the
        /// fixes (a new version from another player, loaded in the lobby) has forgotten what it was told. Seen
        /// live: the client loaded the new version a second after the host had sent the list for the load that
        /// was starting, ran that load without fixes, and the game reported a desync at once. It is told again.
        /// </summary>
        public static void PollHost(IReadOnlyList<PlayerRef> players)
        {
            if (!GameApi.IsHost || _lastDecision == null)
            {
                return;
            }

            foreach (PlayerRef player in players)
            {
                if (player.IsLocal || player.IsInactive || !VersionTold.TryGetValue(player.Actor, out string? told))
                {
                    continue;
                }

                string now = PeerRegistry.VersionOf(player.Actor) ?? string.Empty;
                if (now.Length > 0 && now != told)
                {
                    VersionTold[player.Actor] = now;
                    ModChannel.Send(player.Actor, _lastDecision);
                    Log.Info("[Fixes] " + player.Display + " now runs SyncGuard " + now + "; the fix list of this session was sent to it again.");
                }
            }
        }

        public static void Reset()
        {
            Schedule.Reset();
            VersionTold.Clear();
            _acceptedEpoch = 0;
            _lastDecision = null;
            FixRegistry.Unlatch();
        }

        /// <summary>
        /// Called on the frame the game announces a load on this machine (its session state
        /// changes). This machine may go on simulating for a while yet, so nothing is switched.
        /// </summary>
        public static void OnLoadAnnounced(IReadOnlyList<PlayerRef> players)
        {
            if (GameApi.IsHost)
            {
                // Decided and sent at once: the list should be with the clients before they stop simulating.
                Schedule.AnnounceAsHost(DecideAsHost(players));
            }
            else if (GameApi.HostActor > 0 && !PeerRegistry.TryGet(GameApi.HostActor, out _))
            {
                // Host does not run SyncGuard (e.g. after host migration to an unmodded peer): run without negotiated fixes.
                Schedule.AnnounceAsHost(new List<string>());
            }
            else
            {
                Schedule.AnnounceAsClient(Time.realtimeSinceStartup);
            }
        }

        /// <summary>Called on the first frame this machine is inside the loading process of an announced load.</summary>
        public static void OnLoadingBegan()
        {
            bool waiting = Schedule.WaitingForHost;
            List<string>? set = Schedule.LoadingBegan();
            if (set != null)
            {
                FixRegistry.Latch(set);
            }
            else if (waiting)
            {
                Log.Info("[Fixes] no list from the host for this load yet; the fixes stay as they are until it arrives:\n"
                    + FixRegistry.Describe().TrimEnd('\n'));
            }
        }

        /// <summary>Called when an announced load did not happen and the session goes on.</summary>
        public static void OnLoadAborted()
        {
            Schedule.LoadAborted();
        }

        private static List<string> DecideAsHost(IReadOnlyList<PlayerRef> players)
        {
            var caps = new List<PeerCaps?>();
            var moddedPeers = new List<int>();
            foreach (PlayerRef player in players)
            {
                if (player.IsInactive)
                {
                    continue;
                }

                if (player.IsLocal)
                {
                    caps.Add(PeerRegistry.Local);
                }
                else if (PeerRegistry.TryGet(player.Actor, out PeerCaps? remote))
                {
                    caps.Add(remote);
                    moddedPeers.Add(player.Actor);
                }
                else
                {
                    caps.Add(null);
                }
            }

            List<string> set = FixSetMessage.Intersect(FixRegistry.Offered(), Negotiation.CommonFeatures(caps));
            byte[] message = new FixSetMessage(++_epoch, set).Encode();
            _lastDecision = message;
            foreach (int actor in moddedPeers)
            {
                ModChannel.Send(actor, message);
                VersionTold[actor] = PeerRegistry.VersionOf(actor) ?? string.Empty;
            }

            return set;
        }

        private static void OnMessage(int actor, WireMessage type, byte[] framed)
        {
            if (type != WireMessage.FixSet || GameApi.IsHost || actor != GameApi.HostActor)
            {
                return;
            }

            if (!FixSetMessage.TryDecode(framed, framed.Length, out FixSetMessage? message) || message!.Epoch < _acceptedEpoch)
            {
                return;
            }

            _acceptedEpoch = message.Epoch;

            // Never more than this machine can do; the host only lists what we announced, so this
            // normally changes nothing.
            List<string> set = FixSetMessage.Intersect(message!.Ids, FixRegistry.Offered());
            if (set.Count != message.Ids.Count)
            {
                Log.Warn("[Fixes] the host listed fixes this machine cannot run; the session may not stay in sync.");
            }

            HostListAction action = Schedule.HostList(
                set, Time.realtimeSinceStartup, Recorder.Loading, GameApi.NetState == NetGame.State.Playing);
            if (action == HostListAction.ApplyLate)
            {
                Log.Warn("[Fixes] the host's fix list arrived after loading had finished; applying it now.");
            }

            if (action != HostListAction.Keep)
            {
                FixRegistry.Latch(set);
            }
        }
    }
}
