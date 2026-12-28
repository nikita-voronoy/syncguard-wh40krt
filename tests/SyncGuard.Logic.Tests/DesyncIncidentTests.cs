using System.Collections.Generic;

namespace SyncGuard.Logic.Tests
{
    public static class DesyncIncidentTests
    {
        private static DesyncIncident Incident(int tick, string? folder = null) =>
            new DesyncIncident(new LocalDigest(tick), folder);

        public static void TestOnlyPotentialReportsAreRateLimited()
        {
            var history = new DesyncIncidents(() => 0, (_, _, _) => { });
            Check.True(history.TryBegin(10, serious: false), "first report");
            Check.True(!history.TryBegin(209, serious: false), "199 ticks is too early");
            Check.Equal(10, history.LastReportedTick, "ignored ticks do not move the limit");
            Check.True(history.TryBegin(210, serious: false), "exactly 200 ticks later");
            Check.True(history.TryBegin(210, serious: true), "a serious report always goes through");
            Check.True(history.TryBegin(9, serious: false), "the tick counter moved back");
            history.ResetSession();
            Check.True(history.TryBegin(9, serious: false), "new session");
        }

        public static void TestLateClientFilesFindTheMostRecentFolderAfterResync()
        {
            float now = 10;
            var history = new DesyncIncidents(() => now, (_, _, _) => { });
            history.Record(Incident(17, "older"));
            history.ResetSession();
            history.Record(Incident(17, "latest"));
            history.ResetSession();
            now += 180;
            Check.Equal("latest", history.FolderOfTick(17), "the limit is inclusive");
            Check.Equal(null, history.FolderOfTick(18), "another tick");
            now++;
            Check.Equal(null, history.FolderOfTick(17), "older than three minutes");
        }

        public static void TestDisabledReportsDoNotReuseAnOldSessionFolder()
        {
            var history = new DesyncIncidents(() => 0, (_, _, _) => { });
            history.Record(Incident(4, "earlier"));
            history.ResetSession();
            history.Record(Incident(4));
            Check.Equal(null, history.FolderOfTick(4), "the current incident takes priority even without a folder");
        }

        public static void TestDigestsMatchOnEitherSideOfTheLocalCallback()
        {
            var seen = new List<int>();
            var history = new DesyncIncidents(() => 0, (incident, actor, table) =>
            {
                Check.Equal(table.Tick, incident.Tick, "different ticks must never be compared");
                seen.Add(actor);
            });
            history.Receive(1, new DigestTable(10));
            history.Receive(2, new DigestTable(11));
            history.Receive(3, new DigestTable(10));
            var local = Incident(10);
            history.Record(local);
            Check.Equal(0, seen.Count, "allow the caller to schedule recovery first");
            history.ComparePending(local);
            history.ComparePending(local);
            history.Receive(4, new DigestTable(10));
            Check.Equal("3,1,4", string.Join(",", seen), "early digests newest first, late digest immediately");

            history.ResetSession();
            history.ComparePending(Incident(11));
            Check.Equal(3, seen.Count, "pending digests do not cross a session boundary");
        }

        public static void TestIncidentLimitsEvictOldestEntriesFirst()
        {
            var seen = new List<int>();
            var history = new DesyncIncidents(() => 0, (_, actor, _) => seen.Add(actor));
            for (int i = 0; i < 13; i++)
            {
                history.Record(Incident(i, "folder" + i));
            }

            Check.Equal(null, history.FolderOfTick(0), "oldest folder was evicted");
            Check.Equal("folder1", history.FolderOfTick(1), "the last twelve folders are kept");
            history.Receive(8, new DigestTable(8));
            history.Receive(9, new DigestTable(9));
            Check.Equal("9", string.Join(",", seen), "the last four digests are kept");

            for (int actor = 10; actor <= 18; actor++)
            {
                history.Receive(actor, new DigestTable(20));
            }

            history.ComparePending(Incident(20));
            Check.Equal("9,18,17,16,15,14,13,12,11", string.Join(",", seen), "the last eight pending digests survive");
        }
    }
}
