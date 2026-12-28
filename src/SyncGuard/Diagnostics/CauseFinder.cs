using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using SyncGuard.Core;
using SyncGuard.Logic;
using SyncGuard.Net;

namespace SyncGuard.Diagnostics
{
    /// <summary>
    /// What happens to a recording after a desync. Every machine saves its own into the
    /// incident folder; a client also packs it for the host. The host lays the client's
    /// recording next to its own, finds the first place where they differ and writes that
    /// down as cause.txt, with a summary in the game log.
    ///
    /// A recording is a few megabytes of text, so writing, packing and comparing run on a
    /// worker thread, one job after another. Nothing of the game is touched there: the worker
    /// gets plain data and files, and what it has to say is logged later from the game's thread.
    /// </summary>
    internal static class CauseFinder
    {
        private const int MaxJournalBytes = 96 * 1024 * 1024;
        private const int WaitForSaveMs = 2000;

        private static readonly object Gate = new object();
        private static readonly Queue<Action> Jobs = new Queue<Action>();
        private static readonly List<string> Messages = new List<string>();
        private static readonly Dictionary<string, byte[]> Packed = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        private static readonly HashSet<string> Saving = new HashSet<string>(StringComparer.Ordinal);
        private static readonly HashSet<string> DivergenceFolders = new HashSet<string>(StringComparer.Ordinal);
        private static bool _working;

        public static bool Busy
        {
            get
            {
                lock (Gate)
                {
                    return _working || Jobs.Count > 0 || Saving.Count > 0;
                }
            }
        }

        public static bool IsSaving(string folder)
        {
            lock (Gate)
            {
                return Saving.Contains(folder);
            }
        }

        /// <summary>This machine's recording inside an incident folder.</summary>
        public static string OwnPath(string folder, bool asHost)
        {
            return Path.Combine(folder, asHost ? "trace_host.txt" : "trace_client.txt");
        }

        /// <summary>Saves this machine's recording into the incident folder and, if asked, keeps it packed for the host.</summary>
        public static void SaveOwn(string folder, TraceJournal journal, bool asHost, bool pack)
        {
            string path = OwnPath(folder, asHost);
            lock (Gate)
            {
                Saving.Add(folder);
            }

            Run(() =>
            {
                try
                {
                    string text = TraceCodec.ToText(journal);
                    File.WriteAllText(path, text, new UTF8Encoding(false));
                    byte[]? packed = pack ? TraceCodec.Compress(text) : null;
                    lock (Gate)
                    {
                        if (packed != null)
                        {
                            if (Packed.Count >= 8)
                            {
                                Packed.Clear();
                            }

                            Packed[folder] = packed;
                        }
                    }
                }
                catch (Exception e)
                {
                    Say("[Trace] the event journal could not be saved: " + e);
                }
                finally
                {
                    lock (Gate)
                    {
                        Saving.Remove(folder);
                        Monitor.PulseAll(Gate);
                    }
                }
            });
        }

        /// <summary>The packed recording a client sends to the host, or null if there is none for this incident.</summary>
        public static byte[]? TakePacked(string folder)
        {
            lock (Gate)
            {
                // Saved seconds ago on the worker; if that is somehow still going on, it is worth a short wait.
                DateTime giveUp = DateTime.UtcNow.AddMilliseconds(WaitForSaveMs);
                while (Saving.Contains(folder))
                {
                    int left = (int)(giveUp - DateTime.UtcNow).TotalMilliseconds;
                    if (left <= 0 || !Monitor.Wait(Gate, left))
                    {
                        break;
                    }
                }

                if (Packed.TryGetValue(folder, out byte[]? packed))
                {
                    Packed.Remove(folder);
                    return packed;
                }

                return null;
            }
        }

        /// <summary>Host: a client's recording has arrived. Returns where it will be stored; the comparison follows.</summary>
        public static string Receive(string folder, string senderName, int tick, byte[] packed)
        {
            string clientPath = Path.Combine(folder, "from_" + ReportWriter.SafeName(senderName) + "_trace.txt");
            var strings = L10n.Current;
            string hostName = strings.Get(ReportText.Host);
            foreach (PlayerRef player in SessionWatcher.Snapshot)
            {
                if (player.IsLocal)
                {
                    hostName = player.Display;
                }
            }

            Run(() => Say(Compare(folder, clientPath, packed, hostName, senderName, tick, strings)));
            return clientPath;
        }

        /// <summary>Called twice a second on the game's thread: logs what the worker has to say.</summary>
        public static void Pump()
        {
            string[] ready;
            lock (Gate)
            {
                if (Messages.Count == 0)
                {
                    return;
                }

                ready = Messages.ToArray();
                Messages.Clear();
            }

            foreach (string message in ready)
            {
                Log.Warn(message);
            }
        }

        public static void Reset()
        {
            lock (Gate)
            {
                Jobs.Clear();
                Packed.Clear();
                DivergenceFolders.Clear();
            }
        }

        /// <summary>Queues work for the worker thread. It must touch files and plain data only.</summary>
        public static void RunJob(Action job)
        {
            Run(job);
        }

        /// <summary>From the worker thread: a line for the game log, written from the game's thread at the next pump.</summary>
        public static void Report(string message)
        {
            Say(message);
        }

        private static void Run(Action job)
        {
            lock (Gate)
            {
                Jobs.Enqueue(job);
                if (_working)
                {
                    return;
                }

                _working = true;
            }

            try
            {
                ThreadPool.QueueUserWorkItem(_ => Drain());
            }
            catch (Exception)
            {
                // No worker to be had: slower, but nothing is lost.
                Drain();
            }
        }

        private static void Drain()
        {
            while (true)
            {
                Action job;
                lock (Gate)
                {
                    if (Jobs.Count == 0)
                    {
                        _working = false;
                        return;
                    }

                    job = Jobs.Dequeue();
                }

                try
                {
                    job();
                }
                catch (Exception e)
                {
                    Say("[Trace] a journal job failed: " + e);
                }
            }
        }

        private static void Say(string message)
        {
            lock (Gate)
            {
                Messages.Add(message);
            }
        }

        // Worker thread: files and plain data only.
        private static string Compare(string folder, string clientPath, byte[] packed, string hostName, string clientName, int tick, Translations strings)
        {
            string? clientText = TraceCodec.Decompress(packed, MaxJournalBytes);
            if (clientText == null)
            {
                return "[Cause] the event journal of " + clientName + " for tick " + tick + " could not be unpacked.";
            }

            File.WriteAllText(clientPath, clientText, new UTF8Encoding(false));
            string hostPath = Path.Combine(folder, "trace_host.txt");
            if (!File.Exists(hostPath))
            {
                return "[Cause] the host has no event journal for tick " + tick
                    + " (recording is off, or the journal was saved for an incident a moment earlier).";
            }

            TraceJournal? host = TraceCodec.Parse(File.ReadAllText(hostPath));
            TraceJournal? client = TraceCodec.Parse(clientText);
            if (host == null || client == null)
            {
                return "[Cause] an event journal for tick " + tick + " cannot be read (different versions of the mod?).";
            }

            TraceVerdict verdict = TraceCompare.Run(host, client);
            string rendered = TraceReport.Render(verdict, host, client, hostName, clientName, tick, strings);
            string path = Path.Combine(folder, "cause.txt");
            bool hasDivergence = verdict.FirstTick >= 0 || verdict.HostSuspects.Count > 0 || verdict.ClientSuspects.Count > 0;
            bool writePrimary;
            bool writePerPeer;
            lock (Gate)
            {
                writePerPeer = File.Exists(path);
                writePrimary = !writePerPeer || hasDivergence || !DivergenceFolders.Contains(folder);
                if (hasDivergence)
                {
                    DivergenceFolders.Add(folder);
                }
            }

            if (writePrimary)
            {
                File.WriteAllText(path, rendered, new UTF8Encoding(false));
            }

            if (writePerPeer)
            {
                string peerPath = Path.Combine(folder, "cause_" + ReportWriter.SafeName(clientName) + ".txt");
                File.WriteAllText(peerPath, rendered, new UTF8Encoding(false));
                if (!writePrimary)
                {
                    path = peerPath;
                }
            }

            return "[Cause] " + TraceReport.Headline(verdict, hostName, clientName, tick, strings) + "\n  " + path;
        }
    }
}
