using System;

namespace SyncGuard.Logic
{
    public static partial class SessionEndReport
    {
        private const double EndClusterSeconds = 5;
        private const double RejoinClusterSeconds = 195;
        private const double PreviousRunEndSeconds = 15;

        private readonly struct LogLine
        {
            public LogLine(string line, int offset)
            {
                Text = line.TrimEnd('\r');
                Time = TimeOf(Text);
                Offset = offset;
            }

            public string Text { get; }
            public double Time { get; }
            public int Offset { get; }
            public string? Clock => Time < 0 ? null : Text.Substring(12, 8);
        }

        private static LogLine[] ReadLines(string log)
        {
            string[] raw = log.Split('\n');
            var lines = new LogLine[raw.Length];
            int offset = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                lines[i] = new LogLine(raw[i], offset);
                // Measure before trimming the CR so offsets still refer to the original log.
                offset += raw[i].Length + 1;
            }

            return lines;
        }

        // Both the excerpt sent to the host and its eventual diagnosis use this same end.
        private readonly struct SessionWindow
        {
            public SessionWindow(int first, int last, double referenceTime, bool stale)
            {
                First = first;
                Last = last;
                ReferenceTime = referenceTime;
                Stale = stale;
            }

            public int First { get; }
            public int Last { get; }
            public double ReferenceTime { get; }
            public bool Stale { get; }

            public bool Includes(LogLine line, int index)
            {
                bool end = IsEndLine(line.Text);
                if ((Stale && end) || (First >= 0 && index > Last && !end))
                {
                    return false;
                }

                return ReferenceTime < 0 || line.Time < 0 || Earlier(line.Time, ReferenceTime) <= 2 * MinuteSeconds;
            }
        }

        private static SessionWindow FindEnd(LogLine[] lines, bool previousRun)
        {
            double lastTime = TimeBefore(lines, lines.Length);
            int last = Array.FindLastIndex(lines, line => IsEndLine(line.Text));
            if (last < 0)
            {
                return new SessionWindow(-1, -1, lastTime, stale: false);
            }

            // A previous run may have died mid-session. An old disconnect followed by
            // normal play belongs to an earlier session recorded in the same log.
            if (previousRun && lastTime >= 0 && Earlier(lines[last].Time, lastTime) > PreviousRunEndSeconds)
            {
                return new SessionWindow(-1, -1, lastTime, stale: true);
            }

            int first = StartOfLastCluster(lines, last);
            double reference = lines[first].Time >= 0 ? lines[first].Time : lastTime;
            return new SessionWindow(first, last, reference, stale: false);
        }

        private static int StartOfLastCluster(LogLine[] lines, int last)
        {
            int first = last;
            for (int i = last - 1; i >= 0; i--)
            {
                LogLine line = lines[i];
                bool rejoin = line.Text.IndexOf(RejoinMarker, StringComparison.Ordinal) >= 0;
                double window = rejoin ? RejoinClusterSeconds : EndClusterSeconds;
                if (line.Time >= 0 && Earlier(line.Time, lines[last].Time) > window)
                {
                    if (rejoin)
                    {
                        break;
                    }

                    // An earlier rejoin attempt can still fall inside its longer window.
                    continue;
                }

                if (IsEndLine(line.Text))
                {
                    first = i;
                }
            }

            return first;
        }

        private static double TimeBefore(LogLine[] lines, int index)
        {
            for (int i = index - 1; i >= 0; i--)
            {
                if (lines[i].Time >= 0)
                {
                    return lines[i].Time;
                }
            }

            return -1;
        }
    }
}
