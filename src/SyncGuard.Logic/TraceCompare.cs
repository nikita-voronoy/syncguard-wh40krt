using System;
using System.Collections.Generic;

namespace SyncGuard.Logic
{
    /// <summary>One tick on which the two machines did not do the same.</summary>
    public sealed class TickDifference
    {
        public int Tick;

        /// <summary>Everything that differs on this tick happened while loading, where events are matched without regard to their order.</summary>
        public bool Loading;

        public List<TraceEvent> OnlyHost = new List<TraceEvent>();

        public List<TraceEvent> OnlyClient = new List<TraceEvent>();

        /// <summary>Everything the host recorded inside the game's update on that tick, calculations included.</summary>
        public List<TraceEvent> HostTick = new List<TraceEvent>();

        public List<TraceEvent> ClientTick = new List<TraceEvent>();
    }

    /// <summary>The result of laying two journals side by side.</summary>
    public sealed class TraceVerdict
    {
        public bool Comparable;

        /// <summary>Why the journals could not be compared, when they could not.</summary>
        public string Problem = string.Empty;

        public int FromTick;

        public int ToTick;

        /// <summary>The earliest differing ticks, in detail.</summary>
        public List<TickDifference> Differences = new List<TickDifference>();

        /// <summary>How many ticks differ in the whole compared range.</summary>
        public int DifferingTicks;

        /// <summary>The last events both machines agreed on before the first difference.</summary>
        public List<TraceEvent> Before = new List<TraceEvent>();

        /// <summary>Changes of shared state from outside the simulation that only the host made.</summary>
        public List<TraceEvent> HostSuspects = new List<TraceEvent>();

        public List<TraceEvent> ClientSuspects = new List<TraceEvent>();

        /// <summary>Total count of host-only suspect events before truncation.</summary>
        public int TotalHostSuspects;

        /// <summary>Total count of client-only suspect events before truncation.</summary>
        public int TotalClientSuspects;

        /// <summary>Such changes that both machines made alike; they are counted, not listed.</summary>
        public int SuspectsOnBoth;

        public int FirstTick => Differences.Count > 0 ? Differences[0].Tick : -1;
    }

    /// <summary>
    /// Finds where two machines stopped doing the same thing. Only events from inside the game's
    /// update are compared, tick by tick and in order: that part of the run is what lockstep
    /// requires to be identical. What each machine did to shared state outside that run is
    /// listed separately, because it has no counterpart to compare with and is the usual culprit.
    /// </summary>
    public static class TraceCompare
    {
        private const long MaxLcsCells = 4000000;

        public static TraceVerdict Run(
            TraceJournal host,
            TraceJournal client,
            int maxDetailed = 3,
            int context = 12,
            int suspectTicks = 1200,
            int maxSuspects = 25)
        {
            var verdict = new TraceVerdict();
            if (host.Events.Count == 0 || client.Events.Count == 0)
            {
                verdict.Problem = "one of the journals is empty";
                return verdict;
            }

            // A ring that overflowed has lost the beginning of its first tick, and each machine stops
            // recording in the middle of a tick of its own, so the cut ends are left out.
            verdict.FromTick = Math.Max(host.CoveredFrom, client.CoveredFrom);
            verdict.ToTick = Math.Min(host.CoveredTo, client.CoveredTo);
            if (verdict.FromTick > verdict.ToTick)
            {
                verdict.Problem = "the journals have no ticks in common";
                return verdict;
            }

            verdict.Comparable = true;
            CompareTicks(host, client, verdict, maxDetailed);
            if (verdict.FirstTick >= 0)
            {
                CollectContext(host, verdict, context);
            }

            CompareSuspects(host, client, verdict, suspectTicks, maxSuspects);
            return verdict;
        }

        private static void CompareTicks(TraceJournal host, TraceJournal client, TraceVerdict verdict, int maxDetailed)
        {
            Dictionary<int, List<TraceEvent>> hostTicks = ByTick(host, verdict.FromTick, verdict.ToTick);
            Dictionary<int, List<TraceEvent>> clientTicks = ByTick(client, verdict.FromTick, verdict.ToTick);

            var ticks = new SortedSet<int>(hostTicks.Keys);
            ticks.UnionWith(clientTicks.Keys);
            var none = new List<TraceEvent>();
            foreach (int tick in ticks)
            {
                List<TraceEvent> hostAll = hostTicks.TryGetValue(tick, out List<TraceEvent>? h) ? h : none;
                List<TraceEvent> clientAll = clientTicks.TryGetValue(tick, out List<TraceEvent>? c) ? c : none;
                TickDifference? difference = CompareTick(tick, hostAll, clientAll);
                if (difference == null)
                {
                    continue;
                }

                verdict.DifferingTicks++;
                if (verdict.Differences.Count < maxDetailed)
                {
                    difference.HostTick = hostAll;
                    difference.ClientTick = clientAll;
                    verdict.Differences.Add(difference);
                }
            }
        }

        private static TickDifference? CompareTick(int tick, List<TraceEvent> host, List<TraceEvent> client)
        {
            var left = SplitByPhase(host);
            var right = SplitByPhase(client);
            if (left.Simulation.Count == 0 && left.Loading.Count == 0
                && right.Simulation.Count == 0 && right.Loading.Count == 0)
            {
                return null;
            }

            // Simulation steps must match event for event. During a load the order of
            // completion depends on the local disk, so compare only occurrence counts.
            var difference = new TickDifference { Tick = tick };
            Diff(left.Simulation, right.Simulation, unordered: false, difference.OnlyHost, difference.OnlyClient);
            Diff(left.Loading, right.Loading, unordered: true, difference.OnlyHost, difference.OnlyClient);

            // Saving a game can mark a command as loading on the writer alone.
            CancelAcrossParts(difference.OnlyHost, difference.OnlyClient);
            if (difference.OnlyHost.Count == 0 && difference.OnlyClient.Count == 0)
            {
                return null;
            }

            difference.Loading = difference.OnlyHost.TrueForAll(item => item.Loading)
                && difference.OnlyClient.TrueForAll(item => item.Loading);
            return difference;
        }

        private static void CollectContext(TraceJournal host, TraceVerdict verdict, int context)
        {
            foreach (TraceEvent item in host.Events)
            {
                if (item.Compared && item.Tick >= verdict.FromTick && item.Tick < verdict.FirstTick)
                {
                    verdict.Before.Add(item);
                }
            }

            if (verdict.Before.Count > context)
            {
                verdict.Before.RemoveRange(0, verdict.Before.Count - context);
            }
        }

        private static void CompareSuspects(
            TraceJournal host, TraceJournal client, TraceVerdict verdict, int suspectTicks, int maxSuspects)
        {
            int anchor = verdict.FirstTick >= 0 ? verdict.FirstTick : verdict.ToTick;
            // What both machines did alike from outside the simulation cannot be what set them apart.
            List<TraceEvent> hostSuspects = Suspects(host, anchor - suspectTicks, anchor);
            List<TraceEvent> clientSuspects = Suspects(client, anchor - suspectTicks, anchor);
            Diff(hostSuspects, clientSuspects, unordered: true, verdict.HostSuspects, verdict.ClientSuspects);
            verdict.SuspectsOnBoth = hostSuspects.Count - verdict.HostSuspects.Count;
            verdict.TotalHostSuspects = verdict.HostSuspects.Count;
            verdict.TotalClientSuspects = verdict.ClientSuspects.Count;
            KeepEdges(verdict.HostSuspects, maxSuspects);
            KeepEdges(verdict.ClientSuspects, maxSuspects);
        }

        // Events recorded inside the game's update, per tick, in the order they happened.
        private static Dictionary<int, List<TraceEvent>> ByTick(TraceJournal journal, int from, int to)
        {
            var ticks = new Dictionary<int, List<TraceEvent>>();
            for (int i = 0; i < journal.Events.Count; i++)
            {
                TraceEvent item = journal.Events[i];
                if (!item.InTick || item.Isolated || item.Tick < from || item.Tick > to)
                {
                    continue;
                }

                if (!ticks.TryGetValue(item.Tick, out List<TraceEvent>? list))
                {
                    ticks[item.Tick] = list = new List<TraceEvent>();
                }

                list.Add(item);
            }

            return ticks;
        }

        private static (List<TraceEvent> Simulation, List<TraceEvent> Loading) SplitByPhase(List<TraceEvent> all)
        {
            var simulation = new List<TraceEvent>();
            var loading = new List<TraceEvent>();
            foreach (TraceEvent item in all)
            {
                if (item.Compared)
                {
                    (item.Loading ? loading : simulation).Add(item);
                }
            }

            return (simulation, loading);
        }

        // Takes out pairs of the same event of which one side was recorded during a load and the other was not.
        private static void CancelAcrossParts(List<TraceEvent> onlyHost, List<TraceEvent> onlyClient)
        {
            for (int i = 0; i < onlyHost.Count;)
            {
                int match = -1;
                for (int j = 0; j < onlyClient.Count; j++)
                {
                    if (onlyClient[j].Loading != onlyHost[i].Loading && onlyClient[j].Key == onlyHost[i].Key)
                    {
                        match = j;
                        break;
                    }
                }

                if (match < 0)
                {
                    i++;
                    continue;
                }

                onlyHost.RemoveAt(i);
                onlyClient.RemoveAt(match);
            }
        }

        private static List<TraceEvent> Suspects(TraceJournal journal, int from, int to)
        {
            var suspects = new List<TraceEvent>();
            for (int i = 0; i < journal.Events.Count; i++)
            {
                TraceEvent item = journal.Events[i];
                if (item.Suspect && item.Tick >= from && item.Tick <= to)
                {
                    suspects.Add(item);
                }
            }

            return suspects;
        }

        // Keeps both the earliest suspects (which carry sampled call stacks) and the latest ones before the divergence.
        private static void KeepEdges(List<TraceEvent> events, int max)
        {
            if (events.Count <= max)
            {
                return;
            }

            int head = (max + 1) / 2;
            int tail = max - head;
            events.RemoveRange(head, events.Count - head - tail);
        }

        /// <summary>Fills the lists with the events that have no counterpart on the other side.</summary>
        public static void Diff(
            List<TraceEvent> a, List<TraceEvent> b, bool unordered, List<TraceEvent> onlyA, List<TraceEvent> onlyB)
        {
            int prefix = 0;
            int suffix = 0;
            if (!unordered)
            {
                while (prefix < a.Count && prefix < b.Count && a[prefix].Key == b[prefix].Key)
                {
                    prefix++;
                }

                while (suffix < a.Count - prefix && suffix < b.Count - prefix
                    && a[a.Count - 1 - suffix].Key == b[b.Count - 1 - suffix].Key)
                {
                    suffix++;
                }
            }

            var left = new EventRange(a, prefix, suffix);
            var right = new EventRange(b, prefix, suffix);
            if (left.Count == 0 || right.Count == 0)
            {
                left.AppendFrom(0, onlyA);
                right.AppendFrom(0, onlyB);
                return;
            }

            // Bound the memory used by the longest common subsequence table.
            if (unordered || (long)left.Count * right.Count > MaxLcsCells)
            {
                var counts = new Dictionary<string, int>(StringComparer.Ordinal);
                AddUnmatched(left, right, onlyA, counts);
                counts.Clear();
                AddUnmatched(right, left, onlyB, counts);
                return;
            }

            Ordered(left, right, onlyA, onlyB);
        }

        // A view of a journal after trimming matching ends, without copying events.
        private readonly struct EventRange
        {
            private readonly List<TraceEvent> _events;
            private readonly int _start;

            public EventRange(List<TraceEvent> events, int prefix, int suffix)
            {
                _events = events;
                _start = prefix;
                Count = events.Count - prefix - suffix;
            }

            public int Count { get; }

            public TraceEvent this[int index] => _events[_start + index];

            public void AppendFrom(int index, List<TraceEvent> destination)
            {
                for (int i = index; i < Count; i++)
                {
                    destination.Add(this[i]);
                }
            }

            public string[] Keys()
            {
                var keys = new string[Count];
                for (int i = 0; i < Count; i++)
                {
                    keys[i] = this[i].Key;
                }

                return keys;
            }
        }

        // Compare as multisets. Consume the first matching occurrences so surplus
        // events retain their original order and their own stack sites.
        private static void AddUnmatched(
            EventRange source, EventRange other, List<TraceEvent> unmatched, Dictionary<string, int> counts)
        {
            for (int i = 0; i < other.Count; i++)
            {
                string key = other[i].Key;
                counts[key] = counts.TryGetValue(key, out int seen) ? seen + 1 : 1;
            }

            for (int i = 0; i < source.Count; i++)
            {
                TraceEvent item = source[i];
                string key = item.Key;
                if (counts.TryGetValue(key, out int left) && left > 0)
                {
                    counts[key] = left - 1;
                }
                else
                {
                    unmatched.Add(item);
                }
            }
        }

        private static void Ordered(EventRange a, EventRange b, List<TraceEvent> onlyA, List<TraceEvent> onlyB)
        {
            string[] keysA = a.Keys();
            string[] keysB = b.Keys();
            int[,] length = CommonSubsequenceLengths(keysA, keysB);
            int x = 0;
            int y = 0;
            while (x < a.Count && y < b.Count)
            {
                if (keysA[x] == keysB[y])
                {
                    x++;
                    y++;
                }
                else if (length[x + 1, y] >= length[x, y + 1])
                {
                    // Prefer the first journal on ties to keep the diagnosis stable.
                    onlyA.Add(a[x++]);
                }
                else
                {
                    onlyB.Add(b[y++]);
                }
            }

            a.AppendFrom(x, onlyA);
            b.AppendFrom(y, onlyB);
        }

        private static int[,] CommonSubsequenceLengths(string[] a, string[] b)
        {
            var length = new int[a.Length + 1, b.Length + 1];
            for (int i = a.Length - 1; i >= 0; i--)
            {
                for (int j = b.Length - 1; j >= 0; j--)
                {
                    length[i, j] = a[i] == b[j]
                        ? length[i + 1, j + 1] + 1
                        : Math.Max(length[i + 1, j], length[i, j + 1]);
                }
            }

            return length;
        }
    }
}
