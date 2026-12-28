using System.Collections.Generic;
using System.Text;
using Kingmaker.Networking.NetGameFsm;
using SyncGuard.Compat;
using SyncGuard.Core;
using SyncGuard.Diagnostics;
using SyncGuard.Fixes;
using SyncGuard.Logic;
using SyncGuard.Recovery;
using UnityEngine;

namespace SyncGuard.Net
{
    /// <summary>
    /// Follows the co-op session by looking at the game's public state.
    ///
    /// Polling instead of subscribing to game events is deliberate: it needs no patch and
    /// implements no game interface, so there is nothing here another mod can collide with
    /// and nothing a game update can break at load time. The session state is read every
    /// frame (one property), because the start of a load must be noticed at once; everything
    /// else runs twice a second.
    /// </summary>
    internal static class SessionWatcher
    {
        private static readonly List<PlayerRef> Players = new List<PlayerRef>();
        private static readonly HashSet<int> KnownActors = new HashSet<int>();
        private static readonly List<int> GoneActors = new List<int>();
        private static bool _installed;
        private static bool _wasInRoom;
        private static string _lastRoomName = string.Empty;
        private static NetGame.State _lastState = NetGame.State.PlatformNotInitialized;
        private static float _lastFrameAt;
        private static bool _loadingLastFrame;
        private static bool _loadAnnounced;
        private static int _pollsWhilePlaying;

        /// <summary>While a session is being played, the room is looked at once in this many polls (five seconds).</summary>
        private const int RoomRefreshPolls = 10;

        /// <summary>
        /// Everyone in the room as of the last look. Code that runs inside a game callback
        /// (a desync handler, a network message) uses this instead of asking the game again.
        /// </summary>
        public static IReadOnlyList<PlayerRef> Snapshot => Players;

        public static PlayerRef? FindPlayer(int actor)
        {
            foreach (PlayerRef player in Players)
            {
                if (player.Actor == actor)
                {
                    return player;
                }
            }

            return null;
        }

        public static string? LocalDisplayName()
        {
            foreach (PlayerRef player in Players)
            {
                if (player.IsLocal)
                {
                    return player.Display;
                }
            }

            return null;
        }

        /// <summary>Every frame: notices a load being announced and, later, this machine entering its loading process.</summary>
        public static void EveryFrame()
        {
            // A pause in the game is also a pause in its network traffic: ten seconds of it and the server drops the player.
            float now = Time.realtimeSinceStartup;
            float sinceLastFrame = now - _lastFrameAt;
            bool stalled = _lastFrameAt > 0 && sinceLastFrame >= SessionEnd.StallSeconds;
            _lastFrameAt = now;
            if (!_installed)
            {
                return;
            }

            // The last frame of a load is often a long one, and by now the load is over.
            bool loading = Recorder.Loading;
            if (stalled && _wasInRoom)
            {
                SessionEnd.NoteStall(sinceLastFrame, loading || _loadingLastFrame);
            }

            _loadingLastFrame = loading;
            NetGame.State state = GameApi.NetState;
            if (state != _lastState)
            {
                if (IsTransfer(_lastState) && !IsTransfer(state))
                {
                    FixCoordinator.Cancel();
                }
                _lastState = state;
                OnStateChanged(state);
            }

            if (_loadAnnounced && loading)
            {
                // From here until the load ends this machine simulates nothing: the old session is over
                // for it. A (re)load restarts the tick sequence, so nothing recorded before it is
                // comparable; and this is the one stretch in which the set of active fixes may change.
                _loadAnnounced = false;
                Resync.CancelPending();
                DesyncObserver.ResetSession();
                Recorder.Reset();
                PatchAudit.Invalidate();
                RespecSyncFix.Forget();
                SpaceCombatSkipFix.Forget();
                TickResend.Forget();
            }
        }

        /// <summary>
        /// Immediately handles room exit or direct Room A -&gt; Room B switch before HotReload checks,
        /// so break evidence is always saved before a waiting update replaces the assembly.
        /// </summary>
        public static void FlushRoomExitIfNeeded()
        {
            if (!_installed || !_wasInRoom)
            {
                return;
            }

            if (GameApi.InRoom || Rejoin.Reconnecting)
            {
                // A broken connection still belongs to this room until the rejoin attempt ends.
                if (Rejoin.Reconnecting)
                {
                    return;
                }

                string currentRoom = GameApi.RoomText;
                if (_lastRoomName.Length == 0 || currentRoom.Length == 0
                    || IsRoomPlaceholder(currentRoom) || currentRoom == _lastRoomName)
                {
                    return;
                }
            }

            LeaveCurrentRoom();
        }

        private static bool IsRoomPlaceholder(string name) => name == "-" || name == "?";

        private static bool IsTransfer(NetGame.State state) =>
            state == NetGame.State.UploadSaveAndStartLoading || state == NetGame.State.DownloadSaveAndLoading;

        private static void OnStateChanged(NetGame.State state)
        {
            if (state == NetGame.State.StopPlaying)
            {
                // Noticed within a frame, while the journal still holds the session's last moments.
                SessionEnd.OnSessionEnded();
            }

            bool announces = IsTransfer(state);
            if (_loadAnnounced && !announces)
            {
                // The game left the loading state without this machine ever loading: the session it was in goes on.
                _loadAnnounced = false;
            }

            if (!GameApi.InRoom)
            {
                return;
            }

            if (announces)
            {
                // The transfer hooks negotiate the shared set. Only local repairs are
                // enabled while the game might still simulate the preceding session.
                _loadAnnounced = true;
                RefreshRoom();
                SaveTransfer.Poll(Players);
                FixRegistry.EnterRoom();
            }
            else if (state == NetGame.State.Playing)
            {
                Log.Info("Session is running, tick " + GameApi.CurrentTick + ", area " + GameApi.AreaText + ".");
                RefreshRoom();
                SessionEnd.OnPlaying(Players);
                RoleMemory.OnPlaying();
            }
        }

        /// <summary>Twice a second, after the per-frame load and stall checks.</summary>
        public static void Poll()
        {
            if (!_installed)
            {
                InstallListeners();
            }

            bool inRoom = UpdateRoomMembership();
            Recorder.SetEnabled(inRoom && Main.Settings.Trace && RecorderHooks.Installed > 0);
            Perf.Tick(inRoom);

            // Reports and save work can finish after the room has closed.
            CauseFinder.Pump();
            SessionEnd.Pump();
            SaveTransfer.Pump();
            if (!inRoom)
            {
                return;
            }

            Resync.Poll();
            Collector.Pump();
            PollPeerDetails(GameApi.NetState);
            Rejoin.Poll();
            RoleMemory.Poll();
            SessionEnd.Poll(Players);
            RespecSyncFix.Poll();

            // A mid-session load sends a save without returning to the lobby.
            SaveTransfer.Poll(Players);
            SharedSave.Poll(Players);
        }

        // The game's network statics are ready by the first poll.
        private static void InstallListeners()
        {
            _installed = true;
            ModChannel.Install();
            ModChannel.Received += Route;
            FixCoordinator.Install();
            SharedSave.Install();
            Rejoin.Install();
            TickResend.Install();
            RoleMemory.Install();
            ResyncDialog.Install();
            DesyncObserver.Install();
            Collector.Install();
            LogStartup();
            SessionEnd.RecoverPreviousRun();
        }

        private static bool UpdateRoomMembership()
        {
            // A direct switch needs the old room's report before we record the new room.
            FlushRoomExitIfNeeded();
            bool inRoom = GameApi.InRoom || Rejoin.Reconnecting;
            if (!inRoom)
            {
                if (_wasInRoom)
                {
                    LeaveCurrentRoom();
                }

                return false;
            }

            if (!_wasInRoom)
            {
                _wasInRoom = true;
                _lastRoomName = GameApi.RoomText;
                FixRegistry.EnterRoom();
                Log.Info("Joined room " + _lastRoomName + (GameApi.IsHost ? " as host." : " as client."));
                SessionEnd.OnJoinedRoom();
                PatchAudit.Invalidate();
            }
            else if (!Rejoin.Reconnecting)
            {
                string roomName = GameApi.RoomText;
                if (!IsRoomPlaceholder(roomName))
                {
                    _lastRoomName = roomName;
                }
            }

            return true;
        }

        private static void PollPeerDetails(NetGame.State state)
        {
            // During play, check for late mod and DLC lists every five seconds.
            // In the lobby or during a transfer, refresh on every poll.
            bool playing = state == NetGame.State.Playing;
            if (playing)
            {
                _pollsWhilePlaying++;
                if (_pollsWhilePlaying % RoomRefreshPolls != 0)
                {
                    return;
                }
            }
            else
            {
                _pollsWhilePlaying = 0;
            }

            PeerRegistry.PublishLocal();
            RefreshRoom();
            Preflight.Poll(Players);
#if !NEXUS
            if (!playing)
            {
                Updater.Poll(Players);
            }
#endif
        }

        public static void Reset()
        {
            if (_installed)
            {
                ModChannel.Received -= Route;
            }

            ClearPlayers();
            _installed = false;
            _wasInRoom = false;
            _lastRoomName = string.Empty;
            _loadAnnounced = false;
            _lastState = NetGame.State.PlatformNotInitialized;
        }

        private static void LeaveCurrentRoom()
        {
            _wasInRoom = false;
            Log.Info("Left the room.");
            _lastRoomName = string.Empty;

            // First of all: the journal is still whole and the session's details are still known.
            SessionEnd.OnSessionEnded();
            ClearPlayers();
            FixCoordinator.Reset();
            Collector.Reset();
            Resync.Reset();
            PeerRegistry.Reset();
            Preflight.Reset();
            DesyncObserver.ResetSession();
#if !NEXUS
            Updater.Reset();
#endif
            SaveTransfer.OnLeftRoom();
            SharedSave.Reset();
            RoleMemory.Reset();
            Rejoin.OnLeftRoom();
            SpaceCombatSkipFix.Forget();
            TickResend.Forget();
        }

        private static void ClearPlayers()
        {
            Players.Clear();
            KnownActors.Clear();
            GoneActors.Clear();
        }

        private static void RefreshRoom()
        {
            GameApi.GetPlayers(Players);
            PeerRegistry.Refresh(Players);

            GoneActors.Clear();
            foreach (int known in KnownActors)
            {
                if (FindPlayer(known) == null)
                {
                    GoneActors.Add(known);
                }
            }

            foreach (int gone in GoneActors)
            {
                KnownActors.Remove(gone);
                Collector.OnPeerLeft(gone);
                SharedSave.OnPeerLeft(gone);
#if !NEXUS
                Updater.OnPeerLeft(gone);
#endif
            }

            foreach (PlayerRef player in Players)
            {
                if (!player.IsLocal)
                {
                    KnownActors.Add(player.Actor);
                }
            }
        }

        private static void Route(int actor, WireMessage type, byte[] framed)
        {
            if (type == WireMessage.Hello)
            {
                Preflight.OnHello(actor, framed);
            }
        }

        private static void LogStartup()
        {
            var text = new StringBuilder();
            text.Append("SyncGuard ").Append(Main.Version).Append(" on game ").Append(GameApi.GameVersionText).Append('\n');
            text.Append("  desync listeners: ").Append(YesNo(DesyncObserver.ListenersInstalled))
                .Append(", hash history: ").Append(YesNo(DesyncObserver.HistoryInstalled))
                .Append(", mod channel: ").Append(YesNo(ModChannel.Installed)).Append('\n');
            text.Append("  fixes this machine can run: ").Append(string.Join(", ", FixRegistry.Offered())).Append('\n');
            text.Append("  repairs that need no agreement: ").Append(string.Join(", ", FixRegistry.LocalRepairs())).Append('\n');
            text.Append("  event journal for finding the cause of a desync: ")
                .Append(!Main.Settings.Trace ? "switched off in the settings"
                    : RecorderHooks.Installed == RecorderHooks.Wanted ? "ready, recording starts in a co-op room"
                    : RecorderHooks.Installed + " of " + RecorderHooks.Wanted + " listening points").Append('\n');

            text.Append("  a new version of the mod: ")
                .Append(!Main.Settings.HotReload ? "needs a restart of the game (switched off in the settings)"
                    : HotReload.Available ? "is loaded without restarting the game, in the lobby or outside a co-op session"
                    : "needs a restart of the game (the mod manager does not allow reloading this copy)").Append('\n');

            text.Append("  the save between players: ").Append(SaveTransfer.Status).Append('\n');

#if !NEXUS
            text.Append("  newer versions from other players: ")
                .Append(Main.Settings.AcceptUpdates ? "accepted if signed by the mod's author" : "not accepted (AcceptUpdates is off)")
                .Append(Main.Settings.ShareUpdates ? "; this version is offered to players with an older one" : "; this version is not offered to others").Append('\n');
#endif

            List<OwnerSummary> owners = PatchAudit.Owners();
            if (owners.Count == 0)
            {
                text.Append("  no other code mods have patched the game so far\n");
            }
            else
            {
                text.Append("  code mods in this process:\n");
                foreach (OwnerSummary owner in owners)
                {
                    text.Append("    ").Append(owner.Owner).Append(": ").Append(owner.Methods).Append(" methods, ")
                        .Append(owner.Gameplay).Append(" outside UI/visual code\n");
                }
            }

            foreach (string line in PatchAudit.NetCriticalPatchedByOthers())
            {
                text.Append("  networking code patched by another mod: ").Append(line).Append('\n');
            }

            Log.Info(text.ToString().TrimEnd('\n'));
        }

        private static string YesNo(bool value)
        {
            return value ? "yes" : "NO";
        }
    }
}
