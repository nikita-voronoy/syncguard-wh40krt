using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SyncGuard.Logic
{
    public static partial class TraceReport
    {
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
    }
}
