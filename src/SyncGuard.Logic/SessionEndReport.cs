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
        public static string Headline(LogFindings? host, LogFindings? client, string hostName, string clientName, bool russian)
        {
            return string.Join(" | ", Conclude(host, client, hostName, clientName, russian));
        }

        public static string Render(
            LogFindings? host, LogFindings? client, TraceVerdict? verdict, TraceJournal? hostJournal, TraceJournal? clientJournal,
            string hostName, string clientName, int sessionTick, bool russian)
        {
            var text = new StringBuilder();
            text.Append(T(russian, "HOW A CO-OP SESSION ENDED", "КАК ЗАКОНЧИЛАСЬ КООПЕРАТИВНАЯ СЕССИЯ")).Append('\n');
            text.Append(T(russian, "The session had started at tick ", "Сессия началась на тике ")).Append(sessionTick)
                .Append(T(russian, ". Host: ", ". Хост: ")).Append(hostName).Append(T(russian, ". Client: ", ". Клиент: ")).Append(clientName).Append(".\n");
            if (client != null && client.PreviousRun)
            {
                text.Append(T(
                    russian,
                    "The client's log is the log of its previous run of the game: that run ended inside the session without leaving it.\n",
                    "Лог клиента взят из предыдущего запуска его игры: тот запуск закончился внутри сессии, не выйдя из неё.\n"));
            }

            if (host != null && host.PreviousRun)
            {
                text.Append(T(
                    russian,
                    "The host's log is the log of its previous run of the game: that run ended inside the session without leaving it.\n",
                    "Лог хоста взят из предыдущего запуска его игры: тот запуск закончился внутри сессии, не выйдя из неё.\n"));
            }

            text.Append('\n').Append(T(russian, "1. WHAT HAPPENED\n", "1. ЧТО ПРОИЗОШЛО\n"));
            foreach (string line in Conclude(host, client, hostName, clientName, russian))
            {
                text.Append("   ").Append(line).Append('\n');
            }

            AppendLog(text, client, T(russian, "2. IN THE CLIENT'S LOG (", "2. В ЛОГЕ КЛИЕНТА (") + clientName + ")", russian);
            AppendLog(text, host, T(russian, "3. IN THE HOST'S LOG (", "3. В ЛОГЕ ХОСТА (") + hostName + ")", russian);

            text.Append('\n').Append(T(russian, "4. EVENT JOURNALS\n", "4. ЖУРНАЛЫ СОБЫТИЙ\n"));
            if (verdict == null || hostJournal == null || clientJournal == null)
            {
                text.Append(T(
                    russian,
                    "   There are no journals of both machines to compare (recording is off on one of them, or a journal has not arrived).\n",
                    "   Журналов обеих машин для сравнения нет (на одной из них запись выключена, либо журнал не дошёл).\n"));
                return text.ToString();
            }

            text.Append(T(russian, "   The host's journal ends at tick ", "   Журнал хоста кончается на тике ")).Append(hostJournal.Until >= 0 ? hostJournal.Until : hostJournal.LastTick)
                .Append(T(russian, ", the client's at tick ", ", журнал клиента — на тике ")).Append(clientJournal.Until >= 0 ? clientJournal.Until : clientJournal.LastTick)
                .Append(".\n");
            if (!verdict.Comparable)
            {
                text.Append(T(russian, "   They could not be compared: ", "   Сравнить их не удалось: ")).Append(verdict.Problem).Append('\n');
                return text.ToString();
            }

            if (verdict.FirstTick < 0)
            {
                text.Append(T(
                    russian,
                    "   Up to the end both machines ran the same simulation: every recorded event of ticks ",
                    "   До самого конца обе машины вели одну и ту же симуляцию: все записанные события тиков "))
                    .Append(verdict.FromTick).Append("..").Append(verdict.ToTick)
                    .Append(T(russian, " is the same. The session did not break off because of a desync.\n", " совпадают. Сессия оборвалась не из-за десинка.\n"));
                return text.ToString();
            }

            int endTick = Math.Min(hostJournal.Until >= 0 ? hostJournal.Until : hostJournal.LastTick, clientJournal.Until >= 0 ? clientJournal.Until : clientJournal.LastTick);
            text.Append(T(
                russian,
                "   The simulations had already diverged before the session ended; the details follow.\n\n",
                "   Симуляции разошлись ещё до конца сессии; подробности ниже.\n\n"));
            text.Append(TraceReport.Render(verdict, hostJournal, clientJournal, hostName, clientName, endTick, russian, sessionEnd: true));
            return text.ToString();
        }

        private static string T(bool russian, string english, string russianText)
        {
            return russian ? russianText : english;
        }
    }
}
