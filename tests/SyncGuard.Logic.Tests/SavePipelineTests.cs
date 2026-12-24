using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace SyncGuard.Logic.Tests
{
    /// <summary>The two steps around the game's transfer of a save, with real folders for what each machine keeps.</summary>
    public static class SavePipelineTests
    {
        private static readonly ISaveCodec Deflate = new DeflateCodec();

        private static ISaveCodec Codecs(byte id)
        {
            return id == DeflateCodec.CodecId ? Deflate : throw new InvalidDataException("unknown codec");
        }

        /// <summary>A machine: the folder where its copy of the mod keeps saves that travelled.</summary>
        private sealed class Machine : IDisposable
        {
            public readonly string Folder = Path.Combine(Path.GetTempPath(), "syncguard-tests-" + Guid.NewGuid().ToString("N"));
            public readonly SaveStore Store;

            public Machine()
            {
                Store = new SaveStore(Folder);
            }

            public void Dispose()
            {
                if (Directory.Exists(Folder))
                {
                    Directory.Delete(Folder, true);
                }
            }
        }

        private static byte[] Text(Random random, int length)
        {
            string[] words = { "{\"$id\":\"", "\",\"m_Blueprint\":\"", "\"Value\":", ",\"List\":[", "]},", "0a1b2c3d4e5f", "null", "true" };
            var text = new StringBuilder(length + 32);
            while (text.Length < length)
            {
                text.Append(words[random.Next(words.Length)]).Append(random.Next(100000));
            }

            return Encoding.ASCII.GetBytes(text.ToString(0, length));
        }

        // What the game hands over for sending: a zip of the save's files.
        private static ArraySegment<byte> Payload(params (string Name, byte[] Data)[] files)
        {
            using (var memory = new MemoryStream())
            {
                using (var archive = new ZipArchive(memory, ZipArchiveMode.Create, true))
                {
                    foreach ((string name, byte[] data) in files)
                    {
                        using (Stream stream = archive.CreateEntry(name).Open())
                        {
                            stream.Write(data, 0, data.Length);
                        }
                    }
                }

                // With something in front and behind, as a slice of a larger buffer would have.
                byte[] zip = memory.ToArray();
                var buffer = new byte[zip.Length + 50];
                Buffer.BlockCopy(zip, 0, buffer, 20, zip.Length);
                return new ArraySegment<byte>(buffer, 20, zip.Length);
            }
        }

        private static List<(string Name, byte[] Data)> Read(byte[] zip)
        {
            var files = new List<(string, byte[])>();
            using (var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read))
            {
                foreach (ZipArchiveEntry entry in archive.Entries)
                {
                    using (var copy = new MemoryStream())
                    using (Stream stream = entry.Open())
                    {
                        stream.CopyTo(copy);
                        files.Add((entry.FullName, copy.ToArray()));
                    }
                }
            }

            return files;
        }

        private static void Arrives((string Name, byte[] Data)[] sent, byte[] restoredZip, string what)
        {
            List<(string Name, byte[] Data)> got = Read(restoredZip);
            Check.Equal(sent.Length, got.Count, what + ": number of files");
            for (int i = 0; i < sent.Length; i++)
            {
                Check.Equal(sent[i].Name, got[i].Name, what + ": name of file " + i);
                Check.True(sent[i].Data.SequenceEqual(got[i].Data), what + ": content of " + sent[i].Name);
            }
        }

        private static byte[] Send((string Name, byte[] Data)[] save, Machine from, Machine to, string what, out SavePackResult sent, params Machine[] alsoTo)
        {
            var held = new List<SaveHoldings> { SavePipeline.Holdings(to.Store) };
            held.AddRange(alsoTo.Select(m => SavePipeline.Holdings(m.Store)));
            SavePackResult? packed = SavePipeline.Prepare(Payload(save), from.Store, held, Deflate, Codecs);
            Check.True(packed != null, what + ": a package was made");
            sent = packed!;
            byte[] restored = SavePipeline.Restore(sent.Package, to.Store, Deflate, Codecs, out _);
            Arrives(save, restored, what);
            foreach (Machine other in alsoTo)
            {
                Arrives(save, SavePipeline.Restore(sent.Package, other.Store, Deflate, Codecs, out _), what + " (another receiver)");
            }

            return restored;
        }

        private static IEnumerable<KeyValuePair<string, byte[]>> AsFiles((string Name, byte[] Data)[] save)
        {
            return save.Select(f => new KeyValuePair<string, byte[]>(f.Name, f.Data));
        }

        private static SharedSaveArchive Previews(params (string Name, byte[] Data)[] files)
        {
            using var source = new ZipArchive(new MemoryStream(Payload(files).ToArray()), ZipArchiveMode.Read);
            return SharedSaveArchive.Read(source);
        }

        private static byte[] ReceiveShared(byte[] content, string meta)
        {
            var assembler = new FileAssembler(content.Length);
            ReceivedFile? received = null;
            foreach (byte[] frame in FileCodec.Encode(0, FileKind.SharedSave, 42, content).AsEnumerable().Reverse())
            {
                Check.True(FileCodec.TryDecode(frame, frame.Length, out FilePart? part), "shared save frame");
                received = assembler.Add(3, part!);
            }

            byte[] head = Encoding.UTF8.GetBytes(meta + "\n");
            Check.True(received != null && received.Content.AsSpan().StartsWith(head), "the description arrives in UTF-8");
            return received!.Content[head.Length..];
        }

        public static void TestSharedSavePreviewsTravelWholeAndAsChanges()
        {
            const string meta = "quick\tБыстрое сохранение";
            foreach (ISaveCodec codec in new[] { Deflate, new SaveDeltaTests.BrotliForTests() })
            {
                using var host = new Machine();
                using var client = new Machine();
                var random = new Random(27);
                var game = new[] { ("header.json", Text(random, 2000)), ("area.fog", Text(random, 4000)) };
                ArraySegment<byte> payload = Payload(game);
                SaveExchangeStats Transfer(Machine from, Machine to, int maxBytes, params (string Name, byte[] Data)[] images)
                {
                    var held = new[] { SavePipeline.Holdings(to.Store) };
                    byte[] content = Previews(images).Prepare(payload, meta, maxBytes,
                        (zip, limit) => SavePipeline.Prepare(zip, from.Store, held, codec, SaveDeltaTests.Codecs, limit), out _);
                    Check.True(content.Length <= maxBytes, "the shared save fits the wire budget");
                    byte[] package = ReceiveShared(content, meta);
                    byte[] restored = SavePipeline.Restore(package, to.Store, codec, SaveDeltaTests.Codecs, out SaveExchangeStats stats);
                    Arrives(game.Concat(images).ToArray(), restored, "shared slot, codec " + codec.Id);
                    return stats;
                }

                byte[] low = new byte[8000], high = new byte[90000];
                random.NextBytes(low);
                random.NextBytes(high);
                Check.Equal(4, Transfer(host, client, 128 * 1024, ("header.png", low), ("highres.png", high)).Whole, "first save with both previews");
                random.NextBytes(low);
                high[45000] ^= 1;
                // Only the delta fits. Dropping the large preview based on the zip size would lose it.
                SaveExchangeStats next = Transfer(client, host, 16 * 1024, ("header.png", low), ("highres.png", high));
                Check.Equal(2, next.Same, "only the game files stayed the same");
                Check.Equal(1, next.Patched, "the large preview travelled as changes");
                Check.Equal(2, Transfer(host, client, 4096).Files, "a slot without previews never inherits old images");
                Arrives(game, payload.ToArray(), "the session payload remains untouched");
            }
        }

        public static void TestSharedSaveAddsOnlyMissingRootPreviewsToTheGameZip()
        {
            const string meta = "manual\tОбщий слот";
            var header = ("header.json", new byte[] { 1 });
            var low = ("header.png", new byte[] { 2 });
            var high = ("highres.png", new byte[] { 3 });
            var source = Previews(("header.json", new byte[] { 4 }), ("history", new byte[] { 5 }), ("nested/header.png", new byte[] { 6 }), low, high);
            byte[] SendZip(SharedSaveArchive archive, params (string Name, byte[] Data)[] game) =>
                ReceiveShared(archive.Prepare(Payload(game), meta, 4096, (_, _) => null, out _), meta);

            Arrives(new[] { header, low, high }, SendZip(source, header), "only the two previews return");
            var existing = ("header.png", new byte[] { 7 });
            Arrives(new[] { header, existing, high }, SendZip(source, header, existing, high), "existing entries stay unique and unchanged");
            Arrives(new[] { header, existing, high }, SendZip(source, header, existing), "only the missing preview is added");
            Arrives(new[] { header, high }, SendZip(Previews(("header.png", Array.Empty<byte>()), high), header), "empty thumbnail");
            Arrives(new[] { header, low }, SendZip(Previews(low), header), "missing large preview");
            Arrives(new[] { header, low }, SendZip(Previews(low, ("highres.png", new byte[8 * 1024 * 1024 + 1])), header), "oversized preview");
            Arrives(new[] { header }, SendZip(Previews(("nested/header.png", low.Item2)), header), "no root previews");
        }

        public static void TestSharedSaveBudgetIncludesTheDescriptionAndNewline()
        {
            const string meta = "manual\tМостик";
            int head = Encoding.UTF8.GetByteCount(meta + "\n");
            var header = ("header.json", new byte[] { 1 });
            var low = ("header.png", new byte[] { 2 });
            ArraySegment<byte> payload = Payload(header);
            var source = Previews(low, ("highres.png", new byte[] { 3 }));
            int small = Previews(low).Prepare(payload, meta, 4096, (_, _) => null, out _).Length;
            byte[] SendWithLimit(int max) => ReceiveShared(source.Prepare(payload, meta, max, (_, budget) =>
            {
                Check.Equal(max - head, budget, "budget available for the package");
                return null;
            }, out _), meta);

            Arrives(new[] { header, low }, SendWithLimit(small), "only the thumbnail fits");
            Arrives(new[] { header }, SendWithLimit(small - 1), "one byte short of the thumbnail");
            Arrives(new[] { header }, SendWithLimit(head + payload.Count), "the original just fits");
            try
            {
                SendWithLimit(head + payload.Count - 1);
                throw new InvalidOperationException("the original would exceed the receiver's limit");
            }
            catch (InvalidDataException)
            {
            }

            using var host = new Machine();
            Check.True(SavePipeline.Prepare(payload, host.Store, Array.Empty<SaveHoldings>(), Deflate, Codecs, 1) == null, "oversized package refused");
            Check.Equal(0, host.Store.Ids().Count, "a rejected package stays out of the cache");
        }

        public static void TestSharedSlotIsPublishedOnlyAfterTheWrite()
        {
            using var client = new Machine();
            Directory.CreateDirectory(client.Folder);
            string slot = Path.Combine(client.Folder, "Shared_quick.zks");
            var old = Payload(("header.png", new byte[] { 1 })).ToArray();
            var newer = Payload(("header.png", new byte[] { 2 })).ToArray();
            SharedSaveArchive.Publish(slot, old);
            using (FileStream previous = File.Open(slot, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                SharedSaveArchive.Publish(slot, newer);
                using var copy = new MemoryStream();
                previous.CopyTo(copy);
                Check.True(copy.ToArray().SequenceEqual(old), "an existing reader still sees the complete old save");
            }

            Check.True(File.ReadAllBytes(slot).SequenceEqual(newer), "a new reader sees the new slot");
            string occupied = Path.Combine(client.Folder, "occupied.zks");
            Directory.CreateDirectory(occupied);
            try
            {
                SharedSaveArchive.Publish(occupied, old);
                throw new InvalidOperationException("cannot publish over a directory");
            }
            catch (IOException)
            {
            }

            Check.True(Directory.Exists(occupied), "the existing target is untouched");
            Check.Equal(0, Directory.GetFiles(client.Folder, "*.part").Length, "no partial files left behind");
        }

        public static void TestASaveGoesBackAndForthBetweenTwoMachines()
        {
            var random = new Random(21);
            using (var host = new Machine())
            using (var client = new Machine())
            {
                byte[] area1 = Text(random, 300000), area2 = Text(random, 200000), party = Text(random, 90000), history = Text(random, 250000);
                var first = new[] { ("header.json", Text(random, 3000)), ("area1.json", area1), ("area2.json", area2), ("party.json", party), ("history", history) };
                Send(first, host, client, "the first save, host to client", out SavePackResult sent1);
                Check.True(sent1.Stats.Same + sent1.Stats.SameElsewhere + sent1.Stats.Patched == 0, "nothing to build on the first time");
                Check.Equal(1, host.Store.Ids().Count, "kept on the host");
                Check.Equal(1, client.Store.Ids().Count, "kept on the client");
                Check.True(SaveFormat.Same(host.Store.Ids()[0], client.Store.Ids()[0]), "both keep the same save");

                // An hour later the host loads a newer save.
                byte[] party2 = (byte[])party.Clone();
                party2[4000] ^= 3;
                var second = new[] { ("header.json", Text(random, 3000)), ("area1.json", area1), ("area2.json", area2), ("area3.json", Text(random, 150000)), ("party.json", party2), ("history", history.Concat(Text(random, 5000)).ToArray()) };
                Send(second, host, client, "a newer save, host to client", out SavePackResult sent2);
                Check.Equal(2, sent2.Stats.Same, "areas that did not change");
                Check.Equal(2, sent2.Stats.Patched, "the party and the history go as changes");
                Check.True(sent2.Package.Length < sent1.Package.Length / 2, "smaller: " + sent2.Package.Length + " against " + sent1.Package.Length);

                // Next evening the other player hosts, from a save of the same game that only he has.
                byte[] party3 = (byte[])party2.Clone();
                party3[50000] ^= 9;
                var third = new[] { ("header.json", Text(random, 3000)), ("area1.json", area1), ("area2.json", area2), ("area3.json", second[3].Item2), ("party.json", party3), ("history", second[5].Item2.Concat(Text(random, 2000)).ToArray()) };
                Send(third, client, host, "the client's own save, client to host", out SavePackResult sent3);
                Check.Equal(3, sent3.Stats.Same, "areas that did not change, known from saves that travelled the other way");
                Check.Equal(2, sent3.Stats.Patched, "the party and the history as changes");
                Check.True(sent3.Package.Length < sent1.Package.Length / 5, "small: " + sent3.Package.Length);

                // The very same save again: only a list of files travels.
                Send(third, host, client, "the same save again", out SavePackResult sent4);
                Check.Equal(6, sent4.Stats.Same, "every file as kept");
                Check.True(sent4.Package.Length < 800, "an unchanged save takes " + sent4.Package.Length + " bytes");
            }
        }

        public static void TestTheReceiversOwnSavesSpareTheTransfer()
        {
            // Both players' games write saves of the same campaign. The two copies of the mod have never
            // exchanged one, but the client has read its own newest save.
            var random = new Random(26);
            using (var host = new Machine())
            using (var client = new Machine())
            {
                byte[] area1 = Text(random, 300000), area2 = Text(random, 200000), area3 = Text(random, 180000);
                var clientsOwn = new[] { ("area1.json", area1), ("area2.json", area2), ("area3.json", area3), ("party.json", Text(random, 90000)) };
                int taken = SavePipeline.Import(AsFiles(clientsOwn), client.Store, Deflate, out byte[] ownId);
                Check.Equal(4, taken, "files read from the client's own save");
                Check.True(client.Store.Has(ownId), "kept on the client");

                // The host's save of the same game, a little later: the party differs, one area was added.
                var hostsSave = new[] { ("header.json", Text(random, 3000)), ("area1.json", area1), ("area2.json", area2), ("area3.json", area3), ("area4.json", Text(random, 100000)), ("party.json", Text(random, 90000)) };
                SavePackResult? whole;
                using (var scratch = new Machine())
                {
                    whole = SavePipeline.Prepare(Payload(hostsSave), scratch.Store, new List<SaveHoldings> { new SaveHoldings() }, Deflate, Codecs);
                }

                Send(hostsSave, host, client, "the host's save", out SavePackResult sent);
                Check.Equal(0, sent.Stats.Same, "no save has travelled between them yet");
                Check.Equal(3, sent.Stats.SameElsewhere, "three areas the client already has in its own save");
                Check.Equal(3, sent.Stats.Whole, "the header, the new area and the party travel");
                Check.True(sent.Package.Length < whole!.Package.Length / 2, "less than half: " + sent.Package.Length + " against " + whole.Package.Length);

                // From here on they have a save in common like any other pair.
                Send(hostsSave, client, host, "and back", out SavePackResult back);
                Check.True(back.Stats.Same == 6, "everything as kept");
            }
        }

        public static void TestWithThreePlayersOnlyWhatAllOfThemHoldIsLeftOut()
        {
            var random = new Random(22);
            using (var host = new Machine())
            using (var first = new Machine())
            using (var late = new Machine())
            {
                byte[] area = Text(random, 200000);
                var save1 = new[] { ("area.json", area), ("party.json", Text(random, 50000)) };
                Send(save1, host, first, "two players", out _);

                // A third player joins; he has never received anything.
                var save2 = new[] { ("area.json", area), ("party.json", Text(random, 50000)) };
                Send(save2, host, first, "three players, one new", out SavePackResult sent, late);
                Check.True(sent.Stats.Same == 0 && sent.Stats.SameElsewhere == 0 && sent.Stats.Patched == 0 && sent.Stats.Whole == 2, "sent whole, because one receiver has nothing");

                // From now on all three keep the same save.
                var save3 = new[] { ("area.json", area), ("party.json", Text(random, 50000)) };
                Send(save3, host, first, "three players, all with a base", out SavePackResult again, late);
                Check.True(again.Stats.Same == 1, "built on what all three keep");
            }
        }

        public static void TestTravelledAndOwnSavesHaveLimitsOfTheirOwn()
        {
            var random = new Random(23);
            using (var machine = new Machine())
            using (var other = new Machine())
            {
                var ids = new List<byte[]>();
                for (int i = 0; i < 5; i++)
                {
                    Send(new[] { ("a.json", Text(random, 20000)) }, machine, other, "save " + i, out SavePackResult sent);
                    ids.Add(sent.PayloadId);
                    File.SetLastWriteTimeUtc(Directory.GetFiles(machine.Folder, "*.sgb").OrderBy(File.GetLastWriteTimeUtc).Last(), DateTime.UtcNow.AddSeconds(i - 10));
                }

                List<byte[]> kept = machine.Store.Ids();
                Check.Equal(3, kept.Count, "saves kept");
                Check.True(SaveFormat.Same(kept[0], ids[4]) && SaveFormat.Same(kept[1], ids[3]) && SaveFormat.Same(kept[2], ids[2]), "the newest three, newest first");
                Check.True(machine.Store.Open(ids[0]) == null, "the oldest is gone");
                Check.True(machine.Store.Open(ids[4]) != null, "the newest opens");

                // Saves of the machine's own do not push those out, and have a limit of two.
                var own = new List<byte[]>();
                for (int i = 0; i < 4; i++)
                {
                    SavePipeline.Import(AsFiles(new[] { ("own.json", Text(random, 20000)) }), machine.Store, Deflate, out byte[] id);
                    own.Add(id);
                    File.SetLastWriteTimeUtc(Directory.GetFiles(machine.Folder, "*.sgo").OrderBy(File.GetLastWriteTimeUtc).Last(), DateTime.UtcNow.AddSeconds(i - 10));
                }

                kept = machine.Store.Ids();
                Check.Equal(5, kept.Count, "three that travelled and two of its own");
                Check.True(SaveFormat.Same(kept[0], ids[4]) && SaveFormat.Same(kept[3], own[3]) && SaveFormat.Same(kept[4], own[2]), "the travelled ones first, then its own, newest first");
                Check.Equal(3, Directory.GetFiles(machine.Folder, "*.sgb").Length, "files of the first sort");
                Check.Equal(2, Directory.GetFiles(machine.Folder, "*.sgo").Length, "files of the second sort");

                SaveHoldings holdings = SavePipeline.Holdings(machine.Store);
                Check.Equal(5, holdings.Files.Count, "the content of all five is told to others");
            }
        }

        public static void TestWhatFallsOutOfTheLimitStaysForRebuildingForAWhile()
        {
            // The host prepared a package counting on what the client had told it. Before the package is
            // rebuilt, the client's store moved on and the save it counts on fell out of the limit.
            var random = new Random(27);
            using (var host = new Machine())
            using (var client = new Machine())
            {
                byte[] onlyInTheFirst = Text(random, 70000);
                Send(new[] { ("rare.json", onlyInTheFirst), ("party.json", Text(random, 20000)) }, host, client, "the first save", out SavePackResult first);
                List<SaveHoldings> toldEarlier = new List<SaveHoldings> { SavePipeline.Holdings(client.Store) };

                for (int i = 0; i < 3; i++)
                {
                    Send(new[] { ("party.json", Text(random, 20000)) }, host, client, "a later save " + i, out _);
                    foreach (string file in Directory.GetFiles(client.Folder, "*.sgb"))
                    {
                        File.SetLastWriteTimeUtc(file, File.GetLastWriteTimeUtc(file).AddSeconds(-5));
                    }
                }

                Check.True(!client.Store.Ids().Any(id => SaveFormat.Same(id, first.PayloadId)), "the first save is no longer named as kept");
                Check.True(!SavePipeline.Holdings(client.Store).Files.Contains(SaveFormat.Sha256(onlyInTheFirst)), "nor is the file only it had");

                var again = new[] { ("rare.json", onlyInTheFirst), ("party.json", Text(random, 20000)) };
                SavePackResult? packed;
                using (var scratch = new Machine())
                {
                    packed = SavePipeline.Prepare(Payload(again), scratch.Store, toldEarlier, Deflate, Codecs);
                }

                Check.True(packed != null && packed.Stats.SameElsewhere == 1, "the package counts on the file the client said it had");
                Arrives(again, SavePipeline.Restore(packed!.Package, client.Store, Deflate, Codecs, out _), "and the client still has it, set aside");

                // Ten minutes after it was set aside it is gone for good, at the next change of the store.
                foreach (string file in Directory.GetFiles(client.Folder, "*.old"))
                {
                    File.SetLastWriteTimeUtc(file, DateTime.UtcNow - SaveStore.Grace - TimeSpan.FromSeconds(5));
                }

                Send(new[] { ("party.json", Text(random, 20000)) }, host, client, "one more save", out _);
                Check.True(!Directory.GetFiles(client.Folder, "*.old").Any(f => File.GetLastWriteTimeUtc(f) < DateTime.UtcNow - SaveStore.Grace), "what was set aside long ago is deleted");
            }
        }

        public static void TestAKeptSaveThatWentBadOnDiskIsRefusedAndEverythingKeptIsDropped()
        {
            var random = new Random(24);
            using (var host = new Machine())
            using (var client = new Machine())
            {
                byte[] area = Text(random, 120000);
                var first = new[] { ("area.json", area), ("party.json", Text(random, 40000)) };
                Send(first, host, client, "first", out _);

                // The client's kept copy is damaged on disk, in the middle of a packed file.
                string file = Directory.GetFiles(client.Folder).Single();
                byte[] bytes = File.ReadAllBytes(file);
                bytes[bytes.Length / 3] ^= 0x20;
                File.WriteAllBytes(file, bytes);

                var second = new[] { ("area.json", area), ("party.json", Text(random, 40000)) };
                SavePackResult? packed = SavePipeline.Prepare(Payload(second), host.Store, new List<SaveHoldings> { SavePipeline.Holdings(client.Store) }, Deflate, Codecs);
                Check.True(packed != null && packed.Stats.Same == 1, "the host leaves out what the client said it keeps");
                bool refused = false;
                try
                {
                    SavePipeline.Restore(packed!.Package, client.Store, Deflate, Codecs, out _);
                }
                catch (InvalidDataException)
                {
                    refused = true;
                }

                Check.True(refused, "the damaged copy is found out and nothing is loaded");
                Check.Equal(0, client.Store.Ids().Count, "nothing is named as kept any more");

                // The next attempt: the client names nothing, so the save goes whole and arrives.
                Send(second, host, client, "second attempt", out SavePackResult retry);
                Check.True(retry.Stats.Same == 0 && retry.Stats.Patched == 0, "sent whole this time");
            }
        }

        public static void TestAFirstTransferLeavesABaseEvenWhenItSavesNothing()
        {
            // With deflate on both sides the first package is as large as the game's own payload. It is
            // sent all the same: without it there would never be anything to build the next one on.
            var random = new Random(25);
            using (var host = new Machine())
            using (var client = new Machine())
            {
                var save = new[] { ("a.json", Text(random, 20000)) };
                ArraySegment<byte> payload = Payload(save);
                Send(save, host, client, "first", out SavePackResult sent);
                Check.True(sent.Package.Length < payload.Count + payload.Count / 100 + 512, "about the size of the game's payload: " + sent.Package.Length + " against " + payload.Count);
                Check.Equal(1, client.Store.Ids().Count, "the receiver keeps it");

                Send(save, host, client, "again", out SavePackResult again);
                Check.True(again.Stats.Same == 1 && again.Package.Length < 200, "and the next one builds on it");
            }
        }

        public static void TestASaveWithNoFilesAtAllTravels()
        {
            using (var host = new Machine())
            using (var client = new Machine())
            {
                Send(new (string, byte[])[0], host, client, "an empty save", out SavePackResult sent);
                Check.Equal(0, sent.Stats.Files, "files");
            }
        }

        public static void TestSomethingThatIsNotAPackageIsRefused()
        {
            using (var client = new Machine())
            {
                bool refused = false;
                try
                {
                    SavePipeline.Restore(Encoding.ASCII.GetBytes("PK\u0003\u0004 this is the game's own zip, not ours, and long enough to be looked at"), client.Store, Deflate, Codecs, out _);
                }
                catch (InvalidDataException)
                {
                    refused = true;
                }

                Check.True(refused, "not a package");
            }
        }

        public static void TestACopyOfTheModChecksItselfOnTheRuntimeItRunsOn()
        {
            string folder = Path.Combine(Path.GetTempPath(), "syncguard-tests-" + Guid.NewGuid().ToString("N"));
            try
            {
                Check.True(SavePipeline.SelfTest(folder, Deflate, Codecs) == null, "everything works: " + SavePipeline.SelfTest(folder, Deflate, Codecs));
                Check.True(!Directory.Exists(Path.Combine(folder, "selftest-1")) && !Directory.Exists(Path.Combine(folder, "selftest-2")), "it leaves nothing behind");

                // A packer that gives back something else than was put in is found out.
                string? problem = SavePipeline.SelfTest(folder, new Forgetful(), id => new Forgetful());
                Check.True(problem != null, "a broken packer is noticed");
            }
            finally
            {
                if (Directory.Exists(folder))
                {
                    Directory.Delete(folder, true);
                }
            }
        }

        /// <summary>Packs properly and unpacks to zeros.</summary>
        private sealed class Forgetful : ISaveCodec
        {
            public byte Id => 9;

            public byte[] Pack(byte[] data, int offset, int count)
            {
                return Deflate.Pack(data, offset, count);
            }

            public byte[] Unpack(byte[] packed, int offset, int count, int rawSize)
            {
                return new byte[rawSize];
            }
        }
    }
}
