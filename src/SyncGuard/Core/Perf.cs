using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using SyncGuard.Logic;
using UnityEngine;

namespace SyncGuard.Core
{
    /// <summary>
    /// What the mod itself costs, measured where it runs.
    ///
    /// What runs once a frame or less is timed exactly: the mod's own update, the checks it
    /// makes twice a second, every call stack the event journal writes down, the handling of a
    /// desync. The hooks on the game's busiest methods are another matter: they run thousands
    /// of times a second and take tens of nanoseconds, less than reading the clock twice. They
    /// are counted, every 61st call is timed, and the total is worked out from those (CostProbe).
    ///
    /// A summary goes to the game log every ten minutes in a co-op room and when a session
    /// ends, which is also when a client's log travels to the host.
    /// </summary>
    internal static class Perf
    {
        private const float ReportSeconds = 600f;

        private static readonly List<Entry> Entries = new List<Entry>();

        // The event journal's hooks.
        public static readonly CostProbe Draws = Make("random draws", journal: true);
        public static readonly CostProbe Ids = Make("ids", journal: true);
        public static readonly CostProbe Facts = Make("facts", journal: true);
        public static readonly CostProbe Modifiers = Make("stat modifiers", journal: true);
        public static readonly CostProbe Rules = Make("rule hooks", journal: true);
        public static readonly CostProbe Rest = Make("entities and commands", journal: true);
        public static readonly CostProbe FrameStart = Make("frames", journal: true);

        // The fixes' hooks that sit on busy methods.
        public static readonly CostProbe Subscriptions = Make("subscriptions", journal: false);
        public static readonly CostProbe FactIds = Make("fact ids", journal: false);
        public static readonly CostProbe FactActions = Make("fact actions", journal: false);

        private static long _stacks;
        private static long _frameTicks;
        private static long _frames;
        private static long _pollTicks;
        private static long _slowestPollTicks;
        private static long _desyncTicks;
        private static long _desyncs;
        private static long _bundleTicks;
        private static long _bundleSearches;

        private static long _since = Stopwatch.GetTimestamp();
        private static long _stackTicksReported;
        private static long _stacksReported;
        private static float _nextReport;
        private static bool _wasInRoom;

        // A probe, whose it is, and where it stood at the last summary.
        private sealed class Entry
        {
            public readonly CostProbe Probe;
            public readonly bool Journal;
            public long CallsReported;
            public double TicksReported;

            public Entry(CostProbe probe, bool journal)
            {
                Probe = probe;
                Journal = journal;
            }
        }

        private static CostProbe Make(string name, bool journal)
        {
            var probe = new CostProbe(name);
            Entries.Add(new Entry(probe, journal));
            return probe;
        }

        /// <summary>The mod's whole update of one frame.</summary>
        public static void Frame(long ticks)
        {
            _frameTicks += ticks;
            _frames++;
        }

        /// <summary>The checks made twice a second; part of the frame they ran in.</summary>
        public static void Poll(long ticks)
        {
            _pollTicks += ticks;
            if (ticks > _slowestPollTicks)
            {
                _slowestPollTicks = ticks;
            }
        }

        /// <summary>One call stack of the journal took this long. Timed on its own, so the probes leave it out.</summary>
        public static void StackWalk(long ticks)
        {
            CostProbe.Excluded += ticks;
            _stacks++;
        }

        public static void Desync(long ticks)
        {
            _desyncTicks += ticks;
            _desyncs++;
        }

        public static void BundleSearch(long ticks)
        {
            _bundleTicks += ticks;
            _bundleSearches++;
        }

        /// <summary>Everything the event journal has cost since the game started, in seconds.</summary>
        public static double JournalSeconds()
        {
            double ticks = CostProbe.Excluded;
            foreach (Entry entry in Entries)
            {
                if (entry.Journal)
                {
                    ticks += entry.Probe.Ticks;
                }
            }

            return ticks / Stopwatch.Frequency;
        }

        /// <summary>Twice a second: writes the summary when it is due.</summary>
        public static void Tick(bool inRoom)
        {
            float now = Time.realtimeSinceStartup;
            if (inRoom != _wasInRoom)
            {
                _wasInRoom = inRoom;
                if (inRoom)
                {
                    // The figures of a session start with the session.
                    Summary();
                }

                _nextReport = now + ReportSeconds;
                return;
            }

            if (inRoom && now >= _nextReport)
            {
                _nextReport = now + ReportSeconds;
                Log.Info(Summary());
            }
        }

        /// <summary>The figures since the last summary, and a fresh start.</summary>
        public static string Summary()
        {
            long nowTicks = Stopwatch.GetTimestamp();
            double frequency = Stopwatch.Frequency;
            double seconds = Math.Max(0.001, (nowTicks - _since) / frequency);
            double frame = _frameTicks / frequency;
            double poll = _pollTicks / frequency;
            long stackTicks = CostProbe.Excluded;
            double stacks = (stackTicks - _stackTicksReported) / frequency;
            long stackCount = _stacks - _stacksReported;

            double journal = stacks;
            double fixes = 0;
            var rates = new StringBuilder();
            foreach (Entry entry in Entries)
            {
                long callsNow = entry.Probe.Calls;
                double ticksNow = entry.Probe.Ticks;
                long calls = Math.Max(0, callsNow - entry.CallsReported);
                double ticks = Math.Max(0, ticksNow - entry.TicksReported);
                entry.CallsReported = callsNow;
                entry.TicksReported = ticksNow;
                if (entry.Journal)
                {
                    journal += ticks / frequency;
                }
                else
                {
                    fixes += ticks / frequency;
                }

                if (rates.Length > 0)
                {
                    rates.Append(", ");
                }

                double rate = calls / seconds;
                rates.Append(entry.Probe.Name).Append(' ').Append(rate.ToString(rate < 10 ? "0.0" : "0", CultureInfo.InvariantCulture));
            }

            var text = new StringBuilder("[Perf] the mod's own cost over the last ");
            text.Append(seconds.ToString("0", CultureInfo.InvariantCulture)).Append(" s: ")
                .Append(Percent(frame + journal + fixes, seconds)).Append(" of that time\n");
            text.Append("  its update, once a frame: ").Append(Percent(frame, seconds)).Append(" (").Append(_frames)
                .Append(" frames), of which the checks made twice a second ").Append(Percent(poll, seconds))
                .Append(" (slowest ").Append(Milliseconds(_slowestPollTicks)).Append(" ms)\n");
            text.Append("  the event journal: ").Append(Percent(journal, seconds)).Append(" (").Append(stackCount)
                .Append(" call stacks took ").Append((stacks * 1000).ToString("0.0", CultureInfo.InvariantCulture))
                .Append(" ms; the rest is timed on every ").Append(CostProbe.Every).Append("st call)\n");
            text.Append("  the fixes' checks on the game's busy methods: ").Append(Percent(fixes, seconds)).Append('\n');
            text.Append("  calls a second: ").Append(rates);
            if (_desyncs > 0 || _bundleSearches > 0)
            {
                text.Append("\n  on top of that, once:");
                if (_desyncs > 0)
                {
                    text.Append(' ').Append(_desyncs).Append(" desync report(s) written in ").Append(Milliseconds(_desyncTicks)).Append(" ms");
                }

                if (_bundleSearches > 0)
                {
                    text.Append(_desyncs > 0 ? ";" : string.Empty).Append(' ').Append(_bundleSearches)
                        .Append(" search(es) among the loaded bundles in ").Append(Milliseconds(_bundleTicks)).Append(" ms");
                }
            }

            _frameTicks = _frames = _pollTicks = _slowestPollTicks = 0;
            _desyncTicks = _desyncs = _bundleTicks = _bundleSearches = 0;
            _stackTicksReported = stackTicks;
            _stacksReported = _stacks;
            _since = nowTicks;
            return text.ToString();
        }

        private static string Percent(double part, double whole)
        {
            return (part / whole * 100).ToString("0.0000", CultureInfo.InvariantCulture) + "%";
        }

        private static string Milliseconds(long ticks)
        {
            return (ticks * 1000.0 / Stopwatch.Frequency).ToString("0.00", CultureInfo.InvariantCulture);
        }
    }
}
