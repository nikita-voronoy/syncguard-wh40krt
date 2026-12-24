using System;
using System.Collections.Generic;

namespace SyncGuard.Logic.Tests
{
    public static class FnvTests
    {
        public static void TestKnownVectors()
        {
            // FNV-1a 64 of the empty input is the offset basis.
            Check.Equal(14695981039346656037UL, Fnv.Hash64(string.Empty), "empty string");
            // "a" as UTF-16LE bytes 0x61 0x00, computed independently.
            ulong expected = unchecked((14695981039346656037UL ^ 0x61) * 1099511628211UL);
            expected = unchecked((expected ^ 0x00) * 1099511628211UL);
            Check.Equal(expected, Fnv.Hash64("a"), "single char");
        }

        public static void TestDistinguishesSimilarKeys()
        {
            Check.True(Fnv.Hash64("ent.abc") != Fnv.Hash64("ent.abd"), "neighbouring ids must differ");
            Check.True(Fnv.Hash64("ab") != Fnv.Hash64("ba"), "order must matter");
            Check.True(Fnv.Hash64("я") != Fnv.Hash64("ю"), "non-ASCII chars must differ");
        }
    }

    public static class HashScheduleTests
    {
        public static void TestSliceFollowsTickModuloFive()
        {
            Check.Equal(HashSlice.Player, HashSchedule.SliceOf(6699365), "tick 6699365");
            Check.Equal(HashSlice.SceneEntities, HashSchedule.SliceOf(6699366), "tick 6699366");
            Check.Equal(HashSlice.AreaPersistent, HashSchedule.SliceOf(6699447), "tick 6699447");
            Check.Equal(HashSlice.RandomState, HashSchedule.SliceOf(6699408), "tick 6699408");
            Check.Equal(HashSlice.SyncDataAndSignals, HashSchedule.SliceOf(4), "tick 4");
        }

        public static void TestEntityChunkCyclesEveryFortyTicks()
        {
            Check.Equal(0, HashSchedule.EntityChunkOf(0), "tick 0");
            Check.Equal(0, HashSchedule.EntityChunkOf(4), "tick 4");
            Check.Equal(1, HashSchedule.EntityChunkOf(5), "tick 5");
            Check.Equal(7, HashSchedule.EntityChunkOf(39), "tick 39");
            Check.Equal(0, HashSchedule.EntityChunkOf(40), "tick 40");
            Check.Equal(40, HashSchedule.FullCycleTicks, "full cycle");
        }
    }

    public static class HashRingTests
    {
        public static void TestFindsTheTickOfAHash()
        {
            var ring = new HashRing(8);
            for (int tick = 100; tick < 106; tick++)
            {
                ring.Record(tick, tick * 31);
            }

            var scratch = new List<int>();
            Check.True(ring.TryResolveSlice(103 * 31, scratch, out HashSlice slice, out int newest), "hash is known");
            Check.Equal(103, newest, "tick");
            Check.Equal(HashSlice.RandomState, slice, "slice");
            Check.True(!ring.TryResolveSlice(12345, scratch, out _, out _), "unknown hash");
        }

        public static void TestRepeatedHashOfAStaticSliceIsUnambiguous()
        {
            var ring = new HashRing(32);
            for (int tick = 200; tick < 220; tick++)
            {
                // The random-state slice (tick % 5 == 3) does not change; the others do.
                ring.Record(tick, tick % 5 == 3 ? 777 : tick);
            }

            var scratch = new List<int>();
            Check.True(ring.TryResolveSlice(777, scratch, out HashSlice slice, out int newest), "resolved");
            Check.Equal(HashSlice.RandomState, slice, "slice");
            Check.Equal(218, newest, "newest tick");
            Check.Equal(4, scratch.Count, "four matching ticks");
        }

        public static void TestSameHashInTwoSlicesIsAmbiguous()
        {
            var ring = new HashRing(8);
            ring.Record(10, 5);
            ring.Record(11, 5);
            Check.True(!ring.TryResolveSlice(5, new List<int>(), out _, out _), "must refuse to guess");
        }

        public static void TestOverwritesOldestAndClearsOnTickRegression()
        {
            var ring = new HashRing(4);
            for (int tick = 1; tick <= 6; tick++)
            {
                ring.Record(tick, tick);
            }

            Check.Equal(4, ring.Count, "capacity");
            Check.True(!ring.TryGet(2, out _), "tick 2 was overwritten");
            Check.True(ring.TryGet(3, out int hash) && hash == 3, "tick 3 kept");

            ring.Record(2, 99); // the session was reloaded to an earlier tick
            Check.Equal(1, ring.Count, "history cleared");
            Check.True(ring.TryGet(2, out hash) && hash == 99, "new entry present");
            Check.True(!ring.TryGet(6, out _), "old future ticks dropped");
        }
    }

    public static class PeerCapsTests
    {
        public static void TestRoundTripSortsAndDeduplicates()
        {
            var caps = new PeerCaps(1, "0.1.0", new[] { "diag.digest/1", " diag.hello/1", "diag.digest/1", "" });
            Check.Equal("1|0.1.0|diag.digest/1,diag.hello/1", caps.Encode(), "encoding");
            Check.True(PeerCaps.TryDecode(caps.Encode(), out PeerCaps? decoded), "decodes");
            Check.Equal("0.1.0", decoded!.ModVersion, "version");
            Check.True(decoded.Has("diag.hello/1") && !decoded.Has("diag.hello/2"), "features");
        }

        public static void TestDecodeToleratesFutureFieldsAndRejectsGarbage()
        {
            Check.True(PeerCaps.TryDecode("3|9.9.9|a,b|extra|more", out PeerCaps? future), "future fields ignored");
            Check.Equal(3, future!.Protocol, "protocol");
            Check.True(PeerCaps.TryDecode("1|0.1.0|", out PeerCaps? none) && none!.Features.Count == 0, "no features");
            Check.True(!PeerCaps.TryDecode(null, out _), "null");
            Check.True(!PeerCaps.TryDecode("", out _), "empty");
            Check.True(!PeerCaps.TryDecode("x|1|a", out _), "non-numeric protocol");
            Check.True(!PeerCaps.TryDecode("1|0.1.0", out _), "too few fields");
            Check.True(!PeerCaps.TryDecode("0|0.1.0|a", out _), "protocol below 1");
        }

        public static void TestCommonFeaturesRequireEveryPlayer()
        {
            var a = new PeerCaps(1, "0.1.0", new[] { "fix.a/1", "fix.b/1", "diag.digest/1" });
            var b = new PeerCaps(1, "0.2.0", new[] { "fix.a/1", "fix.b/2", "diag.digest/1" });
            List<string> common = Negotiation.CommonFeatures(new PeerCaps?[] { a, b });
            Check.Equal("diag.digest/1,fix.a/1", string.Join(",", common), "intersection by exact id");

            Check.Equal(0, Negotiation.CommonFeatures(new PeerCaps?[] { a, null }).Count, "a player without the mod");
            Check.Equal(0, Negotiation.CommonFeatures(new PeerCaps?[0]).Count, "nobody");
            Check.Equal(3, Negotiation.CommonFeatures(new PeerCaps?[] { a }).Count, "alone");
        }
    }

    public static class ItemListDiffTests
    {
        private static KeyValuePair<string, string> Mod(string id, string version)
        {
            return new KeyValuePair<string, string>(id, version);
        }

        public static void TestReportsMissingAndVersionMismatch()
        {
            // The actual mod lists from the session log of 16.11.2026.
            var host = new PlayerItems("host", new[] { Mod("EnhancedGraphics", "2.2.0"), Mod("MultiplayerStability", "1.0.0") });
            var peer = new PlayerItems("peer", new[] { Mod("0ToyBox0", "1.7.34"), Mod("MultiplayerStability", "1.0.0"), Mod("W40KAIVO", "0.9.1") });

            List<ItemDifference> diff = ItemListDiff.Compare(new[] { host, peer });
            Check.Equal(3, diff.Count, "three differing mods");
            Check.Equal("0ToyBox0", diff[0].Id, "sorted by id");
            Check.True(diff[0].VersionPerPlayer[0] == null && diff[0].VersionPerPlayer[1] == "1.7.34", "only the peer has ToyBox");
            Check.Equal("EnhancedGraphics", diff[1].Id, "second");
            Check.True(diff[1].SomeoneLacksIt, "missing on one side");
            Check.Equal("W40KAIVO", diff[2].Id, "third");
        }

        public static void TestVersionOnlyMismatchAndNoDifference()
        {
            var a = new PlayerItems("a", new[] { Mod("X", "1.0") });
            var b = new PlayerItems("b", new[] { Mod("X", "1.1") });
            List<ItemDifference> diff = ItemListDiff.Compare(new[] { a, b });
            Check.Equal(1, diff.Count, "one difference");
            Check.True(!diff[0].SomeoneLacksIt, "both have it, versions differ");

            Check.Equal(0, ItemListDiff.Compare(new[] { a, a }).Count, "identical lists");
            Check.Equal(0, ItemListDiff.Compare(new[] { a }).Count, "single player");
        }
    }

    public static class DigestTests
    {
        private static DigestTable Table(int tick, int count, int changedIndex = -1)
        {
            var table = new DigestTable(tick);
            for (int i = 0; i < count; i++)
            {
                table.Set(Fnv.Hash64("ent." + i), i == changedIndex ? 0xDEADUL : (ulong)i * 7919UL);
            }

            return table;
        }

        public static void TestCompareFindsExactlyTheChangedObject()
        {
            DigestTable mine = Table(50, 100);
            DigestTable theirs = Table(50, 100, changedIndex: 42);
            theirs.Set(Fnv.Hash64("ent.extra"), 1);

            DigestDiff diff = DigestTable.Compare(mine, theirs);
            Check.Equal(1, diff.Different.Count, "one changed");
            Check.Equal(Fnv.Hash64("ent.42"), diff.Different[0], "the changed key");
            Check.Equal(0, diff.OnlyMine.Count, "nothing only mine");
            Check.Equal(1, diff.OnlyTheirs.Count, "one only theirs");
            Check.True(DigestTable.Compare(mine, Table(50, 100)).IsEmpty, "identical tables");
        }

        public static void TestCodecRoundTripsAcrossParts()
        {
            DigestTable table = Table(6699365, 3501);
            List<byte[]> parts = DigestCodec.Encode(table, entriesPerPart: 1500);
            Check.Equal(3, parts.Count, "3501 entries in parts of 1500");

            var assembler = new DigestAssembler();
            DigestTable? result = null;
            // Deliver out of order: reliable delivery is ordered per sender, but do not depend on it.
            foreach (int index in new[] { 2, 0, 1 })
            {
                Check.True(DigestCodec.TryDecode(parts[index], parts[index].Length, out DigestPart? part), "part decodes");
                DigestTable? done = assembler.Add(sender: 2, part!);
                Check.True(done == null || index == 1, "only the last part completes the table");
                result = done ?? result;
            }

            Check.True(result != null, "table completed");
            Check.Equal(6699365, result!.Tick, "tick");
            Check.Equal(3501, result.Count, "entry count");
            Check.True(DigestTable.Compare(table, result).IsEmpty, "content identical");
        }

        public static void TestEmptyTableStillSendsOnePart()
        {
            List<byte[]> parts = DigestCodec.Encode(new DigestTable(7));
            Check.Equal(1, parts.Count, "one part");
            Check.True(DigestCodec.TryDecode(parts[0], parts[0].Length, out DigestPart? part), "decodes");
            Check.Equal(0, part!.Keys.Length, "no entries");
            Check.True(new DigestAssembler().Add(1, part) != null, "completes immediately");
        }

        public static void TestRejectsForeignAndTruncatedData()
        {
            byte[] good = DigestCodec.Encode(Table(1, 3))[0];
            Check.True(DigestCodec.TryDecode(good, good.Length, out _), "sanity");

            Check.True(!DigestCodec.TryDecode(good, good.Length - 1, out _), "truncated");
            Check.True(!DigestCodec.TryDecode(new byte[] { 1, 2, 3 }, 3, out _), "too short");

            byte[] foreign = (byte[])good.Clone();
            foreign[0] = (byte)'X';
            Check.True(!DigestCodec.TryDecode(foreign, foreign.Length, out _), "another mod's magic");

            byte[] future = (byte[])good.Clone();
            future[2] = 9;
            Check.True(!DigestCodec.TryDecode(future, future.Length, out _), "unknown protocol version");

            byte[] hello = Wire.Frame(WireMessage.Hello, new byte[20]);
            Check.True(!DigestCodec.TryDecode(hello, hello.Length, out _), "a different message type");

            byte[] badIndex = (byte[])good.Clone();
            Wire.WriteUInt16(badIndex, Wire.HeaderSize + 4, 5); // partIndex 5 of 1
            Check.True(!DigestCodec.TryDecode(badIndex, badIndex.Length, out _), "part index out of range");
        }

        public static void TestAssemblerIgnoresDuplicatesAndKeepsSendersApart()
        {
            List<byte[]> parts = DigestCodec.Encode(Table(9, 10), entriesPerPart: 5);
            DigestCodec.TryDecode(parts[0], parts[0].Length, out DigestPart? first);
            DigestCodec.TryDecode(parts[1], parts[1].Length, out DigestPart? second);

            var assembler = new DigestAssembler();
            Check.True(assembler.Add(1, first!) == null, "first part");
            Check.True(assembler.Add(1, first!) == null, "duplicate ignored");
            Check.True(assembler.Add(2, second!) == null, "another sender does not complete sender 1");
            DigestTable? done = assembler.Add(1, second!);
            Check.True(done != null && done.Count == 10, "sender 1 completes with both parts");
        }
    }

    public static class FileTransferTests
    {
        private static byte[] Bytes(int count)
        {
            var data = new byte[count];
            for (int i = 0; i < count; i++)
            {
                data[i] = (byte)(i * 31 + 7);
            }

            return data;
        }

        private static bool Same(byte[] a, byte[] b)
        {
            if (a.Length != b.Length)
            {
                return false;
            }

            for (int i = 0; i < a.Length; i++)
            {
                if (a[i] != b[i])
                {
                    return false;
                }
            }

            return true;
        }

        public static void TestFileRoundTripsAcrossPartsInAnyOrder()
        {
            byte[] content = Bytes(70_001);
            List<byte[]> parts = FileCodec.Encode(tick: 6699365, FileKind.GameLog, transferId: 9, content, partSize: 24 * 1024);
            Check.Equal(3, parts.Count, "70001 bytes in parts of 24 KB");

            var assembler = new FileAssembler();
            ReceivedFile? file = null;
            foreach (int index in new[] { 1, 2, 0 })
            {
                Check.True(FileCodec.TryDecode(parts[index], parts[index].Length, out FilePart? part), "part decodes");
                file = assembler.Add(sender: 2, part!) ?? file;
            }

            Check.True(file != null, "file completed");
            Check.Equal(6699365, file!.Tick, "tick");
            Check.Equal(FileKind.GameLog, file.Kind, "kind");
            Check.True(Same(content, file.Content), "content identical");
        }

        public static void TestEmptyFileIsOnePart()
        {
            List<byte[]> parts = FileCodec.Encode(1, FileKind.Report, 1, new byte[0]);
            Check.Equal(1, parts.Count, "one part");
            FileCodec.TryDecode(parts[0], parts[0].Length, out FilePart? part);
            ReceivedFile? file = new FileAssembler().Add(1, part!);
            Check.True(file != null && file.Content.Length == 0, "empty file arrives");
        }

        public static void TestRejectsUnknownKindAndTruncation()
        {
            byte[] good = FileCodec.Encode(1, FileKind.Report, 1, Bytes(10))[0];
            Check.True(FileCodec.TryDecode(good, good.Length, out _), "sanity");

            byte[] badKind = (byte[])good.Clone();
            badKind[Wire.HeaderSize + 4] = 77;
            Check.True(!FileCodec.TryDecode(badKind, badKind.Length, out _), "kind outside the closed list");
            Check.True(!FileCodec.TryDecode(good, Wire.HeaderSize + 5, out _), "truncated header");

            byte[] digest = DigestCodec.Encode(new DigestTable(1))[0];
            Check.True(!FileCodec.TryDecode(digest, digest.Length, out _), "a digest message is not a file");
        }

        public static void TestOversizedFileIsDropped()
        {
            var assembler = new FileAssembler(maxFileBytes: 1000);
            List<byte[]> parts = FileCodec.Encode(1, FileKind.Report, 5, Bytes(1500), partSize: 600);
            ReceivedFile? file = null;
            foreach (byte[] framed in parts)
            {
                FileCodec.TryDecode(framed, framed.Length, out FilePart? part);
                file = assembler.Add(1, part!) ?? file;
            }

            Check.True(file == null, "a file over the limit never completes");
        }

        public static void TestTransfersFromDifferentSendersDoNotMix()
        {
            byte[] a = Bytes(50);
            byte[] b = Bytes(60);
            List<byte[]> partsA = FileCodec.Encode(1, FileKind.Report, 7, a, partSize: 30);
            List<byte[]> partsB = FileCodec.Encode(1, FileKind.Report, 7, b, partSize: 30);
            var assembler = new FileAssembler();

            FileCodec.TryDecode(partsA[0], partsA[0].Length, out FilePart? a0);
            FileCodec.TryDecode(partsA[1], partsA[1].Length, out FilePart? a1);
            FileCodec.TryDecode(partsB[0], partsB[0].Length, out FilePart? b0);
            FileCodec.TryDecode(partsB[1], partsB[1].Length, out FilePart? b1);

            Check.True(assembler.Add(1, a0!) == null, "A part 0");
            Check.True(assembler.Add(2, b0!) == null, "B part 0, same transfer id, other sender");
            ReceivedFile? fileA = assembler.Add(1, a1!);
            ReceivedFile? fileB = assembler.Add(2, b1!);
            Check.True(fileA != null && Same(a, fileA.Content), "sender 1 gets its own bytes");
            Check.True(fileB != null && Same(b, fileB.Content), "sender 2 gets its own bytes");
        }
    }

    public static class FixSetMessageTests
    {
        public static void TestRoundTripKeepsEpochAndSortedIds()
        {
            var message = new FixSetMessage(7, new[] { "rng.b/1", "rng.a/1", "rng.b/1", " " });
            byte[] framed = message.Encode();
            Check.True(FixSetMessage.TryDecode(framed, framed.Length, out FixSetMessage? decoded), "decodes");
            Check.Equal(7, decoded!.Epoch, "epoch");
            Check.Equal("rng.a/1,rng.b/1", string.Join(",", decoded.Ids), "ids sorted and deduplicated");
        }

        public static void TestEmptySetMeansNoFixes()
        {
            byte[] framed = new FixSetMessage(1, new string[0]).Encode();
            Check.True(FixSetMessage.TryDecode(framed, framed.Length, out FixSetMessage? decoded), "decodes");
            Check.Equal(0, decoded!.Ids.Count, "an empty list is a valid decision");
        }

        public static void TestRejectsOtherMessagesAndGarbage()
        {
            byte[] hello = Wire.Frame(WireMessage.Hello, new byte[] { 49, 124, 97 });
            Check.True(!FixSetMessage.TryDecode(hello, hello.Length, out _), "another message type");
            byte[] noSeparator = Wire.Frame(WireMessage.FixSet, new byte[] { 49, 50, 51 });
            Check.True(!FixSetMessage.TryDecode(noSeparator, noSeparator.Length, out _), "no epoch separator");
            byte[] badEpoch = Wire.Frame(WireMessage.FixSet, new byte[] { 120, 124, 97 });
            Check.True(!FixSetMessage.TryDecode(badEpoch, badEpoch.Length, out _), "non-numeric epoch");
        }

        public static void TestHostOffersOnlyWhatEveryPlayerAnnounced()
        {
            // The host can run three fixes; the client announced two of them plus a diagnostic feature.
            var host = new PeerCaps(1, "0.2.0", new[] { "diag.digest/1", "rng.a/1", "rng.b/1", "sim.c/1" });
            var client = new PeerCaps(1, "0.2.0", new[] { "diag.digest/1", "rng.a/1", "sim.c/1" });
            var offered = new List<string> { "rng.a/1", "rng.b/1", "sim.c/1" };

            List<string> set = FixSetMessage.Intersect(offered, Negotiation.CommonFeatures(new PeerCaps?[] { host, client }));
            Check.Equal("rng.a/1,sim.c/1", string.Join(",", set), "only the shared fixes, no diagnostic features");

            List<string> withStranger = FixSetMessage.Intersect(offered, Negotiation.CommonFeatures(new PeerCaps?[] { host, client, null }));
            Check.Equal(0, withStranger.Count, "one player without the mod switches every fix off");
        }
    }

    public static class WireTests
    {
        public static void TestIntegerHelpersRoundTrip()
        {
            var buffer = new byte[16];
            Wire.WriteInt32(buffer, 0, -123456789);
            Check.Equal(-123456789, Wire.ReadInt32(buffer, 0), "int32");
            Wire.WriteUInt16(buffer, 4, 65535);
            Check.Equal(65535, Wire.ReadUInt16(buffer, 4), "uint16");
            Wire.WriteUInt64(buffer, 8, 0xFEDCBA9876543210UL);
            Check.Equal(0xFEDCBA9876543210UL, Wire.ReadUInt64(buffer, 8), "uint64");
        }

        public static void TestFrameCarriesTypeAndPayload()
        {
            byte[] framed = Wire.Frame(WireMessage.Hello, new byte[] { 7, 8, 9 });
            Check.True(Wire.TryReadHeader(framed, framed.Length, out WireMessage type), "header");
            Check.Equal(WireMessage.Hello, type, "type");
            Check.Equal(7, (int)framed[Wire.HeaderSize], "payload start");
            Check.Equal(Wire.HeaderSize + 3, framed.Length, "length");
        }
    }
}
