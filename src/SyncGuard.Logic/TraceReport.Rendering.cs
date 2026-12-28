using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SyncGuard.Logic
{
    public static partial class TraceReport
    {
        private static void AppendOnly(StringBuilder text, List<TraceEvent> events, NamedJournal source, Translations strings)
        {
            if (events.Count == 0)
            {
                return;
            }

            text.Append('\n').Append(strings.Format(TraceText.ExclusiveEvents, source.Name, events.Count));
            int shown = Math.Min(events.Count, 20);
            for (int i = 0; i < shown; i++)
            {
                AppendEvent(text, events[i], source.Journal, "     ", strings);
            }

            if (events.Count > shown)
            {
                text.Append(strings.Format(TraceText.MoreEvents, events.Count - shown));
            }
        }

        private static void AppendTick(
            StringBuilder text, List<TraceEvent> all, List<TraceEvent> only, List<TraceEvent> other,
            string name, int tick, Translations strings)
        {
            text.Append('\n').Append(strings.Format(TraceText.TickDetails, tick, name));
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
                text.Append(strings.Get(TraceText.NoTickEvents));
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
                string marker = marked ? "   > " : differs ? "   ~ " : "     ";
                text.Append(marker).Append('[').Append(TraceCodec.Code(item.Kind)).Append("] ").Append(item.Text).Append('\n');
            }

            if (all.Count > shown)
            {
                text.Append(strings.Format(TraceText.MoreEvents, all.Count - shown));
            }
        }

        private static void AppendSuspects(StringBuilder text, List<TraceEvent> suspects, NamedJournal source, Translations strings)
        {
            text.Append('\n').Append("   ").Append(source.Name).Append(": ");
            if (suspects.Count == 0)
            {
                text.Append(strings.Get(TraceText.NoSuspects));
                return;
            }

            text.Append(suspects.Count).Append('\n');
            foreach (TraceEvent item in suspects)
            {
                string key = !item.InTick ? TraceText.OutsideUpdate
                    : item.Copy ? TraceText.CharacterCopy
                    : item.Frame ? TraceText.FrameStep
                    : TraceText.IsolatedRandom;
                text.Append(strings.Format(key, item.Tick));
                AppendEvent(text, item, source.Journal, "       ", strings);
            }
        }

        private static void AppendEvent(StringBuilder text, TraceEvent item, TraceJournal journal, string indent, Translations strings)
        {
            text.Append(indent).Append('[').Append(TraceCodec.Code(item.Kind)).Append("] ").Append(item.Text).Append('\n');
            string? stack = journal.Stack(item.Site);
            if (stack == null)
            {
                return;
            }

            string[] frames = stack.Split(new[] { " <- " }, StringSplitOptions.RemoveEmptyEntries);
            text.Append(indent).Append(strings.Get(TraceText.CalledFrom));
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
