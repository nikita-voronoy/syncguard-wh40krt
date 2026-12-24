using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SyncGuard.Logic
{
    /// <summary>What the tail of a game log says about the end of a co-op session.</summary>
    public sealed class LogFindings
    {
        /// <summary>The lines about the connection and the session, oldest first.</summary>
        public List<string> Lines = new List<string>();

        /// <summary>Why the network library says it disconnected, e.g. ClientTimeout.</summary>
        public string? DisconnectCause;

        /// <summary>Why the game says it stopped the session, e.g. OnDisconnected.</summary>
        public string? StopReason;

        /// <summary>The room told this machine that another player had left.</summary>
        public bool PlayerLeft;

        /// <summary>The longest time, in seconds, the game did not run shortly before the end (from the mod's own notes).</summary>
        public double LongestStall;

        public string? StallLine;

        /// <summary>The engine's own crash banner is in the log.</summary>
        public bool Crashed;

        /// <summary>Time of day of the first line that belongs to the end of the session.</summary>
        public string? EndTime;

        /// <summary>Time of day of the last line of the log.</summary>
        public string? LastTime;

        /// <summary>How long the log had been silent when the session ended, in seconds.</summary>
        public double SilenceBefore;

        /// <summary>What threw during the minute before the end, most frequent first.</summary>
        public List<KeyValuePair<string, int>> Exceptions = new List<KeyValuePair<string, int>>();

        public int ExceptionCount;

        /// <summary>The sender's game was not running any more when the log was collected: this is the log of its previous run.</summary>
        public bool PreviousRun;

        /// <summary>The tick the session ended at, as the sender saw it; -1 when unknown.</summary>
        public int EndedAtTick = -1;
    }
}
