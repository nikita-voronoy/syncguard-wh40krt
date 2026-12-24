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

    }
}
