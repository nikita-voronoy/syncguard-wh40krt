using System;
using System.Collections.Generic;
using Kingmaker.Networking;
using SyncGuard.Core;
using SyncGuard.Fixes;
using SyncGuard.Logic;

namespace SyncGuard.Net
{
    /// <summary>Feature ids this build can offer. An id includes its revision: change behaviour, bump the number.</summary>
    internal static class Features
    {
        /// <summary>Exchange a description of the local setup when a session starts.</summary>
        public const string Hello = "diag.hello/1";

        /// <summary>Exchange state digests when the game detects a desync.</summary>
        public const string Digest = "diag.digest/1";

        /// <summary>As the host, accept desync reports and logs from clients.</summary>
        public const string Collect = "diag.collect/1";

        /// <summary>As the host: takes a client's event journal and compares it with its own.</summary>
        public const string Trace = "diag.trace/1";

        /// <summary>As the host: takes what a client kept about a session that broke off.</summary>
        public const string SessionEnd = "diag.session-end/1";

#if !NEXUS
        /// <summary>Takes a signed package with a newer version of the mod from another player.</summary>
        public const string UpdateAccept = "update.accept/1";
#endif

        /// <summary>
        /// Takes a save as a difference against what it keeps (saves that travelled, and its own), and
        /// keeps what it sends and receives. Revision 1 was 0.6.6, whose packages named a single base.
        /// </summary>
        public const string SaveDifference = "save.difference/2";

        /// <summary>Unpacks Brotli (the game's runtime has it).</summary>
        public const string SaveBrotli = "save.brotli/1";

        /// <summary>Agrees on the depth of a talent reset before the game's command is sent (RespecSyncFix).</summary>
        public const string RespecPlan = "respec.plan/1";

        /// <summary>Keeps the manual and quick saves other players send (SharedSave).</summary>
        public const string SaveShare = "save.share/1";

        /// <summary>As the host, resyncs by itself after a serious desync, so a client need not ask its player (ResyncDialog).</summary>
        public const string ResyncAuto = "resync.auto/1";

        /// <summary>Keeps the session through a client's broken connection and reconnects (Rejoin).</summary>
        /// <remarks>
        /// Revision 1 (0.6.14 to 0.6.18) sent the lost tick messages again as the game's own messages and made
        /// the other side wait three minutes whatever happened. Revision 2 sends copies over the mod's channel
        /// and waits a short time only, so the two do not mix.
        /// </remarks>
        public const string Rejoin = "net.rejoin/2";
    }

    /// <summary>
    /// Who else in the room runs this mod, and what their copy can do.
    ///
    /// Each copy publishes a short string as a Photon player property. Players without the
    /// mod are unaffected: the unmodified game ignores properties it does not know (it writes
    /// one "Unexpected property" line to its log and moves on). Nothing is ever sent to a
    /// player who has not published the property.
    /// </summary>
    internal static class PeerRegistry
    {
        /// <summary>The game itself uses "s", "d", "m", "to" and "pp".</summary>
        public const string PropertyKey = "sg";

        private static readonly Dictionary<int, PeerCaps> Peers = new Dictionary<int, PeerCaps>();
        private static string _published = string.Empty;

        public static PeerCaps Local
        {
            get
            {
                var features = new List<string>();
                if (Main.Settings.ExchangeModLists)
                {
                    features.Add(Features.Hello);
                }

                if (Main.Settings.ShareDigests)
                {
                    features.Add(Features.Digest);
                }

                if (Main.Settings.CollectOnHost)
                {
                    features.Add(Features.Collect);
                    if (Main.Settings.Trace)
                    {
                        features.Add(Features.Trace);
                    }

                    if (Main.Settings.SessionEndReports)
                    {
                        features.Add(Features.SessionEnd);
                    }
                }

#if !NEXUS
                if (Updater.CanReceive)
                {
                    features.Add(Features.UpdateAccept);
                }
#endif

                if (SaveTransfer.Offered)
                {
                    features.Add(Features.SaveDifference);
                    if (SaveTransfer.BrotliOffered)
                    {
                        features.Add(Features.SaveBrotli);
                    }
                }

                if (SharedSave.Offered)
                {
                    features.Add(Features.SaveShare);
                }

                if (Rejoin.Offered)
                {
                    features.Add(Features.Rejoin);
                }

                if (Main.Settings.AutoResync && !GameApi.OnlyOneSave)
                {
                    features.Add(Features.ResyncAuto);
                }

                if (RespecSyncFix.PlansOffered)
                {
                    features.Add(Features.RespecPlan);
                }

                if (FixCoordinator.Installed)
                {
                    features.Add(FixSchedule.Capability);
                    foreach (string id in FixRegistry.Offered())
                    {
                        features.Add(FixSchedule.Advertise(id));
                    }
                }

                return new PeerCaps(PeerCaps.CurrentProtocol, Main.Version, features);
            }
        }

        /// <summary>Publishes the local capabilities if they are not already what the room has.</summary>
        public static void PublishLocal()
        {
            if (!GameApi.InRoom)
            {
                return;
            }

            string encoded = Local.Encode();
            if (encoded == _published)
            {
                return;
            }

            try
            {
                PhotonManager.Instance.SetPlayerProperty(PropertyKey, encoded);
                _published = encoded;
                Log.Debug("Published capabilities: " + encoded);
            }
            catch (Exception e)
            {
                Log.Warn("Could not publish capabilities: " + e.Message);
            }
        }

        /// <summary>Withdraws the property, e.g. when the mod is switched off mid-session.</summary>
        public static void Withdraw()
        {
            try
            {
                if (GameApi.InRoom && _published.Length > 0)
                {
                    PhotonManager.Instance.ClearPlayerProperty(PropertyKey);
                }
            }
            catch (Exception e)
            {
                Log.Debug("Could not withdraw capabilities: " + e.Message);
            }

            Reset();
        }

        public static void Reset()
        {
            Peers.Clear();
            _published = string.Empty;
        }

        /// <summary>Re-reads every other player's published capabilities.</summary>
        public static void Refresh(List<PlayerRef> players)
        {
            Peers.Clear();
            for (int i = 0; i < players.Count; i++)
            {
                PlayerRef player = players[i];
                if (player.IsLocal)
                {
                    continue;
                }

                if (TryRead(player.Actor, out PeerCaps? caps))
                {
                    Peers[player.Actor] = caps!;
                }
            }
        }

        public static bool TryGet(int actor, out PeerCaps? caps)
        {
            return Peers.TryGetValue(actor, out caps);
        }

        /// <summary>The version of the mod a player runs, or null if that player has not announced the mod.</summary>
        public static string? VersionOf(int actor)
        {
            return Peers.TryGetValue(actor, out PeerCaps? caps) ? caps.ModVersion : null;
        }

        public static bool Has(int actor, string feature)
        {
            return Peers.TryGetValue(actor, out PeerCaps? caps) && caps.Has(feature);
        }

        public static PeerCaps? ReadCurrent(int actor) => TryRead(actor, out var caps) ? caps : null;

        private static bool TryRead(int actor, out PeerCaps? caps)
        {
            caps = null;
            try
            {
                if (!GameApi.TryGetPhotonPlayer(actor, out Photon.Realtime.Player? player) || player == null)
                {
                    return false;
                }

                // Not PhotonManager.GetPlayerProperty: it casts the raw value and would throw
                // if some other mod stored a different type under the same key.
                if (!player.CustomProperties.TryGetValue(PropertyKey, out object? raw) || !(raw is byte[] bytes))
                {
                    return false;
                }

                string text = NetMessageSerializer.DeserializeFromSpan<string>(new ReadOnlySpan<byte>(bytes, 0, bytes.Length));
                return PeerCaps.TryDecode(text, out caps);
            }
            catch (Exception e)
            {
                Log.Debug("Could not read capabilities of actor " + actor + ": " + e.Message);
                return false;
            }
        }
    }
}
