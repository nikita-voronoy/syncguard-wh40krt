using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;

namespace SyncGuard.Logic.Tests
{
    /// <summary>Sending a save as a difference: the copy/insert coder, the stored base, the package.</summary>
    public static class SaveDeltaTests
    {
        private static readonly ISaveCodec Deflate = new DeflateCodec();
        private static readonly ISaveCodec Brotli = new BrotliForTests();

        internal static ISaveCodec Codecs(byte id)
        {
            if (id == DeflateCodec.CodecId)
            {
                return Deflate;
            }

            if (id == BrotliForTests.CodecId)
            {
                return Brotli;
            }

            throw new InvalidDataException("unknown codec " + id);
        }

        /// <summary>The same format the game's runtime library writes, from the platform's own implementation.</summary>
        internal sealed class BrotliForTests : ISaveCodec
        {
            public const byte CodecId = 2;

            public byte Id => CodecId;

            public byte[] Pack(byte[] data, int offset, int count)
            {
                using (var memory = new MemoryStream())
                {
                    using (var brotli = new BrotliStream(memory, CompressionLevel.Optimal, true))
                    {
                        brotli.Write(data, offset, count);
                    }

                    return memory.ToArray();
                }
            }

            public byte[] Unpack(byte[] packed, int offset, int count, int rawSize)
            {
                var raw = new byte[rawSize];
                using (var brotli = new BrotliStream(new MemoryStream(packed, offset, count, false), CompressionMode.Decompress))
                {
                    int at = 0;
                    while (at < rawSize)
                    {
                        int read = brotli.Read(raw, at, rawSize - at);
                        if (read <= 0)
                        {
                            break;
                        }

                        at += read;
                    }

                    if (at != rawSize || brotli.ReadByte() >= 0)
                    {
                        throw new InvalidDataException("wrong size");
                    }
                }

                return raw;
            }
        }

        // ---------------------------------------------------------------- helpers

        private static byte[] Text(Random random, int length)
        {
            // Something like the game's JSON: a small alphabet, long repeats, numbers.
            string[] words = { "{\"$id\":\"", "\",\"m_Blueprint\":\"", "\"Value\":", ",\"List\":[", "]},", "0a1b2c3d4e5f", "null", "true", "\"UniqueId\":\"" };
            var text = new StringBuilder(length + 32);
            while (text.Length < length)
            {
                text.Append(words[random.Next(words.Length)]).Append(random.Next(100000));
            }

            return Encoding.ASCII.GetBytes(text.ToString(0, length));
        }

        private static byte[] Noise(Random random, int length)
        {
            var data = new byte[length];
            random.NextBytes(data);
            return data;
        }

        private static byte[] Join(params byte[][] parts)
        {
            return parts.SelectMany(p => p).ToArray();
        }

        private static void RoundTrip(byte[] old, byte[] fresh, string what, int atMost = int.MaxValue)
        {
            byte[] delta = BlockDelta.Make(old, fresh);
            byte[] back = BlockDelta.Apply(old, delta, fresh.Length);
            Check.True(back.SequenceEqual(fresh), what + ": the new file comes back as it was");
            Check.True(delta.Length <= atMost, what + ": instructions take " + delta.Length + " bytes, expected at most " + atMost);
        }

        private static void Throws(Action action, string what)
        {
            try
            {
                action();
            }
            catch (InvalidDataException)
            {
                return;
            }

            throw new InvalidOperationException(what + ": expected to be refused");
        }

        private static List<KeyValuePair<string, byte[]>> Files(params (string Name, byte[] Data)[] files)
        {
            return files.Select(f => new KeyValuePair<string, byte[]>(f.Name, f.Data)).ToList();
        }

        private static readonly SaveBase[] Nothing = new SaveBase[0];

        // held: the bases on the receiving machine.
        private static List<KeyValuePair<string, byte[]>> Take(byte[] package, IList<SaveBase> held, out SaveUnpackResult result, ISaveCodec? codec = null)
        {
            var files = new List<KeyValuePair<string, byte[]>>();
            result = SaveExchange.Unpack(package, SaveExchange.Finder(held), codec ?? Deflate, Codecs, (name, raw) => files.Add(new KeyValuePair<string, byte[]>(name, raw)));
            return files;
        }

        // The content in some bases, as a machine would tell another.
        private static HashSet<byte[]> Holds(IEnumerable<SaveBase> bases)
        {
            return new HashSet<byte[]>(bases.SelectMany(b => b.Entries).Select(e => e.Hash), HashComparer.Instance);
        }

        // here: what the sender keeps. there: what the receiver said it holds; unless given, the same.
        private static SavePackResult Pack(List<KeyValuePair<string, byte[]>> save, IList<SaveBase> here, ISaveCodec? codec = null, ICollection<byte[]>? there = null)
        {
            return SaveExchange.Pack(save, here, there ?? Holds(here), codec ?? Deflate, Codecs);
        }

        private static void SameFiles(List<KeyValuePair<string, byte[]>> expected, List<KeyValuePair<string, byte[]>> actual, string what)
        {
            Check.Equal(expected.Count, actual.Count, what + ": number of files");
            for (int i = 0; i < expected.Count; i++)
            {
                Check.Equal(expected[i].Key, actual[i].Key, what + ": name of file " + i);
                Check.True(expected[i].Value.SequenceEqual(actual[i].Value), what + ": content of " + expected[i].Key);
            }
        }

        // ---------------------------------------------------------------- copy and insert

        public static void TestAFileThatDidNotChangeIsOneCopy()
        {
            byte[] file = Text(new Random(1), 200000);
            RoundTrip(file, file, "unchanged", atMost: 16);
        }

        public static void TestAFileThatGrewAtItsEndIsACopyAndTheTail()
        {
            var random = new Random(2);
            byte[] old = Text(random, 500000);
            byte[] tail = Text(random, 3000);
            RoundTrip(old, Join(old, tail), "appended", atMost: tail.Length + 32);
        }

        public static void TestSmallEditsInALargeFileCostLittle()
        {
            var random = new Random(3);
            byte[] old = Text(random, 400000);
            byte[] fresh = (byte[])old.Clone();
            for (int i = 0; i < 20; i++)
            {
                fresh[random.Next(fresh.Length)] ^= 0x55;
            }

            RoundTrip(old, fresh, "20 bytes changed", atMost: 20 * 96);
        }

        public static void TestInsertedAndRemovedPiecesAreFound()
        {
            var random = new Random(4);
            byte[] a = Text(random, 100000), b = Text(random, 100000), c = Text(random, 100000), extra = Text(random, 5000);
            RoundTrip(Join(a, b, c), Join(a, extra, b, c), "a piece inserted", atMost: extra.Length + 200);
            RoundTrip(Join(a, b, c), Join(a, c), "a piece removed", atMost: 200);
            RoundTrip(Join(a, b, c), Join(c, a, b), "pieces moved", atMost: 400);
        }

        public static void TestFilesWithNothingInCommonAreCarriedWhole()
        {
            var random = new Random(5);
            byte[] old = Noise(random, 50000), fresh = Noise(random, 60000);
            byte[] delta = BlockDelta.Make(old, fresh);
            Check.True(BlockDelta.Apply(old, delta, fresh.Length).SequenceEqual(fresh), "comes back");
            Check.True(delta.Length < fresh.Length + 64, "no more than the file and a little");
        }

        public static void TestEdgesOfTheCoder()
        {
            var random = new Random(6);
            byte[] empty = new byte[0], tiny = Text(random, 10), block = Text(random, 32), big = Text(random, 5000);
            RoundTrip(empty, empty, "nothing into nothing");
            RoundTrip(empty, big, "from nothing");
            RoundTrip(big, empty, "into nothing");
            RoundTrip(tiny, tiny, "smaller than a block");
            RoundTrip(tiny, big, "old smaller than a block");
            RoundTrip(big, tiny, "new smaller than a block");
            RoundTrip(block, block, "exactly one block", atMost: 8);
            RoundTrip(big, Join(tiny, big), "a few bytes in front");
            RoundTrip(new byte[100000], new byte[70000], "all zeros, shorter", atMost: 64);
            RoundTrip(new byte[1000], new byte[100000], "all zeros, longer");
        }

        public static void TestManyRandomEditsRoundTrip()
        {
            var random = new Random(7);
            for (int round = 0; round < 60; round++)
            {
                byte[] old = round % 3 == 0 ? Noise(random, random.Next(1, 20000)) : Text(random, random.Next(1, 60000));
                var fresh = new List<byte>(old);
                int edits = random.Next(0, 12);
                for (int i = 0; i < edits; i++)
                {
                    int at = random.Next(fresh.Count + 1);
                    switch (random.Next(3))
                    {
                        case 0:
                            fresh.InsertRange(at, Text(random, random.Next(1, 300)));
                            break;
                        case 1:
                            fresh.RemoveRange(Math.Min(at, fresh.Count), Math.Min(random.Next(1, 300), fresh.Count - Math.Min(at, fresh.Count)));
                            break;
                        default:
                            if (at < fresh.Count)
                            {
                                fresh[at] ^= 1;
                            }

                            break;
                    }
                }

                RoundTrip(old, fresh.ToArray(), "round " + round);
            }
        }

        public static void TestInstructionsThatDoNotFitAreRefused()
        {
            var random = new Random(8);
            byte[] old = Text(random, 10000), fresh = Join(Text(random, 500), old);
            byte[] delta = BlockDelta.Make(old, fresh);
            Throws(() => BlockDelta.Apply(old, delta, fresh.Length + 1), "a size that is too large");
            Throws(() => BlockDelta.Apply(old, delta, fresh.Length - 1), "a size that is too small");
            Throws(() => BlockDelta.Apply(old.Take(5000).ToArray(), delta, fresh.Length), "an old file that is too short");
            Throws(() => BlockDelta.Apply(old, delta.Take(delta.Length - 1).ToArray(), fresh.Length), "instructions cut short");
            Throws(() => BlockDelta.Apply(old, Join(delta, new byte[] { 1 }), fresh.Length), "instructions with something after them");
            Throws(() => BlockDelta.Apply(old, new byte[] { 3, 9, 0, 0 }, 0), "an unknown instruction");
            Throws(() => BlockDelta.Apply(old, new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0xFF }, 0), "a number that never ends");
            Throws(() => BlockDelta.Apply(old, new byte[0], 0), "nothing at all");
        }

        public static void TestNumbersInOneToFiveBytes()
        {
            foreach (int value in new[] { 0, 1, 127, 128, 16383, 16384, 2097151, 2097152, 268435455, 268435456, int.MaxValue })
            {
                var stream = new MemoryStream();
                Varint.Write(stream, value);
                byte[] bytes = stream.ToArray();
                int position = 0;
                Check.Equal(value, Varint.Read(bytes, ref position), "value read back");
                Check.Equal(bytes.Length, position, "bytes used for " + value);
            }

            Throws(() => { int p = 0; Varint.Read(new byte[] { 0x80, 0x80, 0x80, 0x80, 0x08 }, ref p); }, "a number above the largest");
            Throws(() => { int p = 0; Varint.Read(new byte[] { 0x80 }, ref p); }, "a number cut short");
        }

        // ---------------------------------------------------------------- packing

        public static void TestDeflateRefusesAWrongSize()
        {
            byte[] data = Text(new Random(9), 5000);
            byte[] packed = Deflate.Pack(data, 0, data.Length);
            Check.True(Deflate.Unpack(packed, 0, packed.Length, data.Length).SequenceEqual(data), "comes back");
            Throws(() => Deflate.Unpack(packed, 0, packed.Length, data.Length - 1), "one byte less than there is");
            Throws(() => Deflate.Unpack(packed, 0, packed.Length, data.Length + 1), "one byte more than there is");
            Throws(() => Deflate.Unpack(Noise(new Random(1), 200), 0, 200, 500), "noise");
            Check.Equal(0, Deflate.Unpack(Deflate.Pack(new byte[0], 0, 0), 0, Deflate.Pack(new byte[0], 0, 0).Length, 0).Length, "an empty file");
        }

        // ---------------------------------------------------------------- the whole exchange

        public static void TestASaveSentWholeArrivesAsItWas()
        {
            var random = new Random(10);
            var save = Files(("header.json", Text(random, 3000)), ("area1.json", Text(random, 90000)), ("area1.fog", Noise(random, 4000)), ("empty", new byte[0]), ("history", Text(random, 50000)));
            SavePackResult sent = Pack(save, Nothing);
            Check.True(SaveExchange.IsPackage(sent.Package, 0, sent.Package.Length), "recognised as a package");
            Check.Equal(5, sent.Stats.Whole, "files sent whole");

            var got = Take(sent.Package, Nothing, out SaveUnpackResult received);
            SameFiles(save, got, "first transfer");
            Check.True(SaveFormat.Same(sent.PayloadId, received.PayloadId), "both sides name the save the same");
            Check.True(SaveFormat.Same(SaveBase.Open(sent.BaseFile).Id, SaveBase.Open(received.BaseFile).Id), "both sides keep a base with the same id");
        }

        public static void TestTheNextSaveGoesAsADifferenceInEitherDirection()
        {
            var random = new Random(11);
            byte[] area1 = Text(random, 200000), area2 = Text(random, 150000), party = Text(random, 80000), history = Text(random, 300000);
            var first = Files(("header.json", Text(random, 3000)), ("area1.json", area1), ("area2.json", area2), ("party.json", party), ("history", history));

            // Host to client.
            SavePackResult sent1 = Pack(first, Nothing);
            Take(sent1.Package, Nothing, out SaveUnpackResult received1);
            SaveBase hostBase = SaveBase.Open(sent1.BaseFile), clientBase = SaveBase.Open(received1.BaseFile);

            // They play; the client now hosts from its own copy of the game: one area changed a little,
            // the party changed, the history grew, an area was added and one removed.
            byte[] party2 = (byte[])party.Clone();
            party2[1000] ^= 1;
            party2[70000] ^= 1;
            var second = Files(("header.json", Text(random, 3000)), ("area1.json", Join(area1.Take(100000).ToArray(), Text(random, 700), area1.Skip(100000).ToArray())),
                ("area3.json", Text(random, 120000)), ("party.json", party2), ("history", Join(history, Text(random, 4000))));
            SavePackResult sent2 = Pack(second, new[] { clientBase });
            Check.Equal(0, sent2.Stats.Same, "files that did not change");
            Check.Equal(3, sent2.Stats.Patched, "files sent as changes");
            Check.Equal(2, sent2.Stats.Whole, "files sent whole: the new header and the new area");
            Check.True(sent2.Package.Length < sent1.Package.Length / 3, "the difference is much smaller: " + sent2.Package.Length + " against " + sent1.Package.Length);

            var got = Take(sent2.Package, new[] { hostBase }, out SaveUnpackResult received2);
            SameFiles(second, got, "second transfer, the other way");
            Check.True(SaveFormat.Same(SaveBase.Open(sent2.BaseFile).Id, SaveBase.Open(received2.BaseFile).Id), "both sides keep the new base");

            // And a third time, with nothing changed at all: only the list of files travels.
            SaveBase hostBase2 = SaveBase.Open(received2.BaseFile);
            SavePackResult sent3 = Pack(second, new[] { SaveBase.Open(sent2.BaseFile) });
            Check.Equal(5, sent3.Stats.Same, "files that did not change");
            Check.True(sent3.Package.Length < 600, "an unchanged save takes " + sent3.Package.Length + " bytes");
            SameFiles(second, Take(sent3.Package, new[] { hostBase2 }, out _), "third transfer");
        }

        public static void TestTheTwoSidesMayPackDifferently()
        {
            var random = new Random(12);
            byte[] area = Text(random, 100000);
            var first = Files(("a.json", area), ("b.json", Text(random, 50000)));
            SavePackResult sent1 = Pack(first, Nothing, Brotli);
            Take(sent1.Package, Nothing, out SaveUnpackResult received1, codec: Deflate);

            byte[] area2 = (byte[])area.Clone();
            area2[500] ^= 7;
            var second = Files(("a.json", area2), ("b.json", first[1].Value));
            SaveBase senderBase = SaveBase.Open(sent1.BaseFile), receiverBase = SaveBase.Open(received1.BaseFile);
            SavePackResult sent2 = Pack(second, new[] { senderBase }, Brotli);
            SameFiles(second, Take(sent2.Package, new[] { receiverBase }, out SaveUnpackResult received2, codec: Deflate), "brotli sender, deflate receiver");
            Check.True(SaveFormat.Same(SaveBase.Open(sent2.BaseFile).Id, SaveBase.Open(received2.BaseFile).Id), "the base ids agree although the stored bytes differ");

            // The receiver's base, with one file repacked by deflate, serves as a base for sending back.
            SavePackResult back = Pack(first, new[] { SaveBase.Open(received2.BaseFile) });
            SameFiles(first, Take(back.Package, new[] { SaveBase.Open(sent2.BaseFile) }, out _, codec: Brotli), "sent back");
        }

        public static void TestContentTheReceiverSaysItHasIsNotSent()
        {
            // The two never exchanged a save, but the receiver has a save of its own of the same game:
            // two areas in it are byte for byte what the sender is about to send.
            var random = new Random(31);
            byte[] area1 = Text(random, 150000), area2 = Text(random, 120000);
            SaveBase own = SaveBase.Open(SaveExchange.Describe(Files(("area1.json", area1), ("area2.json", area2), ("party.json", Text(random, 60000))), Deflate, out _, out int count));
            Check.Equal(3, count, "files taken in");
            var save = Files(("header.json", Text(random, 2000)), ("area1.json", area1), ("area2.json", area2), ("party.json", Text(random, 60000)));
            SavePackResult whole = Pack(save, Nothing);
            SavePackResult sent = Pack(save, Nothing, there: Holds(new[] { own }));
            Check.Equal(2, sent.Stats.SameElsewhere, "files the receiver has among its own");
            Check.Equal(2, sent.Stats.Whole, "files it does not have: sent whole, there being nothing here to describe changes against");
            Check.True(sent.Package.Length < whole.Package.Length / 2, "much smaller: " + sent.Package.Length + " against " + whole.Package.Length);

            SameFiles(save, Take(sent.Package, new[] { own }, out SaveUnpackResult received), "rebuilt with the receiver's own files");
            Check.True(SaveFormat.Same(SaveBase.Open(sent.BaseFile).Id, SaveBase.Open(received.BaseFile).Id), "and now both keep the same base");
        }

        public static void TestAFileIsKnownByItsContentWhateverItsName()
        {
            var random = new Random(32);
            byte[] content = Text(random, 80000);
            SaveBase kept = SaveBase.Open(Pack(Files(("old-name.json", content)), Nothing).BaseFile);
            SavePackResult sent = Pack(Files(("new-name.json", content), ("copy.json", content)), new[] { kept });
            Check.Equal(2, sent.Stats.Same, "both files are content the receiver has");
            SameFiles(Files(("new-name.json", content), ("copy.json", content)), Take(sent.Package, new[] { kept }, out _), "under their new names");
        }

        public static void TestChangesGoAgainstAnyEarlierVersionBothSidesHold()
        {
            // No save has travelled between the two, but each has read a save of its own, and in those the
            // party file happens to be the same on both machines. A newer party file then goes as changes.
            var random = new Random(33);
            byte[] party = Text(random, 90000);
            SaveBase sendersOwn = SaveBase.Open(SaveExchange.Describe(Files(("party.json", party), ("only-here.json", Text(random, 5000))), Deflate, out _, out _));
            SaveBase receiversOwn = SaveBase.Open(SaveExchange.Describe(Files(("party.json", party), ("only-there.json", Text(random, 5000))), Brotli, out _, out _));

            byte[] party2 = (byte[])party.Clone();
            party2[45000] ^= 2;
            var save = Files(("party.json", party2), ("only-here.json", sendersOwn.ReadRaw(sendersOwn.Entries[1], Codecs)));
            SavePackResult sent = Pack(save, new[] { sendersOwn }, there: Holds(new[] { receiversOwn }));
            Check.Equal(1, sent.Stats.Patched, "the party goes as changes against the version both hold");
            Check.Equal(1, sent.Stats.Whole, "a file the receiver has no version of goes whole, though the sender keeps it");
            Check.True(sent.Package.Length < 7000, "small: " + sent.Package.Length);
            SameFiles(save, Take(sent.Package, new[] { receiversOwn }, out _), "rebuilt from the receiver's own version");
        }

        public static void TestAPackageThatCountsOnContentThatIsNotThereIsRefused()
        {
            var random = new Random(13);
            var first = Files(("a.json", Text(random, 40000)));
            var other = Files(("a.json", Text(random, 40000)));
            SaveBase mine = SaveBase.Open(Pack(first, Nothing).BaseFile);
            SaveBase theirs = SaveBase.Open(Pack(other, Nothing).BaseFile);
            byte[] changed = (byte[])first[0].Value.Clone();
            changed[5] ^= 1;

            // Changes against a file the receiver does not have.
            SavePackResult patch = Pack(Files(("a.json", changed)), new[] { mine });
            Check.Equal(1, patch.Stats.Patched, "sent as changes");
            Throws(() => Take(patch.Package, Nothing, out _), "nothing kept on the receiver");
            Throws(() => Take(patch.Package, new[] { theirs }, out _), "another file under the same name");

            // "You have it" for content the receiver said it has and has no longer.
            var holds = new HashSet<byte[]>(HashComparer.Instance) { SaveFormat.Sha256(first[0].Value) };
            SavePackResult have = Pack(first, Nothing, there: holds);
            Check.Equal(1, have.Stats.SameElsewhere, "left out because the receiver said it has it");
            Throws(() => Take(have.Package, new[] { theirs }, out _), "the receiver no longer has it");
            SameFiles(first, Take(have.Package, new[] { mine }, out _), "and with it, the save arrives");
        }

        public static void TestADamagedPackageIsRefusedWhereverItIsDamaged()
        {
            var random = new Random(14);
            byte[] area = Text(random, 30000), same = Text(random, 9000);
            SavePackResult first = Pack(Files(("a.json", area), ("same.json", same), ("b.json", Text(random, 20000))), Nothing);
            SaveBase known = SaveBase.Open(first.BaseFile);
            byte[] area2 = (byte[])area.Clone();
            area2[100] ^= 1;
            var files = Files(("a.json", area2), ("same.json", same), ("b.json", Text(random, 20000)), ("c.json", Text(random, 500)));
            SavePackResult second = Pack(files, new[] { known });
            Check.True(second.Stats.Same == 1 && second.Stats.Patched == 1 && second.Stats.Whole == 2, "a package with every kind of part");
            byte[] package = second.Package;

            Take(package, new[] { known }, out _);
            int refused = 0, harmless = 0;
            for (int at = 0; at < package.Length; at += Math.Max(1, package.Length / 400))
            {
                byte[] bent = (byte[])package.Clone();
                bent[at] ^= 0x10;
                List<KeyValuePair<string, byte[]>> got;
                try
                {
                    got = Take(bent, new[] { known }, out _);
                }
                catch (InvalidDataException)
                {
                    refused++;
                    continue;
                }

                // The only way through: a bit that means nothing (the unused end of a packed stream's last
                // byte), so that every file still comes out exactly as it was sent.
                SameFiles(files, got, "a package with byte " + at + " changed, if it is taken at all");
                harmless++;
            }

            Check.True(refused > 300 && harmless < 5, "damaged packages refused: " + refused + ", taken because the change meant nothing: " + harmless);
            Throws(() => Take(package.Take(package.Length - 1).ToArray(), new[] { known }, out _), "a package cut short");
            Throws(() => Take(Join(package, new byte[] { 0 }), new[] { known }, out _), "a package with something after it");
            Check.True(!SaveExchange.IsPackage(new byte[] { (byte)'P', (byte)'K', 3, 4 }, 0, 4), "the game's own zip is not a package");
            Throws(() => Take(Encoding.ASCII.GetBytes("PK\u0003\u0004 the game's own zip, a good deal longer than a package's head, is refused"), Nothing, out _), "the game's own zip");
        }

        public static void TestABaseDamagedOnDiskIsFoundOut()
        {
            var random = new Random(15);
            var save = Files(("a.json", Text(random, 30000)), ("b.json", Text(random, 30000)));
            byte[] file = Pack(save, Nothing).BaseFile;
            SaveBase good = SaveBase.Open(file);
            Check.True(good.ReadRaw(good.Entries[1], Codecs).SequenceEqual(save[1].Value), "a good base reads back");

            byte[] bent = (byte[])file.Clone();
            bent[bent.Length - 20] ^= 4;
            SaveBase damaged = SaveBase.Open(bent);
            Throws(() => damaged.ReadRaw(damaged.Entries[1], Codecs), "content that changed on disk");

            byte[] list = (byte[])file.Clone();
            list[60] ^= 1;
            Throws(() => SaveBase.Open(list), "a damaged list of files");
            Throws(() => SaveBase.Open(file.Take(file.Length - 3).ToArray()), "a file cut short");
            Throws(() => SaveBase.Open(new byte[10]), "not a base at all");
            Check.True(SaveFormat.Same(good.Id, SaveBase.PeekId(file)!), "the id can be read from the head of the file");
            Check.True(SaveBase.PeekId(new byte[100]) == null, "no id in something else");
        }

        public static void TestANameThatAppearsTwiceKeepsBothFiles()
        {
            var random = new Random(16);
            var save = Files(("a.json", Text(random, 5000)), ("dup", Text(random, 4000)), ("dup", Text(random, 4000)), ("z", Text(random, 100)));
            SavePackResult first = Pack(save, Nothing);
            SameFiles(save, Take(first.Package, Nothing, out SaveUnpackResult received), "with a repeated name");
            SavePackResult second = Pack(save, new[] { SaveBase.Open(first.BaseFile) });
            Check.Equal(4, second.Stats.Same, "all four are content the receiver has");
            SameFiles(save, Take(second.Package, new[] { SaveBase.Open(received.BaseFile) }, out _), "again, as a difference");
        }

        public static void TestChangesAreDescribedAgainstTheBaseMostLikeThePayload()
        {
            var random = new Random(17);
            byte[] party = Text(random, 60000);
            var gameA = Files(("a1.json", Text(random, 1000)), ("a2.json", Text(random, 2000)), ("party.json", party));
            var gameB = Files(("a1.json", Text(random, 1100)), ("b2.json", Text(random, 2000)), ("party.json", Text(random, 61000)));
            var bases = new List<SaveBase> { SaveBase.Open(Pack(gameB, Nothing).BaseFile), SaveBase.Open(Pack(gameA, Nothing).BaseFile) };
            var shape = new List<KeyValuePair<string, long>>
            {
                new KeyValuePair<string, long>("a1.json", 1000), new KeyValuePair<string, long>("a2.json", 2000), new KeyValuePair<string, long>("party.json", 60000),
            };
            List<SaveBase> ordered = SaveExchange.ByLikeness(bases, shape);
            Check.True(SaveFormat.Same(ordered[0].Id, bases[1].Id), "the base of the same game comes first");
            Check.Equal(0, SaveExchange.ByLikeness(new List<SaveBase>(), shape).Count, "no bases");

            // The party of game A, changed a little: small against A's party, not against B's.
            byte[] party2 = (byte[])party.Clone();
            party2[30000] ^= 1;
            var next = Files(("a1.json", gameA[0].Value), ("a2.json", gameA[1].Value), ("party.json", party2));
            SavePackResult good = Pack(next, ordered);
            SavePackResult poor = Pack(next, bases);
            Check.True(good.Package.Length < 1500, "against the right base: " + good.Package.Length + " bytes");
            Check.True(poor.Package.Length > good.Package.Length * 5, "against the wrong one it would have been " + poor.Package.Length);
            SameFiles(next, Take(poor.Package, bases, out _), "either way it arrives");
        }

        public static void TestWhatAMachineHoldsTravels()
        {
            var holdings = new SaveHoldings();
            for (int i = 0; i < 300; i++)
            {
                holdings.Files.Add(SaveFormat.Sha256(BitConverter.GetBytes(i)));
            }

            byte[] framed = SaveHoldingsMessage.Encode(holdings);
            Check.True(SaveHoldingsMessage.TryDecode(framed, framed.Length, out SaveHoldings back), "decodes");
            Check.Equal(300, back.Files.Count, "files");
            Check.True(back.Files.Contains(SaveFormat.Sha256(BitConverter.GetBytes(123))), "a hash that was sent is found");
            Check.True(!back.Files.Contains(SaveFormat.Sha256(BitConverter.GetBytes(999))), "one that was not is not");

            byte[] none = SaveHoldingsMessage.Encode(new SaveHoldings());
            Check.True(SaveHoldingsMessage.TryDecode(none, none.Length, out back) && back.Files.Count == 0, "nothing held");
            Check.True(!SaveHoldingsMessage.TryDecode(framed, framed.Length - 1, out _), "cut short");
            Check.True(!SaveHoldingsMessage.TryDecode(Join(framed, new byte[] { 0 }), framed.Length + 1, out _), "too long");
            byte[] wrong = (byte[])framed.Clone();
            wrong[3] = (byte)WireMessage.Hello;
            Check.True(!SaveHoldingsMessage.TryDecode(wrong, wrong.Length, out _), "another kind of message");

            // More than fits is cut, not refused.
            var many = new SaveHoldings();
            for (int i = 0; i < SaveHoldingsMessage.MaxFiles + 500; i++)
            {
                many.Files.Add(SaveFormat.Sha256(BitConverter.GetBytes(i)));
            }

            byte[] cut = SaveHoldingsMessage.Encode(many);
            Check.True(SaveHoldingsMessage.TryDecode(cut, cut.Length, out back) && back.Files.Count == SaveHoldingsMessage.MaxFiles, "cut to the limit");
        }
    }
}
