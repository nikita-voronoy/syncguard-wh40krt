using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using HarmonyLib;
using Kingmaker;
using Kingmaker.Controllers.Net;
using Kingmaker.Networking;
using Kingmaker.Networking.Desync;
using Kingmaker.Networking.Hash;
using SyncGuard.Core;
using SyncGuard.Logic;
using SyncGuard.Net;
using SyncGuard.Recovery;

namespace SyncGuard.Diagnostics
{
    /// <summary>
    /// Listens to the game's own desync detector and explains what it found.
    ///
    /// It changes nothing about detection or about the simulation: the game still decides
    /// when there is a desync and still shows its own dialog. This class adds two listeners
    /// to the detector's handler lists (the extension point the game built for itself) and
    /// one read-only postfix that remembers the local hash of each tick.
    ///
    /// The game calls desync handlers on the same tick on every machine, because every
    /// machine compares the same set of hashes. That is what makes the digests of two
    /// players comparable.
    /// </summary>
    internal static class DesyncObserver
    {
        private const string Feature = "desync";
        private const int MaxPrintedObjects = 40;

        /// <summary>
        /// In a session that keeps drifting, the game raises "potential desync" again after every
        /// quiet spell. Full reports are limited to one per this many ticks (10 seconds). The limit
        /// is counted in ticks, not wall-clock time, so that every player skips the same incidents
        /// and the digests they do build stay comparable.
        /// </summary>
        private const int MinTicksBetweenReports = 200;

        private static readonly HashRing History = new HashRing(512);
        private static readonly List<int> Scratch = new List<int>();
        private static readonly DigestAssembler Assembler = new DigestAssembler();
        private static readonly List<Incident> Incidents = new List<Incident>();
        private static readonly List<KeyValuePair<int, DigestTable>> Unmatched = new List<KeyValuePair<int, DigestTable>>();
        private static List<IDesyncHandler>? _potentialList;
        private static List<IDesyncHandler>? _seriousList;
        private static Handler? _potential;
        private static Handler? _serious;
        private static int _lastReportedTick = int.MinValue;

        /// <summary>One call of a desync handler on this machine.</summary>
        private sealed class Incident
        {
            public Incident(LocalDigest digest, string? folder)
            {
                Digest = digest;
                Folder = folder;
            }

            public LocalDigest Digest { get; }

            /// <summary>The incident folder, or null when reports are switched off.</summary>
            public string? Folder { get; }
        }

        private sealed class Handler : IDesyncHandler
        {
            private readonly bool _isSerious;

            public Handler(bool isSerious)
            {
                _isSerious = isSerious;
            }

            public void RaiseDesync(HashableState data, DesyncMeta meta)
            {
                try
                {
                    OnDesync(_isSerious, ref data, meta);
                }
                catch (Exception e)
                {
                    Log.Error("Desync handler failed", e);
                }
            }
        }

        public static bool ListenersInstalled { get; private set; }

        public static bool HistoryInstalled { get; private set; }

        /// <summary>Short text about the latest desync, for the settings window.</summary>
        public static string LastSummary { get; private set; } = string.Empty;

        public static void Install()
        {
            InstallListeners();
            if (!HistoryInstalled)
            {
                // public int HashCalculator.GetStateHashByNewMethod(int networkStepIndex)
                // This one and not its one-line caller GetCurrentStateHash: a method that small can be
                // inlined by the JIT, and a patch on an inlined method is silently never called.
                HistoryInstalled = SafePatcher.Postfix(
                    Feature,
                    AccessTools.Method(typeof(HashCalculator), nameof(HashCalculator.GetStateHashByNewMethod)),
                    AccessTools.Method(typeof(DesyncObserver), nameof(RecordLocalHash)));
            }

            ModChannel.Received -= OnMessage;
            ModChannel.Received += OnMessage;
            Collector.FolderOfTick = FolderOfTick;
        }

        // Host side: files from a client belong in the folder of the incident with the same tick.
        //
        // The client's files arrive a few seconds after the incident. By then an automatic resync may have begun
        // and reset the session; the incidents are gone, but their folders are not forgotten for another three
        // minutes. (Seen live: in a run of resyncs every journal of the client landed in a folder of its own,
        // away from the host's, and the cause was not worked out until the resyncs had stopped.)
        private static string? FolderOfTick(int tick)
        {
            foreach (Incident incident in Incidents)
            {
                if (incident.Digest.Table.Tick == tick)
                {
                    return incident.Folder;
                }
            }

            float now = UnityEngine.Time.realtimeSinceStartup;
            for (int i = RecentFolders.Count - 1; i >= 0; i--)
            {
                if (RecentFolders[i].Tick == tick && now - RecentFolders[i].At <= RecentFolderSeconds)
                {
                    return RecentFolders[i].Folder;
                }
            }

            return null;
        }

        private const float RecentFolderSeconds = 180f;

        private static readonly List<RecentFolder> RecentFolders = new List<RecentFolder>();

        private readonly struct RecentFolder
        {
            public RecentFolder(int tick, string folder, float at)
            {
                Tick = tick;
                Folder = folder;
                At = at;
            }

            public int Tick { get; }

            public string Folder { get; }

            public float At { get; }
        }

        public static void Uninstall()
        {
            ModChannel.Received -= OnMessage;
            try
            {
                if (_potential != null)
                {
                    _potentialList?.Remove(_potential);
                }

                if (_serious != null)
                {
                    _seriousList?.Remove(_serious);
                }
            }
            catch (Exception e)
            {
                Log.Debug("Removing desync listeners failed: " + e.Message);
            }

            _potential = null;
            _serious = null;
            _potentialList = null;
            _seriousList = null;
            ListenersInstalled = false;
            HistoryInstalled = false; // the postfix itself is removed by SafePatcher.UnpatchAll
            ResetSession();
        }

        /// <summary>Forgets everything tied to one session (ticks restart after a reload).</summary>
        public static void ResetSession()
        {
            History.Clear();
            Assembler.Clear();
            Incidents.Clear();
            Unmatched.Clear();
            _lastReportedTick = int.MinValue;
        }

        private static void InstallListeners()
        {
            if (ListenersInstalled)
            {
                return;
            }

            try
            {
                object? strategy = AccessTools.Field(typeof(SyncNetManager), "m_DesyncDetectionStrategy")?.GetValue(PhotonManager.Sync);
                if (!(strategy is SlidingWindowDesyncDetectionStrategy))
                {
                    Log.Warn("[" + Feature + "] unexpected desync detection strategy ("
                        + (strategy?.GetType().Name ?? "none") + "); desync reports stay off.");
                    return;
                }

                _potentialList = CollectorsOf(strategy, "m_PotentialDesyncHandler");
                _seriousList = CollectorsOf(strategy, "m_SeriousDesyncHandler");
                if (_potentialList == null || _seriousList == null)
                {
                    Log.Warn("[" + Feature + "] the game's desync handler lists were not found; desync reports stay off.");
                    return;
                }

                _potential = new Handler(isSerious: false);
                _serious = new Handler(isSerious: true);
                _potentialList.Add(_potential);
                _seriousList.Add(_serious);
                ListenersInstalled = true;
            }
            catch (Exception e)
            {
                Log.Error("[" + Feature + "] could not attach to the game's desync detector", e);
            }
        }

        private static List<IDesyncHandler>? CollectorsOf(object strategy, string fieldName)
        {
            object? composite = AccessTools.Field(strategy.GetType(), fieldName)?.GetValue(strategy);
            if (!(composite is CompositeDesyncHandler))
            {
                return null;
            }

            return AccessTools.Field(typeof(CompositeDesyncHandler), "m_Collectors")?.GetValue(composite) as List<IDesyncHandler>;
        }

        // Harmony postfix: read-only, never alters the result. __0 is the tick the hash was computed for;
        // it is bound by position so that a renamed parameter in a game update does not break the patch.
        private static void RecordLocalHash(int __0, int __result)
        {
            History.Record(__0, __result);
        }

        private static void OnDesync(bool serious, ref HashableState state, DesyncMeta meta)
        {
            if ((!GameApi.InRoom && !Rejoin.Reconnecting) || meta.PlayersCount < 2)
            {
                return;
            }

            int tick = meta.Tick;
            if (!serious && _lastReportedTick != int.MinValue && tick >= _lastReportedTick
                && tick - _lastReportedTick < MinTicksBetweenReports)
            {
                Log.Warn("[Desync] potential desync again at tick " + tick + " (no new report: the previous one was at tick "
                    + _lastReportedTick + ").");
                return;
            }

            _lastReportedTick = tick;
            long started = Stopwatch.GetTimestamp();

            // Before anything else here runs: the journal must end where the game noticed.
            TraceJournal? journal = Recorder.SnapshotForIncident(tick, LocalName(), force: serious);
            var lines = new List<string>
            {
                (serious ? "SERIOUS" : "POTENTIAL") + " desync detected by the game at tick " + tick
                    + ", room " + meta.RoomId + ", players " + meta.PlayersCount + ", area " + GameApi.AreaText,
            };
            DescribeHashes(lines);
            DescribeTravel(lines, ref state);

            LocalDigest digest = StateDigest.Build(tick, ref state);
            lines.Add("State digest: " + digest.Table.Count + " pieces hashed separately.");

            string? folder = Main.Settings.DesyncReports ? ReportWriter.Write(serious, tick, lines, digest) : null;
            if (folder != null)
            {
                lines.Add("Report folder: " + folder);
                if (journal != null)
                {
                    CauseFinder.SaveOwn(folder, journal, GameApi.IsHost, pack: !GameApi.IsHost);
                    lines.Add("Event journal: " + journal.Events.Count + " events, ticks " + journal.From + ".." + journal.Until
                        + (GameApi.IsHost ? "; the cause is worked out when the client's journal arrives (cause.txt)."
                            : "; it goes to the host, who works out the cause (cause.txt)."));
                }

                if (serious && Main.Settings.StateDump)
                {
                    string? dump = ReportWriter.WriteStateDump(folder, state);
                    if (dump != null)
                    {
                        lines.Add("Full state: " + dump);
                    }
                }
            }

            Log.Warn("[Desync] " + string.Join("\n  ", lines));
            LastSummary = string.Join("\n", lines);

            var incident = new Incident(digest, folder);
            Incidents.Add(incident);
            if (Incidents.Count > 4)
            {
                Incidents.RemoveAt(0);
            }

            if (!string.IsNullOrEmpty(folder))
            {
                RecentFolders.Add(new RecentFolder(digest.Table.Tick, folder!, UnityEngine.Time.realtimeSinceStartup));
                if (RecentFolders.Count > 12)
                {
                    RecentFolders.RemoveAt(0);
                }
            }

            Share(digest);
            Collector.ScheduleSendToHost(tick, folder);
            if (serious)
            {
                Resync.OnSeriousDesync(tick);
            }

            // A digest from another player for this tick may have arrived before our own handler ran.
            for (int i = Unmatched.Count - 1; i >= 0; i--)
            {
                if (Unmatched[i].Value.Tick == tick)
                {
                    Compare(incident, Unmatched[i].Key, Unmatched[i].Value);
                    Unmatched.RemoveAt(i);
                }
            }

            // The game stood still for this long while the report was written: once per desync, and said out loud.
            long spent = Stopwatch.GetTimestamp() - started;
            Perf.Desync(spent);
            Log.Info("[Desync] writing this report held the game for " + (spent * 1000.0 / Stopwatch.Frequency).ToString("0", CultureInfo.InvariantCulture) + " ms.");
        }

        private static string LocalName()
        {
            foreach (PlayerRef player in SessionWatcher.Snapshot)
            {
                if (player.IsLocal)
                {
                    return (GameApi.IsHost ? "host " : "client ") + player.Display;
                }
            }

            return GameApi.IsHost ? "host" : "client";
        }

        // The area alone does not distinguish a ship's bridge from its cabin. Keep this in
        // the short report too, so the first warning is useful even without a state dump.
        private static void DescribeTravel(List<string> lines, ref HashableState state)
        {
            try
            {
                if (state.signalService != null)
                {
                    lines.Add("  Last registered signal: " + state.signalService.SignalKeyCounter
                        + ", pending: " + string.Join(", ", state.signalService.Signals));
                }

                var unit = state.player?.MainCharacterEntity;
                if (unit != null)
                {
                    var p = unit.Position;
                    lines.Add(string.Format(CultureInfo.InvariantCulture,
                        "  Area part: {0}, main character position: ({1:R}, {2:R}, {3:R})",
                        Game.Instance.CurrentlyLoadedAreaPart?.name, p.x, p.y, p.z));
                }
            }
            catch (Exception e)
            {
                Log.Debug("Travel details unavailable: " + e.Message);
            }
        }

        // The local hash history cannot establish which tick a loading peer last hashed.
        private static void DescribeHashes(List<string> lines)
        {
            try
            {
                int? localHash = null;
                PlayerCommandsCollection<SynchronizedData> sync = Game.Instance.SynchronizedDataController.SynchronizedData;
                foreach (PlayerCommands<SynchronizedData> player in sync.Players)
                {
                    foreach (SynchronizedData data in player.Commands)
                    {
                        if (data.IsEmpty)
                        {
                            continue;
                        }

                        NetworkingManager.GetNickName(player.Player, out string nick);
                        lines.Add("  hash " + data.stateHash.ToString("X8") + " from player " + player.Player.Index
                            + (string.IsNullOrEmpty(nick) ? string.Empty : " " + nick)
                            + (player.Player.IsLocal ? " (this machine)" : string.Empty));
                        if (player.Player.IsLocal)
                        {
                            localHash = data.stateHash;
                        }

                        break;
                    }
                }

                if (localHash.HasValue && History.TryResolveSlice(localHash.Value, Scratch, out HashSlice slice, out int hashTick))
                {
                    string line = "  Latest local hash match at tick " + hashTick + ": state slice '" + slice + "'";
                    if (slice == HashSlice.SceneEntities || slice == HashSlice.AreaPersistent)
                    {
                        line += ", entity chunk " + (HashSchedule.EntityChunkOf(hashTick) + 1) + " of " + HashSchedule.EntityChunkCount;
                    }

                    lines.Add(line + ".");
                }
                else
                {
                    lines.Add("  The local state slice could not be determined.");
                }
            }
            catch (Exception e)
            {
                lines.Add("  (player hashes unavailable: " + e.Message + ")");
            }
        }

        private static void Share(LocalDigest digest)
        {
            if (!Main.Settings.ShareDigests)
            {
                return;
            }

            try
            {
                List<byte[]>? parts = null;
                foreach (PlayerRef player in SessionWatcher.Snapshot)
                {
                    if (player.IsLocal || !PeerRegistry.Has(player.Actor, Features.Digest))
                    {
                        continue;
                    }

                    parts ??= DigestCodec.Encode(digest.Table);
                    foreach (byte[] part in parts)
                    {
                        ModChannel.Send(player.Actor, part);
                    }
                }
            }
            catch (Exception e)
            {
                Log.Debug("Sharing the digest failed: " + e.Message);
            }
        }

        private static void OnMessage(int actor, WireMessage type, byte[] framed)
        {
#if NEXUS
            if (!Main.Settings.ShareDigests)
            {
                return;
            }
#endif
            if (type != WireMessage.Digest || !DigestCodec.TryDecode(framed, framed.Length, out DigestPart? part))
            {
                return;
            }

            DigestTable? table = Assembler.Add(actor, part!);
            if (table == null)
            {
                return;
            }

            foreach (Incident incident in Incidents)
            {
                if (incident.Digest.Table.Tick == table.Tick)
                {
                    Compare(incident, actor, table);
                    return;
                }
            }

            Unmatched.Add(new KeyValuePair<int, DigestTable>(actor, table));
            if (Unmatched.Count > 8)
            {
                Unmatched.RemoveAt(0);
            }
        }

        private static void Compare(Incident incident, int actor, DigestTable theirs)
        {
            LocalDigest mine = incident.Digest;
            DigestDiff diff = DigestTable.Compare(mine.Table, theirs);
            string who = "actor " + actor;
            foreach (PlayerRef player in SessionWatcher.Snapshot)
            {
                if (player.Actor == actor)
                {
                    who = player.Display;
                    break;
                }
            }

            var lines = new List<string>();
            if (diff.IsEmpty)
            {
                lines.Add("Compared with " + who + " at tick " + theirs.Tick + ": all " + mine.Table.Count
                    + " pieces match. The difference is in state this digest does not break down.");
            }
            else
            {
                lines.Add("Compared with " + who + " at tick " + theirs.Tick + ": " + diff.Different.Count
                    + " pieces differ, " + diff.OnlyMine.Count + " exist only here, " + diff.OnlyTheirs.Count + " only there.");
                var names = new List<string>();
                foreach (ulong key in diff.Different)
                {
                    names.Add("differs: " + mine.Label(key));
                }

                foreach (ulong key in diff.OnlyMine)
                {
                    names.Add("only here: " + mine.Label(key));
                }

                names.Sort(StringComparer.Ordinal);
                for (int i = 0; i < names.Count && i < MaxPrintedObjects; i++)
                {
                    lines.Add("  " + names[i]);
                }

                if (names.Count > MaxPrintedObjects)
                {
                    lines.Add("  ... and " + (names.Count - MaxPrintedObjects) + " more (see the report file)");
                }
            }

            Log.Warn("[Desync] " + string.Join("\n  ", lines));
            LastSummary += "\n" + string.Join("\n", lines);

            // The report keeps the complete list.
            var full = new List<string> { "== " + lines[0] + " ==" };
            foreach (ulong key in diff.Different)
            {
                full.Add("  differs: " + mine.Label(key));
            }

            foreach (ulong key in diff.OnlyMine)
            {
                full.Add("  only here: " + mine.Label(key));
            }

            ReportWriter.Append(incident.Folder, full);
        }
    }
}
