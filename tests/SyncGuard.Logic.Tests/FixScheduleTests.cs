using System.Collections.Generic;

namespace SyncGuard.Logic.Tests
{
    /// <summary>One negotiated set per real LoadSave, selected by the game's choice of uploader.</summary>
    public static class FixScheduleTests
    {
        private const string Frame = "rng.frame-isolation/1";
        private const string Skip = "space.skip-combat/1";
        private static readonly int[] Pair = { 1, 2 };

        private static List<string> Offered() => new List<string> { Frame, Skip };

        private static PeerCaps Modern(params string[] ids)
        {
            var features = new List<string> { FixSchedule.Capability };
            foreach (string id in ids)
            {
                features.Add(FixSchedule.Advertise(id));
            }

            return new PeerCaps(PeerCaps.CurrentProtocol, "1.0.0", features);
        }

        private static byte[] Upload(FixSchedule sender, PeerCaps? other)
        {
            return sender.PrepareUpload(1, Pair, new PeerCaps?[] { Modern(Frame, Skip), other }, Offered());
        }

        private static byte[] Sent(FixSchedule sender, PeerCaps? other)
        {
            byte[] packet = Upload(sender, other);
            sender.Sent(true);
            return packet;
        }

        private static void ExpectSet(FixSchedule schedule, params string[] expected)
        {
            List<string>? actual = schedule.Commit();
            Check.True(actual != null, "a decision was expected, even when the agreed set is empty");
            Check.Equal(expected.Length, actual!.Count, "number of agreed fixes");
            foreach (string id in expected)
            {
                Check.True(actual.Contains(id), "missing agreed fix " + id);
            }

            Check.True(schedule.Commit() == null, "a later area load cannot reapply a consumed decision");
        }

        public static void TestUploadRequiresSuccessfulSend()
        {
            var sender = new FixSchedule();
            Check.True(Upload(sender, Modern(Frame)).Length > 0, "modern room carries the decision on LoadSave");
            Check.True(!sender.HasDecision, "preparing the packet cannot change the simulation");
            sender.Sent(false);
            Check.True(sender.Commit() == null, "failed send cannot switch fixes");
            Sent(sender, Modern(Frame, Skip));
            ExpectSet(sender, Frame, Skip);
        }

        public static void TestDownloadRequiresObservedLoadAndConsumesItOnce()
        {
            var client = new FixSchedule();
            Check.True(!client.BeginDownload(1, Pair, Offered()), "no LoadSave means no decision");
            client.Observe(1, Sent(new FixSchedule(), Modern(Frame)));
            Check.True(!client.HasDecision, "receipt alone is not the start of a download");
            Check.True(client.BeginDownload(1, Pair, Offered()), "the selected sender has a decision");
            ExpectSet(client, Frame);
            Check.True(!client.BeginDownload(1, Pair, Offered()), "an observed packet is consumed only once");
        }

        public static void TestBackToBackLoadsUseTheirOwnDecisions()
        {
            var sender = new FixSchedule();
            var client = new FixSchedule();
            byte[] first = Sent(sender, Modern(Frame, Skip));
            client.Observe(1, first);
            Check.True(client.BeginDownload(1, Pair, Offered()), "initial campaign");
            ExpectSet(sender, Frame, Skip);
            ExpectSet(client, Frame, Skip);

            byte[] second = Sent(sender, Modern(Frame));
            client.Observe(1, second);
            Check.True(client.BeginDownload(1, Pair, Offered()), "immediate reload after opting out");
            ExpectSet(sender, Frame);
            ExpectSet(client, Frame);
            foreach (byte[] replay in new[] { second, first })
            {
                client.Observe(1, replay);
                Check.True(!client.BeginDownload(1, Pair, Offered()), "duplicate or older decision rejected");
                Check.True(client.Commit() == null, "replay cannot restore an old set");
            }
        }

        public static void TestUploaderReloadInSameLobbyPreservesSequence()
        {
            var sender = new FixSchedule();
            var client = new FixSchedule();
            byte[] original = Sent(sender, Modern(Frame, Skip));
            client.Observe(1, original);
            Check.True(client.BeginDownload(1, Pair, Offered()), "first save");
            ExpectSet(client, Frame, Skip);
            var reloaded = new FixSchedule(sender.LastSequence);
            client.Observe(1, Sent(reloaded, Modern(Frame)));
            Check.True(client.BeginDownload(1, Pair, Offered()), "the replacement assembly uses a fresh sequence");
            ExpectSet(client, Frame);
            client.Observe(1, original);
            Check.True(!client.BeginDownload(1, Pair, Offered()), "the original packet remains stale");
        }

        public static void TestObservationCopiesPooledBufferAndRejectsNonCanonicalInput()
        {
            var client = new FixSchedule();
            byte[] packet = Sent(new FixSchedule(), Modern(Frame));
            client.Observe(1, packet);
            packet[0] = 0;
            Check.True(client.BeginDownload(1, Pair, Offered()), "Photon can reuse the receive buffer");
            ExpectSet(client, Frame);
            foreach (var bad in new byte[][] { new byte[] { Wire.Magic0 },
                Wire.Frame(WireMessage.FixSet, System.Text.Encoding.UTF8.GetBytes("2|@1/1.2/1," + Frame + ",")),
                Wire.Frame(WireMessage.FixSet, System.Text.Encoding.UTF8.GetBytes("2|@1/1.2/1," + Frame + "," + Frame)) })
            {
                client.Observe(1, bad);
                Check.True(!client.BeginDownload(1, Pair, Offered()), "damaged nonempty payload cannot become an empty decision");
            }
        }

        public static void TestSpaceBattlePromptNeedsEveryPlayer()
        {
            int[] actors = { 1, 2, 3 };
            for (int optOut = -1; optOut < actors.Length; optOut++)
            {
                var sender = new FixSchedule();
                var client = new FixSchedule();
                var peers = new PeerCaps?[] { Modern(Frame, Skip), Modern(Frame, Skip), Modern(Frame, Skip) };
                if (optOut >= 0)
                {
                    peers[optOut] = Modern(Frame);
                }

                byte[] packet = sender.PrepareUpload(1, actors, peers, optOut == 0 ? new List<string> { Frame } : Offered());
                sender.Sent(true);
                client.Observe(1, packet);
                Check.True(client.BeginDownload(1, actors, optOut == 1 ? new List<string> { Frame } : Offered()),
                    "download permitted for opt-out index " + optOut);
                string[] expected = optOut < 0 ? new[] { Frame, Skip } : new[] { Frame };
                ExpectSet(sender, expected);
                ExpectSet(client, expected);
            }
        }

        public static void TestSelectedSaveSenderWinsOverLastArrival()
        {
            int[] actors = { 1, 2, 3 };
            var client = new FixSchedule();
            var first = new FixSchedule();
            var third = new FixSchedule();
            PeerCaps all = Modern(Frame, Skip);
            byte[] chosen = first.PrepareUpload(1, actors, new PeerCaps?[] { all, all, Modern(Frame) }, Offered());
            byte[] ignored = third.PrepareUpload(3, actors, new PeerCaps?[] { all, all, all }, Offered());
            client.Observe(1, chosen);
            client.Observe(3, ignored);
            Check.True(client.BeginDownload(1, actors, Offered()), "the game selected actor 1");
            ExpectSet(client, Frame);
        }

        public static void TestWrongSenderAndChangedRosterAreRejected()
        {
            byte[] packet = Sent(new FixSchedule(), Modern(Frame));
            var client = new FixSchedule();
            client.Observe(1, packet);
            Check.True(!client.BeginDownload(2, Pair, Offered()), "different download source");
            client.Observe(2, packet);
            Check.True(!client.BeginDownload(2, Pair, Offered()), "declared sender differs from actual actor");
            client.Observe(1, packet);
            Check.True(!client.BeginDownload(1, new[] { 1, 3 }, Offered()), "same count but different players");
            client.Observe(1, packet);
            Check.True(!client.BeginDownload(1, new[] { 1, 1 }, Offered()), "duplicate actors");
            Check.True(client.Commit() == null, "invalid decision never armed");
            client.Observe(1, packet);
            Check.True(client.BeginDownload(1, new[] { 2, 1 }, Offered()), "different enumeration order is the same room");
            ExpectSet(client, Frame);
        }

        public static void TestUnsupportedFixRejectsEntireDecision()
        {
            var client = new FixSchedule();
            client.Observe(1, Sent(new FixSchedule(), Modern(Frame, Skip)));
            Check.True(!client.BeginDownload(1, Pair, new List<string> { Frame }), "local support changed after advertisement");
            Check.True(client.Commit() == null, "no unilateral partial set");
        }

        public static void TestMalformedPacketCannotReuseEarlierPendingDecision()
        {
            var client = new FixSchedule();
            byte[] valid = Sent(new FixSchedule(), Modern(Frame));
            client.Observe(1, valid);
            client.Observe(1, new byte[] { 0xff });
            Check.True(!client.BeginDownload(1, Pair, Offered()), "unknown nonempty packet replaces previous observation");
            client.Observe(1, valid);
            client.Observe(1, new byte[FixSchedule.MaxBytes + 1]);
            Check.True(!client.BeginDownload(1, Pair, Offered()), "oversized decision invalidates previous observation");
            client.Observe(1, valid[..^1]);
            Check.True(!client.BeginDownload(1, Pair, Offered()), "truncated packet");
            Check.True(client.Commit() == null, "corrupt input cannot enable fixes");
        }

        public static void TestLegacyAndUnknownPeersSelectNoSharedFixes()
        {
            Check.True(!Modern(Frame).Has(Frame), "legacy hosts cannot negotiate raw IDs with a modern peer");
            var old = new PeerCaps(PeerCaps.CurrentProtocol, "0.6.28", new[] { Frame, Skip });
            var incompatible = new PeerCaps(PeerCaps.CurrentProtocol + 1, "1.0.0", Modern(Frame).Features);
            foreach (PeerCaps? peer in new PeerCaps?[] { old, null, incompatible })
            {
                var sender = new FixSchedule();
                var client = new FixSchedule();
                byte[] packet = Sent(sender, peer);
                Check.Equal(0, packet.Length, "legacy-compatible LoadSave stays empty");
                ExpectSet(sender);
                client.Observe(1, packet);
                Check.True(client.BeginDownload(1, Pair, Offered()), "an observed empty LoadSave is valid");
                ExpectSet(client);
            }
        }

        public static void TestNoCommonFixesIsAValidDecision()
        {
            var sender = new FixSchedule();
            var client = new FixSchedule();
            byte[] packet = Sent(sender, Modern());
            ExpectSet(sender);
            client.Observe(1, packet);
            Check.True(client.BeginDownload(1, Pair, new List<string>()), "modern peers can agree on no fixes");
            ExpectSet(client);
        }

        public static void TestSenderCannotEnableAFixItStoppedOffering()
        {
            var sender = new FixSchedule();
            var client = new FixSchedule();
            PeerCaps stale = Modern(Frame, Skip);
            byte[] packet = sender.PrepareUpload(1, Pair, new PeerCaps?[] { stale, stale }, new List<string> { Frame });
            sender.Sent(true);
            ExpectSet(sender, Frame);
            client.Observe(1, packet);
            Check.True(client.BeginDownload(1, Pair, Offered()), "old lobby announcements do not override the uploader's settings");
            ExpectSet(client, Frame);
        }

        public static void TestAbortClearsPendingAndSelectedDecisions()
        {
            var sender = new FixSchedule();
            var client = new FixSchedule();
            byte[] packet = Sent(sender, Modern(Frame));
            sender.Cancel();
            Check.True(sender.Commit() == null, "aborted upload");
            client.Observe(1, packet);
            client.Cancel();
            Check.True(!client.BeginDownload(1, Pair, Offered()), "aborted before selection");
            client.Observe(1, Sent(sender, Modern(Frame)));
            Check.True(client.BeginDownload(1, Pair, Offered()), "a later transfer can start");
            client.Cancel();
            Check.True(client.Commit() == null, "aborted download");
        }

        public static void TestResetForgetsRoomAndPerActorSequence()
        {
            var client = new FixSchedule();
            byte[] packet = Sent(new FixSchedule(), Modern(Frame));
            client.Observe(1, packet);
            Check.True(client.BeginDownload(1, Pair, Offered()), "first room");
            client.Reset();
            Check.True(client.Commit() == null && !client.BeginDownload(1, Pair, Offered()), "no pending load after leaving");
            client.Observe(1, packet);
            Check.True(client.BeginDownload(1, Pair, Offered()), "new room may reuse actor and sequence numbers");
            ExpectSet(client, Frame);
        }
    }
}
