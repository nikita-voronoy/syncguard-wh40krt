using System;
using System.Collections.Generic;

namespace SyncGuard.Logic
{
    /// <summary>Workers post work for the next game-thread poll. Each owner drains its own queue.</summary>
    internal sealed class MainThreadQueue
    {
        private readonly List<Action> _pending = new List<Action>();

        public void Post(Action action)
        {
            lock (_pending)
            {
                _pending.Add(action);
            }
        }

        public void Clear()
        {
            lock (_pending)
            {
                _pending.Clear();
            }
        }

        public void Drain(Action<Exception> reportError)
        {
            Action[] ready;
            lock (_pending)
            {
                if (_pending.Count == 0)
                {
                    return;
                }

                ready = _pending.ToArray();
                _pending.Clear();
            }

            // Game callbacks may post more work or wait for a worker. Run them outside the lock.
            foreach (Action action in ready)
            {
                try
                {
                    action();
                }
                catch (Exception e)
                {
                    reportError(e);
                }
            }
        }
    }
}
