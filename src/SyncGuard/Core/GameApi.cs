using System;
using System.Collections.Generic;
using Kingmaker;
using Kingmaker.GameInfo;
using Kingmaker.Networking;
using Kingmaker.Networking.NetGameFsm;
using Kingmaker.Networking.Player;

namespace SyncGuard.Core
{
    /// <summary>A player in the current Photon room.</summary>
    internal readonly struct PlayerRef
    {
        public PlayerRef(int actor, string userId, string nickName, bool isLocal, bool isInactive = false)
        {
            Actor = actor;
            UserId = userId;
            NickName = nickName;
            IsLocal = isLocal;
            IsInactive = isInactive;
        }

        /// <summary>Photon actor number: the address for direct messages.</summary>
        public int Actor { get; }

        public string UserId { get; }

        public string NickName { get; }

        public bool IsLocal { get; }

        /// <summary>True when the connection dropped and Photon is only holding the player's slot (PlayerTtl).</summary>
        public bool IsInactive { get; }

        public string Display => string.IsNullOrEmpty(NickName) ? "#" + Actor : NickName;
    }

    /// <summary>
    /// The only place that reads the game's network session state. Everything here uses the
    /// game's public API and never throws: a game update that breaks a member degrades one
    /// answer to a safe default instead of taking the mod (or the game) down.
    /// </summary>
    internal static class GameApi
    {
        public static bool PhotonReady
        {
            get
            {
                try
                {
                    return PhotonManager.Initialized && PhotonManager.Instance != null;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        public static bool InRoom
        {
            get
            {
                try
                {
                    return PhotonReady && PhotonManager.Instance.InRoom;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        public static NetGame.State NetState
        {
            get
            {
                try
                {
                    return PhotonManager.NetGame.CurrentState;
                }
                catch (Exception)
                {
                    return NetGame.State.PlatformNotInitialized;
                }
            }
        }

        public static bool IsPlaying => InRoom && NetState == NetGame.State.Playing;

        public static bool IsHost
        {
            get
            {
                try
                {
                    return PhotonReady && PhotonManager.Instance.IsRoomOwner;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        /// <summary>Photon actor number of the host (the room owner), or 0 when unknown.</summary>
        public static int HostActor
        {
            get
            {
                try
                {
                    return InRoom ? PhotonManager.Instance.MasterClientId : 0;
                }
                catch (Exception)
                {
                    return 0;
                }
            }
        }

        /// <summary>
        /// Whether anyone else in the room has a live connection. A player whose place the relay only keeps does
        /// not count. When that cannot be told, the answer is yes: nothing is to be held up on a guess.
        /// </summary>
        public static bool OthersConnected
        {
            get
            {
                try
                {
                    if (!InRoom)
                    {
                        return false;
                    }

                    PhotonManager photon = PhotonManager.Instance;
                    int localActor = photon.LocalClientId;
                    foreach (PlayerInfo info in photon.AllPlayers)
                    {
                        if (info.Player.ActorNumber != localActor
                            && photon.ActorNumberToPhotonPlayer(info.Player, out Photon.Realtime.Player player)
                            && player != null && !player.IsInactive)
                        {
                            return true;
                        }
                    }

                    return false;
                }
                catch (Exception)
                {
                    return true;
                }
            }
        }

        public static int CurrentTick
        {
            get
            {
                try
                {
                    return Game.HasInstance ? Game.Instance.RealTimeController.CurrentNetworkTick : 0;
                }
                catch (Exception)
                {
                    return 0;
                }
            }
        }

        public static string GameVersionText
        {
            get
            {
                try
                {
                    return GameVersion.GetVersion();
                }
                catch (Exception)
                {
                    return "?";
                }
            }
        }

        public static string AreaText
        {
            get
            {
                try
                {
                    if (!Game.HasInstance || Game.Instance.CurrentlyLoadedArea == null)
                    {
                        return "-";
                    }

                    var area = Game.Instance.CurrentlyLoadedArea;
                    return area.name + " (" + area.AssetGuid + ")";
                }
                catch (Exception)
                {
                    return "?";
                }
            }
        }

        public static string RoomText
        {
            get
            {
                try
                {
                    return InRoom ? PhotonManager.Instance.Region + "_" + PhotonManager.Instance.RoomName : "-";
                }
                catch (Exception)
                {
                    return "?";
                }
            }
        }

        /// <summary>True when single-save (Ironman / Grim Darkness) difficulty is active.</summary>
        public static bool OnlyOneSave
        {
            get
            {
                try
                {
                    return Kingmaker.Settings.SettingsRoot.Difficulty.OnlyOneSave.GetValue();
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        /// <summary>Fills <paramref name="result"/> with everyone in the room, ordered by actor number.</summary>
        public static void GetPlayers(List<PlayerRef> result)
        {
            result.Clear();
            try
            {
                if (!InRoom)
                {
                    return;
                }

                PhotonManager photon = PhotonManager.Instance;
                int localActor = photon.LocalClientId;
                foreach (PlayerInfo info in photon.AllPlayers)
                {
                    int actor = info.Player.ActorNumber;
                    bool inactive = actor != localActor
                        && photon.ActorNumberToPhotonPlayer(info.Player, out Photon.Realtime.Player? photonPlayer)
                        && photonPlayer != null && photonPlayer.IsInactive;
                    result.Add(new PlayerRef(actor, info.UserId ?? string.Empty, info.NickName ?? string.Empty, actor == localActor, inactive));
                }

                result.Sort((a, b) => a.Actor.CompareTo(b.Actor));
            }
            catch (Exception e)
            {
                result.Clear();
                Log.Debug("GetPlayers failed: " + e.Message);
            }
        }

        public static bool TryGetPhotonPlayer(int actor, out Photon.Realtime.Player? player)
        {
            player = null;
            try
            {
                return InRoom && PhotonManager.Instance.ActorNumberToPhotonPlayer(new PhotonActorNumber(actor), out player);
            }
            catch (Exception)
            {
                return false;
            }
        }
    }
}
