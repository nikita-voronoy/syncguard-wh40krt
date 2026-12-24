using System;
using System.Collections.Generic;

namespace SyncGuard.Logic
{
    /// <summary>
    /// The last tick messages this machine sent, kept so that they can be sent again after a broken
    /// connection came back: what was under way when it broke never arrived.
    /// </summary>
    public sealed class TickCopyLog
    {
        private readonly int[] _ticks;
        private readonly byte[]?[] _packets;
        private int _next;

        public TickCopyLog(int capacity)
        {
            _ticks = new int[capacity];
            _packets = new byte[]?[capacity];
        }

        public void Keep(int tick, byte[] packet)
        {
            _ticks[_next] = tick;
            _packets[_next] = packet;
            _next = (_next + 1) % _ticks.Length;
        }

        /// <summary>The kept messages for ticks from <paramref name="fromTick"/> on, oldest tick first, one per tick (the latest kept).</summary>
        public List<KeyValuePair<int, byte[]>> From(int fromTick)
        {
            var result = new List<KeyValuePair<int, byte[]>>();

            // Walked from the oldest slot to the newest, so that a later message for the same tick replaces an earlier one.
            for (int i = 0; i < _ticks.Length; i++)
            {
                int slot = (_next + i) % _ticks.Length;
                byte[]? packet = _packets[slot];
                if (packet == null || _ticks[slot] < fromTick)
                {
                    continue;
                }

                int at = result.FindIndex(pair => pair.Key == _ticks[slot]);
                if (at >= 0)
                {
                    result[at] = new KeyValuePair<int, byte[]>(_ticks[slot], packet);
                }
                else
                {
                    result.Add(new KeyValuePair<int, byte[]>(_ticks[slot], packet));
                }
            }

            result.Sort((a, b) => a.Key.CompareTo(b.Key));
            return result;
        }

        public void Clear()
        {
            Array.Clear(_packets, 0, _packets.Length);
            _next = 0;
        }
    }

    /// <summary>
    /// The tick of the last message each player's game delivered here in the ordinary way.
    ///
    /// It is only ever asked about a copy that arrived over the mod's own channel right after a
    /// reconnect; the game's own messages are never held against it. (Revision 0.6.18 kept a set
    /// of every tick seen and dropped the game's own messages that matched it. Tick numbers come
    /// from the game clock in the save, so a load of an older save plays the same numbers again:
    /// the set then swallowed real messages and both games stood still for good.)
    /// </summary>
    public sealed class TickWatermarks
    {
        private readonly Dictionary<int, int> _last = new Dictionary<int, int>();

        /// <summary>A message for <paramref name="tick"/> from <paramref name="player"/> reached the game.</summary>
        public void Note(int player, int tick)
        {
            _last[player] = tick;
        }

        /// <summary>Whether a copy for this tick is something the game does not have yet.</summary>
        public bool IsNew(int player, int tick)
        {
            return !_last.TryGetValue(player, out int last) || tick > last;
        }

        public void Clear()
        {
            _last.Clear();
        }
    }

    /// <summary>What the network client is doing, as far as getting back into the room is concerned.</summary>
    public enum LinkState
    {
        /// <summary>No connection, and none being made.</summary>
        Disconnected,

        /// <summary>Connected to the lobby server, not in a room.</summary>
        OnMaster,

        /// <summary>In the room.</summary>
        InRoom,

        /// <summary>Connecting, authenticating, joining or disconnecting.</summary>
        Busy,
    }

    public enum RejoinStep
    {
        Wait,

        /// <summary>Connect to the room's server and take the place back in one go.</summary>
        ReconnectAndRejoin,

        /// <summary>Connect to the lobby server (the direct way was not possible).</summary>
        ReconnectToMaster,

        /// <summary>From the lobby server: ask for the place in the room.</summary>
        RejoinFromMaster,

        /// <summary>The client has been in between for too long: drop the connection and start over.</summary>
        Drop,

        Done,

        GiveUp,
    }

    /// <summary>
    /// Decides the next step of getting back into the room.
    ///
    /// Revision 0.6.18 only ever acted while the client was disconnected. A first attempt that the
    /// room's server refuses (it often still counts the old connection as alive for a few seconds)
    /// leaves the client connected to the lobby server, and from there nothing was tried again.
    /// </summary>
    public sealed class RejoinPlanner
    {
        public const float RetrySeconds = 3f;
        public const float BusyLimitSeconds = 12f;

        private float _giveUpAt;
        private float _nextTry;
        private float _busySince = -1f;
        private bool _directFailed;

        public int Tries { get; private set; }

        public void Begin(float now, float giveUpAfterSeconds)
        {
            _giveUpAt = now + giveUpAfterSeconds;
            _nextTry = now + 1f;
            _busySince = -1f;
            _directFailed = false;
            Tries = 0;
        }

        public float SecondsLeft(float now)
        {
            return Math.Max(0f, _giveUpAt - now);
        }

        /// <param name="placeGone">The room's server said the room or this player's place in it no longer exists.</param>
        public RejoinStep Next(float now, LinkState link, bool placeGone)
        {
            if (link == LinkState.InRoom)
            {
                return RejoinStep.Done;
            }

            if (placeGone || now >= _giveUpAt)
            {
                return RejoinStep.GiveUp;
            }

            if (link == LinkState.Busy)
            {
                if (_busySince < 0)
                {
                    _busySince = now;
                }

                if (now - _busySince >= BusyLimitSeconds)
                {
                    _busySince = -1f;
                    _nextTry = now + 1f;
                    return RejoinStep.Drop;
                }

                return RejoinStep.Wait;
            }

            _busySince = -1f;
            if (now < _nextTry)
            {
                return RejoinStep.Wait;
            }

            if (link == LinkState.OnMaster)
            {
                return RejoinStep.RejoinFromMaster;
            }

            return _directFailed ? RejoinStep.ReconnectToMaster : RejoinStep.ReconnectAndRejoin;
        }

        /// <summary>The step just returned was carried out; <paramref name="accepted"/> says whether the client took the request.</summary>
        public void Tried(float now, RejoinStep step, bool accepted)
        {
            Tries++;
            _nextTry = now + RetrySeconds;
            if (step == RejoinStep.ReconnectAndRejoin)
            {
                // Not accepted: the client no longer knows the room's server. The lobby server is the way round.
                _directFailed = !accepted;
            }
            else if (step == RejoinStep.ReconnectToMaster && !accepted)
            {
                _directFailed = false;
            }
        }
    }
}
