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

    }
}
