using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using HarmonyLib;
using Kingmaker;
using Kingmaker.EntitySystem.Persistence;
using Kingmaker.EntitySystem.Persistence.JsonUtility;
using Kingmaker.GameCommands;
using Kingmaker.Networking;
using Kingmaker.Settings;
using Kingmaker.Utility.Serialization;
using Newtonsoft.Json;
using SyncGuard.Core;
using SyncGuard.Logic;

namespace SyncGuard.Net
{
    /// <summary>
    /// A manual or quick save in a co-op session is written only on the machine of the player
    /// who made it. If that player is not there next time, nobody else can go on from it.
    ///
    /// This sends every such save, once it is written, to the other players who run this mod,
    /// the same way the session save travels (the difference against what they keep, packed
    /// with Brotli: typically a few hundred kilobytes), slowly enough not to get in the game's
    /// way. Each of them keeps it in its own Saved Games as a manual save named after the
    /// player it came from, "Name: save name". The newest one from each player and slot
    /// replaces the one before, so the folder does not fill up.
    ///
    /// Not done with a single-save (Ironman) difficulty: there may be only one save.
    /// </summary>
    internal static class SharedSave
    {
        private const string Feature = Features.SaveShare;

        /// <summary>
        /// At most one part of 24 KB per half second, and only when the network has sent everything else and the
        /// round trip is short: the game's own traffic always goes first. Revision 0.6.13 sent two parts every half
        /// second whatever the line; seen live, a client with a weak upload lost its connection (ClientTimeout)
        /// 19 seconds into sending a 1.5 MB save.
        /// </summary>
        private const int PartsPerPoll = 1;

        private const int MaxRoundTripMs = 250;

        private static AccessTools.FieldRef<PhotonManager, Photon.Realtime.LoadBalancingClient>? _client;

        private const int MaxSaveBytes = 32 * 1024 * 1024;

        private static readonly List<SaveInfo> Written = new List<SaveInfo>();
        private static readonly List<KeyValuePair<int, byte[]>> Outgoing = new List<KeyValuePair<int, byte[]>>();
        private static readonly List<Action> MainThread = new List<Action>();
        private static readonly FileAssembler Assembler = new FileAssembler(MaxSaveBytes);
        private static int _transfer = Environment.TickCount & 0xffff;
        private static int _roomEpoch;
        private static int _receivingWorkers;
        private static volatile bool _busy;
        private static bool _installed;

        public static bool Busy => _busy || Outgoing.Count > 0 || Volatile.Read(ref _receivingWorkers) > 0;

        public static bool Offered => _installed && Main.Settings.ShareSaves && SaveTransfer.CanShare;

        public static void Install()
        {
            if (_installed)
            {
                return;
            }

            // public static void GameCommandQueueExtensions.SchedulePostSaveCallback(this GameCommandQueue, SaveInfo saveInfo, SaveCreateDTO dto)
            // Called on the machine that wrote the save, right after it was committed.
            _installed = SafePatcher.Postfix(
                Feature,
                AccessTools.Method(typeof(GameCommandQueueExtensions), nameof(GameCommandQueueExtensions.SchedulePostSaveCallback)),
                AccessTools.Method(typeof(SharedSave), nameof(AfterSaveWritten)));
            ModChannel.Received -= OnMessage;
            ModChannel.Received += OnMessage;
        }

        public static void Uninstall()
        {
            ModChannel.Received -= OnMessage;
            _installed = false;
            Reset();
        }

        public static void Reset()
        {
            Interlocked.Increment(ref _roomEpoch);
            lock (Written)
            {
                Written.Clear();
            }

            Outgoing.Clear();
            Assembler.Clear();
        }

        public static void OnPeerLeft(int actor)
        {
            Outgoing.RemoveAll(pair => pair.Key == actor);
            Assembler.RemoveSender(actor);
        }

        private static void AfterSaveWritten(SaveInfo saveInfo)
        {
            try
            {
                if (saveInfo != null && (saveInfo.Type == SaveInfo.SaveType.Manual || saveInfo.Type == SaveInfo.SaveType.Quick))
                {
                    lock (Written)
                    {
                        Written.Add(saveInfo);
                    }
                }
            }
            catch (Exception)
            {
                // Nothing of this may reach the game's save.
            }
        }

        /// <summary>Twice a second in a room, on the main thread.</summary>
        public static void Poll(IReadOnlyList<PlayerRef> players)
        {
            lock (MainThread)
            {
                while (MainThread.Count > 0)
                {
                    Action work = MainThread[0];
                    MainThread.RemoveAt(0);
                    try
                    {
                        work();
                    }
                    catch (Exception e)
                    {
                        Log.Error("[" + Feature + "] ", e);
                    }
                }
            }

            for (int i = 0; i < PartsPerPoll && Outgoing.Count > 0 && LineIsFree(); i++)
            {
                KeyValuePair<int, byte[]> part = Outgoing[0];
                if (!ModChannel.Send(part.Key, part.Value))
                {
                    break;
                }

                Outgoing.RemoveAt(0);
            }

            SaveInfo? next = null;
            lock (Written)
            {
                if (!_busy && Written.Count > 0)
                {
                    next = Written[0];
                    Written.RemoveAt(0);
                }
            }

            if (next == null || !Offered || !GameApi.IsPlaying || OnlyOneSave())
            {
                return;
            }

            var targets = new List<int>();
            var holdings = new List<SaveHoldings>();
            bool brotli = true;
            foreach (PlayerRef player in players)
            {
                if (!player.IsLocal && !player.IsInactive && PeerRegistry.Has(player.Actor, Feature))
                {
                    targets.Add(player.Actor);
                    holdings.Add(SaveTransfer.HoldingsOf(player.Actor));
                    brotli &= PeerRegistry.Has(player.Actor, Features.SaveBrotli);
                }
            }

            if (targets.Count == 0)
            {
                return;
            }

            _busy = true;
            SaveInfo save = next;
            string path = save.FolderName;
            string meta = (save.Type == SaveInfo.SaveType.Quick ? "quick" : "manual") + "\t" + Clean(save.Name);
            int transfer = ++_transfer;
            int epoch = Volatile.Read(ref _roomEpoch);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    Prepare(save, path, meta, transfer, epoch, targets, holdings, brotli);
                }
                catch (Exception e)
                {
                    OnMain(() => Log.Warn("[" + Feature + "] the save could not be prepared for the other players (" + e.GetType().Name + ": " + e.Message + ")."));
                }
                finally
                {
                    _busy = false;
                }
            });
        }

        // On a worker thread.
        private static void Prepare(SaveInfo save, string path, string meta, int transfer, int epoch, List<int> targets, List<SaveHoldings> holdings, bool brotli)
        {
            ArraySegment<byte> payload;
            using (save.GetReadScope())
            {
                // The game's own payload of this save: its files without screenshots, the fog of war reduced.
                payload = SavePacker.RepackSaveToSend(path, null, false);
            }

            SavePackResult? packed = SaveTransfer.PackShared(payload, holdings, brotli);
            byte[] data = packed != null ? packed.Package : Copy(payload);
            byte[] head = Encoding.UTF8.GetBytes(meta + "\n");
            var content = new byte[head.Length + data.Length];
            Buffer.BlockCopy(head, 0, content, 0, head.Length);
            Buffer.BlockCopy(data, 0, content, head.Length, data.Length);
            List<byte[]> parts = FileCodec.Encode(0, FileKind.SharedSave, transfer, content);

            OnMain(() =>
            {
                if (epoch != Volatile.Read(ref _roomEpoch))
                {
                    return;
                }

                foreach (int actor in targets)
                {
                    foreach (byte[] part in parts)
                    {
                        Outgoing.Add(new KeyValuePair<int, byte[]>(actor, part));
                    }
                }

                Log.Info("[" + Feature + "] the save '" + meta.Substring(meta.IndexOf('\t') + 1) + "' goes to the other players to keep: "
                    + (data.Length / 1024) + " KB" + (packed != null ? " (a difference against what they keep, of " + (payload.Count / 1024) + " KB)" : string.Empty)
                    + ", at most " + Math.Max(1, parts.Count / (PartsPerPoll * 2)) + " s in the background, longer when the line is busy.");
            });
        }

        private static void OnMessage(int actor, WireMessage type, byte[] framed)
        {
            if (type != WireMessage.File || !FileCodec.TryDecode(framed, framed.Length, out FilePart? part) || part!.Kind != FileKind.SharedSave)
            {
                return;
            }

            if (!Offered || OnlyOneSave())
            {
                return;
            }

            ReceivedFile? file = Assembler.Add(actor, part);
            if (file == null)
            {
                return;
            }

            string sender = NameOf(actor);
            Interlocked.Increment(ref _receivingWorkers);
            try
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        Keep(sender, file.Content);
                    }
                    catch (Exception e)
                    {
                        OnMain(() => Log.Warn("[" + Feature + "] a save from " + sender + " could not be kept (" + e.GetType().Name + ": " + e.Message + ")."));
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _receivingWorkers);
                    }
                });
            }
            catch
            {
                Interlocked.Decrement(ref _receivingWorkers);
                throw;
            }
        }

        // On a worker thread.
        private static void Keep(string sender, byte[] content)
        {
            int end = Array.IndexOf(content, (byte)'\n');
            if (end <= 0 || end > 512)
            {
                throw new InvalidDataException("no description");
            }

            string[] meta = Encoding.UTF8.GetString(content, 0, end).Split('\t');
            string kind = meta[0];
            string name = meta.Length > 1 ? meta[1] : "save";
            var data = new byte[content.Length - end - 1];
            Buffer.BlockCopy(content, end + 1, data, 0, data.Length);

            byte[] payload = SaveTransfer.UnpackShared(data, out SaveExchangeStats? stats);
            byte[] save = SavePacker.RepackReceivedSave(payload);
            save = Rename(save, sender + ": " + name);

            Directory.CreateDirectory(SaveManager.SavePath);
            string file = Path.Combine(SaveManager.SavePath, "Shared_" + FileSafe(sender) + "_" + FileSafe(kind == "quick" ? "quick_" + name : name) + ".zks");
            string temp = file + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".part";
            File.WriteAllBytes(temp, save);
            try
            {
                if (File.Exists(file))
                {
                    File.Delete(file);
                }

                File.Move(temp, file);
            }
            catch (IOException)
            {
                try
                {
                    File.Delete(temp);
                }
                catch (Exception)
                {
                }

                throw;
            }

            OnMain(() =>
            {
                Log.Info("[" + Feature + "] kept the save '" + name + "' of " + sender + " as '" + sender + ": " + name + "' ("
                    + (data.Length / 1024) + " KB arrived" + (stats != null ? ", " + stats.Files + " files checked against the sender's hash" : string.Empty) + ").");
                try
                {
                    Game.Instance.SaveManager.UpdateSaveListAsync();
                }
                catch (Exception)
                {
                    // The list is read again when the load screen opens.
                }
            });
        }

        // The save's header: a manual save named after the player it came from, so that it neither takes
        // part in this machine's rotation of quick saves nor looks like this player's own.
        private static byte[] Rename(byte[] save, string name)
        {
            using var stream = new MemoryStream();
            stream.Write(save, 0, save.Length);
            using (var zip = new ZipArchive(stream, ZipArchiveMode.Update, leaveOpen: true))
            {
                ZipArchiveEntry? entry = zip.GetEntry("header.json");
                if (entry == null)
                {
                    throw new InvalidDataException("the save has no header");
                }

                JsonSerializer serializer = SaveSystemJsonSerializer.Serializer;
                SaveInfo header;
                using (Stream read = entry.Open())
                {
                    header = serializer.DeserializeObject<SaveInfo>(read);
                }

                header.Name = name;
                header.Type = SaveInfo.SaveType.Manual;
                header.SaveId = Guid.NewGuid().ToString("N");
                entry.Delete();
                using Stream write = zip.CreateEntry("header.json").Open();
                serializer.SerializeObject(header, write);
            }

            return stream.ToArray();
        }

        private static bool LineIsFree()
        {
            try
            {
                _client ??= AccessTools.FieldRefAccess<PhotonManager, Photon.Realtime.LoadBalancingClient>("m_LoadBalancingClient");
                Photon.Realtime.LoadBalancingPeer peer = _client(PhotonManager.Instance).LoadBalancingPeer;
                return peer.QueuedOutgoingCommands == 0 && peer.RoundTripTime < MaxRoundTripMs;
            }
            catch (Exception)
            {
                return false;
            }
        }

        private static bool OnlyOneSave()
        {
            try
            {
                return SettingsRoot.Difficulty.OnlyOneSave.GetValue();
            }
            catch (Exception)
            {
                return true;
            }
        }

        private static string NameOf(int actor)
        {
            foreach (PlayerRef player in SessionWatcher.Snapshot)
            {
                if (player.Actor == actor)
                {
                    return Clean(player.NickName);
                }
            }

            return "player " + actor.ToString(CultureInfo.InvariantCulture);
        }

        private static string Clean(string? text)
        {
            string value = (text ?? string.Empty).Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ').Trim();
            if (value.Length > 64)
            {
                value = value.Substring(0, 64);
            }

            return value.Length > 0 ? value : "save";
        }

        private static string FileSafe(string text)
        {
            var result = new StringBuilder();
            foreach (char c in text)
            {
                result.Append(char.IsLetterOrDigit(c) ? c : '_');
            }

            result.Append('_').Append(((uint)Fnv.Hash64(text)).ToString("x8", CultureInfo.InvariantCulture));
            return result.ToString();
        }

        private static byte[] Copy(ArraySegment<byte> segment)
        {
            var copy = new byte[segment.Count];
            Buffer.BlockCopy(segment.Array!, segment.Offset, copy, 0, segment.Count);
            return copy;
        }

        private static void OnMain(Action action)
        {
            lock (MainThread)
            {
                MainThread.Add(action);
            }
        }
    }
}
