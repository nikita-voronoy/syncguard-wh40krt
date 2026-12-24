using System;
using System.Collections.Generic;
using HarmonyLib;
using Kingmaker;
using Kingmaker.GameCommands;
using Kingmaker.Networking;
using SyncGuard.Core;
using SyncGuard.Logic;
using UnityEngine;

namespace SyncGuard.Net
{
    /// <summary>
    /// The game runs in lockstep: every machine sends, once per network tick, the commands its player
    /// gave for that tick (message 7), and nobody simulates a tick before everyone's message for it has
    /// arrived. Messages that were under way when a connection broke are gone, and after a reconnect
    /// both sides would wait for each other for ever.
    ///
    /// So each machine keeps a copy of the last tick messages it sent. After a reconnect the copies go to
    /// the other side over the mod's own channel, and the receiver hands the game those it does not have
    /// yet. The game's own messages are never touched: this only watches them go by.
    ///
    /// (Revision 0.6.18 sent the copies as the game's own messages and dropped every message for a tick
    /// "already seen". Tick numbers come from the game clock stored in the save, so after a load of an
    /// older save the same numbers come round again; seen live, both games stopped for good four minutes
    /// after such a load, at exactly the tick the session before it had ended on.)
    /// </summary>
    internal static class TickResend
    {
        private const string Feature = Features.Rejoin;
        private const int Kept = 32;
        private const int TickMessage = 7;

        /// <summary>
        /// How far back to resend tick copies after a reconnect. Must cover both sides' command queue lead
        /// (CommandQueue.MaxDelay = 8 ticks on the sender plus up to 8 ticks on the receiver).
        /// </summary>
        private const int TicksBack = 16;

        private static readonly TickCopyLog Sent = new TickCopyLog(Kept);
        private static readonly TickWatermarks Got = new TickWatermarks();
        private static readonly Dictionary<int, float> AcceptUntil = new Dictionary<int, float>();
        private static int _sendingTick = -1;
        private static bool _installed;

        public static bool Installed => _installed;

        public static void Install()
        {
            if (_installed)
            {
                return;
            }

            bool send = SafePatcher.PrefixAndFinalizer(
                Feature,
                AccessTools.Method(typeof(CommandNetManager), nameof(CommandNetManager.SendAllCommands)),
                AccessTools.Method(typeof(TickResend), nameof(BeforeSendAll)),
                AccessTools.Method(typeof(TickResend), nameof(AfterSendAll)));
            bool copy = SafePatcher.Prefix(
                Feature,
                AccessTools.Method(typeof(PhotonManager), nameof(PhotonManager.SendMessageToOthers), new[] { typeof(byte), typeof(byte[]), typeof(int), typeof(int) }),
                AccessTools.Method(typeof(TickResend), nameof(BeforeSendMessage)));
            bool seen = SafePatcher.Prefix(
                Feature,
                AccessTools.Method(typeof(GameCommandQueue), nameof(GameCommandQueue.PushCommandsForPlayer)),
                AccessTools.Method(typeof(TickResend), nameof(BeforePush)));
            _installed = send && copy && seen;
            if (_installed)
            {
                ModChannel.Received -= OnMessage;
                ModChannel.Received += OnMessage;
            }
        }

        public static void Reset()
        {
            ModChannel.Received -= OnMessage;
            _installed = false;
            Forget();
        }

        /// <summary>A load restarts the tick sequence; what was sent and received before it says nothing about what comes.</summary>
        public static void Forget()
        {
            Sent.Clear();
            Got.Clear();
            AcceptUntil.Clear();
        }

        /// <summary>Copies from this player are taken for the next seconds: he, or this machine, has just come back.</summary>
        public static void Accept(int actor, float seconds)
        {
            AcceptUntil[actor] = Time.realtimeSinceStartup + seconds;
        }

        /// <summary>Sends this machine's last tick messages to one player again, as copies.</summary>
        public static int SendCopies(int actor)
        {
            if (!_installed || actor <= 0)
            {
                return 0;
            }

            try
            {
                int sent = 0;
                foreach (KeyValuePair<int, byte[]> kept in Sent.From(GameApi.CurrentTick - TicksBack))
                {
                    var payload = new byte[4 + kept.Value.Length];
                    Wire.WriteInt32(payload, 0, kept.Key);
                    Buffer.BlockCopy(kept.Value, 0, payload, 4, kept.Value.Length);
                    sent += ModChannel.Send(actor, Wire.Frame(WireMessage.TickCopy, payload)) ? 1 : 0;
                }

                PhotonManager.Instance.Send();
                return sent;
            }
            catch (Exception e)
            {
                Log.Error("[" + Feature + "] could not send the tick copies", e);
                return 0;
            }
        }

        private static void OnMessage(int actor, WireMessage type, byte[] framed)
        {
            if (type != WireMessage.TickCopy || framed.Length <= Wire.HeaderSize + 4)
            {
                return;
            }

            try
            {
                if (!AcceptUntil.TryGetValue(actor, out float until) || Time.realtimeSinceStartup > until)
                {
                    return;
                }

                int tick = Wire.ReadInt32(framed, Wire.HeaderSize);
                NetPlayer player = new PhotonActorNumber(actor).ToNetPlayer(NetPlayer.Empty);
                if (player.Equals(NetPlayer.Empty) || !Got.IsNew(player.Index, tick))
                {
                    return;
                }

                // The game's own handler for message 7. It notes the tick through BeforePush below.
                int start = Wire.HeaderSize + 4;
                PhotonManager.Command.OnCommandsReceived(player, new ReadOnlySpan<byte>(framed, start, framed.Length - start));
                Log.Debug("[" + Feature + "] took the copy of tick " + tick + " from actor " + actor + ".");
            }
            catch (Exception e)
            {
                Log.Error("[" + Feature + "] could not take a tick copy", e);
            }
        }

        private static void BeforeSendAll(int tickIndex)
        {
            _sendingTick = tickIndex;
        }

        private static Exception? AfterSendAll(Exception? __exception)
        {
            _sendingTick = -1;
            return __exception;
        }

        private static void BeforeSendMessage(byte code, byte[] bytes, int offset, int length)
        {
            if (code != TickMessage || _sendingTick < 0 || bytes == null || length <= 0)
            {
                return;
            }

            var copy = new byte[length];
            Buffer.BlockCopy(bytes, offset, copy, 0, length);
            Sent.Keep(_sendingTick, copy);
        }

        // Only looks: the game's own messages always go through.
        private static void BeforePush(NetPlayer playerIndex, int tickIndex)
        {
            Got.Note(playerIndex.Index, tickIndex);
        }
    }
}
