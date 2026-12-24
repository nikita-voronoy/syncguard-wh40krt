using System.Collections.Generic;

namespace SyncGuard.Logic.Tests
{
    /// <summary>Getting back into the room after a broken connection, and the tick messages that were lost with it.</summary>
    public static class RejoinTests
    {
        // ---------------------------------------------------------------- the case seen live

        public static void TestALoadOfAnOlderSaveNeverMakesTheGamesOwnMessagesLookLikeCopies()
        {
            // Seen live on 0.6.18: a session ran up to tick 8685599, then a save made at tick 8680704 was
            // loaded. Tick numbers come from the game clock in the save, so the new session counted through
            // the same numbers again, and four minutes later the mod threw away the messages for ticks it
            // had "already seen". Both games stood still. The watermarks are never asked about the game's
            // own messages; they only hold the last tick, and a load forgets them.
            var marks = new TickWatermarks();
            for (int tick = 8685590; tick <= 8685599; tick++)
            {
                marks.Note(2, tick);
            }

            marks.Clear(); // the load
            marks.Note(2, 8680705);
            marks.Note(2, 8680706);
            Check.True(marks.IsNew(2, 8680707), "the next tick of the new session is new");
            Check.True(!marks.IsNew(2, 8680706), "a copy of what just arrived is not");

            // Even without the load being noticed, the last message received decides, not the highest tick ever seen.
            var unnoticed = new TickWatermarks();
            unnoticed.Note(2, 8685599);
            unnoticed.Note(2, 8680705);
            Check.True(unnoticed.IsNew(2, 8680706), "after ticks went back, the following tick is new");
        }

        // ---------------------------------------------------------------- copies

        public static void TestOnlyTheMissingTicksOfACopyAreTaken()
        {
            // The client sent ticks up to 105; the connection broke with 103..105 under way. The host has 102.
            var hostHas = new TickWatermarks();
            for (int tick = 95; tick <= 102; tick++)
            {
                hostHas.Note(2, tick);
            }

            var clientSent = new TickCopyLog(32);
            for (int tick = 70; tick <= 105; tick++)
            {
                clientSent.Keep(tick, new[] { (byte)tick });
            }

            var taken = new List<int>();
            foreach (KeyValuePair<int, byte[]> copy in clientSent.From(105 - 8))
            {
                if (hostHas.IsNew(2, copy.Key))
                {
                    taken.Add(copy.Key);
                    hostHas.Note(2, copy.Key);
                }
            }

            Check.Equal("103,104,105", string.Join(",", taken), "exactly the ticks that never arrived, in order");

            // The copies are sent a second time, to be sure: nothing is taken twice.
            int again = 0;
            foreach (KeyValuePair<int, byte[]> copy in clientSent.From(105 - 8))
            {
                again += hostHas.IsNew(2, copy.Key) ? 1 : 0;
            }

            Check.Equal(0, again, "the second sending adds nothing");
        }

        public static void TestTheCopyLogKeepsTheNewestAndOrdersByTick()
        {
            var log = new TickCopyLog(4);
            for (int tick = 1; tick <= 6; tick++)
            {
                log.Keep(tick, new[] { (byte)tick });
            }

            List<KeyValuePair<int, byte[]>> all = log.From(0);
            Check.Equal(4, all.Count, "only the capacity is kept");
            Check.Equal(3, all[0].Key, "oldest kept first");
            Check.Equal(6, all[3].Key, "newest last");
            Check.Equal(2, log.From(5).Count, "from a tick on");

            log.Keep(6, new byte[] { 66 });
            all = log.From(6);
            Check.Equal(1, all.Count, "one message per tick");
            Check.Equal(66, (int)all[0].Value[0], "the later message for a tick wins");

            log.Clear();
            Check.Equal(0, log.From(0).Count, "cleared");
        }

        public static void TestAPlayerNeverHeardFromIsNew()
        {
            var marks = new TickWatermarks();
            Check.True(marks.IsNew(3, 10), "nothing received from this player yet");
            marks.Note(3, 10);
            Check.True(!marks.IsNew(3, 10), "now it has");
            Check.True(marks.IsNew(4, 10), "each player on their own");
        }

        // ---------------------------------------------------------------- the way back

        public static void TestTheDirectWayIsTriedFirstAndRepeated()
        {
            var plan = new RejoinPlanner();
            plan.Begin(now: 100, giveUpAfterSeconds: 170);
            Check.Equal(RejoinStep.Wait, plan.Next(100.5f, LinkState.Disconnected, false), "a moment for the network first");
            Check.Equal(RejoinStep.ReconnectAndRejoin, plan.Next(101, LinkState.Disconnected, false), "then straight back to the room");
            plan.Tried(101, RejoinStep.ReconnectAndRejoin, accepted: true);
            Check.Equal(RejoinStep.Wait, plan.Next(102, LinkState.Busy, false), "connecting");

            // The network is still down: the attempt ends disconnected, and is repeated.
            Check.Equal(RejoinStep.Wait, plan.Next(103, LinkState.Disconnected, false), "not at once");
            Check.Equal(RejoinStep.ReconnectAndRejoin, plan.Next(104, LinkState.Disconnected, false), "again after the pause");
            plan.Tried(104, RejoinStep.ReconnectAndRejoin, accepted: true);
            Check.Equal(RejoinStep.Done, plan.Next(106, LinkState.InRoom, false), "in the room");
            Check.Equal(2, plan.Tries, "two attempts");
        }

        public static void TestARefusedAttemptIsRepeatedFromTheLobbyServer()
        {
            // The room's server refuses the first attempt (it still counts the old connection as alive).
            // The client then sits on the lobby server. 0.6.18 waited there until its three minutes were up.
            var plan = new RejoinPlanner();
            plan.Begin(now: 0, giveUpAfterSeconds: 170);
            Check.Equal(RejoinStep.ReconnectAndRejoin, plan.Next(1, LinkState.Disconnected, false), "first attempt");
            plan.Tried(1, RejoinStep.ReconnectAndRejoin, accepted: true);
            Check.Equal(RejoinStep.Wait, plan.Next(2, LinkState.Busy, false), "on its way");
            Check.Equal(RejoinStep.Wait, plan.Next(3, LinkState.OnMaster, false), "refused, now on the lobby server: wait out the pause");
            Check.Equal(RejoinStep.RejoinFromMaster, plan.Next(4, LinkState.OnMaster, false), "ask for the place from there");
            plan.Tried(4, RejoinStep.RejoinFromMaster, accepted: true);
            Check.Equal(RejoinStep.Wait, plan.Next(5, LinkState.Busy, false), "joining");
            Check.Equal(RejoinStep.RejoinFromMaster, plan.Next(7.5f, LinkState.OnMaster, false), "refused again: asked again");
            plan.Tried(7.5f, RejoinStep.RejoinFromMaster, accepted: true);
            Check.Equal(RejoinStep.Done, plan.Next(9, LinkState.InRoom, false), "taken back");
        }

        public static void TestWithoutTheRoomsServerTheLobbyServerIsTheWay()
        {
            var plan = new RejoinPlanner();
            plan.Begin(now: 0, giveUpAfterSeconds: 170);
            Check.Equal(RejoinStep.ReconnectAndRejoin, plan.Next(1, LinkState.Disconnected, false), "first attempt");
            plan.Tried(1, RejoinStep.ReconnectAndRejoin, accepted: false);
            Check.Equal(RejoinStep.ReconnectToMaster, plan.Next(4, LinkState.Disconnected, false), "the client has forgotten the room's server");
            plan.Tried(4, RejoinStep.ReconnectToMaster, accepted: true);
            Check.Equal(RejoinStep.RejoinFromMaster, plan.Next(7, LinkState.OnMaster, false), "and from the lobby server into the room");
        }

        public static void TestAClientStuckInBetweenIsDroppedAndStartsOver()
        {
            var plan = new RejoinPlanner();
            plan.Begin(now: 0, giveUpAfterSeconds: 170);
            plan.Next(1, LinkState.Disconnected, false);
            plan.Tried(1, RejoinStep.ReconnectAndRejoin, accepted: true);
            Check.Equal(RejoinStep.Wait, plan.Next(2, LinkState.Busy, false), "connecting");
            Check.Equal(RejoinStep.Wait, plan.Next(13, LinkState.Busy, false), "still within the limit");
            Check.Equal(RejoinStep.Drop, plan.Next(14.5f, LinkState.Busy, false), "too long in between");
            Check.Equal(RejoinStep.Wait, plan.Next(15, LinkState.Disconnected, false), "a moment");
            Check.Equal(RejoinStep.ReconnectAndRejoin, plan.Next(16, LinkState.Disconnected, false), "and over again");
        }

        public static void TestItEndsWhenThePlaceIsGoneOrTimeIsUp()
        {
            var plan = new RejoinPlanner();
            plan.Begin(now: 0, giveUpAfterSeconds: 170);
            Check.Equal(RejoinStep.GiveUp, plan.Next(5, LinkState.OnMaster, placeGone: true), "the room no longer exists");

            plan.Begin(now: 0, giveUpAfterSeconds: 170);
            Check.Equal(RejoinStep.Wait, plan.Next(169, LinkState.Busy, false), "not yet");
            Check.Equal(RejoinStep.GiveUp, plan.Next(170, LinkState.Disconnected, false), "time is up");
            Check.Equal(RejoinStep.Done, plan.Next(171, LinkState.InRoom, false), "but being in the room always counts");
            Check.True(plan.SecondsLeft(100) > 69 && plan.SecondsLeft(100) < 71, "seconds left");
        }
    }
}
