using System;
using System.Collections.Generic;

namespace SyncGuard.Logic
{
    /// <summary>
    /// Which events of the journal get their call stack written down.
    ///
    /// A call stack is by far the most expensive thing the journal does (tens of microseconds
    /// on the game's runtime, against a tenth of a microsecond for the event itself), so it is
    /// paid from an allowance of time that refills as time passes and holds a few milliseconds:
    /// enough for the burst of events at the start of a fight.
    ///
    /// An ordinary event (this buff on that unit, this modifier on that stat) is walked if the
    /// allowance has room and no event with the same key was walked earlier in the frame: the
    /// four hundredth comes from the same code as the first.
    ///
    /// An event that must not go unexplained (an id drawn for nothing that is recorded, a
    /// change on an interface copy inside the simulation) has an allowance of its own. While
    /// that lasts, each such event gets its nearest callers, which is cheap, and the first one
    /// from a given place in a frame gets the whole stack as well.
    ///
    /// Times are in ticks of whatever clock the caller reads.
    /// </summary>
    public sealed class StackBudget
    {
        /// <summary>Ordinary events may take one part in this many of the time that passes: half a percent.</summary>
        public const int OrdinaryShare = 200;

        /// <summary>Events that must be explained may take one part in this many: one percent.</summary>
        public const int UrgentShare = 100;

        /// <summary>Whole stacks for such events in one frame, however many places they come from.</summary>
        public const int MaxWholePerFrame = 24;

        private const int OrdinaryMilliseconds = 6;
        private const int UrgentMilliseconds = 8;

        private readonly long _ordinaryMax;
        private readonly long _urgentMax;
        private readonly HashSet<string> _keysThisFrame = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<int> _placesThisFrame = new HashSet<int>();

        private long _ordinary;
        private long _urgent;
        private long _lastRefill;
        private int _wholeThisFrame;
        private bool _started;

        public StackBudget(long ticksPerSecond)
        {
            _ordinaryMax = ticksPerSecond * OrdinaryMilliseconds / 1000;
            _urgentMax = ticksPerSecond * UrgentMilliseconds / 1000;
            _ordinary = _ordinaryMax;
            _urgent = _urgentMax;
        }

        /// <summary>What is left for ordinary events; below zero right after a walk that overdrew it.</summary>
        public long OrdinaryLeft => _ordinary;

        /// <summary>What is left for events that must be explained.</summary>
        public long UrgentLeft => _urgent;

        /// <summary>A new frame begins at <paramref name="now"/>: the allowances grow by the time that passed, up to their limit.</summary>
        public void BeginFrame(long now)
        {
            if (_started)
            {
                long passed = Math.Max(0, now - _lastRefill);
                _ordinary = Math.Min(_ordinaryMax, _ordinary + passed / OrdinaryShare);
                _urgent = Math.Min(_urgentMax, _urgent + passed / UrgentShare);
            }

            _started = true;
            _lastRefill = now;
            _wholeThisFrame = 0;
            _keysThisFrame.Clear();
            _placesThisFrame.Clear();
        }

        /// <summary>
        /// Whether an ordinary event is walked. Events of one frame with the same
        /// <paramref name="sameAs"/> come from the same code; only the first is.
        /// </summary>
        public bool Ordinary(string? sameAs)
        {
            return _ordinary > 0 && (sameAs == null || _keysThisFrame.Add(sameAs));
        }

        public void ChargeOrdinary(long spent)
        {
            _ordinary -= spent;
        }

        /// <summary>Whether an event that must be explained can still be given its nearest callers.</summary>
        public bool Urgent => _urgent > 0;

        /// <summary>
        /// Whether such an event gets the whole stack too. <paramref name="place"/> stands for its
        /// nearest callers (zero: they could not be told).
        /// </summary>
        public bool Whole(int place)
        {
            if (place == 0 || _wholeThisFrame >= MaxWholePerFrame || !_placesThisFrame.Add(place))
            {
                return false;
            }

            _wholeThisFrame++;
            return true;
        }

        public void ChargeUrgent(long spent)
        {
            _urgent -= spent;
        }
    }
}
