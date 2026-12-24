using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SyncGuard.Logic
{
    public static partial class TraceReport
    {
        // What the first difference means, in words.
        private static List<string> Conclude(
            TickDifference first, TraceVerdict verdict, TraceJournal? host, TraceJournal? client, string hostName, string clientName, bool russian)
        {
            var lines = new List<string>();
            List<TraceEvent> hostOrphans = OrphanIds(first.HostTick);
            List<TraceEvent> clientOrphans = OrphanIds(first.ClientTick);
            bool hostTook = hostOrphans.Count > clientOrphans.Count;
            List<TraceEvent> extra = hostOrphans.Count != clientOrphans.Count
                ? Extra(hostTook ? hostOrphans : clientOrphans, hostTook ? clientOrphans : hostOrphans)
                : new List<TraceEvent>();
            if (extra.Count > 0 && (first.Loading
                || OrphanStartsDivergence(hostTook ? first.HostTick : first.ClientTick, hostTook ? first.ClientTick : first.HostTick, extra[0])))
            {
                // The commonest way two machines part: one of them takes ids from the synchronized stream for
                // something that is not part of the shared game, and from then on every new id differs.
                string taker = hostTook ? hostName : clientName;
                string other = hostTook ? clientName : hostName;
                var ids = new List<string>();
                string? stack = null;
                foreach (TraceEvent item in extra)
                {
                    ids.Add(IdOf(item));
                    stack ??= (hostTook ? host : client)?.Stack(item.Site);
                }

                lines.Add(T(
                    russian,
                    taker + " took " + extra.Count + " more id(s) from the synchronized id stream than " + other
                        + ", and nothing that was recorded there carries them: " + string.Join(", ", ids) + ".",
                    "На машине " + taker + " из общего потока идентификаторов взято на " + extra.Count + " больше, чем на машине " + other
                        + ", и ни один записанный там объект их не получил: " + string.Join(", ", ids) + "."));
                lines.Add(T(
                    russian,
                    "From there on every new id differs between the machines; the buffs and other events listed below as being on one machine only are that shift, not separate differences.",
                    "С этого места все новые идентификаторы на двух машинах разные; баффы и прочие события, перечисленные ниже как «только на одной машине», — это тот же сдвиг, а не отдельные расхождения."));
                if (host != null || client != null)
                {
                    lines.Add(stack != null
                        ? T(russian, "The code that took them: ", "Код, который их взял: ") + Origin(stack)
                        : T(russian, "No call stack was recorded for them.", "Стек вызовов для них не записан."));
                }
            }
            else if (first.OnlyClient.Count == 0)
            {
                lines.Add(T(russian, "Something happened on " + hostName + " that did not happen on " + clientName + ": ",
                    "На машине " + hostName + " произошло то, чего не было на машине " + clientName + ": ") + Short(first.OnlyHost[0]));
            }
            else if (first.OnlyHost.Count == 0)
            {
                lines.Add(T(russian, "Something happened on " + clientName + " that did not happen on " + hostName + ": ",
                    "На машине " + clientName + " произошло то, чего не было на машине " + hostName + ": ") + Short(first.OnlyClient[0]));
            }
            else if (first.OnlyHost[0].Key == first.OnlyClient[0].Key)
            {
                lines.Add(T(russian, "The same events happened in a different order on this tick, starting at: ",
                    "Одни и те же события на этом тике произошли в разном порядке, начиная с: ") + Short(first.OnlyHost[0]));
            }
            else if (Subject(first.OnlyHost[0]) == Subject(first.OnlyClient[0]))
            {
                lines.Add(T(russian, "The same step gave different numbers: ", "Один и тот же шаг дал разные числа: ") + Subject(first.OnlyHost[0]));
                string fields = DifferentFields(first.OnlyHost[0].Text, first.OnlyClient[0].Text, hostName, clientName);
                if (fields.Length > 0)
                {
                    lines.Add(fields);
                }

                foreach (string calculation in DifferentCalculations(first, hostName, clientName))
                {
                    lines.Add(T(russian, "A calculation before it had already come out differently: ", "Расчёт перед ним уже дал разное: ") + calculation);
                }

                lines.Add(T(
                    russian,
                    "So the inputs of that step had diverged earlier, without the game noticing (stat modifiers are not part of its check). Look at section 3 and at the units' stats in both reports.",
                    "Значит, входные данные этого шага разошлись раньше, незаметно для сверки игры (модификаторы характеристик в неё не входят). Смотрите раздел 3 и характеристики юнитов в обоих отчётах."));
            }
            else
            {
                lines.Add(T(russian, "From here the two machines ran differently: ", "С этого места машины пошли разными путями: ")
                    + hostName + ": " + Short(first.OnlyHost[0]) + "; " + clientName + ": " + Short(first.OnlyClient[0]));
            }

            string? foreign = Foreign(first.OnlyHost, host) ?? Foreign(first.OnlyClient, client);
            if (foreign != null)
            {
                lines.Add(T(russian, "The call stack contains code that is not the game's: ", "В стеке вызовов есть код не из игры: ") + foreign);
            }

            int hostSuspectCount = verdict.TotalHostSuspects > 0 ? verdict.TotalHostSuspects : verdict.HostSuspects.Count;
            int clientSuspectCount = verdict.TotalClientSuspects > 0 ? verdict.TotalClientSuspects : verdict.ClientSuspects.Count;
            if (hostSuspectCount + clientSuspectCount > 0)
            {
                lines.Add(T(
                    russian,
                    "Before that, shared state was changed outside the simulation on one machine only: " + hostName + " "
                        + hostSuspectCount + " time(s), " + clientName + " " + clientSuspectCount + " time(s) (section 3).",
                    "До этого общее состояние менялось вне симуляции только на одной машине: " + hostName + " — " + hostSuspectCount
                        + " раз, " + clientName + " — " + clientSuspectCount + " раз (раздел 3)."));
            }

            if (LikelyCause(first, verdict, out TraceEvent cause, out bool onHost))
            {
                string where = (onHost ? hostName : clientName) + T(russian, ", tick ", ", тик ") + cause.Tick;
                string? stack = (onHost ? host : client)?.Stack(cause.Site);
                lines.Add(T(
                    russian,
                    LikelyCauseEnglish + ": a change from outside the simulation that touched the same unit (" + where + "): ",
                    LikelyCauseRussian + ": изменение вне симуляции, затронувшее того же юнита (" + where + "): ") + Short(cause)
                    + (stack != null ? T(russian, "; code: ", "; код: ") + Origin(stack) : string.Empty));
            }

            return lines;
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
