using System;
using System.Collections.Generic;
using System.IO;
using Kingmaker.Networking;
using SyncGuard.Core;
using SyncGuard.Logic;
using SyncGuard.Net;
using UnityEngine;

namespace SyncGuard.Diagnostics
{
    /// <summary>
    /// Gathers the evidence of a desync in one place: the host's machine.
    ///
    /// After an incident every client that runs the mod sends the host its own report, its
    /// event journal and the tail of its own game log. The host stores them in the incident
    /// folder next to its own, so one folder shows both sides of the same tick. Nothing is sent unless the
    /// host has announced that it collects, and nothing is ever sent to a player without the
    /// mod.
    ///
    /// Files travel in small parts, a few per half second, on the same reliable channel the
    /// game uses for its commands, so that the transfer cannot stall the game.
    /// </summary>
    internal static class Collector
    {
        private const int PartsPerPump = 4;
        private const int LogTailBytes = 256 * 1024;
        private const float DelaySeconds = 3f;

        private static readonly Queue<KeyValuePair<int, byte[]>> Outgoing = new Queue<KeyValuePair<int, byte[]>>();
        private static readonly List<Pending> Scheduled = new List<Pending>();
        // Room for a packed event journal, which is the largest thing a client sends.
        private static readonly FileAssembler Assembler = new FileAssembler(8 * 1024 * 1024);
        private static int _nextTransferId = 1;

        public static bool Busy => Outgoing.Count > 0 || Scheduled.Count > 0;

        /// <summary>Resolves the incident folder for a tick on the host; set by the desync observer.</summary>
        public static Func<int, string?>? FolderOfTick { get; set; }

        private sealed class Pending
        {
            public float DueTime;
            public int Tick;
            public string? Folder;
        }

        public static void Install()
        {
            ModChannel.Received -= OnMessage;
            ModChannel.Received += OnMessage;
        }

        public static void Uninstall()
        {
            ModChannel.Received -= OnMessage;
            Reset();
        }

        public static void Reset()
        {
            Outgoing.Clear();
            Scheduled.Clear();
            Assembler.Clear();
        }

        public static void OnPeerLeft(int actor)
        {
            Assembler.RemoveSender(actor);
            if (Outgoing.Count == 0)
            {
                return;
            }

            int count = Outgoing.Count;
            for (int i = 0; i < count; i++)
            {
                KeyValuePair<int, byte[]> item = Outgoing.Dequeue();
                if (item.Key != actor)
                {
                    Outgoing.Enqueue(item);
                }
            }
        }

        /// <summary>
        /// Client side: schedules this incident's files for the host. Sending waits a few seconds so
        /// that the report already contains the comparison with the other players and the log
        /// already contains the lines about the incident.
        /// </summary>
        public static void ScheduleSendToHost(int tick, string? folder)
        {
            if (GameApi.IsHost ? folder == null : !Main.Settings.SendToHost)
            {
                return;
            }

            Scheduled.Add(new Pending { DueTime = Time.realtimeSinceStartup + DelaySeconds, Tick = tick, Folder = folder });
        }

        /// <summary>Called twice a second from the session watcher.</summary>
        public static void Pump()
        {
            try
            {
                float now = Time.realtimeSinceStartup;
                for (int i = Scheduled.Count - 1; i >= 0; i--)
                {
                    if (Scheduled[i].DueTime <= now)
                    {
                        if (!GameApi.IsHost && Scheduled[i].Folder != null
                            && CauseFinder.IsSaving(Scheduled[i].Folder!) && now - Scheduled[i].DueTime < 10f)
                        {
                            // Wait for the worker thread to finish packing the journal instead of blocking the main thread.
                            continue;
                        }

                        Pending pending = Scheduled[i];
                        Scheduled.RemoveAt(i);
                        Enqueue(pending);
                    }
                }

                for (int i = 0; i < PartsPerPump && Outgoing.Count > 0; i++)
                {
                    KeyValuePair<int, byte[]> part = Outgoing.Peek();
                    if (!ModChannel.Send(part.Key, part.Value))
                    {
                        break;
                    }

                    Outgoing.Dequeue();
                }
            }
            catch (Exception e)
            {
                Log.Debug("Collector pump failed: " + e.Message);
            }
        }

        private static void Enqueue(Pending pending)
        {
            if (GameApi.IsHost)
            {
                // The host's own log tail goes straight into the incident folder.
                byte[]? own = ReadGameLogTail();
                if (own != null && pending.Folder != null)
                {
                    File.WriteAllBytes(Path.Combine(pending.Folder, "gamelog_host.txt"), own);
                }

                return;
            }

            int host = GameApi.HostActor;
            if (host <= 0 || !PeerRegistry.Has(host, Features.Collect))
            {
                return;
            }

            if (pending.Folder != null)
            {
                string report = ReportWriter.OwnReport(pending.Folder);
                if (File.Exists(report))
                {
                    Enqueue(host, pending.Tick, FileKind.Report, File.ReadAllBytes(report));
                }

                // Before the log: the journal is what the host needs to name the cause.
                if (PeerRegistry.Has(host, Features.Trace))
                {
                    byte[]? journal = CauseFinder.TakePacked(pending.Folder);
                    if (journal != null)
                    {
                        Enqueue(host, pending.Tick, FileKind.Trace, journal);
                    }
                }
            }

            byte[]? log = ReadGameLogTail();
            if (log != null)
            {
                Enqueue(host, pending.Tick, FileKind.GameLog, log);
            }
        }

        private static void Enqueue(int actor, int tick, FileKind kind, byte[] content)
        {
            int id = _nextTransferId++ & 0xFFFF;
            foreach (byte[] part in FileCodec.Encode(tick, kind, id, content))
            {
                Outgoing.Enqueue(new KeyValuePair<int, byte[]>(actor, part));
            }

            Log.Debug("Queued " + kind + " (" + content.Length + " bytes) for actor " + actor);
        }

#if !NEXUS
        /// <summary>Queues a file for one player.</summary>
        public static void Send(int actor, int tick, FileKind kind, byte[] content)
        {
            Enqueue(actor, tick, kind, content);
        }
#endif

        /// <summary>Client side: queues a file for the host. Returns false if there is no host to send to.</summary>
        public static bool SendToHost(int tick, FileKind kind, byte[] content)
        {
            int host = GameApi.HostActor;
            if (host <= 0 || GameApi.IsHost)
            {
                return false;
            }

            Enqueue(host, tick, kind, content);
            return true;
        }

        private static byte[]? ReadGameLogTail()
        {
            return ReadTail(Path.Combine(Application.persistentDataPath, "GameLogFull.txt"), LogTailBytes);
        }

        /// <summary>The last bytes of a log. The game keeps its log open for writing, so it is opened for shared reading.</summary>
        public static byte[]? ReadTail(string path, int maxBytes)
        {
            try
            {
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long start = Math.Max(0, stream.Length - maxBytes);
                    stream.Seek(start, SeekOrigin.Begin);
                    var buffer = new byte[stream.Length - start];
                    int read = 0;
                    while (read < buffer.Length)
                    {
                        int count = stream.Read(buffer, read, buffer.Length - read);
                        if (count <= 0)
                        {
                            break;
                        }

                        read += count;
                    }

                    if (read < buffer.Length)
                    {
                        Array.Resize(ref buffer, read);
                    }

                    if (start > 0 && buffer.Length > 0)
                    {
                        int skip = 0;
                        while (skip < buffer.Length && skip < 3 && (buffer[skip] & 0xC0) == 0x80)
                        {
                            skip++;
                        }

                        if (skip > 0)
                        {
                            var trimmed = new byte[buffer.Length - skip];
                            Buffer.BlockCopy(buffer, skip, trimmed, 0, trimmed.Length);
                            return trimmed;
                        }
                    }

                    return buffer;
                }
            }
            catch (Exception e)
            {
                Log.Debug("Could not read " + Path.GetFileName(path) + ": " + e.Message);
                return null;
            }
        }

        // Host side: a part of a client's file arrived.
        private static void OnMessage(int actor, WireMessage type, byte[] framed)
        {
            if (type != WireMessage.File || !FileCodec.TryDecode(framed, framed.Length, out FilePart? part))
            {
                return;
            }

#if !NEXUS
            // A new version of the mod goes from any player to any player; everything else is evidence for the host.
            if (part!.Kind == FileKind.Update)
            {
                Updater.OnPart(actor, part);
                return;
            }
#endif

            if (part!.Kind == FileKind.SharedSave)
            {
                return; // SharedSave listens for these itself.
            }

            if (!GameApi.IsHost || !Main.Settings.CollectOnHost)
            {
                return;
            }

            ReceivedFile? file = Assembler.Add(actor, part!);
            if (file == null)
            {
                return;
            }

            string sender = SenderLabel(actor);

            if (file.Kind == FileKind.SessionLog || file.Kind == FileKind.SessionTrace)
            {
                SessionEnd.Receive(sender, file);
                return;
            }

            string? folder = FolderOfTick?.Invoke(file.Tick);
            string? path = file.Kind == FileKind.Trace
                ? CauseFinder.Receive(folder ?? ReportWriter.ReceivedFolder(file.Tick), sender, file.Tick, file.Content)
                : ReportWriter.SaveReceived(folder, sender, file);
            if (path != null)
            {
                string what = file.Kind == FileKind.Report ? "report" : file.Kind == FileKind.Trace ? "event journal" : "game log";
                Log.Info("[Desync] received " + what + " of " + sender + " for tick " + file.Tick + ": " + path);
            }
        }

        private static string SenderLabel(int actor)
        {
            string? display = null;
            foreach (PlayerRef player in SessionWatcher.Snapshot)
            {
                if (player.Actor == actor)
                {
                    display = player.Display;
                    break;
                }
            }

            if (string.IsNullOrEmpty(display))
            {
                return "actor" + actor;
            }

            int sameName = 0;
            foreach (PlayerRef player in SessionWatcher.Snapshot)
            {
                if (player.Display == display)
                {
                    sameName++;
                }
            }

            return sameName > 1 ? display + "_" + actor : display!;
        }
    }
}
