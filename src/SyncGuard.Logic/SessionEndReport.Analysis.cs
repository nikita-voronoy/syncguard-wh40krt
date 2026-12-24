using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SyncGuard.Logic
{
    public static partial class SessionEndReport
    {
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

    }
}
