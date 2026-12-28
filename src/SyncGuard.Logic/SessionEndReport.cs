using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SyncGuard.Logic
{
    /// <summary>
    /// Reads what two machines logged when a co-op session broke off and says, as far as the logs
    /// allow, which side dropped and why. A desync has the event journals to go by; a dropped
    /// connection is explained by the log of the machine that dropped.
    /// </summary>
    public static partial class SessionEndReport
    {
        /// <summary>The first line of a log tail that the mod sends; carries what the log itself cannot say.</summary>
        public const string HeaderPrefix = "#SyncGuard session-end ";

        private const double MinuteSeconds = 60;
        private const int MaxLines = 14;
        private const int MaxExceptionKinds = 5;

        public static string Header(int sessionTick, int endedAtTick, bool previousRun, string version)
        {
            return HeaderPrefix + "session=" + sessionTick.ToString(CultureInfo.InvariantCulture)
                + " ended=" + endedAtTick.ToString(CultureInfo.InvariantCulture)
                + " previous-run=" + (previousRun ? "1" : "0") + " version=" + version;
        }

        public static LogFindings Read(string? log)
        {
            var findings = new LogFindings();
            if (string.IsNullOrEmpty(log))
            {
                return findings;
            }

            LogLine[] lines = ReadLines(log!);
            List<int> markers = ScanMarkers(lines, findings);
            SessionWindow window = FindEnd(lines, findings.PreviousRun);
            if (window.First >= 0)
            {
                LogLine end = lines[window.First];
                findings.EndTime = end.Clock;
                double previous = TimeBefore(lines, window.First);
                if (previous >= 0)
                {
                    findings.SilenceBefore = Earlier(previous, end.Time);
                }
            }

            foreach (int index in markers)
            {
                if (window.Includes(lines[index], index))
                {
                    RecordMarker(findings, lines[index].Text);
                }
            }

            if (findings.Lines.Count > MaxLines)
            {
                findings.Lines.RemoveRange(0, findings.Lines.Count - MaxLines);
            }

            CountExceptions(findings, lines, window);
            return findings;
        }

        /// <summary>
        /// The part of a log that matters for the end of a session: what led up to it and a little of what
        /// followed. A game that loses a player can write megabytes of errors in the next second, so the
        /// last lines of the log are not where the end is.
        /// </summary>
        public static string Excerpt(string log, int before, int after, bool previousRun = false)
        {
            LogLine[] lines = ReadLines(log);
            SessionWindow window = FindEnd(lines, previousRun);
            int anchor = window.First < 0 ? log.Length : lines[window.First].Offset;
            int from;
            int to;
            if (window.First < 0)
            {
                // No end in sight: the log simply stops, and its last lines are what there is.
                from = Math.Max(0, log.Length - before - after);
                to = log.Length;
            }
            else
            {
                from = Math.Max(0, anchor - before);
                to = Math.Min(log.Length, anchor + after);
            }

            // Whole lines only.
            if (from > 0)
            {
                int next = log.IndexOf('\n', from);
                from = next < 0 || next + 1 > anchor ? from : next + 1;
            }

            if (to < log.Length)
            {
                int next = log.IndexOf('\n', to);
                to = next < 0 ? log.Length : next;
            }

            var text = new StringBuilder(to - from + 160);
            if (from > 0)
            {
                text.Append("[... ").Append(from.ToString(CultureInfo.InvariantCulture)).Append(" characters of earlier log left out ...]\n");
            }

            text.Append(log, from, to - from);
            if (to < log.Length)
            {
                text.Append("\n[... ").Append((log.Length - to).ToString(CultureInfo.InvariantCulture)).Append(" characters of later log left out ...]\n");
            }

            return text.ToString();
        }

        /// <summary>One or two lines for the game log.</summary>
        public static string Headline(LogFindings? host, LogFindings? client, string hostName, string clientName, Translations strings)
        {
            return string.Join(" | ", Conclude(host, client, hostName, clientName, strings));
        }

        public static string Render(
            LogFindings? host, LogFindings? client, TraceVerdict? verdict, TraceJournal? hostJournal, TraceJournal? clientJournal,
            string hostName, string clientName, int sessionTick, Translations strings)
        {
            var text = new StringBuilder();
            text.Append(strings.Get(SessionEndText.Title)).Append('\n');
            text.Append(strings.Format(SessionEndText.SessionDetails, sessionTick, hostName, clientName));
            if (client != null && client.PreviousRun)
            {
                text.Append(strings.Get(SessionEndText.ClientPreviousRun));
            }

            if (host != null && host.PreviousRun)
            {
                text.Append(strings.Get(SessionEndText.HostPreviousRun));
            }

            text.Append('\n').Append(strings.Get(SessionEndText.Summary));
            foreach (string line in Conclude(host, client, hostName, clientName, strings))
            {
                text.Append("   ").Append(line).Append('\n');
            }

            AppendLog(text, client, strings.Format(SessionEndText.ClientLog, clientName), strings);
            AppendLog(text, host, strings.Format(SessionEndText.HostLog, hostName), strings);

            text.Append('\n').Append(strings.Get(SessionEndText.Journals));
            if (verdict == null || hostJournal == null || clientJournal == null)
            {
                text.Append(strings.Get(SessionEndText.MissingJournals));
                return text.ToString();
            }

            int hostEnd = hostJournal.Until >= 0 ? hostJournal.Until : hostJournal.LastTick;
            int clientEnd = clientJournal.Until >= 0 ? clientJournal.Until : clientJournal.LastTick;
            text.Append(strings.Format(SessionEndText.JournalEndTicks, hostEnd, clientEnd));
            if (!verdict.Comparable)
            {
                text.Append(strings.Format(SessionEndText.ComparisonFailed, verdict.Problem));
                return text.ToString();
            }

            if (verdict.FirstTick < 0)
            {
                text.Append(strings.Format(SessionEndText.MatchingEvents, verdict.FromTick, verdict.ToTick));
                return text.ToString();
            }

            int endTick = Math.Min(hostEnd, clientEnd);
            text.Append(strings.Get(SessionEndText.SimulationDiverged));
            text.Append(TraceReport.Render(verdict, hostJournal, clientJournal, hostName, clientName, endTick, strings, sessionEnd: true));
            return text.ToString();
        }
    }
}
