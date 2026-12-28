using System;

namespace SyncGuard.Logic.Tests
{
    public static class ResyncRequestTests
    {
        private static readonly DateTime Start = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

        public static void TestDesyncCanSaveImmediatelyAndExpiresAfterNinetySeconds()
        {
            var request = ResyncRequest.AfterDesync(Start);
            Check.True(!request.WaitingForPlayer(Start), "no delay after a desync");
            Check.True(!request.TakeWaitingNotice(Start.AddSeconds(30)), "no rejoin notices");
            Check.True(!request.TimedOut(Start.AddSeconds(90)), "last chance to start a save");
            Check.True(request.TimedOut(Start.AddSeconds(90).AddTicks(1)), "timeout");
        }

        public static void TestRejoinWaitsForPlayerThenAllowsLongCutscenes()
        {
            var request = ResyncRequest.AfterRejoin(Start);
            Check.True(request.WaitingForPlayer(Start.AddSeconds(1)), "give the player time to reconnect");
            Check.True(!request.WaitingForPlayer(Start.AddSeconds(2)), "can refresh saves now");
            Check.True(!request.TimedOut(Start.AddHours(1)), "a returning player can still join");

            Check.True(!request.TakeWaitingNotice(Start.AddSeconds(14)), "too early");
            Check.True(request.TakeWaitingNotice(Start.AddSeconds(15)), "first reminder");
            Check.True(!request.TakeWaitingNotice(Start.AddSeconds(44)), "wait between reminders");
            Check.True(request.TakeWaitingNotice(Start.AddSeconds(45)), "next reminder");
        }

        public static void TestSaveListReadinessIsLocalToOneRequest()
        {
            var first = ResyncRequest.AfterRejoin(Start);
            Check.True(first.TryBeginRefresh(), "start the refresh");
            Check.True(!first.TryBeginRefresh() && !first.SavesReady, "wait for the async refresh");
            first.FinishRefresh();
            Check.True(first.SavesReady && !first.TryBeginRefresh(), "no further refresh while saving is blocked");

            var next = ResyncRequest.AfterDesync(Start.AddMinutes(1));
            Check.True(!next.SavesReady && next.TryBeginRefresh(), "a new request needs fresh saves");
        }
    }
}
