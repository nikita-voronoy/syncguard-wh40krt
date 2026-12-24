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
                FixCoordinator.OnLoadingBegan();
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

            bool inRoom = GameApi.InRoom || Rejoin.Reconnecting;
            if (!inRoom)
            {
                _wasInRoom = false;
                LeaveCurrentRoom();
                return;
            }

            if (!Rejoin.Reconnecting)
            {
                string currentRoom = GameApi.RoomText;
                if (_lastRoomName.Length > 0 && currentRoom.Length > 0 && currentRoom != "-" && currentRoom != "?" && currentRoom != _lastRoomName)
                {
                    _wasInRoom = false;
                    LeaveCurrentRoom();
                }
            }
        }

        private static void OnStateChanged(NetGame.State state)
        {
            if (state == NetGame.State.StopPlaying)
            {
                // Noticed within a frame, while the journal still holds the session's last moments.
                SessionEnd.OnSessionEnded();
            }

            bool announces = state == NetGame.State.UploadSaveAndStartLoading || state == NetGame.State.DownloadSaveAndLoading;
            if (_loadAnnounced && !announces)
            {
                // The game left the loading state without this machine ever loading: the session it was in goes on.
                _loadAnnounced = false;
                FixCoordinator.OnLoadAborted();
            }

            if (!GameApi.InRoom)
            {
                return;
            }

            if (announces)
            {
                // The game has announced a load here. The machine that starts one goes on simulating
                // while it looks for the save, and the others have not been told yet, so the session
                // that is running is left alone: nothing is reset or switched before this machine is
                // inside the loading process. The host decides the fixes now, with a current view of
                // the room, so that its list reaches the clients early.
                _loadAnnounced = true;
                RefreshRoom();
                SaveTransfer.Poll(Players);
                FixRegistry.EnterRoom();
                FixCoordinator.OnLoadAnnounced(Players);
            }
            else if (state == NetGame.State.Playing)
            {
                Log.Info("Session is running, tick " + GameApi.CurrentTick + ", area " + GameApi.AreaText + ".");
                RefreshRoom();
                SessionEnd.OnPlaying(Players);
                RoleMemory.OnPlaying();
            }
        }

        /// <summary>Twice a second: room membership, announcements, comparisons, queued transfers.</summary>
        public static void Poll()
        {
            if (!_installed)
            {
                // Done on the first poll rather than at load, when the game's network statics certainly exist.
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

            // Between a broken connection and its return this machine is still in the session.
            FlushRoomExitIfNeeded();
            bool inRoom = GameApi.InRoom || Rejoin.Reconnecting;
            if (inRoom != _wasInRoom)
            {
                _wasInRoom = inRoom;
                if (inRoom)
                {
                    _lastRoomName = GameApi.RoomText;
                    FixRegistry.EnterRoom();
                    Log.Info("Joined room " + _lastRoomName + (GameApi.IsHost ? " as host." : " as client."));
                    SessionEnd.OnJoinedRoom();
                    PatchAudit.Invalidate();
                }
                else
                {
                    LeaveCurrentRoom();
                }
            }
            else if (inRoom && !Rejoin.Reconnecting)
            {
                string roomName = GameApi.RoomText;
                if (roomName != "-" && roomName != "?")
                {
                    _lastRoomName = roomName;
                }
            }

            // The journal is kept only in a co-op room: alone there is nobody to differ from.
            Recorder.SetEnabled(inRoom && Main.Settings.Trace && RecorderHooks.Installed > 0);
            Perf.Tick(inRoom);

            // Not tied to the room: a comparison may finish after the session fell apart, and the log of
            // a session's end is written a moment after it.
            CauseFinder.Pump();
            SessionEnd.Pump();
            SaveTransfer.Pump();
            if (!inRoom)
            {
                return;
            }

            Resync.Poll();
            Collector.Pump();

            // Who is in the room, what their copies of the mod can do and which mods and DLC they have is
            // settled in the lobby and while the save loads. During play it does not change (a player who
            // leaves ends the session), so it is looked at every five seconds instead of twice a second:
            // often enough for a list that arrived late, and nothing next to hours of play.
            if (GameApi.NetState == NetGame.State.Playing)
            {
                if (++_pollsWhilePlaying % RoomRefreshPolls == 0)
                {
                    PeerRegistry.PublishLocal();
                    RefreshRoom();
                    Preflight.Poll(Players);
                }
            }
            else
            {
                _pollsWhilePlaying = 0;
                PeerRegistry.PublishLocal();
                RefreshRoom();
                Preflight.Poll(Players);
                Updater.Poll(Players);
            }

            Rejoin.Poll();
            FixCoordinator.PollHost(Players);
            RoleMemory.Poll();
            SessionEnd.Poll(Players);
            RespecSyncFix.Poll();

            // Also during play: a save loaded in the middle of a session is sent without passing the lobby.
            SaveTransfer.Poll(Players);
            SharedSave.Poll(Players);
        }

        public static void Reset()
        {
            if (_installed)
            {
                ModChannel.Received -= Route;
            }

            Players.Clear();
            KnownActors.Clear();
            GoneActors.Clear();
            _installed = false;
            _wasInRoom = false;
            _lastRoomName = string.Empty;
            _loadAnnounced = false;
            _lastState = NetGame.State.PlatformNotInitialized;
        }

        private static void LeaveCurrentRoom()
        {
            Log.Info("Left the room.");
            _lastRoomName = string.Empty;

            // First of all: the journal is still whole and the session's details are still known.
            SessionEnd.OnSessionEnded();
            Players.Clear();
            KnownActors.Clear();
            GoneActors.Clear();
            FixCoordinator.Reset();
            Collector.Reset();
            Resync.Reset();
            PeerRegistry.Reset();
            Preflight.Reset();
            DesyncObserver.ResetSession();
            Updater.Reset();
            SaveTransfer.OnLeftRoom();
            SharedSave.Reset();
            RoleMemory.Reset();
            Rejoin.OnLeftRoom();
            SpaceCombatSkipFix.Forget();
            TickResend.Forget();
        }

        private static void RefreshRoom()
        {
            GameApi.GetPlayers(Players);
            PeerRegistry.Refresh(Players);

            GoneActors.Clear();
            foreach (int known in KnownActors)
            {
                bool stillHere = false;
                for (int i = 0; i < Players.Count; i++)
                {
                    if (Players[i].Actor == known)
                    {
                        stillHere = true;
                        break;
                    }
                }

                if (!stillHere)
                {
                    GoneActors.Add(known);
                }
            }

            for (int i = 0; i < GoneActors.Count; i++)
            {
                int gone = GoneActors[i];
                KnownActors.Remove(gone);
                Collector.OnPeerLeft(gone);
                SharedSave.OnPeerLeft(gone);
                Updater.OnPeerLeft(gone);
            }

            for (int i = 0; i < Players.Count; i++)
            {
                if (!Players[i].IsLocal)
                {
                    KnownActors.Add(Players[i].Actor);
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
                    : HotReload.Available ? "is loaded without restarting the game, when this machine is not in a co-op room"
                    : "needs a restart of the game (the mod manager does not allow reloading this copy)").Append('\n');

            text.Append("  the save between players: ").Append(SaveTransfer.Status).Append('\n');

            text.Append("  newer versions from other players: ")
                .Append(Main.Settings.AcceptUpdates ? "accepted if signed by the mod's author" : "not accepted (AcceptUpdates is off)")
                .Append(Main.Settings.ShareUpdates ? "; this version is offered to players with an older one" : "; this version is not offered to others").Append('\n');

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
