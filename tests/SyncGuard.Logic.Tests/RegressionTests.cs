using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SyncGuard.Setup;

namespace SyncGuard.Logic.Tests
{
    public static class RegressionTests
    {
        public static void TestSharedSaveTravelsAndAssemblerDropsDisconnectedSender()
        {
            var payload = new byte[70000];
            for (int i = 0; i < payload.Length; i++)
            {
                payload[i] = (byte)((i * 31 + 7) & 0xFF);
            }

            List<byte[]> frames = FileCodec.Encode(0, FileKind.SharedSave, 42, payload);
            Check.True(frames.Count >= 3, "multi-part shared save");

            var assembler = new FileAssembler(128 * 1024);

            // Start an incomplete transfer from actor 2, then drop actor 2 while actor 3 sends a complete save.
            Check.True(FileCodec.TryDecode(frames[0], frames[0].Length, out FilePart? firstPart), "decodes part 0");
            Check.Equal(FileKind.SharedSave, firstPart!.Kind, "SharedSave kind survives wire decode");
            Check.True(assembler.Add(2, firstPart) == null, "waiting for remaining parts from actor 2");

            Check.True(assembler.Add(3, firstPart) == null, "actor 3 part 0");
            assembler.RemoveSender(2);

            ReceivedFile? completed = null;
            for (int i = 1; i < frames.Count; i++)
            {
                Check.True(FileCodec.TryDecode(frames[i], frames[i].Length, out FilePart? nextPart), "decodes part " + i);
                // Actor 2's partial slot was removed, so actor 2 sending only tail parts cannot assemble anything.
                Check.True(assembler.Add(2, nextPart!) == null, "dropped sender does not complete from tail parts");
                completed = assembler.Add(3, nextPart!);
            }

            Check.True(completed != null, "actor 3 completes shared save");
            Check.Equal(FileKind.SharedSave, completed!.Kind, "assembled kind");
            Check.Equal(payload.Length, completed.Content.Length, "assembled length");
            Check.True(SaveFormat.Same(payload, completed.Content), "assembled content matches byte for byte");

            // Oversized partCount (claiming > maxTotalBytes minimum bytes) is rejected upfront.
            var bogus = new FilePart { Tick = 0, Kind = FileKind.SharedSave, TransferId = 99, PartIndex = 0, PartCount = 50000, Data = new byte[] { 1 } };
            Check.True(assembler.Add(4, bogus) == null, "impossible partCount is rejected");
        }

        public static void TestSaveDeltaRejectsOversizedHeadersAndSlices()
        {
            var codec = new DeflateCodec();
            bool caughtSlice = false;
            try
            {
                codec.Pack(new byte[4], 2, 4);
            }
            catch (InvalidDataException)
            {
                caughtSlice = true;
            }

            Check.True(caughtSlice, "DeflateCodec.Pack rejects out-of-range slice");

            bool caughtOversizedUnpack = false;
            try
            {
                codec.Unpack(new byte[] { 1, 2, 3 }, 0, 3, SaveFormat.MaxEntryBytes + 1);
            }
            catch (InvalidDataException)
            {
                caughtOversizedUnpack = true;
            }

            Check.True(caughtOversizedUnpack, "DeflateCodec.Unpack rejects rawSize > MaxEntryBytes");

            // BlockDelta.Apply rejects oversized freshSize (> MaxEntryBytes).
            bool caughtDelta = false;
            try
            {
                BlockDelta.Apply(new byte[] { 1, 2, 3 }, new byte[] { 0 }, SaveFormat.MaxEntryBytes + 1024);
            }
            catch (InvalidDataException)
            {
                caughtDelta = true;
            }

            Check.True(caughtDelta, "BlockDelta.Apply rejects oversized output length");

            // Craft a SaveExchange SGSD2 header claiming MaxFiles + 1 entries.
            using (var ms = new MemoryStream())
            {
                byte[] magic = Encoding.ASCII.GetBytes("SGSD2");
                ms.Write(magic, 0, magic.Length);
                ms.WriteByte(DeflateCodec.CodecId);
                ms.Write(new byte[32], 0, 32); // save sha256 id
                Varint.Write(ms, 0); // 0 bases
                Varint.Write(ms, SaveFormat.MaxFiles + 1);
                byte[] body = ms.ToArray();
                var package = new byte[body.Length + 8];
                Buffer.BlockCopy(body, 0, package, 0, body.Length);
                ulong check = Fnv.Hash64(package, 0, body.Length);
                for (int i = 0; i < 8; i++)
                {
                    package[body.Length + i] = (byte)(check >> (i * 8));
                }

                bool caughtFiles = false;
                try
                {
                    SaveExchange.Unpack(package, _ => null, codec, _ => codec, (_, __) => { });
                }
                catch (InvalidDataException)
                {
                    caughtFiles = true;
                }

                Check.True(caughtFiles, "SaveExchange.Unpack rejects excessive file count");
            }
        }

        public static void TestSessionEndRecognisesRejoinDisconnectHostCrashAndMidnightWrap()
        {
            // 1. Rejoin-intercepted disconnect line before midnight + StopPlaying after midnight stays in one cluster
            //    and keeps exceptions from right before midnight.
            string clientRejoinLog =
                "[20.11.2026 23:59:50:000 - Default][Exception]: System.IO.IOException: socket closed\n"
                + "[20.11.2026 23:59:58:100 - SyncGuard][Warning]: [net.rejoin/2] the connection broke (ClientTimeout) at tick 9218725. The session is kept; getting back into the room.\n"
                + "[21.11.2026 00:02:50:200 - Net][Message]: [NetGame.StopPlaying] shouldLeave=True, reason=OnDisconnected\n";
            string hostAfterMidnightLog =
                "[21.11.2026 00:00:02:400 - Net][Message]: [OnPlayerLeftRoom] userId=u2 isInactive=True\n";

            LogFindings clientFindings = SessionEndReport.Read(clientRejoinLog);
            LogFindings hostFindings = SessionEndReport.Read(hostAfterMidnightLog);

            Check.Equal("ClientTimeout", clientFindings.DisconnectCause, "rejoin disconnect cause parsed");
            Check.Equal("23:59:58", clientFindings.EndTime, "rejoin disconnect timestamp parsed as cluster start");
            Check.Equal(1, clientFindings.ExceptionCount, "exception at 23:59:50 kept across midnight cluster");

            string reportNormal = SessionEndReport.Render(hostFindings, clientFindings, null, null, null, "Host", "Client", 9218000, Translations.English);
            Check.True(reportNormal.Contains("Client lost the connection to the network server at 23:59:58. Cause in its log: ClientTimeout"),
                "client rejoin timeout rendered with timestamp");

            // Excerpt anchors at the [net.rejoin] line before midnight even when StopPlaying is 172s later after midnight.
            string excerpt = SessionEndReport.Excerpt(new string('x', 5000) + "\n" + clientRejoinLog, 200, 300);
            Check.True(excerpt.Contains("the connection broke (ClientTimeout)"), "Excerpt keeps the rejoin disconnect line across midnight");

            // 2. Host crash / previous run and host exceptions are reported in Render and Headline.
            string hostCrashLog =
                SessionEndReport.Header(500, -1, previousRun: true, "0.6.21") + "\n"
                + "[20.11.2026 21:10:00:000 - Default][Exception]: System.NullReferenceException: Object reference not set\n"
                + "[20.11.2026 21:10:05:000 - Net][Message]: heartbeat\n"
                + "===== Player-prev.log (the engine's own log of that run) =====\n"
                + "SymInit: Symbol-SearchPath\n========== OUTPUTTING STACK TRACE ==========\n0x00007FF crashFrame\n";
            LogFindings crashedHost = SessionEndReport.Read(hostCrashLog);
            Check.True(crashedHost.PreviousRun && crashedHost.Crashed && crashedHost.ExceptionCount == 1, "host crash + previous run + exception parsed");

            string crashReport = SessionEndReport.Render(crashedHost, null, null, null, null, "Host", "Client", 500, Translations.English);
            string crashHeadline = SessionEndReport.Headline(crashedHost, null, "Host", "Client", Translations.English);
            Check.True(crashReport.Contains("The game of Host crashed"), "host crash rendered in report");
            Check.True(crashReport.Contains("In the minute before, the game of Host logged errors: 1"), "host exceptions rendered in report");
            Check.True(crashHeadline.Contains("crashed"), "host crash rendered in headline");
        }

        public static void TestTraceKeepEdgesOrphanOrderSwappedOrderAndModifierSubject()
        {
            // 1. KeepEdges preserves earliest stacked suspect + TotalClientSuspects when > 40 suspects occur.
            var hostEvents = new List<TraceEvent>
            {
                new TraceEvent { Tick = 100, Kind = TraceKind.Command, Flags = TraceFlags.InTick, Text = "Start" },
                new TraceEvent { Tick = 200, Kind = TraceKind.Roll, Flags = TraceFlags.InTick, Text = "RuleRollAttack UnitEntity[Hero]#11111111 {Chance=80,Result=1}" },
                new TraceEvent { Tick = 201, Kind = TraceKind.Command, Flags = TraceFlags.InTick, Text = "End" },
            };
            var clientEvents = new List<TraceEvent>
            {
                new TraceEvent { Tick = 100, Kind = TraceKind.Command, Flags = TraceFlags.InTick, Text = "Start" },
            };
            // Earliest suspect at tick 101 HAS a call stack (Site = 1); 55 subsequent suspects have Site = 0.
            clientEvents.Add(new TraceEvent
            {
                Tick = 101,
                Kind = TraceKind.ModAdd,
                Flags = TraceFlags.None,
                Site = 1,
                Text = "UnitEntity[Hero]#11111111 HitChance -30 None <- ForeignMod",
            });
            for (int i = 0; i < 55; i++)
            {
                clientEvents.Add(new TraceEvent
                {
                    Tick = 102 + i,
                    Kind = TraceKind.ModAdd,
                    Flags = TraceFlags.None,
                    Site = 0,
                    Text = "UnitEntity[Other]#22222222 Speed 1 None <- Noise" + i,
                });
            }

            clientEvents.Add(new TraceEvent { Tick = 200, Kind = TraceKind.Roll, Flags = TraceFlags.InTick, Text = "RuleRollAttack UnitEntity[Hero]#11111111 {Chance=50,Result=0}" });
            clientEvents.Add(new TraceEvent { Tick = 201, Kind = TraceKind.Command, Flags = TraceFlags.InTick, Text = "End" });

            var hostJ = new TraceJournal { Machine = "host", Version = "0.6.21", From = 100, Until = 201, Events = hostEvents };
            var clientJ = new TraceJournal { Machine = "client", Version = "0.6.21", From = 100, Until = 201, Events = clientEvents };
            clientJ.Sites[1] = "SomeForeignMod.CheatPatch.Apply";

            TraceVerdict verdict = TraceCompare.Run(hostJ, clientJ);
            Check.Equal(56, verdict.TotalClientSuspects, "total suspect count preserved");
            Check.Equal(25, verdict.ClientSuspects.Count, "suspect list capped at MaxSuspects");
            Check.Equal(101, verdict.ClientSuspects[0].Tick, "earliest stacked suspect kept by KeepEdges");

            string rendered = TraceReport.Render(verdict, hostJ, clientJ, "Host", "Client", 205, Translations.English);
            Check.True(rendered.Contains("Client 56 time(s)"), "full suspect count shown in summary");
            Check.True(rendered.Contains("LIKELY CAUSE") && rendered.Contains("SomeForeignMod.CheatPatch.Apply"), "likely cause from earliest stacked suspect preserved");

            // 2. Downstream orphan Uuid after an earlier Roll divergence does NOT steal root-cause blame.
            var hostRollFirst = new List<TraceEvent>
            {
                new TraceEvent { Tick = 10, Kind = TraceKind.Command, Flags = TraceFlags.InTick, Text = "Start" },
                new TraceEvent { Tick = 11, Kind = TraceKind.Roll, Flags = TraceFlags.InTick, Text = "RuleRollAttack UnitEntity[Hero]#11111111 {Hit=True}" },
                new TraceEvent { Tick = 11, Kind = TraceKind.Uuid, Flags = TraceFlags.InTick, Text = "GlobalUuid deadbeef0001" },
                new TraceEvent { Tick = 12, Kind = TraceKind.Command, Flags = TraceFlags.InTick, Text = "End" },
            };
            var clientRollFirst = new List<TraceEvent>
            {
                new TraceEvent { Tick = 10, Kind = TraceKind.Command, Flags = TraceFlags.InTick, Text = "Start" },
                new TraceEvent { Tick = 11, Kind = TraceKind.Roll, Flags = TraceFlags.InTick, Text = "RuleRollAttack UnitEntity[Hero]#11111111 {Hit=False}" },
                new TraceEvent { Tick = 12, Kind = TraceKind.Command, Flags = TraceFlags.InTick, Text = "End" },
            };
            var h2 = new TraceJournal { Machine = "h", Version = "0.6.21", From = 10, Until = 12, Events = hostRollFirst };
            var c2 = new TraceJournal { Machine = "c", Version = "0.6.21", From = 10, Until = 12, Events = clientRollFirst };
            string r2 = TraceReport.Render(TraceCompare.Run(h2, c2), h2, c2, "Host", "Client", 15, Translations.English);
            Check.True(r2.Contains("The same step gave different numbers: [roll] RuleRollAttack"), "roll divergence blamed instead of downstream orphan Uuid");

            // 3. Swapped event order & distinct ModAdd sources.
            var hostOrder = new List<TraceEvent>
            {
                new TraceEvent { Tick = 20, Kind = TraceKind.Command, Flags = TraceFlags.InTick, Text = "Start" },
                new TraceEvent { Tick = 21, Kind = TraceKind.Command, Flags = TraceFlags.InTick, Text = "CmdA" },
                new TraceEvent { Tick = 21, Kind = TraceKind.Command, Flags = TraceFlags.InTick, Text = "CmdB" },
                new TraceEvent { Tick = 22, Kind = TraceKind.Command, Flags = TraceFlags.InTick, Text = "End" },
            };
            var clientOrder = new List<TraceEvent>
            {
                new TraceEvent { Tick = 20, Kind = TraceKind.Command, Flags = TraceFlags.InTick, Text = "Start" },
                new TraceEvent { Tick = 21, Kind = TraceKind.Command, Flags = TraceFlags.InTick, Text = "CmdB" },
                new TraceEvent { Tick = 21, Kind = TraceKind.Command, Flags = TraceFlags.InTick, Text = "CmdA" },
                new TraceEvent { Tick = 22, Kind = TraceKind.Command, Flags = TraceFlags.InTick, Text = "End" },
            };
            var h3 = new TraceJournal { Machine = "h", Version = "0.6.21", From = 20, Until = 22, Events = hostOrder };
            var c3 = new TraceJournal { Machine = "c", Version = "0.6.21", From = 20, Until = 22, Events = clientOrder };
            string r3 = TraceReport.Render(TraceCompare.Run(h3, c3), h3, c3, "Host", "Client", 25, Translations.English);
            Check.True(r3.Contains("different order"), "swapped event order explicitly identified");

            var hostMod = new List<TraceEvent>
            {
                new TraceEvent { Tick = 30, Kind = TraceKind.Command, Flags = TraceFlags.InTick, Text = "Start" },
                new TraceEvent { Tick = 31, Kind = TraceKind.ModAdd, Flags = TraceFlags.InTick, Text = "UnitEntity[Hero]#11111111 Strength 10 Buff <- BuffA" },
                new TraceEvent { Tick = 32, Kind = TraceKind.Command, Flags = TraceFlags.InTick, Text = "End" },
            };
            var clientMod = new List<TraceEvent>
            {
                new TraceEvent { Tick = 30, Kind = TraceKind.Command, Flags = TraceFlags.InTick, Text = "Start" },
                new TraceEvent { Tick = 31, Kind = TraceKind.ModAdd, Flags = TraceFlags.InTick, Text = "UnitEntity[Hero]#11111111 Strength 5 Armor <- ItemB" },
                new TraceEvent { Tick = 32, Kind = TraceKind.Command, Flags = TraceFlags.InTick, Text = "End" },
            };
            var h4 = new TraceJournal { Machine = "h", Version = "0.6.21", From = 30, Until = 32, Events = hostMod };
            var c4 = new TraceJournal { Machine = "c", Version = "0.6.21", From = 30, Until = 32, Events = clientMod };
            string r4 = TraceReport.Render(TraceCompare.Run(h4, c4), h4, c4, "Host", "Client", 35, Translations.English);
            Check.True(r4.Contains("ran differently") && r4.Contains("<- BuffA") && r4.Contains("<- ItemB"), "distinct ModAdd sources are not conflated");
        }

        public static void TestInstallerWritesDllLastAndHandlesSelfClosingSettingsXml()
        {
            string dir = Path.Combine(Path.GetTempPath(), "syncguard-reg-" + Guid.NewGuid().ToString("N"));
            try
            {
                // Self-closing <Settings /> XML is expanded into a valid element with AcceptUpdates.
                Directory.CreateDirectory(dir);
                File.WriteAllText(Path.Combine(dir, "Settings.xml"), "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n<Settings xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\" />");
                InstallerCore.SetAcceptUpdates(dir, true);
                string xml = File.ReadAllText(Path.Combine(dir, "Settings.xml"));
                Check.True(xml.Contains("<AcceptUpdates>true</AcceptUpdates>") && xml.Contains("</Settings>") && !xml.Contains("/>"),
                    "self-closing Settings.xml converted cleanly");

                // Even when SyncGuard.dll is first in the input list, InstallerCore writes/swaps it after Info.json and SyncGuard.update.
                var files = new List<KeyValuePair<string, byte[]>>
                {
                    new KeyValuePair<string, byte[]>("SyncGuard.dll", new byte[] { 10, 20, 30 }),
                    new KeyValuePair<string, byte[]>("SyncGuard.pdb", new byte[] { 40, 50 }),
                    new KeyValuePair<string, byte[]>("Info.json", Encoding.UTF8.GetBytes("{\"Version\":\"0.6.21\"}")),
                    new KeyValuePair<string, byte[]>("SyncGuard.update", new byte[] { 60, 70 }),
                };
                InstallerCore.Install(dir, files);
                DateTime infoTime = File.GetLastWriteTimeUtc(Path.Combine(dir, "Info.json"));
                DateTime dllTime = File.GetLastWriteTimeUtc(Path.Combine(dir, "SyncGuard.dll"));
                Check.True(dllTime >= infoTime, "SyncGuard.dll written no earlier than Info.json");
                Check.Equal("0.6.21", InstallerCore.InstalledVersion(dir), "InstalledVersion reads Info.json");
            }
            finally
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, true);
                }
            }
        }

        public static void TestPreviousRunExcerptIgnoresEarlierSessionEnd()
        {
            var sb = new StringBuilder();
            sb.Append("[22.11.2026 06:22:14:900 - Net][Message]: [NetGame.StopPlaying] reason=LoadMainMenuCoroutine\n");
            sb.Append("[22.11.2026 06:22:15:100 - Default][Message]: [SyncGuard] Left the room.\n");
            for (int i = 0; i < 40; i++)
            {
                sb.Append("[22.11.2026 06:25:00:000 - Default][Message]: filler line ").Append(i).Append(" abcdefghijklmnopqrstuvwxyz0123456789\n");
            }

            sb.Append("[22.11.2026 06:33:42:000 - Default][Warning]: [SyncGuard] [Stall] the game did not run for 12.2 s\n");
            sb.Append("[22.11.2026 06:33:43:500 - Net][Message]: SECOND_SESSION_FREEZE_TAIL\n");
            string log = sb.ToString();

            string normalExcerpt = SessionEndReport.Excerpt(log, 300, 150, previousRun: false);
            Check.True(normalExcerpt.Contains("06:22:15:100") && !normalExcerpt.Contains("SECOND_SESSION_FREEZE_TAIL"),
                "live excerpt slices around the last clean room exit");

            string crashExcerpt = SessionEndReport.Excerpt(log, 300, 150, previousRun: true);
            Check.True(crashExcerpt.Contains("SECOND_SESSION_FREEZE_TAIL") && crashExcerpt.Contains("12.2 s"),
                "previous-run excerpt keeps the crashed second session tail instead of truncating at the earlier session exit");
        }
    }
}
