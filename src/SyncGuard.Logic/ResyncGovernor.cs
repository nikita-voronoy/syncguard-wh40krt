using System.Collections.Generic;

namespace SyncGuard.Logic
{
    public enum ResyncDecision
    {
        Resync,
        /// <summary>The same symptom returned as soon as play resumed.</summary>
        StopDidNotHold,
        /// <summary>The session already used its reload budget for this window.</summary>
        StopTooMany,
        /// <summary>A previous decision already disabled automatic resync.</summary>
        Stopped,
    }

    /// <summary>
    /// Protects the session from an automatic reload loop. A recurring effect once caused
    /// a fresh desync eight seconds into every reload. Stop on that first relapse, or on
    /// a fourth attempt in ten minutes, until the players leave the room.
    /// </summary>
    public sealed class ResyncGovernor
    {
        public const int MaxPerWindow = 3;
        public const double WindowSeconds = 600;
        public const double HoldSeconds = 45;

        private enum LoadPhase
        {
            Idle,
            Requested,
            Loading,
        }

        private readonly Queue<double> _starts = new Queue<double>(MaxPerWindow);
        private LoadPhase _phase;
        private double? _resumedAt;

        public bool IsStopped { get; private set; }

        /// <summary>Preview the decision without consuming a slot or stopping automatic resync.</summary>
        public bool WouldResync(double now) => Evaluate(now) == ResyncDecision.Resync;

        public ResyncDecision OnSeriousDesync(double now)
        {
            ResyncDecision decision = Evaluate(now);
            if (decision is ResyncDecision.StopDidNotHold or ResyncDecision.StopTooMany)
            {
                IsStopped = true;
            }

            return decision;
        }

        private ResyncDecision Evaluate(double now)
        {
            if (IsStopped)
            {
                return ResyncDecision.Stopped;
            }

            if (_resumedAt is double resumedAt && now - resumedAt <= HoldSeconds)
            {
                return ResyncDecision.StopDidNotHold;
            }

            // Starts arrive in time order. The oldest of the last three decides the limit.
            if (_starts.Count == MaxPerWindow && now - _starts.Peek() <= WindowSeconds)
            {
                return ResyncDecision.StopTooMany;
            }

            return ResyncDecision.Resync;
        }

        /// <summary>Count an automatic load only once the game accepts it.</summary>
        public void Started(double now)
        {
            if (_starts.Count == MaxPerWindow)
            {
                _starts.Dequeue();
            }

            _starts.Enqueue(now);
            _phase = LoadPhase.Requested;
            _resumedAt = null;
        }

        public void Loading()
        {
            if (_phase == LoadPhase.Requested)
            {
                _phase = LoadPhase.Loading;
            }
        }

        public void Playing(double now)
        {
            // Playing can still describe the old session between the request and the load.
            if (_phase == LoadPhase.Loading)
            {
                _resumedAt = now;
                _phase = LoadPhase.Idle;
            }
        }

        public void Reset()
        {
            _starts.Clear();
            _phase = LoadPhase.Idle;
            _resumedAt = null;
            IsStopped = false;
        }
    }
}
