namespace SyncGuard.Logic.Tests
{
    /// <summary>When the host answers a desync by loading its state for everyone, and when it stops doing so.</summary>
    public static class ResyncGovernorTests
    {
        private static ResyncGovernor AfterThreeLoads()
        {
            var governor = new ResyncGovernor();
            foreach (double start in new[] { 0.0, 200.0, 400.0 })
            {
                governor.Started(start);
                governor.Loading();
                governor.Playing(start + 20);
            }

            return governor;
        }

        public static void TestADesyncThatReturnsRightAfterTheLoadStopsTheReloading()
        {
            // 17:38:43 desync, resync; 17:39:01 play goes on; 17:39:09 the same desync again. On 0.6.19 the host
            // reloaded three times in two minutes before it gave up. One reload shows as much as three.
            var governor = new ResyncGovernor();
            Check.True(governor.WouldResync(0), "nothing has happened yet");
            Check.Equal(ResyncDecision.Resync, governor.OnSeriousDesync(0), "the first desync is answered");
            governor.Started(0);
            governor.Loading();
            governor.Playing(18);
            Check.True(!governor.WouldResync(26), "eight seconds into the reloaded session a resync is no longer promised");
            Check.Equal(ResyncDecision.StopDidNotHold, governor.OnSeriousDesync(26), "the desync came straight back");
            Check.True(governor.IsStopped, "automatic resync has stopped");
            Check.Equal(ResyncDecision.Stopped, governor.OnSeriousDesync(40), "and stays stopped");

            governor.Reset();
            Check.Equal(ResyncDecision.Resync, governor.OnSeriousDesync(50), "a new session starts afresh");
        }

        public static void TestWindowIncludesTheFirstStartAtExactlyTenMinutes()
        {
            var governor = AfterThreeLoads();
            Check.True(!governor.WouldResync(600), "the first start is still in the window");
            Check.True(!governor.IsStopped, "a preview cannot stop automatic resync");
            Check.Equal(ResyncDecision.StopTooMany, governor.OnSeriousDesync(600), "fourth attempt");
        }

        public static void TestPreviewExpiresWithoutStoppingResync()
        {
            var governor = AfterThreeLoads();
            Check.True(!governor.WouldResync(600), "the limit still applies");
            Check.True(governor.WouldResync(601), "the first start has expired");
            Check.Equal(ResyncDecision.Resync, governor.OnSeriousDesync(601), "one slot is free again");
        }

        public static void TestPreviewDoesNotDiscardHistory()
        {
            var governor = AfterThreeLoads();
            Check.True(governor.WouldResync(601), "a later attempt would be allowed");
            Check.Equal(ResyncDecision.StopTooMany, governor.OnSeriousDesync(600),
                "previewing a later time cannot erase the first start");
        }

        public static void TestWindowMovesWithEachSuccessfulStart()
        {
            var governor = AfterThreeLoads();
            governor.Started(601);
            governor.Loading();
            governor.Playing(621);

            Check.True(!governor.WouldResync(800), "starts at 200, 400 and 601 still count");
            Check.True(governor.WouldResync(801), "the second start just expired");
        }

        public static void TestImmediateRelapseTakesPrecedenceOverTheWindowLimit()
        {
            var governor = AfterThreeLoads();
            Check.Equal(ResyncDecision.StopDidNotHold, governor.OnSeriousDesync(465),
                "exactly 45 seconds after play resumed, both limits apply");
        }

        public static void TestDesyncsThatAreMinutesApartAreEachAnswered()
        {
            var governor = new ResyncGovernor();
            Check.Equal(ResyncDecision.Resync, governor.OnSeriousDesync(0), "first");
            governor.Started(0);
            governor.Loading();
            governor.Playing(20);
            Check.True(governor.WouldResync(20 + ResyncGovernor.HoldSeconds + 1), "after the session held for a while");
            Check.Equal(ResyncDecision.Resync, governor.OnSeriousDesync(200), "second, three minutes on");
            governor.Started(200);
            governor.Loading();
            governor.Playing(220);
            Check.Equal(ResyncDecision.Resync, governor.OnSeriousDesync(400), "third");
            governor.Started(400);
            governor.Loading();
            governor.Playing(420);
            Check.True(!governor.WouldResync(500), "three within ten minutes: no fourth is promised");
            Check.Equal(ResyncDecision.StopTooMany, governor.OnSeriousDesync(500), "the fourth within ten minutes stops it");
        }

        public static void TestOldResyncsNoLongerCount()
        {
            var governor = new ResyncGovernor();
            for (int i = 0; i < 3; i++)
            {
                double at = i * 250;
                Check.Equal(ResyncDecision.Resync, governor.OnSeriousDesync(at), "resync " + i);
                governor.Started(at);
                governor.Loading();
                governor.Playing(at + 20);
            }

            // The first one is more than ten minutes back by now.
            Check.Equal(ResyncDecision.Resync, governor.OnSeriousDesync(700), "only two remain within the window");
        }

        public static void TestPlayBeforeTheLoadHasBegunIsNotPlayAfterIt()
        {
            // The request is made in one moment and the game changes state in the next: that last moment of
            // the old session must not be taken for the new one.
            var governor = new ResyncGovernor();
            governor.OnSeriousDesync(0);
            governor.Started(0);
            governor.Playing(0.5);
            Check.Equal(ResyncDecision.Resync, governor.OnSeriousDesync(1), "still the old session");
            governor.Loading();
            governor.Playing(20);
            Check.Equal(ResyncDecision.StopDidNotHold, governor.OnSeriousDesync(30), "ten seconds into the new one");
        }

        public static void TestADesyncReportedWhileTheResyncIsLoadingDoesNotCount()
        {
            // The old session's last hashes may still be compared while everyone is loading.
            var governor = new ResyncGovernor();
            governor.OnSeriousDesync(0);
            governor.Started(0);
            Check.Equal(ResyncDecision.Resync, governor.OnSeriousDesync(5), "play has not gone on yet: not a resync that failed");
            Check.True(!governor.IsStopped, "not stopped");
            governor.Loading();
            governor.Playing(18);
            governor.Playing(19);
            Check.Equal(ResyncDecision.StopDidNotHold, governor.OnSeriousDesync(18 + ResyncGovernor.HoldSeconds), "the hold time counts from the first moment of play");
        }
    }
}
