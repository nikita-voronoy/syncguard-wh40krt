using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SyncGuard.Logic
{
    /// <summary>Turns a comparison of two journals into a text a person can act on.</summary>
    public static class TraceReport
    {
        private const double SecondsPerTick = 0.05;
        private const int MaxTickLines = 60;
        private const int MaxFrames = 12;
        private const string LikelyCauseEnglish = "LIKELY CAUSE";
        private const string LikelyCauseRussian = "ВЕРОЯТНАЯ ПРИЧИНА";

        // Namespaces of the game, its engine and the runtime. A frame from anywhere else is another mod's code.
        private static readonly string[] OwnPrefixes =
        {
            "Kingmaker.", "Owlcat.", "Code.", "Core.", "Warhammer.", "RogueTrader.", "Pathfinding.", "StateHasher.",
            "UnityEngine.", "Unity.", "System.", "Mono.", "UniRx.", "MemoryPack.", "Photon.", "ExitGames.", "TMPro.",
            "DG.", "Rewired.", "Newtonsoft.", "HarmonyLib.", "MonoMod.", "SyncGuard.", "(",

            // A patched game method runs as a generated copy with this name. It says that some mod
            // patched the method, not which one; the mod's own code shows up as a frame of its own.
            "DMD<",
        };

        /// <summary>The first frame of a call stack that belongs neither to the game nor to its runtime.</summary>
        public static string? ForeignFrame(string? stack)
        {
            if (string.IsNullOrEmpty(stack))
            {
                return null;
            }

            foreach (string frame in stack!.Split(new[] { " <- " }, StringSplitOptions.RemoveEmptyEntries))
            {
                bool own = false;
                for (int i = 0; i < OwnPrefixes.Length; i++)
                {
                    if (frame.StartsWith(OwnPrefixes[i], StringComparison.Ordinal))
                    {
                        own = true;
                        break;
                    }
                }

                if (!own)
                {
                    return frame;
                }
            }

            return null;
        }

        /// <summary>One or two lines for the game log.</summary>
        /// <param name="sessionEnd">The journals were kept because the session broke off, not because the game saw a desync.</param>
        public static string Headline(TraceVerdict verdict, string hostName, string clientName, int desyncTick, bool russian, bool sessionEnd = false)
        {
            if (!verdict.Comparable)
            {
                return T(russian, "the journals could not be compared: ", "журналы не удалось сравнить: ") + verdict.Problem;
            }

            if (verdict.FirstTick < 0)
            {
                return T(
                    russian,
                    "the recorded simulation events are identical on both machines up to tick " + verdict.ToTick
                        + "; shared state changed outside the simulation on one machine only: " + verdict.HostSuspects.Count + " time(s) on "
                        + hostName + ", " + verdict.ClientSuspects.Count + " time(s) on " + clientName + ".",
                    "записанные события симуляции совпадают на обеих машинах до тика " + verdict.ToTick
                        + "; общее состояние менялось вне симуляции только на одной машине: " + hostName + " — " + verdict.HostSuspects.Count + ", "
                        + clientName + " — " + verdict.ClientSuspects.Count + ".");
            }

            TickDifference first = verdict.Differences[0];
            var text = new StringBuilder();
            text.Append(T(russian, "first difference at tick ", "первое расхождение на тике ")).Append(first.Tick)
                .Append(T(russian, ", ", ", за ")).Append(Lead(desyncTick - first.Tick, russian))
                .Append(sessionEnd ? T(russian, " before the session ended. ", " до конца сессии. ")
                    : T(russian, " before the game noticed. ", " до того, как игра заметила. "));
            // The log gets what happened and, if there is one, the likely cause; cause.txt has the rest.
            List<string> lines = Conclude(first, verdict, host: null, client: null, hostName, clientName, russian);
            for (int i = 0; i < lines.Count; i++)
            {
                if (i < 2 || lines[i].StartsWith(LikelyCauseEnglish, StringComparison.Ordinal) || lines[i].StartsWith(LikelyCauseRussian, StringComparison.Ordinal))
                {
                    text.Append(i > 0 ? " | " : string.Empty).Append(lines[i]);
                }
            }

            return text.ToString();
        }

        public static string Render(
            TraceVerdict verdict, TraceJournal host, TraceJournal client, string hostName, string clientName, int desyncTick, bool russian,
            bool sessionEnd = false)
        {
            var text = new StringBuilder();
            if (sessionEnd)
            {
                text.Append(T(russian, "EVENT JOURNALS UP TO THE END OF THE SESSION", "ЖУРНАЛЫ СОБЫТИЙ ДО КОНЦА СЕССИИ")).Append('\n');
                text.Append(T(russian, "The session ended around tick ", "Сессия закончилась около тика ")).Append(desyncTick).Append(".\n");
            }
            else
            {
                text.Append(T(russian, "CAUSE OF THE DESYNC", "ПРИЧИНА ДЕСИНКА")).Append('\n');
                text.Append(T(russian, "The game noticed the desync at tick ", "Игра заметила десинк на тике ")).Append(desyncTick).Append(".\n");
            }
            text.Append(T(russian, "Host: ", "Хост: ")).Append(hostName).Append(T(russian, ", events recorded: ", ", записано событий: "))
                .Append(host.Events.Count).Append(". ").Append(host.Note).Append('\n');
            text.Append(T(russian, "Client: ", "Клиент: ")).Append(clientName).Append(T(russian, ", events recorded: ", ", записано событий: "))
                .Append(client.Events.Count).Append(". ").Append(client.Note).Append('\n');
            AppendErrors(text, host, hostName, russian);
            AppendErrors(text, client, clientName, russian);
            if (host.Version != client.Version)
            {
                text.Append(T(
                    russian,
                    "WARNING: the two machines run different versions of the mod (" + host.Version + " and " + client.Version
                        + "). The versions may record events differently, so differences below may come from that.\n",
                    "ВНИМАНИЕ: на машинах разные версии мода (" + host.Version + " и " + client.Version
                        + "). Версии могут записывать события по-разному, так что расхождения ниже могут быть из-за этого.\n"));
            }

            if (!verdict.Comparable)
            {
                text.Append('\n').Append(T(russian, "The journals could not be compared: ", "Журналы не удалось сравнить: "))
                    .Append(verdict.Problem).Append('\n');
                return text.ToString();
            }

            text.Append(T(russian, "Compared: ticks ", "Сравнены тики ")).Append(verdict.FromTick).Append("..").Append(verdict.ToTick)
                .Append(T(russian, " (events inside the game's own update, in order).\n", " (события внутри обновления самой игры, по порядку).\n"));

            if (verdict.FirstTick < 0)
            {
                text.Append('\n').Append(T(
                    russian,
                    "1. NO DIFFERENCE IN THE SIMULATION\n   Every recorded roll, id, buff, stat modifier, spawn and command is the same on both machines.\n   The divergence is in something the recorder does not see, or it came from outside the simulation: see section 3.\n",
                    "1. В ХОДЕ СИМУЛЯЦИИ РАСХОЖДЕНИЙ НЕТ\n   Все записанные броски, идентификаторы, баффы, модификаторы характеристик, появления объектов и команды на обеих машинах одинаковы.\n   Расхождение в том, чего журнал не видит, либо пришло извне симуляции: см. раздел 3.\n"));
            }
            else
            {
                TickDifference first = verdict.Differences[0];
                text.Append('\n').Append(T(russian, "1. FIRST DIFFERENCE IN THE SIMULATION: tick ", "1. ПЕРВОЕ РАСХОЖДЕНИЕ В ХОДЕ СИМУЛЯЦИИ: тик "))
                    .Append(first.Tick).Append(T(russian, ", ", ", за ")).Append(Lead(desyncTick - first.Tick, russian))
                    .Append(sessionEnd ? T(russian, " before the session ended\n", " до конца сессии\n")
                        : T(russian, " before the game noticed\n", " до того, как игра заметила\n"));
                if (first.Loading)
                {
                    text.Append(T(russian, "   (this tick was a load; its events are matched without regard to order)\n",
                        "   (на этом тике шла загрузка; события сопоставлены без учёта порядка)\n"));
                }

                text.Append('\n');
                foreach (string line in Conclude(first, verdict, host, client, hostName, clientName, russian))
                {
                    text.Append("   ").Append(line).Append('\n');
                }

                AppendOnly(text, first.OnlyHost, host, hostName, russian);
                AppendOnly(text, first.OnlyClient, client, clientName, russian);
                AppendTick(text, first.HostTick, first.OnlyHost, first.ClientTick, hostName, first.Tick, russian);
                AppendTick(text, first.ClientTick, first.OnlyClient, first.HostTick, clientName, first.Tick, russian);

                text.Append('\n').Append(T(russian, "2. THE LAST THINGS BOTH MACHINES AGREED ON\n", "2. ПОСЛЕДНЕЕ, ЧТО СОВПАДАЛО НА ОБЕИХ МАШИНАХ\n"));
                if (verdict.Before.Count == 0)
                {
                    text.Append(T(russian, "   (nothing recorded before that tick)\n", "   (до этого тика ничего не записано)\n"));
                }

                foreach (TraceEvent item in verdict.Before)
                {
                    text.Append("   ").Append(item.Tick).Append("  [").Append(TraceCodec.Code(item.Kind)).Append("] ").Append(item.Text).Append('\n');
                }
            }

            text.Append('\n').Append(T(
                russian,
                "3. SHARED STATE CHANGED OUTSIDE THE SIMULATION, ON ONE MACHINE ONLY (the minute before)\n   The simulation never does this: it is interface code, per-frame code or another mod. A change that one machine\n   made and the other did not is where a desync usually starts.\n",
                "3. ОБЩЕЕ СОСТОЯНИЕ МЕНЯЛОСЬ ВНЕ СИМУЛЯЦИИ, ТОЛЬКО НА ОДНОЙ МАШИНЕ (за минуту до этого)\n   Сама симуляция так не делает: это код интерфейса, покадровый код или другой мод. Изменение, которое сделала одна\n   машина и не сделала другая, — то место, где десинк чаще всего начинается.\n"));
            AppendSuspects(text, verdict.HostSuspects, host, hostName, russian);
            AppendSuspects(text, verdict.ClientSuspects, client, clientName, russian);
            if (verdict.SuspectsOnBoth > 0)
            {
                text.Append('\n').Append(T(russian, "   Left out: ", "   Не показаны: ")).Append(verdict.SuspectsOnBoth)
                    .Append(T(russian, " such changes that both machines made alike.\n", " таких изменений, которые обе машины сделали одинаково.\n"));
            }

            if (verdict.Differences.Count > 1)
            {
                text.Append('\n').Append(T(russian, "4. WHAT FOLLOWED: ticks that differ in all: ", "4. ЧТО БЫЛО ДАЛЬШЕ: всего расходится тиков: "))
                    .Append(verdict.DifferingTicks).Append(T(russian, "; the next ones:\n", "; следующие:\n"));
                for (int i = 1; i < verdict.Differences.Count; i++)
                {
                    TickDifference next = verdict.Differences[i];
                    text.Append(T(russian, "   tick ", "   тик ")).Append(next.Tick).Append('\n');
                    AppendOnly(text, next.OnlyHost, host, hostName, russian);
                    AppendOnly(text, next.OnlyClient, client, clientName, russian);
                }
            }

            return text.ToString();
        }

        // A journal with holes in it must say so: what it could not record cannot be compared.
        private static void AppendErrors(StringBuilder text, TraceJournal journal, string name, bool russian)
        {
            if (journal.Errors.Count == 0)
            {
                return;
            }

            text.Append(T(russian, "The recorder of ", "Журнал машины ")).Append(name)
                .Append(T(russian, " could not write down some events:\n", " не смог записать часть событий:\n"));
            foreach (string error in journal.Errors)
            {
                text.Append("   ").Append(error).Append('\n');
            }
        }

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

        private static void AppendOnly(StringBuilder text, List<TraceEvent> events, TraceJournal journal, string name, bool russian)
        {
            if (events.Count == 0)
            {
                return;
            }

            text.Append('\n').Append(T(russian, "   Only on ", "   Только на машине ")).Append(name).Append(" (").Append(events.Count).Append("):\n");
            int shown = Math.Min(events.Count, 20);
            for (int i = 0; i < shown; i++)
            {
                AppendEvent(text, events[i], journal, "     ", russian);
            }

            if (events.Count > shown)
            {
                text.Append(T(russian, "     ... and ", "     ... и ещё ")).Append(events.Count - shown).Append('\n');
            }
        }

        private static void AppendTick(StringBuilder text, List<TraceEvent> all, List<TraceEvent> only, List<TraceEvent> other, string name, int tick, bool russian)
        {
            text.Append('\n').Append(T(russian, "   The whole tick ", "   Весь тик ")).Append(tick).Append(T(russian, " on ", " на машине "))
                .Append(name).Append(T(
                    russian,
                    " ('>' the other machine lacks it, '~' a calculation that came out differently there):\n",
                    " ('>' — этого нет на другой машине, '~' — расчёт, который там дал другое):\n"));
            var marks = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (TraceEvent item in only)
            {
                marks[item.Key] = marks.TryGetValue(item.Key, out int seen) ? seen + 1 : 1;
            }

            var calculations = new HashSet<string>(StringComparer.Ordinal);
            foreach (TraceEvent item in other)
            {
                if (item.Kind == TraceKind.Calc)
                {
                    calculations.Add(item.Key);
                }
            }

            if (all.Count == 0)
            {
                text.Append(T(russian, "     (nothing)\n", "     (ничего)\n"));
            }

            int shown = Math.Min(all.Count, MaxTickLines);
            for (int i = 0; i < shown; i++)
            {
                TraceEvent item = all[i];
                bool marked = item.Compared && marks.TryGetValue(item.Key, out int left) && left > 0;
                if (marked)
                {
                    marks[item.Key]--;
                }

                bool differs = item.Kind == TraceKind.Calc && item.InTick && !item.Frame && !calculations.Contains(item.Key);
                text.Append(marked ? "   > " : differs ? "   ~ " : "     ").Append('[').Append(TraceCodec.Code(item.Kind)).Append("] ").Append(item.Text).Append('\n');
            }

            if (all.Count > shown)
            {
                text.Append(T(russian, "     ... and ", "     ... и ещё ")).Append(all.Count - shown).Append('\n');
            }
        }

        private static void AppendSuspects(StringBuilder text, List<TraceEvent> suspects, TraceJournal journal, string name, bool russian)
        {
            text.Append('\n').Append("   ").Append(name).Append(": ");
            if (suspects.Count == 0)
            {
                text.Append(T(russian, "none recorded\n", "не записано ни одного\n"));
                return;
            }

            text.Append(suspects.Count).Append('\n');
            foreach (TraceEvent item in suspects)
            {
                text.Append("     ").Append(T(russian, "tick ", "тик ")).Append(item.Tick)
                    .Append(!item.InTick ? T(russian, " (outside the game's update)", " (вне обновления игры)")
                        : item.Copy ? T(russian, " (in the simulation, on a copy of a character that the interface keeps for itself)",
                            " (в симуляции, на копии персонажа, которую интерфейс держит для себя)")
                        : item.Frame ? T(russian, " (in a frame step of the update, not a simulation step)", " (в кадровом шаге обновления, не в шаге симуляции)")
                        : T(russian, " (inside the update, random numbers isolated)", " (внутри обновления, случайные числа изолированы)")).Append('\n');
                AppendEvent(text, item, journal, "       ", russian);
            }
        }

        private static void AppendEvent(StringBuilder text, TraceEvent item, TraceJournal journal, string indent, bool russian)
        {
            text.Append(indent).Append('[').Append(TraceCodec.Code(item.Kind)).Append("] ").Append(item.Text).Append('\n');
            string? stack = journal.Stack(item.Site);
            if (stack == null)
            {
                return;
            }

            string[] frames = stack.Split(new[] { " <- " }, StringSplitOptions.RemoveEmptyEntries);
            text.Append(indent).Append(T(russian, "    called from: ", "    вызвано из: "));
            int shown = Math.Min(frames.Length, MaxFrames);
            for (int i = 0; i < shown; i++)
            {
                if (i > 0)
                {
                    text.Append('\n').Append(indent).Append("          <- ");
                }

                text.Append(frames[i]);
            }

            if (frames.Length > shown)
            {
                text.Append(" <- ...");
            }

            text.Append('\n');
        }

        private static string? Foreign(List<TraceEvent> events, TraceJournal? journal)
        {
            if (journal == null)
            {
                return null;
            }

            foreach (TraceEvent item in events)
            {
                string? frame = ForeignFrame(journal.Stack(item.Site));
                if (frame != null)
                {
                    return frame;
                }
            }

            return null;
        }

        // The event without its numbers: "roll RuleRollChance A -> B", "rng RuleSystem", "mod+ Unit Stat None <- Buff".
        private static string Subject(TraceEvent item)
        {
            string text = item.Text ?? string.Empty;
            if (item.Kind == TraceKind.ModAdd || item.Kind == TraceKind.ModRemove)
            {
                // Format: "<Owner> <Stat> <Value>[/<Pct>%] <Descriptor> <- <Source>"
                int firstSpace = text.IndexOf(' ');
                int secondSpace = firstSpace > 0 ? text.IndexOf(' ', firstSpace + 1) : -1;
                int thirdSpace = secondSpace > 0 ? text.IndexOf(' ', secondSpace + 1) : -1;
                if (secondSpace > 0 && thirdSpace > secondSpace)
                {
                    return "[" + TraceCodec.Code(item.Kind) + "] " + text.Substring(0, secondSpace) + text.Substring(thirdSpace);
                }
            }

            int cut = text.IndexOf(" {", StringComparison.Ordinal);
            if (cut < 0)
            {
                cut = text.LastIndexOf(' ');
            }

            return "[" + TraceCodec.Code(item.Kind) + "] " + (cut > 0 ? text.Substring(0, cut) : text);
        }

        private static string Short(TraceEvent item)
        {
            string text = item.Text ?? string.Empty;
            return "[" + TraceCodec.Code(item.Kind) + "] " + (text.Length > 160 ? text.Substring(0, 160) + "..." : text);
        }

        // "{A=1,B=2}" against "{A=1,B=3}" -> "B: 2 on host, 3 on client".
        private static string DifferentFields(string hostText, string clientText, string hostName, string clientName)
        {
            Dictionary<string, string> hostFields = Fields(hostText);
            Dictionary<string, string> clientFields = Fields(clientText);
            var parts = new List<string>();
            foreach (KeyValuePair<string, string> field in hostFields)
            {
                if (clientFields.TryGetValue(field.Key, out string? other) && other != field.Value)
                {
                    parts.Add(field.Key + ": " + hostName + " " + field.Value + ", " + clientName + " " + other);
                }
            }

            return string.Join("; ", parts);
        }

        private static Dictionary<string, string> Fields(string text)
        {
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            int open = text.LastIndexOf('{');
            int close = text.LastIndexOf('}');
            if (open < 0 || close <= open)
            {
                return fields;
            }

            foreach (string pair in text.Substring(open + 1, close - open - 1).Split(','))
            {
                int equals = pair.IndexOf('=');
                if (equals > 0)
                {
                    fields[pair.Substring(0, equals).Trim()] = pair.Substring(equals + 1).Trim();
                }
            }

            return fields;
        }

        private static string Lead(int ticks, bool russian)
        {
            ticks = Math.Max(0, ticks);
            string seconds = (ticks * SecondsPerTick).ToString("0.#", CultureInfo.InvariantCulture);
            return ticks + T(russian, " ticks (", " тиков (") + seconds + T(russian, " s)", " с)");
        }

        private static string T(bool russian, string english, string russianText)
        {
            return russian ? russianText : english;
        }
    }
}
