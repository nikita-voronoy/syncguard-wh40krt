using System.Collections.Generic;

namespace SyncGuard.Logic
{
    /// <summary>What to do with a list of fixes that has just come from the host.</summary>
    public enum HostListAction
    {
        /// <summary>Nothing changes now. The list is kept for the load it belongs to.</summary>
        Keep,

        /// <summary>This machine is loading and simulates nothing: switch to the list now.</summary>
        Apply,

        /// <summary>The load is over and this machine has been playing on its old set: switch now, late, and say so.</summary>
        ApplyLate,
    }

    /// <summary>
    /// When the set of active fixes may change on one machine, and to what.
    ///
    /// A fix changes what the simulation computes or what the state hash covers. Two machines
    /// may therefore differ in their sets only while neither of them is simulating, and that
    /// is not the moment the game announces a load. The machine that starts a load (anyone may:
    /// a client who presses quick load, too) goes on simulating for most of a second while it
    /// looks for the save, and the others have not even been told yet. A set that changes in
    /// that stretch makes this machine's last ticks differ from everyone else's: the game sees
    /// a desync that the mod itself made. Seen live: a client pressed quick load, had no list
    /// from the host for a load the host knew nothing about, fell back to "no fixes" at once,
    /// and its next state hash covered random streams the host's left out.
    ///
    /// So a change is only prepared when a load is announced. It is carried out when this
    /// machine is inside the game's loading process, where nothing is simulated. And a client
    /// that has no list for the load keeps the set it has until the host's list arrives: the
    /// host decided that set for the session being left, and decides again for the next one.
    /// </summary>
    public sealed class FixSchedule
    {
        /// <summary>A list from the host this recent belongs to the load that is being announced now.</summary>
        public const double FreshSeconds = 20;

        private List<string>? _fromHost;
        private double _fromHostAt = double.NegativeInfinity;
        private List<string>? _next;

        /// <summary>A load has been announced on this machine and its loading process has not begun.</summary>
        public bool LoadAnnounced { get; private set; }

        /// <summary>As a client: the last load was announced without a list from the host, and none has come since.</summary>
        public bool WaitingForHost { get; private set; }

        /// <summary>The host announces a load: the set it decided is what this machine switches to once it stops simulating.</summary>
        public void AnnounceAsHost(IEnumerable<string> decided)
        {
            LoadAnnounced = true;
            WaitingForHost = false;
            _next = new List<string>(decided);
        }

        /// <summary>A client announces a load, its own or one it was told about.</summary>
        public void AnnounceAsClient(double now)
        {
            LoadAnnounced = true;
            if (_fromHost != null && now - _fromHostAt < FreshSeconds)
            {
                // The host's list came before this machine heard of the load: the usual order.
                _next = _fromHost;
                WaitingForHost = false;
            }
            else
            {
                // Nothing for this load yet. What is active stays active until the host says otherwise.
                _next = null;
                WaitingForHost = true;
            }
        }

        /// <summary>
        /// This machine has entered the loading process of the announced load: nothing is
        /// simulated from here until the load ends. Returns the set to switch to, or null
        /// when the set stays as it is.
        /// </summary>
        public List<string>? LoadingBegan()
        {
            if (!LoadAnnounced)
            {
                return null;
            }

            LoadAnnounced = false;
            List<string>? set = _next;
            _next = null;
            return set;
        }

        /// <summary>The announced load did not happen: the session goes on as it was.</summary>
        public void LoadAborted()
        {
            LoadAnnounced = false;
            WaitingForHost = false;
            _next = null;
        }

        /// <summary>
        /// A list from the host has arrived on a client.
        /// <paramref name="loading"/>: this machine is inside the game's loading process.
        /// <paramref name="playing"/>: a session is being played.
        /// </summary>
        public HostListAction HostList(IEnumerable<string> set, double now, bool loading, bool playing)
        {
            _fromHost = new List<string>(set);
            _fromHostAt = now;
            if (loading)
            {
                WaitingForHost = false;
                _next = null;
                return HostListAction.Apply;
            }

            if (LoadAnnounced)
            {
                // The load is announced here but this machine is still simulating: the switch waits for the loading process.
                _next = _fromHost;
                WaitingForHost = false;
                return HostListAction.Keep;
            }

            if (playing && WaitingForHost)
            {
                // A load takes far longer than a message, so this should not happen. Following the host
                // late is still better than staying different from it.
                WaitingForHost = false;
                return HostListAction.ApplyLate;
            }

            // For a load this machine has not heard of yet: the host announces its list before the
            // game's own "load this save" message goes out.
            return HostListAction.Keep;
        }

        /// <summary>The list the host sent last, or null.</summary>
        public IReadOnlyList<string>? FromHost => _fromHost;

        public void Reset()
        {
            _fromHost = null;
            _fromHostAt = double.NegativeInfinity;
            _next = null;
            LoadAnnounced = false;
            WaitingForHost = false;
        }
    }
}
