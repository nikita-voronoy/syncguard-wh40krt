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
            Dictionary<int, List<TraceEvent>> hostTicks = ByTick(host, verdict.FromTick, verdict.ToTick);
            Dictionary<int, List<TraceEvent>> clientTicks = ByTick(client, verdict.FromTick, verdict.ToTick);

            var ticks = new SortedSet<int>(hostTicks.Keys);
            ticks.UnionWith(clientTicks.Keys);
            var none = new List<TraceEvent>();
            foreach (int tick in ticks)
            {
                List<TraceEvent> hostAll = hostTicks.TryGetValue(tick, out List<TraceEvent>? h) ? h : none;
                List<TraceEvent> clientAll = clientTicks.TryGetValue(tick, out List<TraceEvent>? c) ? c : none;
                List<TraceEvent> hostCompared = Select(hostAll);
                List<TraceEvent> clientCompared = Select(clientAll);
                if (hostCompared.Count == 0 && clientCompared.Count == 0)
                {
                    continue;
                }

                // Simulation steps must match event for event. A load creates the same things on
                // every machine, but what finishes first there depends on the disk.
                var difference = new TickDifference { Tick = tick };
                Diff(Part(hostCompared, loading: false), Part(clientCompared, loading: false), false, difference.OnlyHost, difference.OnlyClient);
                int ordered = difference.OnlyHost.Count + difference.OnlyClient.Count;
                Diff(Part(hostCompared, loading: true), Part(clientCompared, loading: true), true, difference.OnlyHost, difference.OnlyClient);

                // The same step can carry the loading mark on one machine only. Seen live: the machine
                // that writes a save is inside a loading process for that moment, so the commands of
                // that tick are marked there and nowhere else, and one command looked like two
                // differences an hour before the real one. Such a pair is one event.
                if (CancelAcrossParts(difference.OnlyHost, difference.OnlyClient) > 0)
                {
                    ordered = CountOutsideLoading(difference.OnlyHost) + CountOutsideLoading(difference.OnlyClient);
                }

                if (difference.OnlyHost.Count == 0 && difference.OnlyClient.Count == 0)
                {
                    continue;
                }

                difference.Loading = ordered == 0;

                verdict.DifferingTicks++;
                if (verdict.Differences.Count < maxDetailed)
                {
                    difference.HostTick = hostAll;
                    difference.ClientTick = clientAll;
                    verdict.Differences.Add(difference);
                }
            }

            int anchor = verdict.FirstTick >= 0 ? verdict.FirstTick : verdict.ToTick;
            if (verdict.FirstTick >= 0)
            {
                for (int i = 0; i < host.Events.Count; i++)
                {
                    TraceEvent item = host.Events[i];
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

            // What both machines did alike from outside the simulation cannot be what set them apart.
            List<TraceEvent> hostSuspects = Suspects(host, anchor - suspectTicks, anchor);
            List<TraceEvent> clientSuspects = Suspects(client, anchor - suspectTicks, anchor);
            Diff(hostSuspects, clientSuspects, true, verdict.HostSuspects, verdict.ClientSuspects);
            verdict.SuspectsOnBoth = hostSuspects.Count - verdict.HostSuspects.Count;
            verdict.TotalHostSuspects = verdict.HostSuspects.Count;
            verdict.TotalClientSuspects = verdict.ClientSuspects.Count;
            KeepEdges(verdict.HostSuspects, maxSuspects);
            KeepEdges(verdict.ClientSuspects, maxSuspects);
            return verdict;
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

        private static List<TraceEvent> Select(List<TraceEvent> all)
        {
            var compared = new List<TraceEvent>(all.Count);
            for (int i = 0; i < all.Count; i++)
            {
                if (all[i].Compared)
                {
                    compared.Add(all[i]);
                }
            }

            return compared;
        }

        private static List<TraceEvent> Part(List<TraceEvent> events, bool loading)
        {
            var part = new List<TraceEvent>();
            for (int i = 0; i < events.Count; i++)
            {
                if (events[i].Loading == loading)
                {
                    part.Add(events[i]);
                }
            }

            return part;
        }

        // Takes out pairs of the same event of which one side was recorded during a load and the other was not.
        private static int CancelAcrossParts(List<TraceEvent> onlyHost, List<TraceEvent> onlyClient)
        {
            int cancelled = 0;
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
                cancelled++;
            }

            return cancelled;
        }

        private static int CountOutsideLoading(List<TraceEvent> events)
        {
            int count = 0;
            for (int i = 0; i < events.Count; i++)
            {
                if (!events[i].Loading)
                {
                    count++;
                }
            }

            return count;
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
        public static void Diff(List<TraceEvent> a, List<TraceEvent> b, bool unordered, List<TraceEvent> onlyA, List<TraceEvent> onlyB)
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

            int n = a.Count - prefix - suffix;
            int m = b.Count - prefix - suffix;
            if (n == 0 && m == 0)
            {
                return;
            }

            if (unordered || (long)n * m > MaxLcsCells)
            {
                Unordered(a, prefix, n, b, prefix, m, onlyA, onlyB);
                return;
            }

            // Longest common subsequence of the two middles; what is not on it has no counterpart.
            var keysA = new string[n];
            var keysB = new string[m];
            for (int i = 0; i < n; i++)
            {
                keysA[i] = a[prefix + i].Key;
            }

            for (int j = 0; j < m; j++)
            {
                keysB[j] = b[prefix + j].Key;
            }

            var length = new int[n + 1, m + 1];
            for (int i = n - 1; i >= 0; i--)
            {
                for (int j = m - 1; j >= 0; j--)
                {
                    length[i, j] = keysA[i] == keysB[j] ? length[i + 1, j + 1] + 1 : Math.Max(length[i + 1, j], length[i, j + 1]);
                }
            }

            int x = 0;
            int y = 0;
            while (x < n && y < m)
            {
                if (keysA[x] == keysB[y])
                {
                    x++;
                    y++;
                }
                else if (length[x + 1, y] >= length[x, y + 1])
                {
                    onlyA.Add(a[prefix + x]);
                    x++;
                }
                else
                {
                    onlyB.Add(b[prefix + y]);
                    y++;
                }
            }

            for (; x < n; x++)
            {
                onlyA.Add(a[prefix + x]);
            }

            for (; y < m; y++)
            {
                onlyB.Add(b[prefix + y]);
            }
        }

        private static void Unordered(
            List<TraceEvent> a, int startA, int countA, List<TraceEvent> b, int startB, int countB,
            List<TraceEvent> onlyA, List<TraceEvent> onlyB)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int j = 0; j < countB; j++)
            {
                string key = b[startB + j].Key;
                counts[key] = counts.TryGetValue(key, out int seen) ? seen + 1 : 1;
            }

            for (int i = 0; i < countA; i++)
            {
                string key = a[startA + i].Key;
                if (counts.TryGetValue(key, out int left) && left > 0)
                {
                    counts[key] = left - 1;
                }
                else
                {
                    onlyA.Add(a[startA + i]);
                }
            }

            counts.Clear();
            for (int i = 0; i < countA; i++)
            {
                string key = a[startA + i].Key;
                counts[key] = counts.TryGetValue(key, out int seen) ? seen + 1 : 1;
            }

            for (int j = 0; j < countB; j++)
            {
                string key = b[startB + j].Key;
                if (counts.TryGetValue(key, out int left) && left > 0)
                {
                    counts[key] = left - 1;
                }
                else
                {
                    onlyB.Add(b[startB + j]);
                }
            }
        }
    }
}
