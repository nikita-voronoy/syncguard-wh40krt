using System;
using System.Collections.Generic;

namespace SyncGuard.Logic
{
    public static partial class TraceReport
    {
        // The log and the full report share the same explanation. Keep the likely cause
        // even when only the first few supporting lines fit in the log.
        private static List<string> Conclude(
            TraceVerdict verdict, string hostName, string clientName, Translations strings,
            TraceJournal? host = null, TraceJournal? client = null, int evidenceLimit = int.MaxValue)
        {
            TickDifference first = verdict.Differences[0];
            var lines = new List<string>();
            var (extraIds, fromHost) = ExtraOrphanIds(first);
            if (extraIds.Count > 0)
            {
                AddIdShift(lines, extraIds, fromHost ? hostName : clientName, fromHost ? clientName : hostName,
                    fromHost ? host : client, strings);
            }
            else
            {
                AddEventDifference(lines, first, hostName, clientName, strings);
            }

            string? foreign = Foreign(first.OnlyHost, host) ?? Foreign(first.OnlyClient, client);
            if (foreign != null)
            {
                lines.Add(strings.Format(TraceText.ExternalCode, foreign));
            }

            int hostSuspectCount = verdict.TotalHostSuspects > 0 ? verdict.TotalHostSuspects : verdict.HostSuspects.Count;
            int clientSuspectCount = verdict.TotalClientSuspects > 0 ? verdict.TotalClientSuspects : verdict.ClientSuspects.Count;
            if (hostSuspectCount + clientSuspectCount > 0)
            {
                lines.Add(strings.Format(TraceText.OutsideChangeCounts, hostName, hostSuspectCount, clientName, clientSuspectCount));
            }

            if (lines.Count > evidenceLimit)
            {
                lines.RemoveRange(evidenceLimit, lines.Count - evidenceLimit);
            }

            if (LikelyCause(first, verdict, out TraceEvent cause, out bool onHost))
            {
                string? stack = (onHost ? host : client)?.Stack(cause.Site);
                lines.Add(strings.Format(TraceText.LikelyCause, onHost ? hostName : clientName, cause.Tick, Short(cause),
                    stack != null ? strings.Format(TraceText.CauseSource, Origin(stack)) : string.Empty));
            }

            return lines;
        }

        // Extra IDs matter only when they explain the first divergence. An earlier
        // difference in the simulation can itself change how many IDs get drawn.
        private static (List<TraceEvent> Ids, bool FromHost) ExtraOrphanIds(TickDifference first)
        {
            List<TraceEvent> host = OrphanIds(first.HostTick);
            List<TraceEvent> client = OrphanIds(first.ClientTick);
            if (host.Count == client.Count)
            {
                return (new List<TraceEvent>(), false);
            }

            bool fromHost = host.Count > client.Count;
            List<TraceEvent> extra = fromHost ? Extra(host, client) : Extra(client, host);
            if (!first.Loading && extra.Count > 0)
            {
                List<TraceEvent> taker = fromHost ? first.HostTick : first.ClientTick;
                List<TraceEvent> other = fromHost ? first.ClientTick : first.HostTick;
                if (!OrphanStartsDivergence(taker, other, extra[0]))
                {
                    extra.Clear();
                }
            }

            return (extra, fromHost);
        }

        private static void AddIdShift(
            List<string> lines, List<TraceEvent> extra, string taker, string other, TraceJournal? journal, Translations strings)
        {
            var ids = new List<string>();
            string? stack = null;
            foreach (TraceEvent item in extra)
            {
                ids.Add(IdOf(item));
                stack ??= journal?.Stack(item.Site);
            }

            lines.Add(strings.Format(TraceText.ExtraIds, taker, extra.Count, other, string.Join(", ", ids)));
            lines.Add(strings.Get(TraceText.IdShift));
            if (journal != null)
            {
                lines.Add(stack != null
                    ? strings.Format(TraceText.IdSource, Origin(stack))
                    : strings.Get(TraceText.NoIdStack));
            }
        }

        private static void AddEventDifference(
            List<string> lines, TickDifference first, string hostName, string clientName, Translations strings)
        {
            if (first.OnlyClient.Count == 0)
            {
                lines.Add(strings.Format(TraceText.ExclusiveEvent, hostName, clientName, Short(first.OnlyHost[0])));
                return;
            }
            if (first.OnlyHost.Count == 0)
            {
                lines.Add(strings.Format(TraceText.ExclusiveEvent, clientName, hostName, Short(first.OnlyClient[0])));
                return;
            }

            TraceEvent host = first.OnlyHost[0];
            TraceEvent client = first.OnlyClient[0];
            if (host.Key == client.Key)
            {
                lines.Add(strings.Format(TraceText.EventOrder, Short(host)));
                return;
            }

            string subject = Subject(host);
            if (subject != Subject(client))
            {
                lines.Add(strings.Format(TraceText.DifferentEvents, hostName, Short(host), clientName, Short(client)));
                return;
            }

            lines.Add(strings.Format(TraceText.DifferentValues, subject));
            string fields = DifferentFields(host.Text, client.Text, hostName, clientName);
            if (fields.Length > 0)
            {
                lines.Add(fields);
            }

            foreach (string calculation in DifferentCalculations(first, hostName, clientName))
            {
                lines.Add(strings.Format(TraceText.EarlierCalculation, calculation));
            }

            lines.Add(strings.Get(TraceText.EarlierInputs));
        }

        // Ids drawn on a tick that no fact or entity recorded on that tick carries.
        private static List<TraceEvent> OrphanIds(List<TraceEvent> tick)
        {
            var orphans = new List<TraceEvent>();
            foreach (TraceEvent item in tick)
            {
                if (item.Kind != TraceKind.Uuid || !item.Compared)
                {
                    continue;
                }

                string id = IdOf(item);
                if (id.Length < 8)
                {
                    continue;
                }

                string mark = "#" + id.Substring(0, 8);
                bool carried = false;
                foreach (TraceEvent other in tick)
                {
                    if (other.Kind != TraceKind.Uuid && other.Text != null && other.Text.IndexOf(mark, StringComparison.Ordinal) >= 0)
                    {
                        carried = true;
                        break;
                    }
                }

                if (!carried)
                {
                    orphans.Add(item);
                }
            }

            return orphans;
        }

        // The orphans of one machine that the other does not have, earliest first, as many as it has more.
        private static List<TraceEvent> Extra(List<TraceEvent> more, List<TraceEvent> fewer)
        {
            var known = new HashSet<string>(StringComparer.Ordinal);
            foreach (TraceEvent item in fewer)
            {
                known.Add(IdOf(item));
            }

            var extra = new List<TraceEvent>();
            foreach (TraceEvent item in more)
            {
                if (!known.Contains(IdOf(item)) && extra.Count < more.Count - fewer.Count)
                {
                    extra.Add(item);
                }
            }

            return extra;
        }

        // True when nothing in the compared simulation diverged on this tick before the first extra orphan id was drawn.
        private static bool OrphanStartsDivergence(List<TraceEvent> takerTick, List<TraceEvent> otherTick, TraceEvent firstOrphan)
        {
            int otherAt = 0;
            for (int i = 0; i < takerTick.Count; i++)
            {
                TraceEvent item = takerTick[i];
                if (!item.Compared)
                {
                    continue;
                }

                if (item.Kind == firstOrphan.Kind && item.Text == firstOrphan.Text)
                {
                    return true;
                }

                while (otherAt < otherTick.Count && !otherTick[otherAt].Compared)
                {
                    otherAt++;
                }

                if (otherAt >= otherTick.Count || otherTick[otherAt].Key != item.Key)
                {
                    return false;
                }

                otherAt++;
            }

            return false;
        }

        // "GlobalUuid 55073f9261d0" -> "55073f9261d0"
        private static string IdOf(TraceEvent item)
        {
            string text = item.Text ?? string.Empty;
            int space = text.LastIndexOf(' ');
            return space >= 0 ? text.Substring(space + 1) : text;
        }

        // Calculations of the differing tick that both machines made about the same thing with another result.
        private static List<string> DifferentCalculations(TickDifference first, string hostName, string clientName)
        {
            var found = new List<string>();
            var used = new HashSet<int>();
            foreach (TraceEvent mine in first.HostTick)
            {
                if (mine.Kind != TraceKind.Calc || found.Count >= 4)
                {
                    continue;
                }

                for (int i = 0; i < first.ClientTick.Count; i++)
                {
                    TraceEvent theirs = first.ClientTick[i];
                    if (theirs.Kind != TraceKind.Calc || used.Contains(i) || Subject(theirs) != Subject(mine))
                    {
                        continue;
                    }

                    used.Add(i);
                    if (theirs.Text != mine.Text)
                    {
                        string fields = DifferentFields(mine.Text, theirs.Text, hostName, clientName);
                        found.Add(Subject(mine) + (fields.Length > 0 ? ": " + fields : string.Empty));
                    }

                    break;
                }
            }

            return found;
        }

        // The latest change from outside the simulation, on either machine, that names an entity of the first differing event.
        private static bool LikelyCause(TickDifference first, TraceVerdict verdict, out TraceEvent cause, out bool onHost)
        {
            cause = default;
            onHost = false;
            var labels = new List<string>();
            if (first.OnlyHost.Count > 0)
            {
                labels.AddRange(Labels(first.OnlyHost[0].Text));
            }

            if (first.OnlyClient.Count > 0)
            {
                labels.AddRange(Labels(first.OnlyClient[0].Text));
            }

            bool found = false;
            for (int side = 0; side < 2; side++)
            {
                List<TraceEvent> suspects = side == 0 ? verdict.HostSuspects : verdict.ClientSuspects;
                for (int i = suspects.Count - 1; i >= 0; i--)
                {
                    TraceEvent item = suspects[i];
                    if (item.Tick > first.Tick || (found && item.Tick <= cause.Tick) || !Mentions(item.Text, labels))
                    {
                        continue;
                    }

                    cause = item;
                    onHost = side == 0;
                    found = true;
                    break;
                }
            }

            return found;
        }

        private static bool Mentions(string? text, List<string> labels)
        {
            if (text == null)
            {
                return false;
            }

            foreach (string label in labels)
            {
                if (text.IndexOf(label, StringComparison.Ordinal) >= 0)
                {
                    return true;
                }
            }

            return false;
        }

        // The names of entities in an event's text: Type[Blueprint]#id.
        private static List<string> Labels(string? text)
        {
            var labels = new List<string>();
            if (text == null)
            {
                return labels;
            }

            int at = 0;
            while (at < text.Length)
            {
                int close = text.IndexOf("]#", at, StringComparison.Ordinal);
                if (close < 0)
                {
                    break;
                }

                int open = text.LastIndexOf('[', close);
                int start = open;
                while (start > 0 && (char.IsLetterOrDigit(text[start - 1]) || text[start - 1] == '_'))
                {
                    start--;
                }

                int end = close + 2;
                while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '-'))
                {
                    end++;
                }

                if (open >= at && start < open && end > close + 2)
                {
                    string label = text.Substring(start, end - start);
                    if (!labels.Contains(label))
                    {
                        labels.Add(label);
                    }
                }

                at = close + 2;
            }

            return labels;
        }

        // The part of a call stack that says who did it: the frame of a mod if there is one, else the nearest game code.
        private static string Origin(string stack)
        {
            string? foreign = ForeignFrame(stack);
            if (foreign != null)
            {
                return foreign;
            }

            var shown = new List<string>();
            foreach (string frame in stack.Split(new[] { " <- " }, StringSplitOptions.RemoveEmptyEntries))
            {
                // The generated copy of a patched method repeats the name of the frame next to it.
                if (frame.IndexOf("DMD<", StringComparison.Ordinal) >= 0)
                {
                    continue;
                }

                shown.Add(frame);
                if (shown.Count == 5)
                {
                    break;
                }
            }

            return string.Join(" <- ", shown);
        }
    }
}
