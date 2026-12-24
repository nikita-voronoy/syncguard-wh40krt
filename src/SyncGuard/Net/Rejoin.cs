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
    internal static partial class Rejoin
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

    }
}
