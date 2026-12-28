using System;
using System.Collections.Generic;
using System.Globalization;

namespace SyncGuard.Logic
{
    public static partial class SessionEndReport
    {
        private const string DisconnectMarker = "OnDisconnected() cause=";
        private const string RejoinMarker = "the connection broke (";
        private const string StopMarker = "[NetGame.StopPlaying]";
        private const string PlayerLeftMarker = "[OnPlayerLeftRoom]";

        private static List<int> ScanMarkers(LogLine[] lines, LogFindings findings)
        {
            var markers = new List<int>();
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Text;
                if (i < 3 && line.StartsWith(HeaderPrefix, StringComparison.Ordinal))
                {
                    findings.PreviousRun = line.IndexOf(" previous-run=1", StringComparison.Ordinal) >= 0;
                    findings.EndedAtTick = Number(line, " ended=");
                    continue;
                }

                if (lines[i].Time >= 0)
                {
                    findings.LastTime = lines[i].Clock;
                }

                bool crash = IsCrash(line);
                findings.Crashed |= crash;
                if (crash || IsEndLine(line) || IsSessionEvent(line))
                {
                    markers.Add(i);
                }
            }

            return markers;
        }

        private static bool IsCrash(string line) =>
            line.IndexOf("Crash!!!", StringComparison.Ordinal) >= 0
            || line.IndexOf("OUTPUTTING STACK TRACE", StringComparison.Ordinal) >= 0
            || line.IndexOf("Caught fatal signal", StringComparison.Ordinal) >= 0;

        private static bool IsSessionEvent(string line) =>
            line.IndexOf("[Stall]", StringComparison.Ordinal) >= 0
            || line.IndexOf("[Desync] SERIOUS", StringComparison.Ordinal) >= 0
            || line.IndexOf("[Desync] POTENTIAL", StringComparison.Ordinal) >= 0
            || line.IndexOf("Left the room.", StringComparison.Ordinal) >= 0;

        private static bool IsEndLine(string line) =>
            line.IndexOf(DisconnectMarker, StringComparison.Ordinal) >= 0
            || line.IndexOf(RejoinMarker, StringComparison.Ordinal) >= 0
            || line.IndexOf(StopMarker, StringComparison.Ordinal) >= 0
            || line.IndexOf(PlayerLeftMarker, StringComparison.Ordinal) >= 0;

        private static void RecordMarker(LogFindings findings, string line)
        {
            string display = Shorten(line);
            findings.Lines.Add(display);

            // Prefer the network callback over a hint logged during a rejoin attempt.
            findings.DisconnectCause = WordAfter(line, DisconnectMarker)
                ?? findings.DisconnectCause
                ?? WordAfter(line, RejoinMarker);
            if (line.IndexOf(StopMarker, StringComparison.Ordinal) >= 0)
            {
                // The first stop explains the break. Later stops can just be cleanup.
                findings.StopReason ??= WordAfter(line, "reason=");
            }

            findings.PlayerLeft |= line.IndexOf(PlayerLeftMarker, StringComparison.Ordinal) >= 0;
            if (line.IndexOf("[Stall]", StringComparison.Ordinal) >= 0 && line.IndexOf("while loading", StringComparison.Ordinal) < 0)
            {
                double seconds = Seconds(line);
                if (seconds > findings.LongestStall)
                {
                    findings.LongestStall = seconds;
                    findings.StallLine = display;
                }
            }
        }

        // Count only exceptions from the minute leading up to the end.
        private static void CountExceptions(LogFindings findings, LogLine[] lines, SessionWindow window)
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal);
            int limit = window.First >= 0 ? window.First : lines.Length;
            for (int i = 0; i < limit; i++)
            {
                LogLine line = lines[i];
                if (line.Text.IndexOf("][Exception]:", StringComparison.Ordinal) < 0)
                {
                    continue;
                }

                if (window.ReferenceTime >= 0 && line.Time >= 0 && Earlier(line.Time, window.ReferenceTime) > MinuteSeconds)
                {
                    continue;
                }

                string key = ExceptionKey(lines, i);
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

        private static string ExceptionKey(LogLine[] lines, int index)
        {
            string what = string.Empty;
            string where = string.Empty;
            for (int i = index + 1; i < lines.Length && i <= index + 6; i++)
            {
                string next = lines[i].Text.Trim();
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

            return (what.Length > 0 ? what : "?") + (where.Length > 0 ? " @ " + where : string.Empty);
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

        private static string? WordAfter(string line, string marker)
        {
            int at = line.IndexOf(marker, StringComparison.Ordinal);
            if (at < 0)
            {
                return null;
            }

            int start = at + marker.Length;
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
