using System.Collections.Generic;

namespace SyncGuard.Logic
{
    /// <summary>
    /// Fixed-size history of the local state hash per network tick.
    /// Used to work out which tick (and therefore which state slice) a hash value
    /// that came back over the network belongs to.
    /// </summary>
    public sealed class HashRing
    {
        private readonly int[] _ticks;
        private readonly int[] _hashes;
        private int _next;
        private int _count;
        private int _lastTick = int.MinValue;

        public HashRing(int capacity = 256)
        {
            _ticks = new int[capacity];
            _hashes = new int[capacity];
        }

        public int Count => _count;

        public int LastTick => _lastTick;

        /// <summary>Records the hash for a tick. A tick that goes backwards (a reload) clears the history.</summary>
        public void Record(int tick, int hash)
        {
            if (tick <= _lastTick)
            {
                Clear();
            }

            _ticks[_next] = tick;
            _hashes[_next] = hash;
            _next = (_next + 1) % _ticks.Length;
            if (_count < _ticks.Length)
            {
                _count++;
            }

            _lastTick = tick;
        }

        public void Clear()
        {
            _next = 0;
            _count = 0;
            _lastTick = int.MinValue;
        }

        public bool TryGet(int tick, out int hash)
        {
            for (int i = 0; i < _count; i++)
            {
                int index = Index(i);
                if (_ticks[index] == tick)
                {
                    hash = _hashes[index];
                    return true;
                }
            }

            hash = 0;
            return false;
        }

        /// <summary>Ticks whose recorded hash equals <paramref name="hash"/>, newest first.</summary>
        public void FindTicks(int hash, List<int> result)
        {
            result.Clear();
            for (int i = 0; i < _count; i++)
            {
                int index = Index(i);
                if (_hashes[index] == hash)
                {
                    result.Add(_ticks[index]);
                }
            }
        }

        /// <summary>
        /// The slice a hash value belongs to, if every tick that produced this value agrees on it.
        /// A static slice yields the same hash every five ticks, which is still unambiguous.
        /// </summary>
        public bool TryResolveSlice(int hash, List<int> scratch, out HashSlice slice, out int newestTick)
        {
            FindTicks(hash, scratch);
            slice = default;
            newestTick = 0;
            if (scratch.Count == 0)
            {
                return false;
            }

            newestTick = scratch[0];
            slice = HashSchedule.SliceOf(newestTick);
            for (int i = 1; i < scratch.Count; i++)
            {
                if (HashSchedule.SliceOf(scratch[i]) != slice)
                {
                    return false;
                }
            }

            return true;
        }

        // i = 0 is the newest entry.
        private int Index(int i)
        {
            int index = _next - 1 - i;
            if (index < 0)
            {
                index += _ticks.Length;
            }

            return index;
        }
    }
}
