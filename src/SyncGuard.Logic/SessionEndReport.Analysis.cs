using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SyncGuard.Logic
{
    public static partial class SessionEndReport
    {
        // What can be said for certain, in the order of how much it explains.
        private static List<string> Conclude(LogFindings? host, LogFindings? client, string hostName, string clientName, Translations strings)
        {
            var lines = new List<string>();
            if (client == null)
            {
                lines.Add(strings.Format(SessionEndText.ClientLogPending, clientName));
            }
            else if (client.Crashed)
            {
                lines.Add(strings.Format(SessionEndText.Crash, clientName));
            }
            else if (client.DisconnectCause != null)
            {
                lines.Add(strings.Format(SessionEndText.ClientDisconnected, clientName, client.EndTime ?? string.Empty,
                    client.DisconnectCause, Explain(client.DisconnectCause, strings)));
            }
            else if (client.StopReason != null)
            {
                lines.Add(strings.Format(SessionEndText.SessionStopped, clientName, client.EndTime ?? string.Empty, client.StopReason));
            }
            else if (client.PreviousRun)
            {
                lines.Add(strings.Format(SessionEndText.LogInterrupted, clientName, client.LastTime ?? string.Empty));
            }
            else
            {
                lines.Add(strings.Format(SessionEndText.UnknownCause, clientName));
            }

            AddStall(lines, client, clientName, strings);
            AddStall(lines, host, hostName, strings);
            if (client != null && client.ExceptionCount > 0)
            {
                lines.Add(ErrorSummary(client, clientName, strings));
            }

            if (host != null && host.Crashed)
            {
                lines.Add(strings.Format(SessionEndText.Crash, hostName));
            }
            else if (host != null && host.PlayerLeft)
            {
                lines.Add(strings.Format(SessionEndText.PlayerLeft, hostName, host.EndTime ?? string.Empty));
            }
            else if (host != null && host.DisconnectCause != null)
            {
                lines.Add(strings.Format(SessionEndText.HostDisconnected, hostName, host.EndTime ?? string.Empty,
                    host.DisconnectCause, Explain(host.DisconnectCause, strings)));
            }
            else if (host != null && host.StopReason != null)
            {
                // Nobody dropped: the host's game ended the session, as it does when the host leaves it.
                lines.Add(strings.Format(SessionEndText.SessionStopped, hostName, host.EndTime ?? string.Empty, host.StopReason));
            }
            else if (host != null && host.PreviousRun)
            {
                lines.Add(strings.Format(SessionEndText.LogInterrupted, hostName, host.LastTime ?? string.Empty));
            }

            if (host != null && host.ExceptionCount > 0 && (host.Crashed || host.PreviousRun || host.DisconnectCause != null))
            {
                lines.Add(ErrorSummary(host, hostName, strings));
            }

            return lines;
        }

        private static string ErrorSummary(LogFindings findings, string name, Translations strings)
        {
            return findings.Exceptions.Count == 0
                ? strings.Format(SessionEndText.Errors, name, findings.ExceptionCount)
                : strings.Format(SessionEndText.ErrorsWithMostFrequent, name, findings.ExceptionCount, findings.Exceptions[0].Key);
        }

        private static void AddStall(List<string> lines, LogFindings? findings, string name, Translations strings)
        {
            if (findings == null || findings.LongestStall < 3)
            {
                return;
            }

            string seconds = findings.LongestStall.ToString("0.#", CultureInfo.InvariantCulture);
            string message = strings.Format(SessionEndText.Stalled, name, seconds);
            lines.Add(findings.LongestStall >= 8 ? message + " " + strings.Get(SessionEndText.StallTimeout) : message);
        }

        private static string Explain(string cause, Translations strings)
        {
            switch (cause)
            {
                case "ClientTimeout":
                    return strings.Get(SessionEndText.DisconnectClientTimeout);
                case "ServerTimeout":
                    return strings.Get(SessionEndText.DisconnectServerTimeout);
                case "DisconnectByServerLogic":
                    return strings.Get(SessionEndText.DisconnectServerRequested);
                case "DisconnectByServerReasonUnknown":
                    return strings.Get(SessionEndText.DisconnectServerUnknown);
                case "DisconnectByClientLogic":
                    return strings.Get(SessionEndText.DisconnectClientRequested);
                case "DisconnectByOperationLimit":
                    return strings.Get(SessionEndText.DisconnectOperationLimit);
                case "DisconnectByDisconnectMessage":
                    return strings.Get(SessionEndText.DisconnectDisconnectMessage);
                case "Exception":
                case "ExceptionOnConnect":
                case "DnsExceptionOnConnect":
                    return strings.Get(SessionEndText.DisconnectSocketError);
                case "ApplicationQuit":
                    return strings.Get(SessionEndText.DisconnectApplicationQuit);
                default:
                    return string.Empty;
            }
        }

        private static void AppendLog(StringBuilder text, LogFindings? findings, string title, Translations strings)
        {
            text.Append('\n').Append(title).Append('\n');
            if (findings == null)
            {
                text.Append(strings.Get(SessionEndText.NoLog));
                return;
            }

            if (findings.Lines.Count == 0)
            {
                text.Append(strings.Get(SessionEndText.NoSessionEntries));
            }

            foreach (string line in findings.Lines)
            {
                text.Append("   ").Append(line).Append('\n');
            }

            if (findings.SilenceBefore >= 3)
            {
                text.Append(strings.Format(SessionEndText.SilentLog, findings.SilenceBefore.ToString("0.#", CultureInfo.InvariantCulture)));
            }

            if (findings.ExceptionCount > 0)
            {
                text.Append(strings.Format(SessionEndText.ErrorCount, findings.ExceptionCount));
                foreach (KeyValuePair<string, int> kind in findings.Exceptions)
                {
                    text.Append("     ").Append(kind.Value).Append(" x ").Append(kind.Key).Append('\n');
                }
            }

            // Where a log has no end of the session in it, the place it stops at is the news.
            if (findings.LastTime != null && findings.EndTime == null)
            {
                text.Append(strings.Format(SessionEndText.LastLine, findings.LastTime));
            }
        }

    }
}
