using System.Collections.Generic;

namespace SyncGuard.Logic.Tests
{
    public static class TraceDiffTests
    {
        private static List<TraceEvent> Events(params string[] names)
        {
            var events = new List<TraceEvent>();
            foreach (string name in names)
            {
                events.Add(new TraceEvent { Kind = TraceKind.Command, Text = name, Site = events.Count });
            }

            return events;
        }

        public static void TestOrderedDiffKeepsItsTieBreakAndAppendsToExistingResults()
        {
            var host = Events("start", "a", "b", "end");
            var client = Events("start", "b", "a", "end");
            var onlyHost = Events("earlier");
            var onlyClient = Events();
            TraceCompare.Diff(host, client, unordered: false, onlyHost, onlyClient);
            Check.Equal(2, onlyHost.Count, "the earlier result survives");
            Check.Equal("a", onlyHost[1].Text, "prefer the host on an equal-length choice");
            Check.Equal(1, onlyClient.Count, "one unmatched client event");
            Check.Equal("a", onlyClient[0].Text, "matching the b events leaves both a events");
        }

        public static void TestUnorderedDiffConsumesEachOccurrenceOnce()
        {
            var host = Events("a", "b", "a", "c", "a");
            var client = Events("c", "a", "b", "b", "a");
            var onlyHost = Events();
            var onlyClient = Events();
            TraceCompare.Diff(host, client, unordered: true, onlyHost, onlyClient);
            Check.Equal(1, onlyHost.Count, "one extra a event");
            Check.Equal(4, onlyHost[0].Site, "the last a keeps its stack site");
            Check.Equal(1, onlyClient.Count, "one extra b event");
            Check.Equal(3, onlyClient[0].Site, "the last b keeps its stack site");
        }

        public static void TestExcessiveOrderedComparisonFallsBackToCounts()
        {
            var host = Events("start");
            var client = Events("start");
            for (int i = 0; i < 2002; i++)
            {
                host.Add(new TraceEvent { Text = i % 2 == 0 ? "a" : "b" });
                client.Add(new TraceEvent { Text = i % 2 == 0 ? "b" : "a" });
            }

            var onlyHost = Events();
            var onlyClient = Events();
            TraceCompare.Diff(host, client, unordered: false, onlyHost, onlyClient);
            Check.True(onlyHost.Count == 0 && onlyClient.Count == 0, "large middles use the unordered path");
        }
    }
}
