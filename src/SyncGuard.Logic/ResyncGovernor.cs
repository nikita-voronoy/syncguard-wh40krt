using System.Collections.Generic;

namespace SyncGuard.Logic
{
    public enum ResyncDecision
    {
        /// <summary>Load the host's state for everyone.</summary>
        Resync,

        /// <summary>The desync came back right after a resync: reloading does not help. Automatic resync stops now.</summary>
        StopDidNotHold,

        /// <summary>Too many resyncs in a short time. Automatic resync stops now.</summary>
        StopTooMany,

        /// <summary>Automatic resync had already stopped.</summary>
        Stopped,
    }

    /// <summary>
    /// Decides whether the host answers a serious desync by loading its state for everyone.
    ///
    /// A resync repairs a desync whose cause has passed. It cannot repair one whose cause is still
    /// there after the load: the session then drifts apart again at once, and reloading in a loop
    /// only takes the game away from the players. Seen live on 2026-11-20: an effect that started
    /// anew on every load desynced the session eight to ten seconds after each of three resyncs in
    /// two minutes. So a desync that returns within <see cref="HoldSeconds"/> of play after an
    /// automatic resync stops automatic resync until the session is left; so does a third resync
    /// within ten minutes.
    /// </summary>
    public sealed class ResyncGovernor
    {
        public const int MaxPerWindow = 3;
        public const double WindowSeconds = 600;
        public const double HoldSeconds = 45;

        private readonly List<double> _started = new List<double>();
        private double _resumedAt = double.NaN;
        private bool _waitingToResume;
        private bool _sawLoading;

        public bool IsStopped { get; private set; }

        /// <summary>Whether a serious desync right now would be answered with a resync. Changes nothing.</summary>
        public bool WouldResync(double now)
        {
            return !IsStopped && !WithinHold(now) && Recent(now) < MaxPerWindow;
        }

        /// <summary>A serious desync was reported.</summary>
        public ResyncDecision OnSeriousDesync(double now)
        {
            if (IsStopped)
            {
                return ResyncDecision.Stopped;
            }

            if (WithinHold(now))
            {
                IsStopped = true;
                return ResyncDecision.StopDidNotHold;
            }

            if (Recent(now) >= MaxPerWindow)
            {
                IsStopped = true;
                return ResyncDecision.StopTooMany;
            }

            return ResyncDecision.Resync;
        }

        /// <summary>An automatic resync has begun: the game is saving and everyone will load.</summary>
        public void Started(double now)
        {
            _started.Add(now);
            _waitingToResume = true;
            _sawLoading = false;
            _resumedAt = double.NaN;
        }

        /// <summary>Called while a load is going on.</summary>
        public void Loading()
        {
            _sawLoading |= _waitingToResume;
        }

        /// <summary>Called while the session is being played. The first call after a resync's load marks the moment play went on.</summary>
        public void Playing(double now)
        {
            if (_waitingToResume && _sawLoading)
            {
                _waitingToResume = false;
                _resumedAt = now;
            }
        }

        public void Reset()
        {
            _started.Clear();
            _resumedAt = double.NaN;
            _waitingToResume = false;
            _sawLoading = false;
            IsStopped = false;
        }

        // Between the start of a resync and the moment play goes on nothing is simulated; a desync reported
        // then belongs to the session that is being replaced.
        private bool WithinHold(double now)
        {
            return !_waitingToResume && !double.IsNaN(_resumedAt) && now - _resumedAt <= HoldSeconds;
        }

        private int Recent(double now)
        {
            _started.RemoveAll(time => now - time > WindowSeconds);
            return _started.Count;
        }
    }
}
