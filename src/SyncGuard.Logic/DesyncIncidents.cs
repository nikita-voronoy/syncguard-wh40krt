using System;
using System.Collections.Generic;

namespace SyncGuard.Logic
{
    internal sealed class DesyncIncident
    {
        public DesyncIncident(LocalDigest digest, string? folder)
        {
            Digest = digest;
            Folder = folder;
        }

        public int Tick => Digest.Table.Tick;
        public LocalDigest Digest { get; }
        public string? Folder { get; }
    }

    /// <summary>Pairs local reports, remote digests and late client files by simulation tick.</summary>
    internal sealed class DesyncIncidents
    {
        // All peers must use the same tick interval for potential desyncs. Only the
        // lifetime of a folder for late files depends on local wall-clock time.
        private const int MinTicksBetweenReports = 200;
        private const float RecentFolderSeconds = 180f;
        private const int MaxIncidents = 4;
        private const int MaxPending = 8;
        private const int MaxFolders = 12;

        private readonly Func<float> _now;
        private readonly Action<DesyncIncident, int, DigestTable> _compare;
        private readonly List<DesyncIncident> _incidents = new List<DesyncIncident>();
        private readonly List<(int Actor, DigestTable Table)> _pending = new List<(int, DigestTable)>();
        private readonly List<(int Tick, string Path, float At)> _folders = new List<(int, string, float)>();

        public DesyncIncidents(Func<float> now, Action<DesyncIncident, int, DigestTable> compare)
        {
            _now = now;
            _compare = compare;
        }

        public int? LastReportedTick { get; private set; }

        public bool TryBegin(int tick, bool serious)
        {
            if (!serious && LastReportedTick is int last && tick >= last && tick - last < MinTicksBetweenReports)
            {
                return false;
            }

            LastReportedTick = tick;
            return true;
        }

        public void Record(DesyncIncident incident)
        {
            Remember(_incidents, incident, MaxIncidents);
            if (!string.IsNullOrEmpty(incident.Folder))
            {
                Remember(_folders, (incident.Tick, incident.Folder!, _now()), MaxFolders);
            }
        }

        public string? FolderOfTick(int tick)
        {
            DesyncIncident? current = Find(tick);
            if (current != null)
            {
                // A current incident with reports disabled also shadows any old folder.
                return current.Folder;
            }

            float now = _now();
            for (int i = _folders.Count - 1; i >= 0; i--)
            {
                var folder = _folders[i];
                if (folder.Tick == tick && now - folder.At <= RecentFolderSeconds)
                {
                    return folder.Path;
                }
            }

            return null;
        }

        public void Receive(int actor, DigestTable table)
        {
            DesyncIncident? match = Find(table.Tick);
            if (match != null)
            {
                _compare(match, actor, table);
                return;
            }

            Remember(_pending, (actor, table), MaxPending);
        }

        // A remote digest can arrive before our own handler runs. Compare those
        // only after the local journal is saved and recovery has been scheduled.
        public void ComparePending(DesyncIncident incident)
        {
            for (int i = _pending.Count - 1; i >= 0; i--)
            {
                var item = _pending[i];
                if (item.Table.Tick == incident.Tick)
                {
                    _compare(incident, item.Actor, item.Table);
                    _pending.RemoveAt(i);
                }
            }
        }

        public void ResetSession()
        {
            _incidents.Clear();
            _pending.Clear();
            LastReportedTick = null;
            // Keep recent folders. A resync can begin before the client's files arrive.
        }

        private DesyncIncident? Find(int tick)
        {
            foreach (DesyncIncident incident in _incidents)
            {
                if (incident.Tick == tick)
                {
                    return incident;
                }
            }

            return null;
        }

        private static void Remember<T>(List<T> items, T item, int limit)
        {
            items.Add(item);
            if (items.Count > limit)
            {
                items.RemoveAt(0);
            }
        }
    }
}
