using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SyncGuard.Logic
{
    /// <summary>What the tail of a game log says about the end of a co-op session.</summary>
    public sealed class LogFindings
    {
        /// <summary>The lines about the connection and the session, oldest first.</summary>
        public List<string> Lines = new List<string>();

        /// <summary>Why the network library says it disconnected, e.g. ClientTimeout.</summary>
        public string? DisconnectCause;

        /// <summary>Why the game says it stopped the session, e.g. OnDisconnected.</summary>
        public string? StopReason;

        /// <summary>The room told this machine that another player had left.</summary>
        public bool PlayerLeft;

        /// <summary>The longest time, in seconds, the game did not run shortly before the end (from the mod's own notes).</summary>
        public double LongestStall;

        public string? StallLine;

        /// <summary>The engine's own crash banner is in the log.</summary>
        public bool Crashed;

        /// <summary>Time of day of the first line that belongs to the end of the session.</summary>
        public string? EndTime;

        /// <summary>Time of day of the last line of the log.</summary>
        public string? LastTime;

        /// <summary>How long the log had been silent when the session ended, in seconds.</summary>
        public double SilenceBefore;

        /// <summary>What threw during the minute before the end, most frequent first.</summary>
        public List<KeyValuePair<string, int>> Exceptions = new List<KeyValuePair<string, int>>();

        public int ExceptionCount;

        /// <summary>The sender's game was not running any more when the log was collected: this is the log of its previous run.</summary>
        public bool PreviousRun;

        /// <summary>The tick the session ended at, as the sender saw it; -1 when unknown.</summary>
        public int EndedAtTick = -1;
    }

    /// <summary>
    /// Reads what two machines logged when a co-op session broke off and says, as far as the logs
    /// allow, which side dropped and why. A desync has the event journals to go by; a dropped
    /// connection is explained by the log of the machine that dropped.
    /// </summary>
    public static class SessionEndReport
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

        // What can be said for certain, in the order of how much it explains.
        private static List<string> Conclude(LogFindings? host, LogFindings? client, string hostName, string clientName, bool russian)
        {
            var lines = new List<string>();
            if (client == null)
            {
                lines.Add(T(
                    russian,
                    "The log of " + clientName + " has not arrived yet. It comes when that player joins this host's room again (with mod version 0.6.1 or newer), and this file is then written anew.",
                    "Лог машины " + clientName + " ещё не получен. Он придёт, когда этот игрок снова войдёт в комнату к этому хосту (с модом версии 0.6.1 или новее), и этот файл будет записан заново."));
            }
            else if (client.Crashed)
            {
                lines.Add(T(russian, "The game of " + clientName + " crashed: the engine's crash record is in its log.",
                    "Игра на машине " + clientName + " аварийно завершилась: в её логе есть запись движка о падении."));
            }
            else if (client.DisconnectCause != null)
            {
                lines.Add(T(russian, clientName + " lost the connection to the network server at " + client.EndTime + ". Cause in its log: ",
                    clientName + ": соединение с сетевым сервером потеряно в " + client.EndTime + ". Причина по логу: ")
                    + client.DisconnectCause + Explain(client.DisconnectCause, russian));
            }
            else if (client.StopReason != null)
            {
                lines.Add(T(russian, "The game of " + clientName + " stopped the session itself at " + client.EndTime + ", reason: ",
                    "Игра на машине " + clientName + " сама остановила сессию в " + client.EndTime + ", причина: ") + client.StopReason + ".");
            }
            else if (client.PreviousRun)
            {
                lines.Add(T(
                    russian,
                    "The log of " + clientName + " has no record of a lost connection: it simply stops at " + client.LastTime
                        + ". The game was closed, froze and was closed, or crashed without a trace in this log.",
                    "В логе машины " + clientName + " нет записи о потере связи: он просто обрывается в " + client.LastTime
                        + ". Игра была закрыта, зависла и была закрыта, либо упала, не оставив следа в этом логе."));
            }
            else
            {
                lines.Add(T(russian, "The log of " + clientName + " does not say why the session ended.", "Лог машины " + clientName + " не говорит, почему сессия закончилась."));
            }

            AddStall(lines, client, clientName, russian);
            AddStall(lines, host, hostName, russian);
            if (client != null && client.ExceptionCount > 0)
            {
                lines.Add(T(russian, "In the minute before, the game of " + clientName + " logged errors: ", "За минуту до этого игра на машине " + clientName + " записала ошибок: ")
                    + client.ExceptionCount + (client.Exceptions.Count > 0 ? T(russian, "; most often: ", "; чаще всего: ") + client.Exceptions[0].Key : string.Empty));
            }

            if (host != null && host.Crashed)
            {
                lines.Add(T(russian, "The game of " + hostName + " crashed: the engine's crash record is in its log.",
                    "Игра на машине " + hostName + " аварийно завершилась: в её логе есть запись движка о падении."));
            }
            else if (host != null && host.PlayerLeft)
            {
                lines.Add(T(russian, hostName + " learnt from the server that the player had left at " + host.EndTime + ".",
                    hostName + ": сервер сообщил об уходе игрока в " + host.EndTime + "."));
            }
            else if (host != null && host.DisconnectCause != null)
            {
                lines.Add(T(russian, hostName + " lost the connection to the network server at " + host.EndTime + ": ",
                    hostName + ": соединение с сетевым сервером потеряно в " + host.EndTime + ": ")
                    + host.DisconnectCause + Explain(host.DisconnectCause, russian));
            }
            else if (host != null && host.StopReason != null)
            {
                // Nobody dropped: the host's game ended the session, as it does when the host leaves it.
                lines.Add(T(russian, "The game of " + hostName + " stopped the session itself at " + host.EndTime + ", reason: ",
                    "Игра на машине " + hostName + " сама остановила сессию в " + host.EndTime + ", причина: ") + host.StopReason + ".");
            }
            else if (host != null && host.PreviousRun)
            {
                lines.Add(T(
                    russian,
                    "The log of " + hostName + " has no record of a lost connection: it simply stops at " + host.LastTime
                        + ". The game was closed, froze and was closed, or crashed without a trace in this log.",
                    "В логе машины " + hostName + " нет записи о потере связи: он просто обрывается в " + host.LastTime
                        + ". Игра была закрыта, зависла и была закрыта, либо упала, не оставив следа в этом логе."));
            }

            if (host != null && host.ExceptionCount > 0 && (host.Crashed || host.PreviousRun || host.DisconnectCause != null))
            {
                lines.Add(T(russian, "In the minute before, the game of " + hostName + " logged errors: ", "За минуту до этого игра на машине " + hostName + " записала ошибок: ")
                    + host.ExceptionCount + (host.Exceptions.Count > 0 ? T(russian, "; most often: ", "; чаще всего: ") + host.Exceptions[0].Key : string.Empty));
            }

            return lines;
        }

        private static void AddStall(List<string> lines, LogFindings? findings, string name, bool russian)
        {
            if (findings == null || findings.LongestStall < 3)
            {
                return;
            }

            string seconds = findings.LongestStall.ToString("0.#", CultureInfo.InvariantCulture);
            lines.Add(T(
                russian,
                "Shortly before, the game of " + name + " did not run for " + seconds + " s (a single frame took that long)."
                    + (findings.LongestStall >= 8 ? " A pause of that length is enough for the server to drop the connection." : string.Empty),
                "Незадолго до этого игра на машине " + name + " не работала " + seconds + " с (столько длился один кадр)."
                    + (findings.LongestStall >= 8 ? " Такой паузы достаточно, чтобы сервер разорвал соединение." : string.Empty)));
        }

        private static string Explain(string cause, bool russian)
        {
            switch (cause)
            {
                case "ClientTimeout":
                    return T(russian, " (it stopped getting answers from the server for about ten seconds: its network, or its game was not running)",
                        " (около десяти секунд не приходили ответы сервера: сеть этой машины, либо её игра в это время не работала)");
                case "ServerTimeout":
                    return T(russian, " (the server stopped getting its packets: its network, or its game was not running)",
                        " (сервер перестал получать её пакеты: сеть этой машины, либо её игра в это время не работала)");
                case "DisconnectByServerLogic":
                    return T(russian, " (the server closed the connection on purpose, for example the player was removed from the room)",
                        " (сервер закрыл соединение намеренно, например игрока удалили из комнаты)");
                case "DisconnectByServerReasonUnknown":
                    return T(russian, " (the server closed the connection without saying why)", " (сервер закрыл соединение, не назвав причину)");
                case "DisconnectByClientLogic":
                    return T(russian, " (the game left the room itself)", " (игра сама вышла из комнаты)");
                case "DisconnectByOperationLimit":
                    return T(russian, " (it sent more messages per second than the server allows)", " (отправлено больше сообщений в секунду, чем разрешает сервер)");
                case "DisconnectByDisconnectMessage":
                    return T(russian, " (the server sent an order to disconnect)", " (сервер прислал команду отключиться)");
                case "Exception":
                case "ExceptionOnConnect":
                case "DnsExceptionOnConnect":
                    return T(russian, " (a network socket error on that machine)", " (ошибка сетевого сокета на этой машине)");
                case "ApplicationQuit":
                    return T(russian, " (the game was being closed)", " (игра закрывалась)");
                default:
                    return string.Empty;
            }
        }

        private static void AppendLog(StringBuilder text, LogFindings? findings, string title, bool russian)
        {
            text.Append('\n').Append(title).Append('\n');
            if (findings == null)
            {
                text.Append(T(russian, "   (no log)\n", "   (лога нет)\n"));
                return;
            }

            if (findings.Lines.Count == 0)
            {
                text.Append(T(russian, "   (nothing about the connection or the session)\n", "   (о соединении и сессии ничего нет)\n"));
            }

            foreach (string line in findings.Lines)
            {
                text.Append("   ").Append(line).Append('\n');
            }

            if (findings.SilenceBefore >= 3)
            {
                text.Append(T(russian, "   The log had been silent for ", "   Перед этим лог молчал ")).Append(findings.SilenceBefore.ToString("0.#", CultureInfo.InvariantCulture))
                    .Append(T(russian, " s before that.\n", " с.\n"));
            }

            if (findings.ExceptionCount > 0)
            {
                text.Append(T(russian, "   Errors in the minute before: ", "   Ошибок за минуту до этого: ")).Append(findings.ExceptionCount).Append('\n');
                foreach (KeyValuePair<string, int> kind in findings.Exceptions)
                {
                    text.Append("     ").Append(kind.Value).Append(" x ").Append(kind.Key).Append('\n');
                }
            }

            // Where a log has no end of the session in it, the place it stops at is the news.
            if (findings.LastTime != null && findings.EndTime == null)
            {
                text.Append(T(russian, "   Last line of the log: ", "   Последняя строка лога: ")).Append(findings.LastTime).Append('\n');
            }
        }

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

        private static string T(bool russian, string english, string russianText)
        {
            return russian ? russianText : english;
        }
    }
}
