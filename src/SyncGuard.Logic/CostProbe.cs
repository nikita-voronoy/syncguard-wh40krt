using System;
using System.Diagnostics;

namespace SyncGuard.Logic
{
    /// <summary>
    /// What one hook on a busy method of the game costs: how often it runs and how long it takes.
    ///
    /// Such a hook runs thousands of times a second and takes tens of nanoseconds, less than
    /// reading the clock twice, so timing every call would cost more than the call. Every call
    /// is counted, every 61st is timed, and the total is worked out from those. The clock
    /// counts in steps of 100 ns on the game's runtime, coarser than most of what is timed:
    /// one reading says nothing, the sum over thousands does.
    ///
    /// Not safe to share between threads, and not meant to be: a count that is off by a few
    /// calls from another thread is still the right figure.
    /// </summary>
    public sealed class CostProbe
    {
        /// <summary>A prime, so that the timed calls do not fall into step with anything the game does in rounds.</summary>
        public const int Every = 61;

        /// <summary>
        /// Time that is measured on its own (the journal's call stacks are, one by one). Whatever is
        /// added here while a probe is timing a call is left out of that call, so that nothing is
        /// counted twice.
        /// </summary>
        public static long Excluded;

        /// <summary>What two readings of the clock with nothing in between differ by, in clock ticks. Taken off every timed call.</summary>
        public static readonly double ClockTicks = MeasureClock();

        private int _countdown = Every;
        private long _timed;
        private long _ticks;
        private long _excludedAtBegin;

        public CostProbe(string name)
        {
            Name = name;
        }

        public string Name { get; }

        /// <summary>Calls so far.</summary>
        public long Calls => _timed * Every + (Every - _countdown);

        /// <summary>The time of all calls so far in clock ticks, worked out from the timed ones.</summary>
        public double Ticks => Math.Max(0, _ticks - _timed * ClockTicks) * Every;

        /// <summary>At the start of the hook. Zero for a call that is only counted; otherwise what <see cref="End(long)"/> needs.</summary>
        public long Begin()
        {
            if (--_countdown > 0)
            {
                return 0;
            }

            _countdown = Every;
            _excludedAtBegin = Excluded;
            return Stopwatch.GetTimestamp();
        }

        /// <summary>At the end of the hook, with what <see cref="Begin"/> returned.</summary>
        public void End(long started)
        {
            if (started != 0)
            {
                End(started, Stopwatch.GetTimestamp());
            }
        }

        /// <summary>The same with the clock's reading given: the timed call ran from <paramref name="started"/> to <paramref name="now"/>.</summary>
        public void End(long started, long now)
        {
            if (started == 0)
            {
                return;
            }

            long spent = now - started - (Excluded - _excludedAtBegin);
            if (spent > 0)
            {
                _ticks += spent;
            }

            _timed++;
        }

        private static double MeasureClock()
        {
            const int Readings = 2048;
            long sum = 0;
            for (int i = 0; i < Readings; i++)
            {
                long first = Stopwatch.GetTimestamp();
                sum += Stopwatch.GetTimestamp() - first;
            }

            return sum / (double)Readings;
        }
    }
}
