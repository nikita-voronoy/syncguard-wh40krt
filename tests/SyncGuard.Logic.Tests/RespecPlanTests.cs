using System.Collections.Generic;

namespace SyncGuard.Logic.Tests
{
    /// <summary>A talent reset whose depth is agreed before the game's command is sent.</summary>
    public static class RespecPlanTests
    {
        private const string Jae = "16962689a49050a3b68a63989ab53014";

        // ---------------------------------------------------------------- the messages

        public static void TestAPlanSurvivesTheWire()
        {
            byte[] framed = new RespecPlan(7, 2, Jae, 0).Encode();
            Check.True(RespecPlan.TryDecode(framed, framed.Length, out RespecPlan? plan), "decodes");
            Check.Equal(7, plan!.Id, "id");
            Check.Equal(2, plan.Issuer, "the player whose command it is");
            Check.Equal(Jae, plan.Unit, "the character");
            Check.Equal(0, plan.Level, "the level the reset ends at");

            byte[] odd = new RespecPlan(1, 1, "unit|with|bars", 15).Encode();
            Check.True(RespecPlan.TryDecode(odd, odd.Length, out RespecPlan? oddPlan), "an id with separators in it");
            Check.Equal("unit|with|bars", oddPlan!.Unit, "the id is taken whole");
        }

        public static void TestAPlanThatMakesNoSenseIsRefused()
        {
            Check.True(!Decodes(new RespecPlan(1, 0, Jae, 0)), "no player has index 0");
            Check.True(!Decodes(new RespecPlan(1, 7, Jae, 0)), "nor index 7");
            Check.True(!Decodes(new RespecPlan(1, 1, Jae, -1)), "a level below nothing");
            Check.True(!Decodes(new RespecPlan(1, 1, string.Empty, 0)), "no character");
            Check.True(!Decodes(new RespecPlan(1, 1, new string('x', RespecPlan.MaxUnitIdLength + 1), 0)), "an id longer than any id");

            byte[] other = RespecPlanNote.Encode(WireMessage.RespecConfirm, 5);
            Check.True(!RespecPlan.TryDecode(other, other.Length, out _), "another kind of message");
            Check.True(!RespecPlan.TryDecode(new byte[] { 1, 2, 3 }, 3, out _), "not one of ours");
        }

        public static void TestConfirmationsAndCancellationsCarryTheId()
        {
            byte[] confirm = RespecPlanNote.Encode(WireMessage.RespecConfirm, 41);
            Check.True(RespecPlanNote.TryDecode(confirm, confirm.Length, WireMessage.RespecConfirm, out int id), "decodes");
            Check.Equal(41, id, "the id");
            Check.True(!RespecPlanNote.TryDecode(confirm, confirm.Length, WireMessage.RespecCancel, out _), "a confirmation is not a cancellation");
        }

        // ---------------------------------------------------------------- the machine that asks

        public static void TestTheCommandWaitsUntilEveryOtherMachineKnowsThePlan()
        {
            var outbox = new RespecOutbox();
            RespecPlan plan = outbox.Begin(issuer: 2, Jae, level: 0, new[] { 1, 3 }, now: 100);
            Check.True(outbox.IsWaiting(Jae), "waiting for confirmations");
            Check.Equal(0, outbox.TakeReady().Count, "nobody has answered");

            outbox.Confirm(plan.Id, from: 1);
            Check.Equal(0, outbox.TakeReady().Count, "one of two has answered");
            outbox.Confirm(plan.Id, from: 1);
            Check.Equal(0, outbox.TakeReady().Count, "the same one twice is still one");

            outbox.Confirm(plan.Id, from: 3);
            List<RespecPlan> ready = outbox.TakeReady();
            Check.Equal(1, ready.Count, "everyone knows: the command may go");
            Check.Equal(plan.Id, ready[0].Id, "the plan");
            Check.True(!outbox.IsWaiting(Jae), "and it has left the outbox");
            Check.Equal(0, outbox.TakeReady().Count, "it is handed out once");
        }

        public static void TestAPlanNobodyConfirmsIsGivenUp()
        {
            var outbox = new RespecOutbox();
            RespecPlan plan = outbox.Begin(2, Jae, 0, new[] { 1 }, now: 100);
            Check.Equal(0, outbox.TakeExpired(100 + RespecOutbox.TimeoutSeconds - 0.1).Count, "still in time");
            List<RespecPlan> expired = outbox.TakeExpired(100 + RespecOutbox.TimeoutSeconds);
            Check.Equal(1, expired.Count, "time is up");
            Check.Equal(plan.Id, expired[0].Id, "the plan that is given up");

            // The answer that comes after all changes nothing: no command is sent for this plan.
            outbox.Confirm(plan.Id, 1);
            Check.Equal(0, outbox.TakeReady().Count, "a late confirmation does not bring it back");
        }

        public static void TestAConfirmedPlanDoesNotExpire()
        {
            var outbox = new RespecOutbox();
            RespecPlan plan = outbox.Begin(2, Jae, 0, new[] { 1 }, now: 100);
            outbox.Confirm(plan.Id, 1);
            Check.Equal(0, outbox.TakeExpired(1000).Count, "confirmed plans are ready, not late");
            Check.Equal(1, outbox.TakeReady().Count, "ready");
        }

        public static void TestAloneInTheRoomAPlanIsReadyAtOnce()
        {
            var outbox = new RespecOutbox();
            outbox.Begin(1, Jae, 0, new int[0], now: 0);
            Check.Equal(1, outbox.TakeReady().Count, "there is nobody to wait for");
        }

        public static void TestPlansGetDifferentIds()
        {
            var outbox = new RespecOutbox();
            RespecPlan first = outbox.Begin(1, Jae, 0, new[] { 2 }, 0);
            RespecPlan second = outbox.Begin(1, "another", 0, new[] { 2 }, 0);
            Check.True(first.Id != second.Id, "two plans, two ids");
            outbox.Reset();
            Check.Equal(0, outbox.Count, "a new session starts empty");
        }

        // ---------------------------------------------------------------- every machine

        public static void TestACommandFindsThePlanOfItsPlayerForItsCharacterOnce()
        {
            var inbox = new RespecInbox();
            inbox.Add(new RespecPlan(1, issuer: 2, Jae, level: 0));

            Check.True(!inbox.TryTake(1, Jae, out _), "a command of another player for the same character has no plan");
            Check.True(!inbox.TryTake(2, "another", out _), "nor has a command of that player for another character");
            Check.True(inbox.TryTake(2, Jae, out RespecPlan? plan), "the command the plan was made for");
            Check.Equal(0, plan!.Level, "how deep");
            Check.True(!inbox.TryTake(2, Jae, out _), "the next command of the same kind has none: a plan is used once");
        }

        public static void TestANewerPlanReplacesTheOlderOne()
        {
            var inbox = new RespecInbox();
            inbox.Add(new RespecPlan(1, 2, Jae, 0));
            inbox.Add(new RespecPlan(2, 2, Jae, 15));
            Check.Equal(1, inbox.Count, "one plan for one player and character");
            Check.True(inbox.TryTake(2, Jae, out RespecPlan? plan), "found");
            Check.Equal(15, plan!.Level, "the newer plan");
        }

        public static void TestOnlyItsOwnerCanCallAPlanOff()
        {
            var inbox = new RespecInbox();
            inbox.Add(new RespecPlan(4, 2, Jae, 0));
            inbox.Cancel(issuer: 1, planId: 4);
            Check.Equal(1, inbox.Count, "another player's word about plan 4 means his own plan 4");
            inbox.Cancel(issuer: 2, planId: 5);
            Check.Equal(1, inbox.Count, "another plan of the owner");
            inbox.Cancel(issuer: 2, planId: 4);
            Check.Equal(0, inbox.Count, "called off");
            Check.True(!inbox.TryTake(2, Jae, out _), "a command that comes after all goes as deep as the game says");
        }

        public static void TestTwoMachinesAgreeOnWhichCommandHasAPlan()
        {
            // The machine that asks puts the plan into its own inbox when it sends the command, the other
            // one when the plan arrives, which is earlier. In between, a reset of the same character
            // ordered by the other player must come out the same on both: without a plan.
            var asking = new RespecInbox();
            var other = new RespecInbox();
            var plan = new RespecPlan(1, issuer: 2, Jae, level: 0);
            other.Add(plan);

            bool onAsking = asking.TryTake(1, Jae, out _);
            bool onOther = other.TryTake(1, Jae, out _);
            Check.True(!onAsking && !onOther, "player 1's own command has no plan on either machine");

            asking.Add(plan);
            Check.True(asking.TryTake(2, Jae, out RespecPlan? a) && other.TryTake(2, Jae, out RespecPlan? b) && a!.Level == b!.Level,
                "player 2's command has the same plan on both");
        }

        private static bool Decodes(RespecPlan plan)
        {
            byte[] framed = plan.Encode();
            return RespecPlan.TryDecode(framed, framed.Length, out _);
        }
    }
}
