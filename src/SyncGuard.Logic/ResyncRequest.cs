using System;

namespace SyncGuard.Logic
{
    /// <summary>One pending host save. A returning player can wait through a long cutscene.</summary>
    internal sealed class ResyncRequest
    {
        private enum SaveListState
        {
            Stale,
            Refreshing,
            Ready,
        }

        public const int TimeoutSeconds = 90;

        private SaveListState _saveList;
        private readonly DateTime _requestedAt;
        private DateTime _nextNotice;

        private ResyncRequest(DateTime now, bool automatic)
        {
            Automatic = automatic;
            _requestedAt = now;
            _nextNotice = now.AddSeconds(15);
        }

        public static ResyncRequest AfterDesync(DateTime now) => new ResyncRequest(now, automatic: true);
        public static ResyncRequest AfterRejoin(DateTime now) => new ResyncRequest(now, automatic: false);

        public bool Automatic { get; }
        public bool SavesReady => _saveList == SaveListState.Ready;

        public bool TimedOut(DateTime now) => Automatic && (now - _requestedAt).TotalSeconds > TimeoutSeconds;
        public bool WaitingForPlayer(DateTime now) => !Automatic && (now - _requestedAt).TotalSeconds < 2;

        public bool TakeWaitingNotice(DateTime now)
        {
            if (Automatic || now < _nextNotice)
            {
                return false;
            }

            _nextNotice = now.AddSeconds(30);
            return true;
        }

        public bool TryBeginRefresh()
        {
            if (_saveList != SaveListState.Stale)
            {
                return false;
            }

            _saveList = SaveListState.Refreshing;
            return true;
        }

        public void FinishRefresh() => _saveList = SaveListState.Ready;
    }
}
