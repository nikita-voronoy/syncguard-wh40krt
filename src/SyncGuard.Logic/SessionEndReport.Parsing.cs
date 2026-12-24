using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SyncGuard.Logic
{
    public static partial class SessionEndReport
    {
        // Exceptions the game logged in the minute before the session ended, by what threw.
        private static void CountExceptions(LogFindings findings, string[] lines, double[] times, int endIndex, double endTime)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            int limit = endIndex >= 0 ? endIndex : lines.Length;
            for (int i = 0; i < limit; i++)
            {
                if (lines[i].IndexOf("][Exception]:", StringComparison.Ordinal) < 0)
                {
                    continue;
                }

                if (endTime >= 0 && times[i] >= 0 && Earlier(times[i], endTime) > MinuteSeconds)
                {
                    continue;
                }

                string what = string.Empty;
                string where = string.Empty;
                for (int j = i + 1; j < lines.Length && j <= i + 6; j++)
                {
                    string next = lines[j].Trim();
                    if (next.Length == 0)
                    {
                        continue;
                    }

                    if (next.StartsWith("at ", StringComparison.Ordinal))
                    {
                        int cut = next.IndexOf('(');
                        where = cut > 3 ? next.Substring(3, cut - 3).Trim() : next.Substring(3);
                        break;
                    }

                    if (what.Length == 0 && next[0] != '[')
                    {
                        what = next.Length > 90 ? next.Substring(0, 90) : next;
                    }
                }

                string key = (what.Length > 0 ? what : "?") + (where.Length > 0 ? " @ " + where : string.Empty);
                counts[key] = counts.TryGetValue(key, out int seen) ? seen + 1 : 1;
                findings.ExceptionCount++;
            }

            var kinds = new List<KeyValuePair<string, int>>(counts);
            kinds.Sort((a, b) => b.Value != a.Value ? b.Value.CompareTo(a.Value) : string.CompareOrdinal(a.Key, b.Key));
            if (kinds.Count > MaxExceptionKinds)
            {
                kinds.RemoveRange(MaxExceptionKinds, kinds.Count - MaxExceptionKinds);
            }

            findings.Exceptions = kinds;
        }

        private static bool IsEndLine(string line)
        {
            return line.IndexOf("OnDisconnected() cause=", StringComparison.Ordinal) >= 0
                || line.IndexOf("the connection broke (", StringComparison.Ordinal) >= 0
                || line.IndexOf("[NetGame.StopPlaying]", StringComparison.Ordinal) >= 0
                || line.IndexOf("[OnPlayerLeftRoom]", StringComparison.Ordinal) >= 0;
        }

        // "[17.11.2026 04:46:46:626 - Net][Message]: ..." -> seconds since midnight, or -1 for a line without a time.
        private static double TimeOf(string line)
        {
            if (line.Length < 26 || line[0] != '[' || line[11] != ' ' || line[14] != ':' || line[17] != ':')
            {
                return -1;
            }

            if (!int.TryParse(line.Substring(12, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int hours)
                || !int.TryParse(line.Substring(15, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int minutes)
                || !int.TryParse(line.Substring(18, 2), NumberStyles.None, CultureInfo.InvariantCulture, out int seconds))
            {
                return -1;
            }

            int millis = 0;
            if (line.Length > 24 && line[20] == ':')
            {
                int.TryParse(line.Substring(21, 3), NumberStyles.None, CultureInfo.InvariantCulture, out millis);
            }

            return hours * 3600 + minutes * 60 + seconds + millis / 1000.0;
        }

        // How much earlier a time of day is than another, across midnight if need be.
        private static double Earlier(double earlier, double later)
        {
            double difference = later - earlier;
            if (difference < -12 * 3600)
            {
                return difference + 24 * 3600;
            }

            if (difference > 12 * 3600)
            {
                return difference - 24 * 3600;
            }

            return difference;
        }

        private static string? Clock(string line)
        {
            return TimeOf(line) < 0 ? null : line.Substring(12, 8);
        }

        // "[17.11.2026 04:46:46:626 - Net][Message]: text" -> "04:46:46:626  [Net] text", cut to a readable length.
        private static string Shorten(string line)
        {
            string text = line.Trim();
            if (TimeOf(line) >= 0)
            {
                int dash = line.IndexOf(" - ", 12, StringComparison.Ordinal);
                int channelEnd = dash < 0 ? -1 : line.IndexOf(']', dash);
                int textStart = channelEnd < 0 ? -1 : line.IndexOf("]: ", channelEnd, StringComparison.Ordinal);
                text = dash < 0 || channelEnd < 0 || textStart < 0
                    ? line.Substring(12)
                    : line.Substring(12, dash - 12) + "  [" + line.Substring(dash + 3, channelEnd - dash - 3) + "] " + line.Substring(textStart + 3);
            }

            return text.Length > 220 ? text.Substring(0, 220) + "..." : text;
        }

        private static string Word(string line, int start)
        {
            int end = start;
            while (end < line.Length && (char.IsLetterOrDigit(line[end]) || line[end] == '_'))
            {
                end++;
            }

            return line.Substring(start, end - start);
        }

        private static int Number(string line, string key)
        {
            int at = line.IndexOf(key, StringComparison.Ordinal);
            if (at < 0)
            {
                return -1;
            }

            int start = at + key.Length;
            int end = start;
            while (end < line.Length && (char.IsDigit(line[end]) || (end == start && line[end] == '-')))
            {
                end++;
            }

            return int.TryParse(line.Substring(start, end - start), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int value) ? value : -1;
        }

        // "[Stall] the game did not run for 11.4 s ..." -> 11.4
        private static double Seconds(string line)
        {
            int at = line.IndexOf(" for ", StringComparison.Ordinal);
            if (at < 0)
            {
                return 0;
            }

            int start = at + 5;
            int end = start;
            while (end < line.Length && (char.IsDigit(line[end]) || line[end] == '.'))
            {
                end++;
            }

            return double.TryParse(line.Substring(start, end - start), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out double value) ? value : 0;
        }
    }
}
