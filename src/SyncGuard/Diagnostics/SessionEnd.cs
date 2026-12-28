using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SyncGuard.Core;
using SyncGuard.Logic;
using SyncGuard.Net;
using UnityEngine;

namespace SyncGuard.Diagnostics
{
    /// <summary>
    /// Keeps the evidence of a co-op session that broke off, and gets the client's half of it
    /// to the host.
    ///
    /// A desync is something both machines notice on the same tick, so they can exchange what
    /// they know on the spot. A dropped connection is different: the machine that dropped is
    /// the one that knows why, and it has just lost the way to say so. So each machine keeps
    /// the tail of its game log and its event journal at the moment its session ends, and a
    /// client hands them over the next time it joins the same host. The host files them next
    /// to its own and writes cause.txt: which side dropped, and what its log gives as the
    /// reason.
    ///
    /// A game that crashed or was closed inside a session cannot keep anything. For that case
    /// a marker file exists for as long as a session is running; finding it at the next start
    /// means the previous run ended inside a session, and the previous run's log is still on
    /// disk under the name the game gives it.
    /// </summary>
    internal static class SessionEnd
    {
        private const string MarkerName = "session.marker";
        private const string InfoName = "session.txt";
        private const string PendingName = "pending.txt";
        private const string SentName = "sent.txt";

        // A game that has just lost a player can log megabytes of errors within a second, so the end of the
        // session is looked for in a large piece of the log and only the part around it is kept.
        private const int LogWindowBytes = 8 * 1024 * 1024;
        private const int LogCharsBefore = 200 * 1000;
        private const int LogCharsAfter = 40 * 1000;
        private const int EngineLogTailBytes = 64 * 1024;
        private const float LogDelaySeconds = 2f;
        private const float LookForPendingSeconds = 90f;
        private const int MaxSentAtOnce = 2;

        /// <summary>Both machines enter the session on the tick of the save; a few ticks of slack cost nothing.</summary>
        private const int SessionTickTolerance = 200;

        /// <summary>A frame this long is a pause worth a line in the log.</summary>
        public const float StallSeconds = 2f;

        private static readonly TimeSpan MaxAge = TimeSpan.FromHours(12);
        private static readonly List<Ended> Waiting = new List<Ended>();
        private static readonly List<KeyValuePair<int, string>> Own = new List<KeyValuePair<int, string>>();
        private static readonly HashSet<string> ClientCauseFolders = new HashSet<string>(StringComparer.Ordinal);
        private static readonly List<Action> MainThread = new List<Action>();

        private static bool _playing;
        private static bool _asHost;
        private static int _sessionTick;
        private static string _hostId = string.Empty;
        private static string _room = string.Empty;
        private static string _localName = string.Empty;
        private static string _otherNames = string.Empty;
        private static string? _logStart;
        private static float _lookForPendingUntil;
        private static bool _recovered;

        private sealed class Ended
        {
            public string Folder = string.Empty;
            public string HostId = string.Empty;
            public string LocalName = string.Empty;
            public string OtherNames = string.Empty;
            public bool AsHost;
            public int SessionTick;
            public int EndTick;
            public float Due;
        }

        private static string DataDir => Path.Combine(Application.persistentDataPath, "SyncGuard");

        private static string MarkerPath => Path.Combine(DataDir, MarkerName);

        /// <summary>The session of this room has started (again): every machine is simulating from here.</summary>
        public static void OnPlaying(IReadOnlyList<PlayerRef> players)
        {
            if (!Main.Settings.SessionEndReports)
            {
                return;
            }

            try
            {
                _playing = true;
                _asHost = GameApi.IsHost;
                _sessionTick = GameApi.CurrentTick;
                _room = GameApi.RoomText;
                _hostId = string.Empty;
                LearnPlayers(players);
                WriteMarker();
            }
            catch (Exception e)
            {
                Log.Debug("Could not note the start of the session: " + e.Message);
            }
        }

        // Who is who, for as long as the room can still tell.
        private static void LearnPlayers(IReadOnlyList<PlayerRef> players)
        {
            int host = GameApi.HostActor;
            var others = new List<string>();
            foreach (PlayerRef player in players)
            {
                if (player.Actor == host)
                {
                    _hostId = player.UserId;
                }

                if (player.IsLocal)
                {
                    _localName = player.Display;
                }
                else
                {
                    others.Add(player.Display);
                }
            }

            if (others.Count > 0)
            {
                _otherNames = string.Join(", ", others);
            }
        }

        private static void WriteMarker()
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(
                MarkerPath,
                "host=" + _hostId + "\nrole=" + Role(_asHost) + "\nsession=" + _sessionTick.ToString(CultureInfo.InvariantCulture)
                    + "\nroom=" + _room + "\nlocal=" + _localName + "\nothers=" + _otherNames + "\nlogstart=" + LogStart() + "\n",
                new UTF8Encoding(false));
        }

        /// <summary>
        /// The session is over, or this machine is no longer in the room. Call before anything about the
        /// room is forgotten; a second call for the same session does nothing.
        /// </summary>
        public static void OnSessionEnded()
        {
            _lookForPendingUntil = 0;
            DeleteMarker();
            if (!_playing)
            {
                return;
            }

            _playing = false;
            try
            {
                int endTick = GameApi.CurrentTick;
                string folder = ReportWriter.SessionEndFolder(endTick, null);
                TraceJournal? journal = Recorder.Snapshot(Role(_asHost));
                if (journal != null)
                {
                    CauseFinder.SaveOwn(folder, journal, _asHost, pack: false);
                }

                File.WriteAllText(Path.Combine(folder, InfoName), Info(_sessionTick, endTick, _asHost, _hostId, _room, previousRun: false), new UTF8Encoding(false));

                // The lines about the disconnect are still being written; the log is read a moment later.
                Waiting.Add(new Ended
                {
                    Folder = folder,
                    HostId = _hostId,
                    AsHost = _asHost,
                    SessionTick = _sessionTick,
                    EndTick = endTick,
                    LocalName = _localName,
                    OtherNames = _otherNames,
                    Due = Time.realtimeSinceStartup + LogDelaySeconds,
                });
                Remember(_sessionTick, folder);
                Log.Info("[Session] the co-op session that started at tick " + _sessionTick + " ended at tick " + endTick
                    + ". Kept to find out why: " + folder);

                // Here, so that it is in the piece of the log that is kept and sent to the host.
                Log.Info(Perf.Summary());
            }
            catch (Exception e)
            {
                Log.Error("[Session] could not keep the evidence of the session's end", e);
            }
        }

        /// <summary>A session has just ended and its log has not been put away yet.</summary>
        public static bool Busy => Waiting.Count > 0;

        public static void OnJoinedRoom()
        {
            _lookForPendingUntil = Time.realtimeSinceStartup + LookForPendingSeconds;
        }

        /// <summary>Twice a second, in a room or not: writes the log tails that were waiting for the log to settle.</summary>
        public static void Pump()
        {
            DrainMainThread();
            if (Waiting.Count == 0)
            {
                return;
            }

            float now = Time.realtimeSinceStartup;
            for (int i = Waiting.Count - 1; i >= 0; i--)
            {
                Ended ended = Waiting[i];
                if (ended.Due > now)
                {
                    continue;
                }

                Waiting.RemoveAt(i);
                try
                {
                    byte[]? window = Collector.ReadTail(Path.Combine(Application.persistentDataPath, "GameLogFull.txt"), LogWindowBytes);
                    if (window == null)
                    {
                        continue;
                    }

                    string excerpt = SessionEndReport.Excerpt(Encoding.UTF8.GetString(window), LogCharsBefore, LogCharsAfter, previousRun: false);
                    WriteLog(
                        ended.Folder, ended.AsHost, SessionEndReport.Header(ended.SessionTick, ended.EndTick, previousRun: false, Main.Version),
                        new UTF8Encoding(false).GetBytes(excerpt), null);
                    if (!ended.AsHost)
                    {
                        if (Main.Settings.SendToHost && ended.HostId.Length > 0)
                        {
                            WritePending(ended.Folder, ended.HostId, ended.SessionTick);
                        }

                        continue;
                    }

                    // The host says at once what its own side shows; the client's side replaces this when it arrives.
                    string folder = ended.Folder;
                    var strings = L10n.Current;
                    string hostName = ended.LocalName.Length > 0 ? ended.LocalName : strings.Get("Report.Host");
                    string clientName = ended.OtherNames.Length > 0 ? ended.OtherNames : strings.Get("Report.Client");
                    int sessionTick = ended.SessionTick;
                    CauseFinder.RunJob(() => CauseFinder.Report(Summarise(folder, null, hostName, clientName, sessionTick, strings)));
                }
                catch (Exception e)
                {
                    Log.Error("[Session] could not keep the game log of the session's end", e);
                }
            }
        }

        /// <summary>Twice a second while in a room: a client hands over what it kept, once the host is known to take it.</summary>
        public static void Poll(IReadOnlyList<PlayerRef> players)
        {
            if (_playing && _hostId.Length == 0)
            {
                // The room had not listed the host yet when the session started.
                try
                {
                    LearnPlayers(players);
                    if (_hostId.Length > 0)
                    {
                        WriteMarker();
                    }
                }
                catch (Exception e)
                {
                    Log.Debug("Could not complete the session marker: " + e.Message);
                }
            }

            if (_lookForPendingUntil <= 0)
            {
                return;
            }

            if (Time.realtimeSinceStartup > _lookForPendingUntil || GameApi.IsHost || !Main.Settings.SendToHost)
            {
                _lookForPendingUntil = 0;
                return;
            }

            int host = GameApi.HostActor;
            if (host <= 0 || !PeerRegistry.Has(host, Features.SessionEnd))
            {
                return; // the host's copy of the mod has not announced itself yet
            }

            string hostId = string.Empty;
            foreach (PlayerRef player in players)
            {
                if (player.Actor == host)
                {
                    hostId = player.UserId;
                }
            }

            if (hostId.Length == 0)
            {
                return;
            }

            _lookForPendingUntil = 0;
            try
            {
                SendPending(hostId);
            }
            catch (Exception e)
            {
                Log.Error("[Session] could not send the kept evidence to the host", e);
            }
        }

        /// <summary>Once, at start-up: did the previous run of the game end inside a session?</summary>
        public static void RecoverPreviousRun()
        {
            if (_recovered)
            {
                return;
            }

            _recovered = true;
            try
            {
                if (!File.Exists(MarkerPath))
                {
                    return;
                }

                Dictionary<string, string> marker = ReadPairs(MarkerPath);
                DeleteMarker();
                if (!Main.Settings.SessionEndReports)
                {
                    return;
                }

                // The game renames the log of a run when the next run starts. Its first line carries the
                // time the run began, which tells this run's predecessor from an older one.
                string previous = Path.Combine(Application.persistentDataPath, "GameLogFullPrev.txt");
                marker.TryGetValue("logstart", out string? logStart);
                if (!File.Exists(previous) || string.IsNullOrEmpty(logStart) || FirstLine(previous) != logStart)
                {
                    return;
                }

                byte[]? window = Collector.ReadTail(previous, LogWindowBytes);
                if (window == null)
                {
                    return;
                }

                string excerpt = SessionEndReport.Excerpt(Encoding.UTF8.GetString(window), LogCharsBefore, LogCharsAfter, previousRun: true);
                byte[] tail = new UTF8Encoding(false).GetBytes(excerpt);

                marker.TryGetValue("session", out string? sessionText);
                int.TryParse(sessionText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sessionTick);
                marker.TryGetValue("host", out string? hostId);
                marker.TryGetValue("room", out string? room);
                marker.TryGetValue("local", out string? localSaved);
                marker.TryGetValue("others", out string? othersSaved);
                bool asHost = marker.TryGetValue("role", out string? role) && role == "host";

                string folder = ReportWriter.SessionEndFolder(sessionTick, "previous-run");
                File.WriteAllText(Path.Combine(folder, InfoName), Info(sessionTick, -1, asHost, hostId ?? string.Empty, room ?? string.Empty, previousRun: true), new UTF8Encoding(false));

                // The engine's own log is where a crash leaves its trace.
                byte[]? engine = Collector.ReadTail(Path.Combine(Application.persistentDataPath, "Player-prev.log"), EngineLogTailBytes);
                WriteLog(folder, asHost, SessionEndReport.Header(sessionTick, -1, previousRun: true, Main.Version), tail, engine);
                if (!asHost && !string.IsNullOrEmpty(hostId) && Main.Settings.SendToHost)
                {
                    WritePending(folder, hostId!, sessionTick);
                }
                else if (asHost)
                {
                    var strings = L10n.Current;
                    string hostName = !string.IsNullOrEmpty(localSaved) ? localSaved! : strings.Get("Report.Host");
                    string clientName = !string.IsNullOrEmpty(othersSaved) ? othersSaved! : strings.Get("Report.Client");
                    CauseFinder.RunJob(() => CauseFinder.Report(Summarise(folder, null, hostName, clientName, sessionTick, strings)));
                }

                Remember(sessionTick, folder);
                Log.Info("[Session] the previous run of the game ended inside a co-op session without leaving it (a crash, a kill or a quit). Its log is kept: " + folder);
            }
            catch (Exception e)
            {
                Log.Error("[Session] could not look at how the previous run ended", e);
            }
        }

        /// <summary>Host: a client's file about a session that broke off has arrived.</summary>
        public static void Receive(string senderName, ReceivedFile file)
        {
            try
            {
                string? existing = FolderOfSession(file.Tick);
                string folder = existing ?? ReportWriter.SessionEndFolder(file.Tick, "received");
                if (existing == null)
                {
                    Remember(file.Tick, folder);
                }

                string safe = ReportWriter.SafeName(senderName);
                if (file.Kind == FileKind.SessionTrace)
                {
                    // Sent first; the report is written when the log follows.
                    byte[] packed = file.Content;
                    string tracePath = Path.Combine(folder, "from_" + safe + "_trace.txt");
                    CauseFinder.RunJob(() =>
                    {
                        string? text = TraceCodec.Decompress(packed, 96 * 1024 * 1024);
                        if (text != null)
                        {
                            File.WriteAllText(tracePath, text, new UTF8Encoding(false));
                        }
                    });
                    Log.Info("[Session] received the event journal of " + senderName + " about the session that broke off: " + tracePath);
                    return;
                }

                string logPath = Path.Combine(folder, "from_" + safe + "_gamelog.txt");
                File.WriteAllBytes(logPath, file.Content);
                Log.Info("[Session] received the game log of " + senderName + " about the session that broke off: " + logPath);

                var strings = L10n.Current;
                string hostName = strings.Get("Report.Host");
                foreach (PlayerRef player in SessionWatcher.Snapshot)
                {
                    if (player.IsLocal)
                    {
                        hostName = player.Display;
                    }
                }

                int sessionTick = file.Tick;
                CauseFinder.RunJob(() => CauseFinder.Report(Summarise(folder, safe, hostName, senderName, sessionTick, strings)));
            }
            catch (Exception e)
            {
                Log.Error("[Session] could not store what " + senderName + " sent about the session that broke off", e);
            }
        }

        /// <summary>The game stood still for one long frame.</summary>
        public static void NoteStall(float seconds, bool loading)
        {
            string text = seconds.ToString("0.0", CultureInfo.InvariantCulture) + " s (one frame took that long), tick " + GameApi.CurrentTick
                + (loading ? ", while loading" : string.Empty);
            Log.Warn("[Stall] the game did not run for " + text);
            Recorder.Add(TraceKind.Note, "the game did not run for " + text, stack: false);
        }

        public static void Reset()
        {
            DeleteMarker();
            Waiting.Clear();
            lock (MainThread)
            {
                MainThread.Clear();
            }

            lock (ClientCauseFolders)
            {
                ClientCauseFolders.Clear();
            }

            _playing = false;
            _lookForPendingUntil = 0;
        }

        // Worker thread: files and plain data only.
        private static string Summarise(string folder, string? safeSender, string hostName, string clientName, int sessionTick, Translations strings)
        {
            string? hostLog = ReadText(Path.Combine(folder, "gamelog_host.txt"));
            string? clientLog = safeSender == null ? null : ReadText(Path.Combine(folder, "from_" + safeSender + "_gamelog.txt"));
            TraceJournal? hostJournal = TraceCodec.Parse(ReadText(Path.Combine(folder, "trace_host.txt")));
            TraceJournal? clientJournal = safeSender == null ? null : TraceCodec.Parse(ReadText(Path.Combine(folder, "from_" + safeSender + "_trace.txt")));
            TraceVerdict? verdict = hostJournal != null && clientJournal != null ? TraceCompare.Run(hostJournal, clientJournal) : null;
            LogFindings? host = hostLog != null ? SessionEndReport.Read(hostLog) : null;
            LogFindings? client = clientLog != null ? SessionEndReport.Read(clientLog) : null;

            string rendered = SessionEndReport.Render(host, client, verdict, hostJournal, clientJournal, hostName, clientName, sessionTick, strings);
            string path = Path.Combine(folder, "cause.txt");
            if (safeSender == null)
            {
                File.WriteAllText(path, rendered, new UTF8Encoding(false));
            }
            else
            {
                bool clientExplains = client != null && (client.DisconnectCause != null || client.Crashed || client.PreviousRun
                    || client.ExceptionCount > 0 || (verdict != null && (verdict.FirstTick >= 0 || verdict.ClientSuspects.Count > 0)));
                bool writePrimary;
                bool hadPreviousClient;
                lock (ClientCauseFolders)
                {
                    hadPreviousClient = ClientCauseFolders.Contains(folder);
                    writePrimary = !hadPreviousClient || clientExplains;
                    if (clientExplains)
                    {
                        ClientCauseFolders.Add(folder);
                    }
                }

                if (writePrimary)
                {
                    File.WriteAllText(path, rendered, new UTF8Encoding(false));
                }

                if (hadPreviousClient)
                {
                    string peerPath = Path.Combine(folder, "cause_" + safeSender + ".txt");
                    File.WriteAllText(peerPath, rendered, new UTF8Encoding(false));
                    if (!writePrimary)
                    {
                        path = peerPath;
                    }
                }
            }

            return "[Cause] " + strings.Get("Report.EndPrefix")
                + SessionEndReport.Headline(host, client, hostName, clientName, strings) + "\n  " + path;
        }

        // A client's kept evidence goes to the host it was playing with, and to nobody else.
        private static void SendPending(string hostId)
        {
            int sent = 0;
            foreach (DirectoryInfo folder in ReportWriter.SessionEndFolders())
            {
                string pending = Path.Combine(folder.FullName, PendingName);
                if (!File.Exists(pending))
                {
                    continue;
                }

                if (DateTime.UtcNow - folder.CreationTimeUtc > MaxAge)
                {
                    File.Delete(pending);
                    continue;
                }

                Dictionary<string, string> info = ReadPairs(pending);
                if (!info.TryGetValue("host", out string? wanted) || wanted != hostId
                    || !info.TryGetValue("session", out string? sessionText)
                    || !int.TryParse(sessionText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sessionTick))
                {
                    continue;
                }

                string log = Path.Combine(folder.FullName, "gamelog_client.txt");
                if (!File.Exists(log))
                {
                    continue;
                }

                string folderPath = folder.FullName;
                string trace = Path.Combine(folderPath, "trace_client.txt");
                int tick = sessionTick;
                string targetHost = hostId;
                CauseFinder.RunJob(() =>
                {
                    byte[]? compressedTrace = File.Exists(trace) ? TraceCodec.Compress(File.ReadAllText(trace)) : null;
                    byte[] logBytes = File.ReadAllBytes(log);
                    lock (MainThread)
                    {
                        MainThread.Add(() => DeliverPending(folderPath, pending, targetHost, tick, compressedTrace, logBytes));
                    }
                });
                if (++sent >= MaxSentAtOnce)
                {
                    break;
                }
            }
        }

        private static void DeliverPending(string folderPath, string pending, string expectedHostId, int sessionTick, byte[]? compressedTrace, byte[] logBytes)
        {
            if (GameApi.IsHost || !Main.Settings.SendToHost)
            {
                return;
            }

            int host = GameApi.HostActor;
            if (host <= 0 || !PeerRegistry.Has(host, Features.SessionEnd))
            {
                return;
            }

            string currentHostId = string.Empty;
            foreach (PlayerRef player in SessionWatcher.Snapshot)
            {
                if (player.Actor == host)
                {
                    currentHostId = player.UserId;
                }
            }

            if (currentHostId != expectedHostId)
            {
                return;
            }

            // The journal first: the host writes its summary when the log arrives.
            if (compressedTrace != null)
            {
                Collector.SendToHost(sessionTick, FileKind.SessionTrace, compressedTrace);
            }

            if (!Collector.SendToHost(sessionTick, FileKind.SessionLog, logBytes))
            {
                return;
            }

            string done = Path.Combine(folderPath, SentName);
            if (File.Exists(done))
            {
                File.Delete(done);
            }

            if (File.Exists(pending))
            {
                File.Move(pending, done);
            }

            Log.Info("[Session] sent the host what this machine kept about the session that broke off: " + folderPath);
        }

        private static void DrainMainThread()
        {
            Action[] ready;
            lock (MainThread)
            {
                if (MainThread.Count == 0)
                {
                    return;
                }

                ready = MainThread.ToArray();
                MainThread.Clear();
            }

            foreach (Action action in ready)
            {
                try
                {
                    action();
                }
                catch (Exception e)
                {
                    Log.Debug("SessionEnd main-thread action failed: " + e.Message);
                }
            }
        }

        // The host's own folder for the session that started at this tick, if it kept one.
        private static string? FolderOfSession(int sessionTick)
        {
            for (int i = Own.Count - 1; i >= 0; i--)
            {
                if (Math.Abs((long)Own[i].Key - sessionTick) <= SessionTickTolerance && Directory.Exists(Own[i].Value))
                {
                    return Own[i].Value;
                }
            }

            int looked = 0;
            foreach (DirectoryInfo folder in ReportWriter.SessionEndFolders())
            {
                if (++looked > 8)
                {
                    break;
                }

                string info = Path.Combine(folder.FullName, InfoName);
                if (!File.Exists(info))
                {
                    continue;
                }

                Dictionary<string, string> pairs = ReadPairs(info);
                if (pairs.TryGetValue("role", out string? role) && role == "host"
                    && pairs.TryGetValue("session", out string? text)
                    && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int tick)
                    && Math.Abs((long)tick - sessionTick) <= SessionTickTolerance)
                {
                    return folder.FullName;
                }
            }

            return null;
        }

        private static void Remember(int sessionTick, string folder)
        {
            Own.Add(new KeyValuePair<int, string>(sessionTick, folder));
            if (Own.Count > 8)
            {
                Own.RemoveAt(0);
            }
        }

        private static void WriteLog(string folder, bool asHost, string header, byte[] tail, byte[]? engineLog)
        {
            using (var stream = new FileStream(Path.Combine(folder, asHost ? "gamelog_host.txt" : "gamelog_client.txt"), FileMode.Create, FileAccess.Write))
            {
                byte[] first = new UTF8Encoding(false).GetBytes(header + "\n");
                stream.Write(first, 0, first.Length);
                stream.Write(tail, 0, tail.Length);
                if (engineLog != null)
                {
                    byte[] title = new UTF8Encoding(false).GetBytes("\n\n===== Player-prev.log (the engine's own log of that run) =====\n");
                    stream.Write(title, 0, title.Length);
                    stream.Write(engineLog, 0, engineLog.Length);
                }
            }
        }

        private static void WritePending(string folder, string hostId, int sessionTick)
        {
            File.WriteAllText(
                Path.Combine(folder, PendingName),
                "host=" + hostId + "\nsession=" + sessionTick.ToString(CultureInfo.InvariantCulture) + "\n",
                new UTF8Encoding(false));
        }

        private static string Info(int sessionTick, int endTick, bool asHost, string hostId, string room, bool previousRun)
        {
            return "session=" + sessionTick.ToString(CultureInfo.InvariantCulture)
                + "\nended=" + endTick.ToString(CultureInfo.InvariantCulture)
                + "\nrole=" + Role(asHost) + "\nhost=" + hostId + "\nroom=" + room
                + "\nprevious-run=" + (previousRun ? "1" : "0")
                + "\nmod=" + Main.Version + "\ntime=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "\n";
        }

        private static string Role(bool asHost)
        {
            return asHost ? "host" : "client";
        }

        private static void DeleteMarker()
        {
            try
            {
                File.Delete(MarkerPath);
            }
            catch (Exception e)
            {
                Log.Debug("Could not remove the session marker: " + e.Message);
            }
        }

        // The first line of this run's game log; read once it is non-empty.
        private static string LogStart()
        {
            if (string.IsNullOrEmpty(_logStart))
            {
                _logStart = FirstLine(Path.Combine(Application.persistentDataPath, "GameLogFull.txt"));
            }

            return _logStart!;
        }

        private static string FirstLine(string path)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    var buffer = new byte[300];
                    int read = stream.Read(buffer, 0, buffer.Length);
                    string text = Encoding.UTF8.GetString(buffer, 0, Math.Max(0, read));
                    int end = text.IndexOf('\n');
                    return (end >= 0 ? text.Substring(0, end) : text).Trim();
                }
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private static string? ReadText(string path)
        {
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }

        private static Dictionary<string, string> ReadPairs(string path)
        {
            var pairs = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string line in File.ReadAllLines(path))
            {
                int equals = line.IndexOf('=');
                if (equals > 0)
                {
                    pairs[line.Substring(0, equals).Trim()] = line.Substring(equals + 1).Trim();
                }
            }

            return pairs;
        }
    }
}
