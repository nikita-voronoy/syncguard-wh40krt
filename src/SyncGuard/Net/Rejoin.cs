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
    /// <summary>
    /// A client whose connection breaks during a session is taken out of it by the game, and the
    /// host, left alone, ends the session too.
    ///
    /// With this, both machines running it:
    ///
    ///   - the host creates its rooms so that the relay keeps a dropped player's place for three
    ///     minutes (Photon's PlayerTtl) instead of removing him at once;
    ///   - a client whose connection breaks stays in the game and gets back into the room by
    ///     itself, trying every few seconds;
    ///   - the host waits for him for a short time only (fifteen seconds by default). Back within
    ///     it, both sides exchange copies of the tick messages that were lost and the game goes on
    ///     where it stopped;
    ///   - after that time the host's game goes on without him, exactly as the game does when a
    ///     player leaves. If he gets back later, while his place is still kept, the host saves and
    ///     everyone loads that state, as after a desync.
    ///
    /// Nobody is left standing: every wait has an end that needs nothing from the other machine.
    /// (Revision 1 made the host wait the whole three minutes with the game standing still. A
    /// player who had simply closed the game, or whose game had crashed, froze the other for
    /// three minutes; a client whose host had gone waited the same way, because the relay hands
    /// the room to the remaining player and it then took itself for the host.)
    ///
    /// A player who closes the game leaves the room for good first, so nobody waits for him.
    /// If the host's connection breaks, the game behaves as without the mod.
    /// </summary>
    internal static class Rejoin
    {
        private const string Feature = Features.Rejoin;

        /// <summary>How long the relay keeps a dropped player's place, in milliseconds.</summary>
        private const int KeepPlaceMilliseconds = 180000;

        /// <summary>After a return within the wait: how long the game gets to move on before the host's state is loaded instead.</summary>
        private const float ReturnCheckSeconds = 6f;

        /// <summary>A client back in the room that the host never takes back gives up after this long.</summary>
        private const float HostAnswerSeconds = 300f;

        private const int ErrorRoomGone = 32758;
        private const int ErrorPlaceGone = 32748;
        private const int ErrorInvalidAuth = 32755;
        private const int ErrorAuthTicketExpired = 32753;

        private sealed class Wait
        {
            public string Name = string.Empty;
            public float ReleaseAt;
            public int LastNotice;
        }

        private sealed class Back
        {
            public string Name = string.Empty;
            public float At;
            public int Tick;
            public int ResentCount;
        }

        // ---- host: players who dropped
        private static readonly Dictionary<int, Wait> Waiting = new Dictionary<int, Wait>();
        private static readonly Dictionary<int, string> Released = new Dictionary<int, string>();
        private static readonly Dictionary<int, Back> Returned = new Dictionary<int, Back>();

        // ---- client: its own connection
        private static readonly RejoinPlanner Planner = new RejoinPlanner();
        private static bool _reconnecting;
        private static DisconnectCause _cause;
        private static int _joinError;
        private static float _nextNotice;
        private static float _backAt = -1f;
        private static int _tickAtBack;
        private static int _resentCount;

        // ---- what was true while the connection was there. Once it has broken, or a player has dropped,
        // the room can no longer be asked: the relay names the remaining player the room's owner at once.
        private static bool _sessionHost;
        private static int _hostActor;
        private static int _initialHostActor;
        private static string _roomName = string.Empty;
        private static bool _armed;

        private static AccessTools.FieldRef<PhotonManager, LoadBalancingClient>? _client;
        private static MethodInfo? _gameLeaveHandler;
        private static bool _installed;
        private static bool _passThrough;
        private static bool _quitHooked;

        /// <summary>This machine is between a broken connection and its return: for the mod, it is still in the session.</summary>
        public static bool Reconnecting => _reconnecting;

        public static bool Offered => _installed && Main.Settings.Rejoin;

        private static float WaitSeconds => Math.Max(0, Math.Min(60, Main.Settings.RejoinWaitSeconds));

        public static void Install()
        {
            if (_installed)
            {
                return;
            }

            try
            {
                _client = AccessTools.FieldRefAccess<PhotonManager, LoadBalancingClient>("m_LoadBalancingClient");
            }
            catch (Exception e)
            {
                Log.Warn("[" + Feature + "] the game's network client is not where it was (" + e.Message + "); a broken connection ends the session as usual.");
                return;
            }

            _gameLeaveHandler = AccessTools.Method(typeof(PhotonManager), "Photon.Realtime.IInRoomCallbacks.OnPlayerLeftRoom");
            bool create = SafePatcher.Prefix(
                Feature,
                AccessTools.Method(typeof(PhotonManager), nameof(PhotonManager.CreateRoom), new[] { typeof(EnterRoomParams) }),
                AccessTools.Method(typeof(Rejoin), nameof(BeforeCreateRoom)));
            bool disconnected = SafePatcher.Prefix(
                Feature,
                AccessTools.Method(typeof(PhotonManager), "Photon.Realtime.IConnectionCallbacks.OnDisconnected"),
                AccessTools.Method(typeof(Rejoin), nameof(BeforeDisconnected)));
            bool left = SafePatcher.PrefixAndPostfix(
                Feature,
                _gameLeaveHandler,
                AccessTools.Method(typeof(Rejoin), nameof(BeforePlayerLeft)),
                AccessTools.Method(typeof(Rejoin), nameof(AfterPlayerLeft)));
            bool entered = SafePatcher.Prefix(
                Feature,
                AccessTools.Method(typeof(PhotonManager), "Photon.Realtime.IInRoomCallbacks.OnPlayerEnteredRoom"),
                AccessTools.Method(typeof(Rejoin), nameof(BeforePlayerEntered)));
            bool start = SafePatcher.Postfix(
                Feature,
                AccessTools.Method(typeof(PhotonManager), nameof(PhotonManager.GetActorNumbersAtStart)),
                AccessTools.Method(typeof(Rejoin), nameof(AfterActorNumbersAtStart)));
            bool tickGate = SafePatcher.Prefix(
                Feature,
                AccessTools.Method(typeof(RealTimeController), nameof(RealTimeController.NextTickCommandsReady)),
                AccessTools.Method(typeof(Rejoin), nameof(BeforeNextTickReady)));
            SafePatcher.Prefix(
                Feature,
                AccessTools.Method(typeof(NetGame), nameof(NetGame.StartGame), new[] { typeof(SaveInfoKey), typeof(Action) }),
                AccessTools.Method(typeof(Rejoin), nameof(BeforeStartGame)));

            // Only tells why a way back was refused; without it the attempts simply go on until time is up.
            SafePatcher.Prefix(
                Feature,
                AccessTools.Method(typeof(PhotonManager), "Photon.Realtime.IMatchmakingCallbacks.OnJoinRoomFailed"),
                AccessTools.Method(typeof(Rejoin), nameof(BeforeJoinRoomFailed)));

            _installed = create && disconnected && left && entered && start && tickGate;
            if (!_installed)
            {
                Log.Warn("[" + Feature + "] only part of the reconnect could be set up; it stays off.");
                return;
            }

            if (!_quitHooked)
            {
                _quitHooked = true;
                Application.quitting += OnQuitting;
            }
        }

        public static void Reset()
        {
            if (_quitHooked)
            {
                _quitHooked = false;
                Application.quitting -= OnQuitting;
            }

            _installed = false;
            _reconnecting = false;
            OnLeftRoom();
        }

        /// <summary>The session is over on this machine: nobody is waited for any more.</summary>
        public static void OnLeftRoom()
        {
            Waiting.Clear();
            Released.Clear();
            Returned.Clear();
            _armed = false;
            _sessionHost = false;
            _hostActor = 0;
            _initialHostActor = 0;
            _backAt = -1f;
        }

        /// <summary>Twice a second.</summary>
        public static void Poll()
        {
            float now = Time.realtimeSinceStartup;
            NetGame.State state = GameApi.NetState;
            if (_reconnecting)
            {
                PollReconnect(now, state);
                return;
            }

            KeepPlacesOnlyWhilePlaying(state);
            if (GameApi.InRoom && state == NetGame.State.Playing)
            {
                int currentMaster = GameApi.HostActor;
                if (_initialHostActor == 0 && currentMaster > 0)
                {
                    _initialHostActor = currentMaster;
                    _sessionHost = GameApi.IsHost;
                }

                if (!_sessionHost && _initialHostActor > 0 && currentMaster > 0 && currentMaster != _initialHostActor)
                {
                    // In a 3+ player room, the original host dropped and Photon handed MasterClientId to a client.
                    Log.Warn("[" + Feature + "] the session's host (#" + _initialHostActor + ") is gone; ending the co-op session.");
                    Tell("The host has left. The session is over.", "Хост покинул игру. Сессия окончена.");
                    _initialHostActor = 0;
                    _armed = false;
                    PhotonManager.Instance.StopPlaying("StopPlayingIfLastPlayer");
                    return;
                }

                _hostActor = _initialHostActor > 0 ? _initialHostActor : currentMaster;
                _roomName = Client()?.CurrentRoom?.Name ?? _roomName;
                _armed = Offered && !_sessionHost && _hostActor > 0 && PeerRegistry.Has(_hostActor, Feature);
            }
            else
            {
                _armed = false;
                if (state != NetGame.State.Playing)
                {
                    _initialHostActor = 0;
                }
            }

            PollWaiting(now, state);
            PollReturned(now, state);
            PollBack(now, state);
        }

        // =====================================================================================
        // Every machine: closing the game
        // =====================================================================================

        // The game only drops the connection when it closes. In a room that keeps places, that looks like a
        // broken connection, and the others would wait for someone who is not coming back.
        private static void OnQuitting()
        {
            try
            {
                LoadBalancingClient? client = Client();
                if (client == null || !client.InRoom)
                {
                    return;
                }

                client.OpLeaveRoom(becomeInactive: false);
                for (int i = 0; i < 4 && client.LoadBalancingPeer.SendOutgoingCommands(); i++)
                {
                }
            }
            catch (Exception)
            {
                // The game is closing; the others then wait the short time and go on.
            }
        }

        // =====================================================================================
        // Host: rooms that keep a dropped player's place
        // =====================================================================================

        private static void BeforeCreateRoom(EnterRoomParams roomParams)
        {
            if (!Offered || roomParams?.RoomOptions == null)
            {
                return;
            }

            roomParams.RoomOptions.PlayerTtl = KeepPlaceMilliseconds;
        }

        // In the lobby and during a load a kept place only does harm: the player who dropped still stands in
        // the list, cannot join again under his own name, and a load would wait for him. The room is created
        // keeping places (that is known to work); as its owner this machine asks the relay to stop keeping them
        // whenever no session is being played. If the relay does not follow, places are simply kept throughout.
        private static void KeepPlacesOnlyWhilePlaying(NetGame.State state)
        {
            try
            {
                if (!Offered || !GameApi.InRoom || !GameApi.IsHost)
                {
                    return;
                }

                Room? room = Client()?.CurrentRoom;
                int want = state == NetGame.State.Playing ? KeepPlaceMilliseconds : 0;
                if (room != null && room.PlayerTtl != want)
                {
                    room.PlayerTtl = want;
                    Log.Debug("[" + Feature + "] asked the relay to keep a dropped player's place for " + (want / 1000) + " s.");
                }
            }
            catch (Exception e)
            {
                Log.Debug("[" + Feature + "] could not change how long places are kept: " + e.Message);
            }
        }

        // Returns false to keep the player for the game while the host waits for him.
        private static bool BeforePlayerLeft(Player otherPlayer, out bool __state)
        {
            __state = false;
            if (_passThrough || otherPlayer == null)
            {
                return true;
            }

            try
            {
                int actor = otherPlayer.ActorNumber;
                if (!otherPlayer.IsInactive)
                {
                    // Gone for good: left on purpose, or the relay has stopped keeping the place.
                    Waiting.Remove(actor);
                    Released.Remove(actor);
                    Returned.Remove(actor);
                    return true;
                }

                Returned.Remove(actor);
                string name = string.IsNullOrEmpty(otherPlayer.NickName) ? "#" + actor : otherPlayer.NickName;
                bool hostHere = Offered && _sessionHost && GameApi.NetState == NetGame.State.Playing;
                if (hostHere && PeerRegistry.Has(actor, Feature) && !Released.ContainsKey(actor))
                {
                    float wait = OtherActivePlayers(actor) == 0 ? WaitSeconds : 0f;
                    if (wait > 0)
                    {
                        Waiting[actor] = new Wait { Name = name, ReleaseAt = Time.realtimeSinceStartup + wait, LastNotice = (int)wait };
                        Log.Warn("[" + Feature + "] " + name + " lost the connection; the game waits " + (int)wait
                            + " s for the return, then goes on without them (the place stays kept for " + (KeepPlaceMilliseconds / 1000) + " s).");
                        Tell(name + " lost the connection. Waiting " + (int)wait + " s…", name + " потерял связь. Ждём " + (int)wait + " с…");
                        return false;
                    }

                    // With more players the game goes on at once; a return later is met with the host's state.
                    Released[actor] = name;
                    Log.Warn("[" + Feature + "] " + name + " lost the connection; the game goes on without them. If their game reconnects, everyone loads the host's state.");
                    Tell(name + " lost the connection. The game goes on; they can still reconnect.", name + " потерял связь. Игра продолжается; он ещё может переподключиться.");
                    return true;
                }

                // A dropped player nobody will wait for (this machine is not the host, or the player has no way
                // back): the game handles the leave, and afterwards the session must not go on alone with a place
                // held for someone who will not come.
                __state = !hostHere || !Released.ContainsKey(actor);
                return true;
            }
            catch (Exception)
            {
                return true;
            }
        }

        private static void AfterPlayerLeft(Player otherPlayer, bool __state)
        {
            // While Photon holds an inactive player's slot (PlayerTtl > 0), PhotonManager.AllPlayers still
            // includes them, whereas PhotonManager.OnPlayerLeftRoom just wiped their DLC and mod entries.
            // Without restoring them right away, DlcNetManager.AllPlayersHaveDlc thinks that player owns zero
            // DLCs and disables all DLC content on the next save load or resync.
            if (otherPlayer != null && otherPlayer.IsInactive)
            {
                RestoreListsOf(otherPlayer);
            }

            if (!__state)
            {
                return;
            }

            try
            {
                if (!_sessionHost && _initialHostActor > 0 && otherPlayer != null && otherPlayer.ActorNumber == _initialHostActor
                    && GameApi.NetState == NetGame.State.Playing)
                {
                    Log.Warn("[" + Feature + "] the session's host left or lost connection; ending the session.");
                    Tell("The host has left. The session is over.", "Хост покинул игру. Сессия окончена.");
                    _initialHostActor = 0;
                    PhotonManager.Instance.StopPlaying("StopPlayingIfLastPlayer");
                    return;
                }

                if (OtherConnectedPlayers() == 0 && GameApi.NetState == NetGame.State.Playing)
                {
                    // What the game does itself when the last other player leaves, message included.
                    Log.Info("[" + Feature + "] the last other player dropped and nobody waits for them: the session ends, the game goes on alone.");
                    PhotonManager.Instance.StopPlaying("StopPlayingIfLastPlayer");
                    Kingmaker.PubSubSystem.Core.EventBus.RaiseEvent((Kingmaker.PubSubSystem.INetLobbyPlayersHandler h) =>
                    {
                        h.HandleLastPlayerLeftLobby();
                    });
                }
            }
            catch (Exception e)
            {
                Log.Error("[" + Feature + "] could not end the session after the last player dropped", e);
            }
        }

        // Returns false for a player back within the wait: for the game he never left.
        private static bool BeforePlayerEntered(Player newPlayer)
        {
            try
            {
                if (newPlayer == null)
                {
                    return true;
                }

                int actor = newPlayer.ActorNumber;
                float now = Time.realtimeSinceStartup;
                if (Waiting.TryGetValue(actor, out Wait? wait))
                {
                    Waiting.Remove(actor);
                    if (GameApi.NetState == NetGame.State.Playing)
                    {
                        Returned[actor] = new Back { Name = wait.Name, At = now, Tick = GameApi.CurrentTick };
                        TickResend.Accept(actor, ReturnCheckSeconds + 2f);
                        int sent = TickResend.SendCopies(actor);
                        Log.Info("[" + Feature + "] " + wait.Name + " is back; sent the last " + sent + " tick message(s) again so that the game can go on where it stopped.");
                        Tell(wait.Name + " is back.", wait.Name + " вернулся.");
                        return false;
                    }

                    // A load began while he was away: he is brought back in with the host's state.
                    Released[actor] = wait.Name;
                    RunGameLeave(actor);
                }

                if (Released.TryGetValue(actor, out string? name))
                {
                    Released.Remove(actor);
                    RestoreListsOf(newPlayer);
                    if (GameApi.OnlyOneSave)
                    {
                        Log.Warn("[" + Feature + "] " + name + " is back, but single-save (Ironman) difficulty prevents creating a co-op resync save; reload from the lobby to bring them back in.");
                        Tell(
                            name + " is back, but Ironman mode prevents automatic state reload. Return to the lobby to load together.",
                            name + " вернулся, но режим одного сохранения не позволяет автоматически перезагрузить состояние. Перезайдите через лобби.");
                    }
                    else
                    {
                        Log.Info("[" + Feature + "] " + name + " is back after the game went on without them; loading the host's state for everyone.");
                        Tell(name + " is back. Loading the host's state for everyone…", name + " вернулся. Загружаю состояние хоста для всех…");
                        Resync.RequestAfterRejoin();
                    }

                    return true;
                }

                if (Offered && GameApi.NetState == NetGame.State.Playing && PeerRegistry.Has(actor, Feature) && IsActivePlayer(actor))
                {
                    // The client dropped and rejoined faster than Photon's server timeout (~10 s), so
                    // OnPlayerLeftRoom never ran here. Skipping the lobby-join callback avoids UI errors
                    // and resends the missed lockstep ticks immediately.
                    string fastName = string.IsNullOrEmpty(newPlayer.NickName) ? "#" + actor : newPlayer.NickName;
                    if (_sessionHost)
                    {
                        Returned[actor] = new Back { Name = fastName, At = now, Tick = GameApi.CurrentTick };
                    }

                    TickResend.Accept(actor, ReturnCheckSeconds + 2f);
                    int sent = TickResend.SendCopies(actor);
                    Log.Info("[" + Feature + "] " + fastName + " reconnected before the server reported a drop; sent the last "
                        + sent + " tick message(s) again so that the game can go on where it stopped.");
                    if (_sessionHost)
                    {
                        Tell(fastName + " reconnected.", fastName + " переподключился.");
                    }

                    return false;
                }

                return true;
            }
            catch (Exception)
            {
                return true;
            }
        }

        // A load started by the host takes everyone in the room. A player whose place is only being kept
        // cannot answer, and the load would wait for him until the relay gives his place up.
        private static void AfterActorNumbersAtStart(ref PhotonActorNumber[] __result)
        {
            try
            {
                Room? room = Client()?.CurrentRoom;
                if (__result == null || room == null)
                {
                    return;
                }

                var kept = new List<PhotonActorNumber>(__result.Length);
                foreach (PhotonActorNumber number in __result)
                {
                    Player? player = number.IsValid ? room.GetPlayer(number.ActorNumber) : null;
                    if (player != null && player.IsInactive)
                    {
                        continue;
                    }

                    kept.Add(number);
                }

                if (kept.Count != __result.Length)
                {
                    Log.Info("[" + Feature + "] a load begins without " + (__result.Length - kept.Count) + " player(s) whose place is only being kept.");
                    __result = kept.ToArray();
                }
            }
            catch (Exception)
            {
                // The list stays as the game made it.
            }
        }

        // If the host tries to start or load a game while the ONLY other players in the room are inactive
        // ghosts (PlayerTtl), AfterActorNumbersAtStart removes every remote target and StreamsController
        // faults with DataTransportAllTargetsLeftException, kicking the host out instead of loading.
        private static bool BeforeStartGame(SaveInfoKey saveInfoKey, Action callback, ref bool __result)
        {
            try
            {
                if (!GameApi.InRoom || !GameApi.IsHost || GameApi.OthersConnected)
                {
                    return true;
                }

                if (saveInfoKey.IsEmpty)
                {
                    Log.Warn("[" + Feature + "] declined StartGameWithoutSave: no other player is currently connected (only held slots remain).");
                    __result = false;
                    return false;
                }

                if (Kingmaker.Game.HasInstance && Kingmaker.Game.Instance.SaveManager.TryFind(saveInfoKey, out SaveInfo saveInfo) && saveInfo != null)
                {
                    Log.Info("[" + Feature + "] host is loading '" + saveInfo.Name + "' while no other player is connected: leaving the empty co-op room and loading locally.");
                    Waiting.Clear();
                    Released.Clear();
                    Returned.Clear();
                    PhotonManager.Instance.StopPlaying("StopPlayingIfLastPlayer");
                    Kingmaker.Game.Instance.LoadGameLocal(saveInfo, callback);
                    __result = true;
                    return false;
                }
            }
            catch (Exception e)
            {
                Log.Debug("[" + Feature + "] BeforeStartGame check failed: " + e.Message);
            }

            return true;
        }

        // While reconnecting, PhotonManager.Initialized / InRoom become false, which makes the game's
        // PlayersReadyMask fall back to NetPlayerGroup.Offline (bit 0). Because every NetPlayer mask also
        // sets bit 0, NextTickCommandsReady would return true on every frame and let the disconnected
        // client simulate solo at 20 Hz, overflowing CommandQueue and desyncing from the paused host.
        private static bool BeforeNextTickReady(ref bool __result)
        {
            if (_reconnecting)
            {
                __result = false;
                return false;
            }

            return true;
        }

        private static void PollWaiting(float now, NetGame.State state)
        {
            if (Waiting.Count == 0)
            {
                return;
            }

            foreach (int actor in new List<int>(Waiting.Keys))
            {
                Wait wait = Waiting[actor];
                if (state != NetGame.State.Playing)
                {
                    Release(actor, "a load began");
                    continue;
                }

                int left = (int)Math.Ceiling(wait.ReleaseAt - now);
                if (left <= 0)
                {
                    Release(actor, "the wait is over");
                }
                else if (left <= wait.LastNotice - 5)
                {
                    wait.LastNotice = left;
                    Tell(wait.Name + " lost the connection. Waiting " + left + " s more…", wait.Name + " потерял связь. Ждём ещё " + left + " с…");
                }
            }
        }

        private static void PollReturned(float now, NetGame.State state)
        {
            if (Returned.Count == 0)
            {
                return;
            }

            foreach (int actor in new List<int>(Returned.Keys))
            {
                Back back = Returned[actor];
                if (state != NetGame.State.Playing || Recorder.Loading)
                {
                    Returned.Remove(actor);
                    continue;
                }

                float elapsed = now - back.At;
                if ((back.ResentCount == 0 && elapsed >= 1.5f) || (back.ResentCount == 1 && elapsed >= 3.5f))
                {
                    back.ResentCount++;
                    TickResend.SendCopies(actor);
                }

                if (elapsed < ReturnCheckSeconds)
                {
                    continue;
                }

                Returned.Remove(actor);
                int tick = GameApi.CurrentTick;
                if (tick != back.Tick)
                {
                    Log.Info("[" + Feature + "] the game goes on after the return of " + back.Name + ": tick " + back.Tick + " -> " + tick + ", nothing reloaded.");
                    continue;
                }

                // The game must run again before it can save, so the player is let go first.
                RunGameLeave(actor);
                RestoreListsOf(Client()?.CurrentRoom?.GetPlayer(actor));
                if (GameApi.OnlyOneSave)
                {
                    Log.Warn("[" + Feature + "] the game did not move on after the return of " + back.Name + " (tick " + tick + "), and single-save difficulty prevents creating a co-op resync save.");
                    Tell(
                        "Could not resume where the game stopped, and Ironman mode prevents automatic reload. Return to the lobby to load together.",
                        "Продолжить с места обрыва не удалось, а режим одного сохранения не позволяет перезагрузить состояние автоматически. Перезайдите через лобби.");
                }
                else
                {
                    Log.Warn("[" + Feature + "] the game did not move on after the return of " + back.Name + " (tick " + tick + "); going on without them and loading the host's state for everyone.");
                    Tell("Could not go on where the game stopped. Loading the host's state for everyone…", "Продолжить с места обрыва не удалось. Загружаю состояние хоста для всех…");
                    Resync.RequestAfterRejoin();
                }
            }
        }

        private static void Release(int actor, string why)
        {
            if (!Waiting.TryGetValue(actor, out Wait? wait))
            {
                return;
            }

            Waiting.Remove(actor);
            Released[actor] = wait.Name;
            Log.Warn("[" + Feature + "] " + wait.Name + " is not back (" + why + "): the game goes on without them. If their game reconnects while the place is kept, everyone loads the host's state.");
            Tell(
                wait.Name + " is not back. The game goes on; if they reconnect, the host's state is loaded.",
                wait.Name + " не вернулся. Игра продолжается; если он переподключится, загрузится состояние хоста.");
            RunGameLeave(actor);
        }

        // What the game does when a player leaves: he is no longer waited for, and his characters go to those who stay.
        private static void RunGameLeave(int actor)
        {
            try
            {
                Player? player = Client()?.CurrentRoom?.GetPlayer(actor);
                if (player == null || _gameLeaveHandler == null)
                {
                    return;
                }

                _passThrough = true;
                _gameLeaveHandler.Invoke(PhotonManager.Instance, new object[] { player });
            }
            catch (Exception e)
            {
                Log.Error("[" + Feature + "] the game's handling of a player leaving failed", e.InnerException ?? e);
            }
            finally
            {
                _passThrough = false;
            }
        }

        // When a player leaves, the game forgets which DLC and mods he has; it learns them only when he sets
        // them, which a returning player does not do again. Without them the next load would count him as
        // having no DLC at all and start without the content everyone owns.
        private static void RestoreListsOf(Player? player)
        {
            if (player == null)
            {
                return;
            }

            try
            {
                PhotonManager.DLC.OnPlayerUpdate(player);
                PhotonManager.Mods.OnPlayerUpdate(player);
            }
            catch (Exception e)
            {
                Log.Error("[" + Feature + "] could not restore the returned player's DLC and mod lists", e);
            }
        }

        // =====================================================================================
        // Client: its own connection
        // =====================================================================================

        // Returns false to keep the session: the mod gets back into the room instead.
        private static bool BeforeDisconnected(DisconnectCause cause)
        {
            if (_passThrough)
            {
                return true;
            }

            if (_reconnecting)
            {
                // An attempt that failed. The session is still being kept.
                return false;
            }

            try
            {
                bool authFailure = cause == DisconnectCause.CustomAuthenticationFailed
                    || cause == DisconnectCause.AuthenticationTicketExpired
                    || cause == DisconnectCause.InvalidAuthentication;
                bool unexpected = cause != DisconnectCause.DisconnectByClientLogic && cause != DisconnectCause.None && !authFailure;
                if (!unexpected || !_armed || GameApi.NetState != NetGame.State.Playing)
                {
                    return true;
                }

                float now = Time.realtimeSinceStartup;
                _armed = false;
                _cause = cause;
                _reconnecting = true;
                _joinError = 0;
                _backAt = -1f;
                _nextNotice = now + 10f;
                Planner.Begin(now, KeepPlaceMilliseconds / 1000f - 10f);

                // The host's copies may arrive before this machine has noticed that it is back.
                AcceptFromActivePeers(KeepPlaceMilliseconds / 1000f);
                Log.Warn("[" + Feature + "] the connection broke (" + cause + ") at tick " + GameApi.CurrentTick + ". The session is kept; getting back into the room.");
                Tell("Connection lost. Reconnecting…", "Связь потеряна. Переподключение…");
                return false;
            }
            catch (Exception)
            {
                return true;
            }
        }

        private static void BeforeJoinRoomFailed(short returnCode)
        {
            if (_reconnecting)
            {
                _joinError = returnCode;
                Log.Info("[" + Feature + "] the room did not take this machine back yet (code " + returnCode + ").");
            }
        }

        private static void PollReconnect(float now, NetGame.State state)
        {
            LoadBalancingClient? client = Client();
            if (state != NetGame.State.Playing)
            {
                // The player left for the menu, or the game ended the session for a reason of its own.
                _reconnecting = false;
                if (client != null && Link(client) != LinkState.Disconnected)
                {
                    try
                    {
                        _passThrough = true;
                        client.Disconnect();
                    }
                    catch (Exception)
                    {
                    }
                    finally
                    {
                        _passThrough = false;
                    }
                }

                Log.Info("[" + Feature + "] the session was left while reconnecting; no more attempts.");
                return;
            }

            if (client == null)
            {
                return;
            }

            bool authGone = _joinError == ErrorInvalidAuth || _joinError == ErrorAuthTicketExpired;
            bool placeGone = _joinError == ErrorRoomGone || _joinError == ErrorPlaceGone || authGone;
            RejoinStep step = Planner.Next(now, Link(client), placeGone);
            try
            {
                switch (step)
                {
                    case RejoinStep.Done:
                        OnBackInRoom(now, client);
                        return;
                    case RejoinStep.GiveUp:
                        _reconnecting = false;
                        Log.Warn("[" + Feature + "] could not get back into the room (" + (placeGone ? "the place there is gone, code " + _joinError : "time is up")
                            + ", " + Planner.Tries + " attempt(s)); the session ends as the game ends it.");
                        EndAsTheGameWould();
                        return;
                    case RejoinStep.ReconnectAndRejoin:
                        Tried(now, step, client.ReconnectAndRejoin());
                        break;
                    case RejoinStep.ReconnectToMaster:
                        Tried(now, step, client.ReconnectToMaster());
                        break;
                    case RejoinStep.RejoinFromMaster:
                        _joinError = 0;
                        Tried(now, step, client.OpRejoinRoom(_roomName));
                        break;
                    case RejoinStep.Drop:
                        Log.Info("[" + Feature + "] the network client hangs in between (" + client.State + "); starting over.");
                        client.Disconnect();
                        break;
                }
            }
            catch (Exception e)
            {
                Planner.Tried(now, step, false);
                Log.Warn("[" + Feature + "] attempt " + Planner.Tries + " failed: " + e.Message);
            }

            if (now >= _nextNotice)
            {
                _nextNotice = now + 10f;
                int left = (int)Planner.SecondsLeft(now);
                Tell(
                    "Reconnecting… " + left + " s left. The menu (Esc) still works.",
                    "Переподключение… осталось " + left + " с. Меню (Esc) работает.");
            }
        }

        private static void Tried(float now, RejoinStep step, bool accepted)
        {
            Planner.Tried(now, step, accepted);
            Log.Info("[" + Feature + "] attempt " + Planner.Tries + ": " + step + (accepted ? " sent." : " could not be sent."));
        }

        private static LinkState Link(LoadBalancingClient client)
        {
            if (client.InRoom)
            {
                return LinkState.InRoom;
            }

            switch (client.State)
            {
                case ClientState.Disconnected:
                case ClientState.PeerCreated:
                    return LinkState.Disconnected;
                case ClientState.ConnectedToMasterServer:
                case ClientState.JoinedLobby:
                    return LinkState.OnMaster;
                default:
                    return LinkState.Busy;
            }
        }

        private static void OnBackInRoom(float now, LoadBalancingClient client)
        {
            _reconnecting = false;
            if (client.CurrentRoom.MasterClientId != _hostActor)
            {
                // The host went while this machine was away; there is no session to come back to.
                Log.Warn("[" + Feature + "] back in the room after " + Planner.Tries + " attempt(s), but the host is no longer there; the session ends.");
                Tell("The host has left. The session is over.", "Хост покинул игру. Сессия окончена.");
                PhotonManager.Instance.StopPlaying("StopPlayingIfLastPlayer");
                return;
            }

            _backAt = now;
            _tickAtBack = GameApi.CurrentTick;
            _resentCount = 0;
            _nextNotice = now + 8f;
            AcceptFromActivePeers(ReturnCheckSeconds + 2f);
            int sent = SendCopiesToActivePeers();
            Log.Info("[" + Feature + "] back in the room after " + Planner.Tries + " attempt(s), tick " + _tickAtBack + "; sent the last " + sent + " tick message(s) again.");
            Tell("Connection restored.", "Связь восстановлена.");
        }

        // After the return: the game either moves on, or the host loads its state for everyone.
        private static void PollBack(float now, NetGame.State state)
        {
            if (_backAt < 0)
            {
                return;
            }

            if (state != NetGame.State.Playing || Recorder.Loading)
            {
                _backAt = -1f;
                return;
            }

            float elapsed = now - _backAt;
            if ((_resentCount == 0 && elapsed >= 1.5f) || (_resentCount == 1 && elapsed >= 3.5f))
            {
                _resentCount++;
                SendCopiesToActivePeers();
            }

            int tick = GameApi.CurrentTick;
            if (tick != _tickAtBack)
            {
                Log.Info("[" + Feature + "] the game goes on after the return: tick " + _tickAtBack + " -> " + tick + ".");
                _backAt = -1f;
                return;
            }

            if (now - _backAt >= HostAnswerSeconds)
            {
                _backAt = -1f;
                Log.Warn("[" + Feature + "] the host did not take this machine back within " + (int)HostAnswerSeconds + " s; the session ends.");
                Tell("The host did not answer. The session is over.", "Хост не ответил. Сессия окончена.");
                PhotonManager.Instance.StopPlaying("OnDisconnected");
                return;
            }

            if (now >= _nextNotice)
            {
                _nextNotice = now + 15f;
                Tell(
                    "Connected. Waiting for the host to load its state for everyone (it has to be able to save)…",
                    "Связь есть. Жду, пока хост загрузит своё состояние для всех (ему нужно дождаться момента, когда игра может сохраниться)…");
            }
        }

        private static void EndAsTheGameWould()
        {
            try
            {
                UINetUtility.HandlePhotonDisconnectedError(_cause, allowReconnect: false);
            }
            catch (Exception)
            {
                // The message is a courtesy; ending the session is what matters.
            }

            try
            {
                _passThrough = true;
                PhotonManager.Instance.StopPlaying("OnDisconnected");
            }
            catch (Exception e)
            {
                Log.Error("[" + Feature + "] could not end the session", e);
            }
            finally
            {
                _passThrough = false;
            }
        }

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
