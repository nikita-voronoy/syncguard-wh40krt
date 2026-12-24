using System.Collections.Generic;

namespace SyncGuard.Logic.Tests
{
    /// <summary>When the set of active fixes changes on a machine: never while it is still simulating.</summary>
    public static class FixScheduleTests
    {
        private static readonly string[] All = { "hash.visual-streams/1", "rng.frame-isolation/1" };

        private static readonly string[] None = new string[0];

        // ---------------------------------------------------------------- the case seen live

        public static void TestAClientThatStartsALoadKeepsItsFixesUntilTheHostSaysOtherwise()
        {
            // A session is being played with every fix on. The client presses quick load: the game
            // announces the load on that machine, which goes on simulating for most of a second, and
            // the host knows nothing yet. The host's last list is from the start of the session.
            var client = new FixSchedule();
            Check.Equal(HostListAction.Keep, client.HostList(All, now: 100, loading: false, playing: false), "the list for the first load, before it is announced here");
            client.AnnounceAsClient(now: 101);
            Same(All, client.LoadingBegan(), "the first load switches to the host's list");

            // Twenty-six seconds into the session.
            client.AnnounceAsClient(now: 127);
            Check.True(client.LoadAnnounced, "a load is announced");
            Check.True(client.WaitingForHost, "there is no list for this load");

            // The loading process begins: nothing to switch to, so nothing is switched off either.
            Check.True(client.LoadingBegan() == null, "the set stays as it is when loading begins without a list");
            Check.True(!client.LoadAnnounced, "the announcement is used up");

            // The host hears of the load, decides, and its list arrives while this machine loads.
            Check.Equal(HostListAction.Apply, client.HostList(All, now: 128, loading: true, playing: false), "the host's list during loading");
            Check.True(!client.WaitingForHost, "no longer waiting");
        }

        public static void TestNothingIsSwitchedAtTheAnnouncementItself()
        {
            // The host starts a load with a different set (a player without the mod has joined).
            // It simulates on until its loading process begins: the switch waits for that.
            var host = new FixSchedule();
            host.AnnounceAsHost(None);
            Check.True(host.LoadAnnounced, "announced");
            Same(None, host.LoadingBegan(), "the host switches when its loading begins");
            Check.True(host.LoadingBegan() == null, "and only once");
        }

        // ---------------------------------------------------------------- the usual order

        public static void TestTheHostsListComesFirstAndIsUsedWhenLoadingBegins()
        {
            var client = new FixSchedule();
            Check.Equal(HostListAction.Keep, client.HostList(All, now: 10, loading: false, playing: true), "a list for a load not announced here yet");
            client.AnnounceAsClient(now: 10.9);
            Check.True(!client.WaitingForHost, "the list is fresh, so there is nothing to wait for");
            Same(All, client.LoadingBegan(), "applied when loading begins");
        }

        public static void TestAListThatArrivesBetweenAnnouncementAndLoadingWaitsForTheLoading()
        {
            var client = new FixSchedule();
            client.AnnounceAsClient(now: 50);
            Check.True(client.WaitingForHost, "nothing yet");
            Check.Equal(HostListAction.Keep, client.HostList(None, now: 50.2, loading: false, playing: true), "this machine is still simulating");
            Check.True(!client.WaitingForHost, "the list is here");
            Same(None, client.LoadingBegan(), "switched when loading begins");
        }

        public static void TestAnOldListIsNotTakenForTheNewLoad()
        {
            var client = new FixSchedule();
            client.HostList(All, now: 0, loading: false, playing: false);
            client.AnnounceAsClient(now: FixSchedule.FreshSeconds + 1);
            Check.True(client.WaitingForHost, "a list older than " + FixSchedule.FreshSeconds + " s belongs to an earlier load");
            Check.True(client.LoadingBegan() == null, "nothing is switched");

            client.HostList(All, now: 100, loading: false, playing: false);
            client.AnnounceAsClient(now: 100 + FixSchedule.FreshSeconds - 1);
            Check.True(!client.WaitingForHost, "a list a little younger than that is for this load");
        }

        // ---------------------------------------------------------------- what should not happen, and still must end well

        public static void TestAListThatComesAfterTheLoadIsAppliedLateRatherThanNever()
        {
            var client = new FixSchedule();
            client.AnnounceAsClient(now: 5);
            Check.True(client.LoadingBegan() == null, "loading without a list");
            Check.Equal(HostListAction.ApplyLate, client.HostList(All, now: 60, loading: false, playing: true), "the list arrives when the session is already being played");
            Check.Equal(HostListAction.Keep, client.HostList(All, now: 61, loading: false, playing: true), "a second one is for the next load");
        }

        public static void TestAListDuringLoadingReplacesWhatWasPrepared()
        {
            // The announcement prepared the list that was fresh; a newer one arrives while this machine
            // is already loading but before the announcement was acted on.
            var client = new FixSchedule();
            client.HostList(All, now: 1, loading: false, playing: true);
            client.AnnounceAsClient(now: 2);
            Check.Equal(HostListAction.Apply, client.HostList(None, now: 3, loading: true, playing: false), "the newer list, during loading");
            Check.True(client.LoadingBegan() == null, "the older one is not applied over it afterwards");
            Same(None, client.FromHost, "the newer list is the host's word");
        }

        public static void TestALoadThatDidNotHappenChangesNothing()
        {
            var client = new FixSchedule();
            client.AnnounceAsClient(now: 5);
            client.LoadAborted();
            Check.True(!client.LoadAnnounced && !client.WaitingForHost, "as before the announcement");
            Check.True(client.LoadingBegan() == null, "a later loading (of an area, say) switches nothing");
            Check.Equal(HostListAction.Keep, client.HostList(All, now: 6, loading: false, playing: true), "and a list that comes during play is kept for its load");

            var host = new FixSchedule();
            host.AnnounceAsHost(None);
            host.LoadAborted();
            Check.True(host.LoadingBegan() == null, "the host's decision for a load that did not happen is dropped");
        }

        public static void TestLoadingWithoutAnAnnouncementSwitchesNothing()
        {
            // Moving to another area is a loading process too, on every machine, with no session load announced.
            var client = new FixSchedule();
            client.HostList(All, now: 1, loading: false, playing: true);
            Check.True(client.LoadingBegan() == null, "no announcement, no switch");
        }

        public static void TestResetForgetsTheRoom()
        {
            var client = new FixSchedule();
            client.HostList(All, now: 1, loading: false, playing: false);
            client.AnnounceAsClient(now: 2);
            client.Reset();
            Check.True(client.FromHost == null && !client.LoadAnnounced && !client.WaitingForHost, "nothing is left of the room");
            client.AnnounceAsClient(now: 3);
            Check.True(client.WaitingForHost, "the list of the room that was left is not used in the next one");
        }

        private static void Same(IReadOnlyList<string> expected, IReadOnlyList<string>? actual, string what)
        {
            Check.True(actual != null, what + ": a set was expected");
            Check.Equal(string.Join(",", expected), string.Join(",", actual!), what);
        }
    }
}
