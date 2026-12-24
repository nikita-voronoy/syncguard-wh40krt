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
        private const double EndClusterSeconds = 5;
        private const double RejoinClusterSeconds = 195;
        private const double PreviousRunEndSeconds = 15;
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

            string[] lines = log!.Split('\n');
            var times = new double[lines.Length];
            var marks = new List<int>();
            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].TrimEnd('\r');
                lines[i] = line;
                times[i] = TimeOf(line);
                if (i < 3 && line.StartsWith(HeaderPrefix, StringComparison.Ordinal))
                {
                    findings.PreviousRun = line.IndexOf(" previous-run=1", StringComparison.Ordinal) >= 0;
                    findings.EndedAtTick = Number(line, " ended=");
                    continue;
                }

                if (times[i] >= 0)
                {
                    findings.LastTime = Clock(line);
                }

                if (line.IndexOf("Crash!!!", StringComparison.Ordinal) >= 0
                    || line.IndexOf("OUTPUTTING STACK TRACE", StringComparison.Ordinal) >= 0
                    || line.IndexOf("Caught fatal signal", StringComparison.Ordinal) >= 0)
                {
                    findings.Crashed = true;
                    marks.Add(i);
                }
                else if (IsEndLine(line) || line.IndexOf("[Stall]", StringComparison.Ordinal) >= 0
                    || line.IndexOf("[Desync] SERIOUS", StringComparison.Ordinal) >= 0 || line.IndexOf("[Desync] POTENTIAL", StringComparison.Ordinal) >= 0
                    || line.IndexOf("Left the room.", StringComparison.Ordinal) >= 0)
                {
                    marks.Add(i);
                }
            }

            FindEnd(lines, times, out int first, out int last);
            double lastLine = -1;
            for (int i = lines.Length - 1; i >= 0 && lastLine < 0; i--)
            {
                lastLine = times[i];
            }

            // The log of a run that died inside a session has no end of that session in it. Lines about
            // leaving that are not at its very end belong to some earlier session of the same run.
            bool staleEnds = false;
            if (findings.PreviousRun && last >= 0 && lastLine >= 0 && Earlier(times[last], lastLine) > PreviousRunEndSeconds)
            {
                first = -1;
                last = -1;
                staleEnds = true;
            }

            double endTime = first >= 0 ? times[first] : -1;
            if (first >= 0)
            {
                findings.EndTime = Clock(lines[first]);
                for (int i = first - 1; i >= 0; i--)
                {
                    if (times[i] >= 0)
                    {
                        findings.SilenceBefore = Earlier(times[i], endTime);
                        break;
                    }
                }
            }

            // What counts is what led up to the end; where the log has no end, what led up to its last line.
            double reference = endTime >= 0 ? endTime : lastLine;
            foreach (int index in marks)
            {
                string line = lines[index];
                bool endLine = IsEndLine(line);
                if ((staleEnds && endLine) || (first >= 0 && index > last && !endLine))
                {
                    continue;
                }

                if (reference >= 0 && times[index] >= 0 && Earlier(times[index], reference) > 2 * MinuteSeconds)
                {
                    continue;
                }

                findings.Lines.Add(Shorten(line));
                int cause = line.IndexOf("OnDisconnected() cause=", StringComparison.Ordinal);
                if (cause >= 0)
                {
                    findings.DisconnectCause = Word(line, cause + "OnDisconnected() cause=".Length);
                }
                else
                {
                    int rejoinCause = line.IndexOf("the connection broke (", StringComparison.Ordinal);
                    if (rejoinCause >= 0)
                    {
                        findings.DisconnectCause ??= Word(line, rejoinCause + "the connection broke (".Length);
                    }
                }

                int reason = line.IndexOf("[NetGame.StopPlaying]", StringComparison.Ordinal) >= 0 ? line.IndexOf("reason=", StringComparison.Ordinal) : -1;
                if (reason >= 0)
                {
                    // The first reason is the cause; a later one is the session winding down.
                    findings.StopReason ??= Word(line, reason + "reason=".Length);
                }

                if (line.IndexOf("[OnPlayerLeftRoom]", StringComparison.Ordinal) >= 0)
                {
                    findings.PlayerLeft = true;
                }

                if (line.IndexOf("[Stall]", StringComparison.Ordinal) >= 0 && line.IndexOf("while loading", StringComparison.Ordinal) < 0)
                {
                    double seconds = Seconds(line);
                    if (seconds > findings.LongestStall)
                    {
                        findings.LongestStall = seconds;
                        findings.StallLine = Shorten(line);
                    }
                }
            }

            if (findings.Lines.Count > MaxLines)
            {
                findings.Lines.RemoveRange(0, findings.Lines.Count - MaxLines);
            }

            CountExceptions(findings, lines, times, first, reference);
            return findings;
        }

        /// <summary>
        /// The part of a log that matters for the end of a session: what led up to it and a little of what
        /// followed. A game that loses a player can write megabytes of errors in the next second, so the
        /// last lines of the log are not where the end is.
        /// </summary>
        public static string Excerpt(string log, int before, int after, bool previousRun = false)
        {
            var starts = new List<int>();
            var lines = new List<string>();
            int position = 0;
            while (position < log.Length)
            {
                int end = log.IndexOf('\n', position);
                if (end < 0)
                {
                    end = log.Length;
                }

                starts.Add(position);
                lines.Add(log.Substring(position, end - position).TrimEnd('\r'));
                position = end + 1;
            }

            string[] all = lines.ToArray();
            var times = new double[all.Length];
            for (int i = 0; i < all.Length; i++)
            {
                times[i] = TimeOf(all[i]);
            }

            FindEnd(all, times, out int first, out int last);
            if (previousRun && last >= 0)
            {
                double lastLine = -1;
                for (int i = all.Length - 1; i >= 0 && lastLine < 0; i--)
                {
                    lastLine = times[i];
                }

                if (lastLine >= 0 && Earlier(times[last], lastLine) > PreviousRunEndSeconds)
                {
                    first = -1;
                }
            }
            int from;
            int to;
            if (first < 0)
            {
                // No end in sight: the log simply stops, and its last lines are what there is.
                from = Math.Max(0, log.Length - before - after);
                to = log.Length;
            }
            else
            {
                from = Math.Max(0, starts[first] - before);
                to = Math.Min(log.Length, starts[first] + after);
            }

            // Whole lines only.
            if (from > 0)
            {
                int next = log.IndexOf('\n', from);
                from = next < 0 || next + 1 > (first >= 0 ? starts[first] : log.Length) ? from : next + 1;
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

        // The end of a session is the last cluster of lines about leaving; a log can hold earlier ones too.
        private static void FindEnd(string[] lines, double[] times, out int first, out int last)
        {
            last = -1;
            for (int i = lines.Length - 1; i >= 0; i--)
            {
                if (IsEndLine(lines[i]))
                {
                    last = i;
                    break;
                }
            }

            first = last;
            for (int i = last - 1; i >= 0 && last >= 0; i--)
            {
                bool rejoinDrop = lines[i].IndexOf("the connection broke (", StringComparison.Ordinal) >= 0;
                double window = rejoinDrop ? RejoinClusterSeconds : EndClusterSeconds;
                if (times[i] >= 0 && Earlier(times[i], times[last]) > window)
                {
                    if (!rejoinDrop)
                    {
                        continue;
                    }

                    break;
                }

                if (IsEndLine(lines[i]))
                {
                    first = i;
                }
            }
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
            text.Append(strings.Get("SessionEnd.Title")).Append('\n');
            text.Append(strings.Format("SessionEnd.SessionDetails", sessionTick, hostName, clientName));
            if (client != null && client.PreviousRun)
            {
                text.Append(strings.Get("SessionEnd.ClientPreviousRun"));
            }

            if (host != null && host.PreviousRun)
            {
                text.Append(strings.Get("SessionEnd.HostPreviousRun"));
            }

            text.Append('\n').Append(strings.Get("SessionEnd.Summary"));
            foreach (string line in Conclude(host, client, hostName, clientName, strings))
            {
                text.Append("   ").Append(line).Append('\n');
            }

            AppendLog(text, client, strings.Format("SessionEnd.ClientLog", clientName), strings);
            AppendLog(text, host, strings.Format("SessionEnd.HostLog", hostName), strings);

            text.Append('\n').Append(strings.Get("SessionEnd.Journals"));
            if (verdict == null || hostJournal == null || clientJournal == null)
            {
                text.Append(strings.Get("SessionEnd.MissingJournals"));
                return text.ToString();
            }

            int hostEnd = hostJournal.Until >= 0 ? hostJournal.Until : hostJournal.LastTick;
            int clientEnd = clientJournal.Until >= 0 ? clientJournal.Until : clientJournal.LastTick;
            text.Append(strings.Format("SessionEnd.JournalEndTicks", hostEnd, clientEnd));
            if (!verdict.Comparable)
            {
                text.Append(strings.Format("SessionEnd.ComparisonFailed", verdict.Problem));
                return text.ToString();
            }

            if (verdict.FirstTick < 0)
            {
                text.Append(strings.Format("SessionEnd.MatchingEvents", verdict.FromTick, verdict.ToTick));
                return text.ToString();
            }

            int endTick = Math.Min(hostEnd, clientEnd);
            text.Append(strings.Get("SessionEnd.SimulationDiverged"));
            text.Append(TraceReport.Render(verdict, hostJournal, clientJournal, hostName, clientName, endTick, strings, sessionEnd: true));
            return text.ToString();
        }
    }
}
