using System;
using System.Collections.Generic;

namespace SyncGuard.Logic.Tests
{
    /// <summary>The flight recorder: storage, the text form, and finding where two machines parted.</summary>
    public static class TraceTests
    {
        private const TraceFlags Sim = TraceFlags.InTick;

        public static void TestRingKeepsTheNewest()
        {
            var ring = new TraceRing(3);
            for (int i = 1; i <= 5; i++)
            {
                ring.Add(new TraceEvent { Tick = i, Kind = TraceKind.Rng, Text = "s " + i });
            }

            List<TraceEvent> kept = ring.ToList();
            Check.Equal(3, kept.Count, "count");
            Check.Equal(3, kept[0].Tick, "oldest kept");
            Check.Equal(5, kept[2].Tick, "newest");
            ring.Clear();
            Check.Equal(0, ring.ToList().Count, "after clear");
        }

        public static void TestJournalSurvivesItsTextForm()
        {
            var journal = new TraceJournal { Machine = "host", Version = "0.6.0", Note = "cost 3 ms" };
            journal.Sites[7] = "Kingmaker.A.B <- Kingmaker.C.D";
            journal.Sites[9] = "never used";
            journal.Events.Add(new TraceEvent { Tick = 10, Kind = TraceKind.FactAdd, Flags = Sim, Site = 7, Text = "Buff X on\tUnit\nA" });
            journal.Events.Add(new TraceEvent { Tick = 11, Kind = TraceKind.ModAdd, Flags = TraceFlags.Isolated | TraceFlags.InTick, Text = "m" });
            journal.Events.Add(new TraceEvent { Tick = 11, Kind = TraceKind.EntityAdd, Flags = TraceFlags.Loading, Text = "e" });

            string text = TraceCodec.ToText(journal);
            TraceJournal? back = TraceCodec.Parse(text);

            Check.True(back != null, "must parse");
            Check.Equal("host", back!.Machine, "machine");
            Check.Equal("0.6.0", back.Version, "version");
            Check.Equal("cost 3 ms", back.Note, "note");
            Check.Equal(3, back.Events.Count, "events");
            Check.Equal("Buff X on Unit A", back.Events[0].Text, "separators inside a text are replaced");
            Check.Equal(TraceKind.FactAdd, back.Events[0].Kind, "kind");
            Check.Equal("Kingmaker.A.B <- Kingmaker.C.D", back.Stack(back.Events[0].Site), "stack");
            Check.True(!back.Sites.ContainsKey(9), "stacks nobody refers to are not written");
            Check.True(back.Events[1].Isolated && back.Events[1].InTick, "flags of the second event");
            Check.True(back.Events[2].Loading && !back.Events[2].InTick, "flags of the third event");
            Check.Equal<TraceJournal?>(null, TraceCodec.Parse("something else"), "foreign text");
            Check.Equal<TraceJournal?>(null, TraceCodec.Parse("#SyncGuardTrace 99\n"), "newer format");
        }

        public static void TestCompressionRoundTripsAndIsBounded()
        {
            var text = new System.Text.StringBuilder();
            for (int i = 0; i < 5000; i++)
            {
                text.Append(i).Append("\tT\trng\tRuleSystem 0000abcd\t3\n");
            }

            byte[] packed = TraceCodec.Compress(text.ToString());
            Check.True(packed.Length < text.Length / 4, "repetitive text must shrink");
            Check.Equal(text.ToString(), TraceCodec.Decompress(packed, 10 * 1024 * 1024), "round trip");
            Check.Equal<string?>(null, TraceCodec.Decompress(packed, 1000), "over the limit");
            Check.Equal<string?>(null, TraceCodec.Decompress(new byte[] { 1, 2, 3 }, 1000), "not a compressed stream");
        }

        public static void TestIdenticalRunsHaveNoDifference()
        {
            TraceJournal host = Journal("host", Run());
            TraceJournal client = Journal("client", Run());

            TraceVerdict verdict = TraceCompare.Run(host, client);

            Check.True(verdict.Comparable, "comparable");
            Check.Equal(-1, verdict.FirstTick, "no first difference");
            Check.Equal(0, verdict.DifferingTicks, "no differing ticks");
        }

        public static void TestFindsTheEventOnlyOneMachineHas()
        {
            List<TraceEvent> clientRun = Run();
            // The client's interface copy applies a buff to the real unit a second time on tick 104.
            int at = clientRun.FindIndex(e => e.Tick == 104 && e.Kind == TraceKind.Roll);
            clientRun.Insert(at, new TraceEvent { Tick = 104, Kind = TraceKind.FactAdd, Flags = Sim, Site = 1, Text = "Buff Bonus on Unit[Abelard]#8ceb8cac #3a583ca4" });
            clientRun.Insert(at, new TraceEvent { Tick = 104, Kind = TraceKind.Uuid, Flags = Sim, Site = 1, Text = "GlobalUuid 3a583ca4ff53" });
            TraceJournal host = Journal("host", Run());
            TraceJournal client = Journal("client", clientRun);
            client.Sites[1] = "Kingmaker.UnitLogic.Buffs.BuffCollection.Add <- ToyBox.Something.Do <- UnityModManagerNet.UnityModManager+UI.OnGUI";

            TraceVerdict verdict = TraceCompare.Run(host, client);

            Check.Equal(104, verdict.FirstTick, "first differing tick");
            Check.Equal(0, verdict.Differences[0].OnlyHost.Count, "nothing extra on the host");
            Check.Equal(2, verdict.Differences[0].OnlyClient.Count, "two extra events on the client");
            Check.Equal(TraceKind.Uuid, verdict.Differences[0].OnlyClient[0].Kind, "in the order they happened");
            Check.True(verdict.Before.Count > 0 && verdict.Before[verdict.Before.Count - 1].Tick < 104, "context comes from before the difference");

            string report = TraceReport.Render(verdict, host, client, "Host", "Friend", 110, Translations.English);
            Check.True(report.Contains("FIRST DIFFERENCE IN THE SIMULATION: tick 104"), "the tick is named");
            Check.True(report.Contains("Something happened on Friend that did not happen on Host"), "the side is named");
            Check.True(report.Contains("ToyBox.Something.Do"), "the foreign frame is pointed out");
            Check.True(report.Contains("6 ticks (0.3 s)"), "how long before detection");
            string russian = TraceReport.Render(verdict, host, client, "Хост", "Друг", 110, Translations.For("ruRU"));
            Check.True(russian.Contains("ПЕРВОЕ РАСХОЖДЕНИЕ В ХОДЕ СИМУЛЯЦИИ: тик 104"), "russian headline");
            Check.True(TraceReport.Headline(verdict, "Host", "Friend", 110, Translations.English).Contains("tick 104"), "log headline");
        }

        public static void TestSameStepWithDifferentNumbersPointsAtTheInputs()
        {
            List<TraceEvent> hostRun = Run();
            List<TraceEvent> clientRun = Run();
            int at = hostRun.FindIndex(e => e.Tick == 104 && e.Kind == TraceKind.Roll);
            hostRun[at] = new TraceEvent { Tick = 104, Kind = TraceKind.Roll, Flags = Sim, Text = "RuleRollParry Lacerax -> Argenta {Chance=35,Roll=30,Result=True}" };
            clientRun[at] = new TraceEvent { Tick = 104, Kind = TraceKind.Roll, Flags = Sim, Text = "RuleRollParry Lacerax -> Argenta {Chance=20,Roll=30,Result=False}" };

            TraceVerdict verdict = TraceCompare.Run(Journal("host", hostRun), Journal("client", clientRun));
            string report = TraceReport.Render(verdict, Journal("host", hostRun), Journal("client", clientRun), "Host", "Friend", 120, Translations.English);

            Check.Equal(104, verdict.FirstTick, "first differing tick");
            Check.True(report.Contains("The same step gave different numbers"), "recognised as the same step");
            Check.True(report.Contains("Chance: Host 35, Friend 20"), "the differing input is named");
            Check.True(!report.Contains("Roll: Host"), "equal fields are not listed");
        }

        public static void TestLoadIsComparedWithoutOrder()
        {
            const TraceFlags load = TraceFlags.InTick | TraceFlags.Loading;
            var hostRun = new List<TraceEvent>
            {
                new TraceEvent { Tick = 99, Kind = TraceKind.Command, Flags = Sim, Text = "start" },
                new TraceEvent { Tick = 100, Kind = TraceKind.EntityAdd, Flags = load, Text = "Unit[Commoner]#1" },
                new TraceEvent { Tick = 100, Kind = TraceKind.EntityAdd, Flags = load, Text = "Unit[Blacksmith]#2" },
                new TraceEvent { Tick = 100, Kind = TraceKind.EntityAdd, Flags = load, Text = "Unit[Noble]#3" },
                new TraceEvent { Tick = 102, Kind = TraceKind.Command, Flags = Sim, Text = "end" },
            };
            var clientRun = new List<TraceEvent>
            {
                new TraceEvent { Tick = 99, Kind = TraceKind.Command, Flags = Sim, Text = "start" },
                new TraceEvent { Tick = 100, Kind = TraceKind.EntityAdd, Flags = load, Text = "Unit[Noble]#3" },
                new TraceEvent { Tick = 100, Kind = TraceKind.EntityAdd, Flags = load, Text = "Unit[Commoner]#1" },
                new TraceEvent { Tick = 102, Kind = TraceKind.Command, Flags = Sim, Text = "end" },
            };

            TraceVerdict verdict = TraceCompare.Run(Journal("host", hostRun), Journal("client", clientRun));

            Check.Equal(100, verdict.FirstTick, "the load tick differs");
            Check.True(verdict.Differences[0].Loading, "recognised as a load");
            Check.Equal(1, verdict.Differences[0].OnlyHost.Count, "only the missing unit is reported, not the order");
            Check.Equal("Unit[Blacksmith]#2", verdict.Differences[0].OnlyHost[0].Text, "the missing unit");
            Check.Equal(0, verdict.Differences[0].OnlyClient.Count, "nothing extra on the client");
        }

        public static void TestEndsOfTheRecordingsAreLeftOut()
        {
            List<TraceEvent> hostRun = Run();
            List<TraceEvent> clientRun = Run();
            // The client's ring lost the start of tick 100, and the host stopped recording inside tick 108.
            clientRun.RemoveAt(0);
            hostRun.RemoveAt(hostRun.Count - 1);

            TraceVerdict verdict = TraceCompare.Run(Journal("host", hostRun), Journal("client", clientRun));

            Check.True(verdict.Comparable, "comparable");
            Check.Equal(101, verdict.FromTick, "the first common tick is skipped");
            Check.Equal(107, verdict.ToTick, "the last common tick is skipped");
            Check.Equal(-1, verdict.FirstTick, "the cut ends are not mistaken for a difference");
        }

        public static void TestWhatIsNotTheSharedRunIsNotCompared()
        {
            List<TraceEvent> clientRun = Run();
            int at = clientRun.FindIndex(e => e.Tick == 103);
            clientRun.Insert(at, new TraceEvent { Tick = 103, Kind = TraceKind.Calc, Flags = Sim, Text = "RuleCalculateDamage tooltip" });
            clientRun.Insert(at, new TraceEvent { Tick = 103, Kind = TraceKind.FactAdd, Flags = Sim | TraceFlags.Isolated, Text = "Buff on a copy" });
            clientRun.Insert(at, new TraceEvent { Tick = 103, Kind = TraceKind.ModAdd, Flags = TraceFlags.None, Site = 2, Text = "Unit[Argenta] WeaponSkill 5 <- ToyBox" });

            TraceJournal client = Journal("client", clientRun);
            TraceVerdict verdict = TraceCompare.Run(Journal("host", Run()), client);

            Check.Equal(-1, verdict.FirstTick, "calculations, isolated events and events outside the update are no difference");
            Check.Equal(0, verdict.HostSuspects.Count, "the host changed nothing from outside");
            Check.Equal(2, verdict.ClientSuspects.Count, "the client's two changes from outside the simulation are listed");
            string report = TraceReport.Render(verdict, Journal("host", Run()), client, "Host", "Friend", 108, Translations.English);
            Check.True(report.Contains("NO DIFFERENCE IN THE SIMULATION"), "says so");
            Check.True(report.Contains("Unit[Argenta] WeaponSkill 5 <- ToyBox"), "and shows what was changed from outside");
        }

        public static void TestRecognisesCodeThatIsNotTheGames()
        {
            Check.Equal<string?>("ToyBox.BaseUnitDataUtils.DoRespec",
                TraceReport.ForeignFrame("Kingmaker.UnitLogic.PartUnitProgression.Respec <- ToyBox.BaseUnitDataUtils.DoRespec <- UnityEngine.GUI.CallWindowDelegate"), "a mod's frame");
            Check.Equal<string?>(null, TraceReport.ForeignFrame("Kingmaker.A.B <- Owlcat.C.D <- System.Action.Invoke <- (wrapper dynamic-method) X"), "game and runtime only");
            Check.Equal<string?>(null, TraceReport.ForeignFrame(null), "no stack");
        }

        public static void TestJournalsWithoutCommonTicksAreNotCompared()
        {
            var early = new List<TraceEvent> { new TraceEvent { Tick = 1, Kind = TraceKind.Command, Flags = Sim, Text = "a" } };
            TraceVerdict verdict = TraceCompare.Run(Journal("host", early), Journal("client", Run()));
            Check.True(!verdict.Comparable, "not comparable");
            Check.True(TraceReport.Render(verdict, Journal("host", early), Journal("client", Run()), "Host", "Friend", 108, Translations.English)
                .Contains("could not be compared"), "the report says why");
        }

        public static void TestTheRecorderSaysWhichTicksAreWhole()
        {
            // Both rings start at a load on tick 100 and were copied during tick 110; the host recorded nothing after tick 104.
            List<TraceEvent> hostRun = Run().FindAll(e => e.Tick <= 104);
            List<TraceEvent> clientRun = Run();
            clientRun.Insert(0, new TraceEvent { Tick = 100, Kind = TraceKind.FactAdd, Flags = Sim, Text = "Buff Extra on Unit[A]#1" });
            clientRun.Add(new TraceEvent { Tick = 107, Kind = TraceKind.ModAdd, Flags = Sim, Text = "Unit[A]#1 WeaponSkill 5" });
            TraceJournal host = Journal("host", hostRun);
            TraceJournal client = Journal("client", clientRun);
            host.From = client.From = 100;
            host.Until = client.Until = 110;

            TraceVerdict verdict = TraceCompare.Run(host, client, maxDetailed: 10);

            Check.Equal(100, verdict.FromTick, "the first tick is whole and is compared");
            Check.Equal(109, verdict.ToTick, "a machine that recorded nothing lately still covers those ticks");
            Check.Equal(100, verdict.FirstTick, "a difference on the first tick is found");
            Check.True(verdict.Differences.Exists(d => d.Tick == 107), "and so is what only one machine did after the other fell silent");

            TraceJournal? back = TraceCodec.Parse(TraceCodec.ToText(host));
            Check.Equal(100, back!.From, "from survives the text form");
            Check.Equal(110, back.Until, "until survives the text form");
        }

        public static void TestAJournalThatStoppedEarlyIsComparedOnlyUpToWhereItStopped()
        {
            // Seen live: the client's recorder switched itself off in the middle of a session, its journal
            // still claimed to run to the end, and everything the host recorded afterwards was reported
            // as "only on the host". The journal now names the tick it stopped at.
            List<TraceEvent> hostRun = Run();
            hostRun.Add(new TraceEvent { Tick = 107, Kind = TraceKind.Rng, Flags = Sim, Text = "Animation3 70010f74" });
            hostRun.Add(new TraceEvent { Tick = 108, Kind = TraceKind.ModAdd, Flags = Sim, Text = "Unit[A]#1 WeaponSkill 5" });
            List<TraceEvent> clientRun = Run().FindAll(e => e.Tick <= 104);
            TraceJournal host = Journal("host", hostRun);
            TraceJournal client = Journal("client", clientRun);
            host.From = client.From = 100;
            host.Until = 110;
            client.Until = 105;

            TraceVerdict verdict = TraceCompare.Run(host, client, maxDetailed: 10);

            Check.Equal(104, verdict.ToTick, "nothing after the tick the client stopped at is compared");
            Check.True(!verdict.Differences.Exists(d => d.Tick > 104), "what the host did later is no difference");
        }

        public static void TestACommandMarkedAsLoadingOnTheMachineThatSavesIsTheSameCommand()
        {
            // Seen live: the host pressed quick save. Writing a save is a loading process on that
            // machine only, so the next command of the same tick carried the loading mark there and
            // not on the client. The comparison called it the first difference, 3235 seconds before
            // the real one, and never showed the real one.
            const TraceFlags load = TraceFlags.InTick | TraceFlags.Loading;
            var hostRun = new List<TraceEvent>
            {
                new TraceEvent { Tick = 99, Kind = TraceKind.Command, Flags = Sim, Text = "start" },
                new TraceEvent { Tick = 100, Kind = TraceKind.Command, Flags = Sim, Text = "SaveGameCommand" },
                new TraceEvent { Tick = 100, Kind = TraceKind.Command, Flags = load, Text = "RequestPauseGameCommand" },
                new TraceEvent { Tick = 101, Kind = TraceKind.Command, Flags = Sim, Text = "RequestPauseGameCommand" },
                new TraceEvent { Tick = 103, Kind = TraceKind.Command, Flags = Sim, Text = "end" },
            };
            var clientRun = new List<TraceEvent>(hostRun);
            clientRun[2] = new TraceEvent { Tick = 100, Kind = TraceKind.Command, Flags = Sim, Text = "RequestPauseGameCommand" };

            Check.Equal(-1, TraceCompare.Run(Journal("host", hostRun), Journal("client", clientRun)).FirstTick,
                "the same command, marked as loading on one machine only");

            // A command that one machine really did not have is still a difference, whatever its mark.
            clientRun.RemoveAt(2);
            TraceVerdict missing = TraceCompare.Run(Journal("host", hostRun), Journal("client", clientRun));
            Check.Equal(100, missing.FirstTick, "a command only the host has");
            Check.Equal(1, missing.Differences[0].OnlyHost.Count, "events only on the host");

            // And two different commands do not cancel each other.
            clientRun.Insert(2, new TraceEvent { Tick = 100, Kind = TraceKind.Command, Flags = Sim, Text = "FinishRespecGameCommand" });
            TraceVerdict other = TraceCompare.Run(Journal("host", hostRun), Journal("client", clientRun));
            Check.Equal(100, other.FirstTick, "different commands in the same place");
            Check.True(!other.Differences[0].Loading, "one of them happened in the simulation: the order of the tick is in question");
        }

        public static void TestALoadInsideATickIsMatchedWithoutOrderAndTheRestInOrder()
        {
            const TraceFlags load = TraceFlags.InTick | TraceFlags.Loading;
            var hostRun = new List<TraceEvent>
            {
                new TraceEvent { Tick = 99, Kind = TraceKind.Command, Flags = Sim, Text = "start" },
                new TraceEvent { Tick = 100, Kind = TraceKind.Command, Flags = Sim, Text = "AreaTransitionGameCommand" },
                new TraceEvent { Tick = 100, Kind = TraceKind.EntityAdd, Flags = load, Text = "Unit[Commoner]#1" },
                new TraceEvent { Tick = 100, Kind = TraceKind.EntityAdd, Flags = load, Text = "Unit[Noble]#3" },
                new TraceEvent { Tick = 101, Kind = TraceKind.Rng, Flags = Sim, Text = "RuleSystem 00000001" },
                new TraceEvent { Tick = 101, Kind = TraceKind.Rng, Flags = Sim, Text = "RuleSystem 00000002" },
                new TraceEvent { Tick = 103, Kind = TraceKind.Command, Flags = Sim, Text = "end" },
            };
            var clientRun = new List<TraceEvent>(hostRun);
            clientRun[2] = hostRun[3];
            clientRun[3] = hostRun[2];

            Check.Equal(-1, TraceCompare.Run(Journal("host", hostRun), Journal("client", clientRun)).FirstTick,
                "a load may finish its pieces in another order");

            clientRun[4] = hostRun[5];
            clientRun[5] = hostRun[4];
            TraceVerdict verdict = TraceCompare.Run(Journal("host", hostRun), Journal("client", clientRun));
            Check.Equal(101, verdict.FirstTick, "the simulation may not");
            Check.True(!verdict.Differences[0].Loading, "and that is not put down to loading");
        }

        public static void TestFrameStepsAreNotTheSharedRun()
        {
            const TraceFlags frame = TraceFlags.InTick | TraceFlags.Frame;
            List<TraceEvent> hostRun = Run();
            List<TraceEvent> clientRun = Run();
            // Both machines run the same interface code between simulation steps, each on a tick of its own.
            hostRun.Insert(hostRun.FindIndex(e => e.Tick == 103), new TraceEvent { Tick = 103, Kind = TraceKind.ModAdd, Flags = frame, Text = "Unit[A]#1 Speed 1 <- Tooltip" });
            clientRun.Insert(clientRun.FindIndex(e => e.Tick == 105), new TraceEvent { Tick = 105, Kind = TraceKind.ModAdd, Flags = frame, Text = "Unit[A]#1 Speed 1 <- Tooltip" });
            // Only the client's animation code draws from a unit's own stream.
            clientRun.Insert(clientRun.FindIndex(e => e.Tick == 106), new TraceEvent { Tick = 106, Kind = TraceKind.Rng, Flags = frame, Text = "own stream of Unit[A]#1 0000beef" });

            TraceJournal host = Journal("host", hostRun);
            TraceJournal client = Journal("client", clientRun);
            TraceVerdict verdict = TraceCompare.Run(host, client);

            Check.Equal(-1, verdict.FirstTick, "frame steps are not compared tick by tick");
            Check.Equal(0, verdict.HostSuspects.Count, "what both machines did alike is not held against either");
            Check.Equal(1, verdict.SuspectsOnBoth, "it is counted");
            Check.Equal(1, verdict.ClientSuspects.Count, "what only one machine did is listed");
            Check.Equal(TraceKind.Rng, verdict.ClientSuspects[0].Kind, "the draw");
            string report = TraceReport.Render(verdict, host, client, "Host", "Friend", 108, Translations.English);
            Check.True(report.Contains("in a frame step of the update"), "the report says where it happened");
            Check.True(report.Contains("Left out: 1"), "and how much it left out");
            Check.True(TraceCodec.Parse(TraceCodec.ToText(client))!.Events.Exists(e => e.Frame && e.Kind == TraceKind.Rng), "the flag survives the text form");
        }

        public static void TestAPatchedGameMethodIsNotForeignCode()
        {
            Check.Equal<string?>(null, TraceReport.ForeignFrame("DMD<Kingmaker.Utility.StatefulRandom.Rand::Get> <- Kingmaker.A.B"), "a patched method");
            Check.Equal<string?>("ToyBox.Patches.Postfix",
                TraceReport.ForeignFrame("Kingmaker.A.B <- ToyBox.Patches.Postfix <- DMD<Kingmaker.C::D>"), "the patch itself");
        }

        public static void TestAFullRingIsComparedThroughItsTextForm()
        {
            // Two full rings of 60000 events: a load of 9000 pieces in another order, then 1700 ticks of play.
            const TraceFlags load = TraceFlags.InTick | TraceFlags.Loading;
            var hostRun = new List<TraceEvent>();
            var clientRun = new List<TraceEvent>();
            for (int i = 0; i < 9000; i++)
            {
                hostRun.Add(new TraceEvent { Tick = 5000, Kind = TraceKind.EntityAdd, Flags = load, Text = "Unit[Npc" + i + "]#" + i.ToString("x8") + " in Scene" });
                clientRun.Add(new TraceEvent { Tick = 5000, Kind = TraceKind.EntityAdd, Flags = load, Text = "Unit[Npc" + (8999 - i) + "]#" + (8999 - i).ToString("x8") + " in Scene" });
            }

            for (int tick = 5001; tick <= 6700; tick++)
            {
                for (int n = 0; n < 30; n++)
                {
                    var item = new TraceEvent
                    {
                        Tick = tick,
                        Kind = n % 3 == 0 ? TraceKind.Rng : n % 3 == 1 ? TraceKind.ModAdd : TraceKind.Roll,
                        Flags = Sim,
                        Site = 1 + n % 5,
                        Text = "RuleSystem " + (tick * 31 + n).ToString("x8"),
                    };
                    hostRun.Add(item);
                    clientRun.Add(item);
                }
            }

            // The one thing that differs: a modifier the client never got, twenty seconds before the end.
            int at = clientRun.FindIndex(e => e.Tick == 6300 && e.Kind == TraceKind.ModAdd);
            clientRun.RemoveAt(at);

            TraceJournal host = Journal("host", hostRun);
            TraceJournal client = Journal("client", clientRun);
            host.From = client.From = 5000;
            host.Until = client.Until = 6701;
            for (int site = 1; site <= 5; site++)
            {
                host.Sites[site] = client.Sites[site] = "Kingmaker.A.B" + site + " <- Kingmaker.C.D";
            }

            TraceJournal hostBack = TraceCodec.Parse(TraceCodec.Decompress(TraceCodec.Compress(TraceCodec.ToText(host)), 64 * 1024 * 1024))!;
            TraceJournal clientBack = TraceCodec.Parse(TraceCodec.Decompress(TraceCodec.Compress(TraceCodec.ToText(client)), 64 * 1024 * 1024))!;
            TraceVerdict verdict = TraceCompare.Run(hostBack, clientBack);

            Check.Equal(60000, hostBack.Events.Count, "events");
            Check.Equal(5000, verdict.FromTick, "from");
            Check.Equal(6700, verdict.ToTick, "to");
            Check.Equal(6300, verdict.FirstTick, "the reordered load is no difference; the missing modifier is");
            Check.Equal(1, verdict.DifferingTicks, "and nothing else");
            Check.Equal(1, verdict.Differences[0].OnlyHost.Count, "one event");
            string report = TraceReport.Render(verdict, hostBack, clientBack, "Host", "Friend", 6700, Translations.For("ruRU"));
            Check.True(report.Contains("тик 6300, за 400 тиков (20 с)"), "the report names the tick and the lead");
            Check.True(report.Contains("Kingmaker.A.B"), "and the code");
        }

        public static void TestDifferentModVersionsAreCalledOut()
        {
            TraceJournal host = Journal("host", Run());
            TraceJournal client = Journal("client", Run());
            client.Version = "0.6.1";
            TraceVerdict verdict = TraceCompare.Run(host, client);
            Check.True(TraceReport.Render(verdict, host, client, "Host", "Friend", 108, Translations.English).Contains("different versions of the mod (test and 0.6.1)"), "warned");
            Check.True(!TraceReport.Render(verdict, host, Journal("client", Run()), "Host", "Friend", 108, Translations.English).Contains("WARNING"), "not warned when equal");
        }

        public static void TestTheReportFollowsADifferentRollBackToWhatChangedTheUnit()
        {
            // The parry of 03:55: same random numbers, different chance. Here the client's tooltip code had
            // put a modifier on the real unit a few seconds earlier, outside the simulation.
            List<TraceEvent> hostRun = Run();
            List<TraceEvent> clientRun = Run();
            const string attack = "UnitEntity[Lacerax]#3a583ca4 -> UnitEntity[Argenta]#8ceb8cac";
            int at = hostRun.FindIndex(e => e.Tick == 106 && e.Kind == TraceKind.Roll);
            hostRun[at] = new TraceEvent { Tick = 106, Kind = TraceKind.Roll, Flags = Sim, Text = "RuleRollParry " + attack + " {Chance=35,Result=True,Roll=30}" };
            clientRun[at] = new TraceEvent { Tick = 106, Kind = TraceKind.Roll, Flags = Sim, Text = "RuleRollParry " + attack + " {Chance=20,Result=False,Roll=30}" };
            hostRun.Insert(at, new TraceEvent { Tick = 106, Kind = TraceKind.Calc, Flags = Sim, Text = "RuleCalculateParryChance " + attack + " {Result=35}" });
            clientRun.Insert(at, new TraceEvent { Tick = 106, Kind = TraceKind.Calc, Flags = Sim, Text = "RuleCalculateParryChance " + attack + " {Result=20}" });
            // After the different outcome the client goes on to deal damage; the host does not.
            clientRun.Insert(at + 2, new TraceEvent { Tick = 106, Kind = TraceKind.Roll, Flags = Sim, Text = "RuleDealDamage UnitEntity[Argenta]#8ceb8cac -> UnitEntity[Lacerax]#3a583ca4 {Result=14}" });
            clientRun.Insert(clientRun.FindIndex(e => e.Tick == 103), new TraceEvent
            {
                Tick = 103,
                Kind = TraceKind.ModAdd,
                Flags = TraceFlags.None,
                Site = 4,
                Text = "UnitEntity[Lacerax]#3a583ca4 WeaponSkill -15 None <- PreviewBuff",
            });
            // A change to some other unit is not blamed.
            clientRun.Insert(clientRun.FindIndex(e => e.Tick == 105), new TraceEvent
            {
                Tick = 105,
                Kind = TraceKind.ModAdd,
                Flags = TraceFlags.None,
                Text = "UnitEntity[Bystander]#77777777 Speed 1 None <- Tooltip",
            });
            TraceJournal host = Journal("host", hostRun);
            TraceJournal client = Journal("client", clientRun);
            client.Sites[4] = "DMD<Kingmaker.EntitySystem.Stats.ModifiableValue::AddModifier> <- Kingmaker.UI.Common.CalculatorUnitPair.UpdateCalculator <- UnityEngine.EventSystems.EventSystem.Update";

            TraceVerdict verdict = TraceCompare.Run(host, client);
            string report = TraceReport.Render(verdict, host, client, "Host", "Friend", 108, Translations.English);
            string headline = TraceReport.Headline(verdict, "Host", "Friend", 108, Translations.English);

            Check.Equal(106, verdict.FirstTick, "first differing tick");
            Check.True(report.Contains("The same step gave different numbers: [roll] RuleRollParry"), "the step is named although more followed on one machine");
            Check.True(report.Contains("Chance: Host 35, Friend 20"), "the differing input");
            Check.True(report.Contains("A calculation before it had already come out differently: [calc] RuleCalculateParryChance"), "the calculation behind it");
            Check.True(report.Contains("LIKELY CAUSE: a change from outside the simulation that touched the same unit (Friend, tick 103)"), "the change to the same unit is singled out");
            Check.True(report.Contains("code: Kingmaker.UI.Common.CalculatorUnitPair.UpdateCalculator"), "with the code that made it");
            Check.True(report.Contains("~ [calc] RuleCalculateParryChance"), "the differing calculation is marked in the tick listing");
            Check.True(headline.Contains("LIKELY CAUSE") && headline.Contains("WeaponSkill -15"), "the log line carries the likely cause");
            Check.True(!headline.Contains("Bystander"), "and not the unrelated change");
        }

        public static void TestIdsTakenForNothingSharedAreNamedAsTheCause()
        {
            // The desync of 17.11.2026 05:26: at the start of a fight the client drew two ids that no recorded
            // fact or entity carries; every buff after that got the id the host gave to the next one.
            var hostRun = new List<TraceEvent>();
            var clientRun = new List<TraceEvent>();
            string[] ids = { "55073f9261d0", "0fbe8fa88526", "938008f10fa2", "f93194501cef", "680f659484a4" };
            string[] buffs = { "MilitantsHelmet_CountBuff on UnitEntity[Argenta]#95a4d24a", "PreparationTurnFX on UnitEntity[Player]#20f43e34", "PreparationTurnFX on UnitEntity[Abelard]#8ceb8cac" };
            void Add(List<TraceEvent> run, TraceKind kind, string text, int site = 0) =>
                run.Add(new TraceEvent { Tick = 500, Kind = kind, Flags = Sim, Site = site, Text = text });
            foreach (List<TraceEvent> run in new[] { hostRun, clientRun })
            {
                run.Add(new TraceEvent { Tick = 499, Kind = TraceKind.Command, Flags = Sim, Text = "before" });
                Add(run, TraceKind.Uuid, "GlobalUuid aaaaaaaa0001");
                Add(run, TraceKind.FactAdd, "Buff Shared on UnitEntity[Glaito]#7933b241 #aaaaaaaa");
                Add(run, TraceKind.ModAdd, "UnitEntity[Glaito]#7933b241 Resolve 1 None <- BaseResolve_Feature");
            }

            Add(clientRun, TraceKind.Uuid, "GlobalUuid " + ids[0], site: 7);
            Add(clientRun, TraceKind.Uuid, "GlobalUuid " + ids[1], site: 7);
            for (int i = 0; i < buffs.Length; i++)
            {
                Add(hostRun, TraceKind.Uuid, "GlobalUuid " + ids[i]);
                Add(hostRun, TraceKind.FactAdd, "Buff " + buffs[i] + " #" + ids[i].Substring(0, 8));
                Add(hostRun, TraceKind.ModAdd, "UnitEntity[X]#1 Resolve 1 None <- BaseResolve_Feature");
                Add(clientRun, TraceKind.Uuid, "GlobalUuid " + ids[i + 2]);
                Add(clientRun, TraceKind.FactAdd, "Buff " + buffs[i] + " #" + ids[i + 2].Substring(0, 8));
                Add(clientRun, TraceKind.ModAdd, "UnitEntity[X]#1 Resolve 1 None <- BaseResolve_Feature");
            }

            foreach (List<TraceEvent> run in new[] { hostRun, clientRun })
            {
                run.Add(new TraceEvent { Tick = 501, Kind = TraceKind.Command, Flags = Sim, Text = "after" });
                run.Add(new TraceEvent { Tick = 502, Kind = TraceKind.Command, Flags = Sim, Text = "end" });
            }

            TraceJournal host = Journal("host", hostRun);
            TraceJournal client = Journal("client", clientRun);
            client.Sites[7] = "DMD<Kingmaker.Utility.GuidUtility.Uuid::CreateGuid> <- Kingmaker.Utility.GuidUtility.Uuid.CreateString <- Kingmaker.UnitLogic.Abilities.AbilityData..ctor <- Kingmaker.UI.ActionBar.Slot.Refresh";
            client.Errors.Add("NullReferenceException: Object reference not set @ at SyncGuard.Diagnostics.RecorderHooks.Label");

            TraceVerdict verdict = TraceCompare.Run(host, client);
            string report = TraceReport.Render(verdict, host, client, "Host", "Friend", 506, Translations.English);

            Check.Equal(500, verdict.FirstTick, "tick");
            Check.True(report.Contains("Friend took 2 more id(s) from the synchronized id stream than Host, and nothing that was recorded there carries them: 55073f9261d0, 0fbe8fa88526."), "the two ids are named");
            Check.True(report.Contains("that shift, not separate differences"), "what follows is put down to the shift");
            Check.True(report.Contains("The code that took them: Kingmaker.Utility.GuidUtility.Uuid.CreateString <- Kingmaker.UnitLogic.Abilities.AbilityData..ctor <- Kingmaker.UI.ActionBar.Slot.Refresh"), "with the code that drew them");
            Check.True(report.Contains("The recorder of Friend could not write down some events:") && report.Contains("RecorderHooks.Label"), "holes in a journal are reported");
            Check.True(TraceReport.Headline(verdict, "Host", "Friend", 506, Translations.English).Contains("took 2 more id(s)"), "log headline");
            Check.True(TraceCodec.Parse(TraceCodec.ToText(client))!.Errors.Count == 1, "errors survive the text form");
        }

        public static void TestWhatHappensToACopyIsNotComparedButHeldAgainstTheMachine()
        {
            const TraceFlags copy = TraceFlags.InTick | TraceFlags.Copy;
            List<TraceEvent> clientRun = Run();
            clientRun.Insert(clientRun.FindIndex(e => e.Tick == 104), new TraceEvent { Tick = 104, Kind = TraceKind.FactAdd, Flags = copy, Site = 3, Text = "Buff PreparationTurnFX on UnitEntity[Solomorne]#511e7235 #c0ffee00" });
            TraceJournal client = Journal("client", clientRun);
            client.Sites[3] = "Kingmaker.UnitLogic.Buffs.BuffCollection.Add <- Kingmaker.Controllers.TurnBased.TurnController.BeginPreparationTurn";
            TraceJournal host = Journal("host", Run());

            TraceVerdict verdict = TraceCompare.Run(host, client);
            Check.Equal(-1, verdict.FirstTick, "copies differ from machine to machine and are not compared");
            Check.Equal(1, verdict.ClientSuspects.Count, "but a copy that reacts inside the simulation is listed");
            string report = TraceReport.Render(verdict, host, client, "Host", "Friend", 108, Translations.English);
            Check.True(report.Contains("in the simulation, on a copy of a character that the interface keeps for itself"), "and called what it is");
            Check.True(TraceCodec.Parse(TraceCodec.ToText(client))!.Events.Exists(e => e.Copy), "the flag survives the text form");
        }

        // Ticks 100..108 of a fight: a command, rolls with their random draws, a buff, an id.
        private static List<TraceEvent> Run()
        {
            var events = new List<TraceEvent>();
            for (int tick = 100; tick <= 108; tick++)
            {
                events.Add(new TraceEvent { Tick = tick, Kind = TraceKind.Rng, Flags = Sim, Text = "RuleSystem " + (tick * 7919).ToString("x8") });
                if (tick % 2 == 0)
                {
                    events.Add(new TraceEvent { Tick = tick, Kind = TraceKind.Roll, Flags = Sim, Text = "RuleRollChance Unit[A]#1 {Chance=50,Roll=" + tick + "}" });
                }

                if (tick == 102)
                {
                    events.Add(new TraceEvent { Tick = tick, Kind = TraceKind.Command, Flags = Sim, Text = "UseAbilityGameCommand" });
                    events.Add(new TraceEvent { Tick = tick, Kind = TraceKind.Uuid, Flags = Sim, Text = "GlobalUuid aaaabbbbcccc" });
                    events.Add(new TraceEvent { Tick = tick, Kind = TraceKind.FactAdd, Flags = Sim, Text = "Buff Marker on Unit[A]#1" });
                }
            }

            return events;
        }

        private static TraceJournal Journal(string machine, List<TraceEvent> events)
        {
            return new TraceJournal { Machine = machine, Version = "test", Events = events };
        }
    }
}
