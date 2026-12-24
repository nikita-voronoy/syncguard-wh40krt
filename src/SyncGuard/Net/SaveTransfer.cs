using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Threading;
using HarmonyLib;
using Kingmaker.EntitySystem.Persistence;
using Kingmaker.Networking;
using Kingmaker.Networking.Tools;
using SyncGuard.Core;
using SyncGuard.Logic;

namespace SyncGuard.Net
{
    /// <summary>
    /// A faster transfer of the save between players who both run this mod.
    ///
    /// The game sends the whole save, nine megabytes and growing, every time a session starts or
    /// a save is loaded, through a relay that passes about a quarter of a megabyte a second:
    /// forty seconds each time. Three things are done about it:
    ///
    ///   - both sides keep the save that travelled, whoever sent it, and the next one goes as a
    ///     difference: a file the receiver holds already is not sent, a file it holds an earlier
    ///     version of goes as changes, and only the rest goes whole (SaveExchange);
    ///   - both players' games write saves of the same campaign (each machine makes its own
    ///     autosave at every change of area), so a machine that is not hosting reads its own
    ///     newest save, and whatever the host's save shares with it is not sent either. It makes no
    ///     difference which player hosts next, or from whose copy of the game the save is loaded;
    ///   - what does travel is packed with Brotli from the game's runtime instead of deflate.
    ///
    /// The game's own code stays in charge of everything else. It asks SavePacker for the bytes
    /// to send and hands the received bytes back to SavePacker; this class only replaces those
    /// bytes on the way out and puts the original ones back on the way in. The transport, the
    /// progress bar and the loading that follows see a smaller payload and nothing else.
    ///
    /// It is used only when every other player in the room has announced it. On the receiving
    /// side every rebuilt file is checked against the hash the sender gave; a save that does not
    /// check out is refused, never loaded. And it gets one chance: if preparing or rebuilding a
    /// save ever fails, this copy stops offering the feature until the game is restarted, so the
    /// very next attempt travels the game's own way.
    /// </summary>
    internal static class SaveTransfer
    {
        private const string Feature = "save-transfer";

        /// <summary>What the relay was measured to pass, for the estimate in the log line.</summary>
        private const double RelayKilobytesPerSecond = 233;

        private static readonly ISaveCodec Deflate = new DeflateCodec();
        private static readonly SaveHoldings NothingHeld = new SaveHoldings();
        private static readonly List<string> Messages = new List<string>();
        private static readonly Dictionary<int, SaveHoldings> PeerHoldings = new Dictionary<int, SaveHoldings>();
        private static readonly Dictionary<int, int> Announced = new Dictionary<int, int>();

        private static NativeBrotli? _brotli;
        private static string? _brotliProblem;
        private static string? _problem;
        private static SaveStore? _store;
        private static string _folder = string.Empty;
        private static string _savesFolder = string.Empty;
        private static volatile Targets? _targets;
        private static volatile Announcement? _announcement;
        private static int _announcements;
        private static int _activeWorkers;
        private static volatile bool _broken;
        private static bool _ownSaveRead;

        public static bool Busy => Volatile.Read(ref _activeWorkers) > 0;

        /// <summary>The actual recipients when LoadSave was sent, for the worker that packs this save.</summary>
        private sealed class Targets
        {
            public Targets(bool allBrotli, List<SaveHoldings> holdings)
            {
                AllBrotli = allBrotli;
                Holdings = holdings;
            }

            public bool AllBrotli { get; }

            /// <summary>For each other player, what that player's copy of the mod said it keeps.</summary>
            public List<SaveHoldings> Holdings { get; }
        }

        /// <summary>What this machine keeps, ready to be told to others; made off the main thread.</summary>
        private sealed class Announcement
        {
            public Announcement(byte[] framed, int number)
            {
                Framed = framed;
                Number = number;
            }

            public byte[] Framed { get; }

            public int Number { get; }
        }

        public static bool Installed { get; private set; }

        /// <summary>Announced to the other players: this copy can take a save as a difference.</summary>
        public static bool Offered => Installed && !_broken && Main.Settings.FastSaveTransfer;

        /// <summary>Announced to the other players: this copy can unpack Brotli.</summary>
        public static bool BrotliOffered => Offered && _brotli != null;

        public static string Status
        {
            get
            {
                if (!Main.Settings.FastSaveTransfer)
                {
                    return "switched off in the settings";
                }

                if (!Installed)
                {
                    return "the game's own way (" + (_problem ?? "not set up") + ")";
                }

                if (_broken)
                {
                    return "the game's own way until the game is restarted (" + _problem + ")";
                }

                return "as a difference, when every player has this; checked on this machine at start-up; packed with "
                    + (_brotli != null ? "Brotli from the game's runtime" : "deflate (no Brotli in this runtime: " + _brotliProblem + ")");
            }
        }

        /// <summary>On the main thread, at start-up.</summary>
        public static void Install()
        {
            if (Installed)
            {
                return;
            }

            string data = UnityEngine.Application.persistentDataPath;
            _folder = Path.Combine(data, "SyncGuard", "SaveCache");
            _savesFolder = Path.Combine(data, "Saved Games");
            _store = new SaveStore(_folder);
            _broken = false;

            // Everything but the game's two methods is tried out right here, on the runtime the game runs
            // on: zip, hashing, packing, the folder. With Brotli first, and without it if that is what fails.
            _brotli = NativeBrotli.TryCreate(out _brotliProblem);
            _problem = SavePipeline.SelfTest(_folder, _brotli ?? Deflate, Codecs);
            if (_problem != null && _brotli != null)
            {
                _brotliProblem = _problem;
                _brotli = null;
                _problem = SavePipeline.SelfTest(_folder, Deflate, Codecs);
            }

            if (_problem != null)
            {
                Log.Warn("[" + Feature + "] the faster save transfer failed its own check on this machine (" + _problem + "); saves travel the game's own way.");
                return;
            }

            // public static ArraySegment<byte> SavePacker.RepackSaveToSend(SaveInfo saveInfo)
            // public static byte[] SavePacker.RepackReceivedSave(byte[] saveBytes)
            // Both hold a using block, so the JIT does not inline them; both run on a worker thread.
            bool sending = SafePatcher.Postfix(
                Feature,
                AccessTools.Method(typeof(SavePacker), nameof(SavePacker.RepackSaveToSend), new[] { typeof(SaveInfo) }),
                AccessTools.Method(typeof(SaveTransfer), nameof(AfterRepackToSend)));
            bool receiving = sending && SafePatcher.Prefix(
                Feature,
                AccessTools.Method(typeof(SavePacker), nameof(SavePacker.RepackReceivedSave), new[] { typeof(byte[]) }),
                AccessTools.Method(typeof(SaveTransfer), nameof(BeforeRepackReceived)));

            Installed = sending && receiving;
            if (!Installed)
            {
                _problem = "the game's save packer looks different in this game version";
                return;
            }

            ModChannel.Received -= OnMessage;
            ModChannel.Received += OnMessage;
            InBackground(RefreshAnnouncement);
        }

        public static void Uninstall()
        {
            ModChannel.Received -= OnMessage;
            Installed = false;
            OnLeftRoom();
        }

        public static void OnLeftRoom()
        {
            _targets = null;
            _ownSaveRead = false;
            PeerHoldings.Clear();
            Announced.Clear();
        }

        // Called on the main thread just before the reliable LoadSave. The worker can
        // start before the next lobby poll. Never reuse that poll's list of players.
        public static void PrepareUpload(int local, int[] actors, IReadOnlyList<PeerCaps?> caps)
        {
            _targets = Offered && _store != null ? SelectTargets(local, actors, caps) : null;
        }

        private static Targets? SelectTargets(int local, int[] actors, IReadOnlyList<PeerCaps?> caps)
        {
            if (actors.Length != caps.Count || Array.IndexOf(actors, local) < 0)
            {
                return null;
            }

            bool allBrotli = true;
            var holdings = new List<SaveHoldings>();
            for (int i = 0; i < actors.Length; i++)
            {
                int actor = actors[i];
                if (actor == local)
                {
                    continue;
                }

                PeerCaps? peer = caps[i];
                if (peer == null || peer.Protocol != PeerCaps.CurrentProtocol || !peer.Has(Features.SaveDifference))
                {
                    return null;
                }
                allBrotli &= peer.Has(Features.SaveBrotli);
                holdings.Add(PeerHoldings.TryGetValue(actor, out SaveHoldings? held) ? held : NothingHeld);
            }
            return holdings.Count > 0 ? new Targets(allBrotli, holdings) : null;
        }

        /// <summary>Twice a second in a room, on the main thread.</summary>
        public static void Poll(IReadOnlyList<PlayerRef> players)
        {
            Pump();
            if (!Offered || _store == null)
            {
                _targets = null;
                return;
            }

            // Tell each of them what is kept here, once, and again whenever that changes. Announce cached
            // saves right away so a host who starts within a second of joining still sends a difference;
            // SaveStore keeps any evicted base as .old for ten minutes for rebuilding, and ReadOwnSave sends
            // a refreshed announcement as soon as it finishes importing any new local save.
            Announcement? announcement = _announcement;
            for (int i = 0; i < players.Count; i++)
            {
                PlayerRef player = players[i];
                if (player.IsLocal || player.IsInactive || !PeerRegistry.Has(player.Actor, Features.SaveDifference))
                {
                    continue;
                }

                // A client can use its newest autosave as a base even before receiving a save.
                if (!_ownSaveRead && !GameApi.IsHost)
                {
                    _ownSaveRead = true;
                    InBackground(ReadOwnSave);
                }

                if (announcement == null || (Announced.TryGetValue(player.Actor, out int told) && told == announcement.Number))
                {
                    continue;
                }

                if (ModChannel.Send(player.Actor, announcement.Framed))
                {
                    Announced[player.Actor] = announcement.Number;
                }
            }
        }

        /// <summary>Writes what the worker threads had to say into the log. On the main thread.</summary>
        public static void Pump()
        {
            string[] lines;
            lock (Messages)
            {
                if (Messages.Count == 0)
                {
                    return;
                }

                lines = Messages.ToArray();
                Messages.Clear();
            }

            foreach (string line in lines)
            {
                Log.Info(line);
            }
        }

        private static void OnMessage(int actor, WireMessage type, byte[] framed)
        {
            if (type == WireMessage.SaveHoldings && SaveHoldingsMessage.TryDecode(framed, framed.Length, out SaveHoldings holdings))
            {
                PeerHoldings[actor] = holdings;
            }
        }

        private static ISaveCodec Codecs(byte id)
        {
            if (id == DeflateCodec.CodecId)
            {
                return Deflate;
            }

            if (id == NativeBrotli.CodecId && _brotli != null)
            {
                return _brotli;
            }

            throw new InvalidDataException("data packed in a way this machine cannot unpack (" + id + ")");
        }

        // ---- sending

        // Harmony postfix, on a worker thread. __result is the game's payload: a zip of the save's files
        // without the screenshots, the fog of war already reduced.
        private static void AfterRepackToSend(ref ArraySegment<byte> __result)
        {
            Targets? targets = _targets;
            SaveStore? store = _store;
            if (!Offered || store == null || targets == null)
            {
                return;
            }

            Interlocked.Increment(ref _activeWorkers);
            try
            {
                ArraySegment<byte> payload = __result;
                if (payload.Array == null || payload.Count < 4)
                {
                    return;
                }

                var watch = Stopwatch.StartNew();
                ISaveCodec codec = targets.AllBrotli && _brotli != null ? _brotli : Deflate;
                SavePackResult? packed;
                lock (StoreLock)
                {
                    packed = SavePipeline.Prepare(payload, store, targets.Holdings, codec, Codecs);
                    if (packed != null)
                    {
                        RefreshAnnouncement();
                    }
                }

                if (packed == null)
                {
                    Say("[Save] this save would have come out larger than the game's own payload; it goes the game's own way.");
                    return;
                }

                __result = new ArraySegment<byte>(packed.Package);

                SaveExchangeStats stats = packed.Stats;
                int has = stats.Same + stats.SameElsewhere;
                Say("[Save] sending " + Size(packed.Package.Length) + " where the game would send " + Size(payload.Count) + ": about "
                    + Seconds(packed.Package.Length) + " on the wire instead of " + Seconds(payload.Count) + ". Of " + stats.Files + " files the other side has "
                    + has + " already" + (stats.SameElsewhere > 0 ? " (" + stats.SameElsewhere + " of them only among its own saves)" : string.Empty) + ", "
                    + stats.Patched + " go as changes, " + stats.Whole + " whole; packed with " + (codec.Id == NativeBrotli.CodecId ? "Brotli" : "deflate")
                    + ", prepared in " + watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s.");
            }
            catch (Exception e)
            {
                // __result is untouched: the game's own payload goes out.
                GiveUp("a smaller transfer could not be prepared (" + e.GetType().Name + ": " + e.Message + ")", "This save goes the game's own way.");
            }
            finally
            {
                Interlocked.Decrement(ref _activeWorkers);
            }
        }

        // ---- receiving

        // Harmony prefix, on a worker thread. __0 is what arrived. If it is the game's own payload it is
        // left alone. If it is one of ours it is replaced by the payload it describes, and the game goes on
        // with that; if that payload cannot be rebuilt exactly, the exception ends the download.
        private static void BeforeRepackReceived(ref byte[] __0)
        {
            if (__0 == null || !SaveExchange.IsPackage(__0, 0, __0.Length))
            {
                return;
            }

            SaveStore store = _store ?? throw new InvalidDataException("a save arrived as a difference, but this copy of the mod keeps no saves");
            byte[] package = __0;
            Interlocked.Increment(ref _activeWorkers);
            try
            {
                var watch = Stopwatch.StartNew();
                SaveExchangeStats stats;
                lock (StoreLock)
                {
                    __0 = SavePipeline.Restore(package, store, _brotli ?? Deflate, Codecs, out stats);
                    RefreshAnnouncement();
                }

                Say("[Save] received " + Size(package.Length) + " and rebuilt the save from it"
                    + (stats.Same + stats.Patched > 0 ? " and from what is kept here" : string.Empty) + ": " + stats.Files + " files, "
                    + (stats.RawBytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB, every one checked against the sender's hash ("
                    + stats.Same + " as kept, " + stats.Patched + " from changes, " + stats.Whole + " whole); took "
                    + watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture) + " s.");
            }
            catch (Exception e)
            {
                GiveUp("the save that arrived as a difference could not be rebuilt exactly (" + e.Message + ")",
                    "It is not loaded, and what was kept here is dropped. Start the session again: the save will travel the game's own way.");
                lock (StoreLock)
                {
                    RefreshAnnouncement();
                }

                throw;
            }
            finally
            {
                Interlocked.Decrement(ref _activeWorkers);
            }
        }

        // One failure and this copy stops offering the feature until the game is restarted: the other
        // players' copies see that within a moment, and the next save travels as it does without the mod.
        private static void GiveUp(string what, string then)
        {
            _problem = what;
            _broken = true;
            Say("[Save] " + what + ". " + then + " The faster transfer stays off on this machine until the game is restarted.");
        }

        // ---- this machine's own saves

        // On a worker thread. Reads the newest save the game wrote on this machine, as the files a sender's
        // game would put into its payload, and keeps it; the same save is not read twice.
        private static void ReadOwnSave()
        {
            lock (StoreLock)
            {
                ReadNewestOwnSave();
                RefreshAnnouncement();
            }
        }

        private static void ReadNewestOwnSave()
        {
            SaveStore? store = _store;
            if (store == null || !Directory.Exists(_savesFolder))
            {
                return;
            }

            FileInfo? newest = null;
            foreach (string path in Directory.GetFiles(_savesFolder, "*.zks"))
            {
                var file = new FileInfo(path);
                if (file.Length > 0 && (newest == null || file.LastWriteTimeUtc > newest.LastWriteTimeUtc))
                {
                    newest = file;
                }
            }

            if (newest == null)
            {
                return;
            }

            try
            {
                string mark = newest.FullName + "|" + newest.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture) + "|" + newest.Length.ToString(CultureInfo.InvariantCulture);
                string note = Path.Combine(_folder, "own-save.txt");
                if (File.Exists(note))
                {
                    string[] lines = File.ReadAllLines(note);
                    if (lines.Length == 2 && lines[0] == mark)
                    {
                        foreach (byte[] id in store.Ids())
                        {
                            if (SaveFormat.Hex(id) == lines[1])
                            {
                                return;
                            }
                        }
                    }
                }

                var watch = Stopwatch.StartNew();
                int files;
                byte[] kept;
                using (var archive = new ZipArchive(File.Open(newest.FullName, FileMode.Open, FileAccess.Read, FileShare.Read), ZipArchiveMode.Read))
                {
                    files = SavePipeline.Import(AsSent(archive), store, _brotli ?? Deflate, out kept);
                }

                Directory.CreateDirectory(_folder);
                File.WriteAllLines(note, new[] { mark, SaveFormat.Hex(kept) });
                Say("[Save] read this machine's newest save (" + newest.Name + ", " + files + " files) in "
                    + watch.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)
                    + " s: whatever the next save from another player shares with it will not be sent.");
            }
            catch (Exception e)
            {
                // Nothing depends on it: the save simply travels as if this machine had none of its own.
                Say("[Save] this machine's newest save (" + newest.Name + ") could not be read (" + e.GetType().Name + ": " + e.Message + "); it is not used.");
            }
        }

        // The files of a save as the game's sender puts them into its payload: no screenshots, the fog of
        // war reduced by the game's own code. The header is left out: a sender rewrites it, so it never
        // matches.
        private static IEnumerable<KeyValuePair<string, byte[]>> AsSent(ZipArchive archive)
        {
            long largestFog = 0;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                if (IsFog(entry.Name) && entry.Length > largestFog)
                {
                    largestFog = entry.Length;
                }
            }

            FogOfWarAreaCompressor? fog = largestFog > 0 ? new FogOfWarAreaCompressor(largestFog) : null;
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string name = entry.Name;
                if (name == "header.png" || name == "highres.png" || name == "header.json")
                {
                    continue;
                }

                byte[] raw = SavePipeline.Read(entry);
                if (fog != null && IsFog(name))
                {
                    using (var input = new MemoryStream(raw, false))
                    using (var output = new MemoryStream())
                    {
                        fog.Compress(input, output);
                        raw = output.ToArray();
                    }
                }

                yield return new KeyValuePair<string, byte[]>(entry.FullName, raw);
            }
        }

        private static bool IsFog(string name)
        {
            return name.EndsWith(".fog", StringComparison.Ordinal);
        }

        // ---- what is told to others

        // On a worker thread: reads what is kept, which is a few files of a few megabytes.
        // ---- for SharedSave: the same store and packing, outside a session load

        /// <summary>Packing and unpacking of saves are not done by two threads at once.</summary>
        internal static readonly object StoreLock = new object();

        internal static bool CanShare => Offered && _store != null;

        /// <summary>What a player has said it keeps, or nothing.</summary>
        internal static SaveHoldings HoldingsOf(int actor)
        {
            return PeerHoldings.TryGetValue(actor, out SaveHoldings? held) ? held : NothingHeld;
        }

        /// <summary>A package for these players, or null to try the zip or a smaller copy. On any thread.</summary>
        internal static SavePackResult? PackShared(ArraySegment<byte> payload, IList<SaveHoldings> holdings, bool brotli, int budget)
        {
            SaveStore store = _store ?? throw new InvalidOperationException("no store");
            Interlocked.Increment(ref _activeWorkers);
            try
            {
                lock (StoreLock)
                {
                    SavePackResult? packed = SavePipeline.Prepare(payload, store, holdings, brotli && _brotli != null ? _brotli : Deflate, Codecs, budget);
                    if (packed != null)
                    {
                        RefreshAnnouncement();
                    }

                    return packed;
                }
            }
            finally
            {
                Interlocked.Decrement(ref _activeWorkers);
            }
        }

        /// <summary>The payload a package describes; a payload that came whole is returned as it is. On any thread.</summary>
        internal static byte[] UnpackShared(byte[] data, out SaveExchangeStats? stats)
        {
            stats = null;
            if (!SaveExchange.IsPackage(data, 0, data.Length))
            {
                return data;
            }

            SaveStore store = _store ?? throw new InvalidDataException("a save arrived as a difference, but this copy of the mod keeps no saves");
            Interlocked.Increment(ref _activeWorkers);
            try
            {
                lock (StoreLock)
                {
                    try
                    {
                        byte[] payload = SavePipeline.Restore(data, store, _brotli ?? Deflate, Codecs, out SaveExchangeStats restored);
                        stats = restored;
                        RefreshAnnouncement();
                        return payload;
                    }
                    catch
                    {
                        // SavePipeline.Restore clears the store on hash/corruption failure; keep the announcement honest.
                        RefreshAnnouncement();
                        throw;
                    }
                }
            }
            finally
            {
                Interlocked.Decrement(ref _activeWorkers);
            }
        }

        private static void RefreshAnnouncement()
        {
            SaveStore? store = _store;
            if (store == null)
            {
                return;
            }

            lock (StoreLock)
            {
                byte[] framed = SaveHoldingsMessage.Encode(SavePipeline.Holdings(store));
                _announcement = new Announcement(framed, Interlocked.Increment(ref _announcements));
            }
        }

        private static void InBackground(Action work)
        {
            Interlocked.Increment(ref _activeWorkers);
            try
            {
                ThreadPool.QueueUserWorkItem(_ =>
                {
                    try
                    {
                        work();
                    }
                    catch (Exception e)
                    {
                        Say("[Save] background work failed (" + e.GetType().Name + ": " + e.Message + ").");
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _activeWorkers);
                    }
                });
            }
            catch
            {
                Interlocked.Decrement(ref _activeWorkers);
                throw;
            }
        }

        // ---- wording

        private static void Say(string line)
        {
            lock (Messages)
            {
                Messages.Add(line);
            }
        }

        private static string Size(long bytes)
        {
            return (bytes / 1024.0).ToString("0", CultureInfo.InvariantCulture) + " KB";
        }

        private static string Seconds(long bytes)
        {
            double seconds = bytes / 1024.0 / RelayKilobytesPerSecond;
            return seconds.ToString(seconds < 10 ? "0.0" : "0", CultureInfo.InvariantCulture) + " s";
        }
    }
}
