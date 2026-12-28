using System;
using System.Collections.Generic;

namespace SyncGuard.Logic.Tests
{
    /// <summary>What the logs of two machines say when a co-op session breaks off.</summary>
    public static class SessionEndTests
    {
        private const string ClientLog =
            "#SyncGuard session-end session=7284780 ended=7290001 previous-run=0 version=0.6.1\n"
            + "[17.11.2026 14:40:10:000 - Net][Message]: [NetGame.StopPlaying] shouldLeave=True, reason=SomethingMuchEarlier\n"
            + "[17.11.2026 14:46:20:100 - AI][Message]: [ START TURN ]: UnitEntity[ArgentaCompanion][PC_Human_Argenta(Clone)]#95a4d24a\n"
            + "[17.11.2026 14:46:24:000 - Default][Exception]: \n"
            + "System.NullReferenceException: Object reference not set to an instance of an object\n"
            + "   at Kingmaker.UI.Something.Update() (in :0)\n"
            + " --- End of Exception Stack Trace ---\n"
            + "[17.11.2026 14:46:24:900 - Default][Exception]: \r\n"
            + "System.NullReferenceException: Object reference not set to an instance of an object\r\n"
            + "   at Kingmaker.UI.Something.Update() (in :0)\r\n"
            + "[17.11.2026 14:46:36:300 - SyncGuard][Warning]: [Stall] the game did not run for 11.4 s (one frame took that long), tick 7290001\n"
            + "[17.11.2026 14:46:36:310 - Net][Message]: PhotonManager.OnDisconnected() cause=ClientTimeout\n"
            + "[17.11.2026 14:46:36:311 - Net][Message]: [NetGame.StopPlaying] shouldLeave=True, reason=OnDisconnected\n"
            + "[17.11.2026 14:46:36:400 - SyncGuard][Message]: Left the room.\n"
            + "[17.11.2026 14:46:37:000 - Net][Message]: [NetGame][FSM] State changed: StopPlaying -> NetInitialized\n";

        private const string HostLog =
            "[17.11.2026 04:46:32:931 - AI][Message]: [ START TURN ]: UnitEntity[ArgentaCompanion][PC_Human_Argenta(Clone)]#95a4d24a\n"
            + "[17.11.2026 04:46:35:429 - Default][Message]: New high ground (218.02, 78.29, 68.17)\n"
            + "[17.11.2026 04:46:46:626 - Net][Message]: [OnPlayerLeftRoom] '76561198061815814' 2, 100\n"
            + "[17.11.2026 04:46:46:626 - Net][Message]: [NetGame.StopPlaying] shouldLeave=True, reason=StopPlayingIfLastPlayer\n"
            + "[17.11.2026 04:46:46:627 - Default][Exception]: \n"
            + "System.NullReferenceException: Object reference not set to an instance of an object\n"
            + "   at Kingmaker.Networking.Settings.PlayerRole.OnPlayerLeftRoom(Kingmaker.Networking.NetPlayer) (in :0)\n"
            + "[17.11.2026 04:46:46:707 - SyncGuard][Message]: Left the room.\n";

        public static void TestTheClientsLogNamesWhyItDropped()
        {
            LogFindings client = SessionEndReport.Read(ClientLog);

            Check.Equal<string?>("ClientTimeout", client.DisconnectCause, "cause");
            Check.Equal<string?>("OnDisconnected", client.StopReason, "the game's reason, from the end of the session and not from minutes before");
            Check.Equal<string?>("14:46:36", client.EndTime, "when");
            Check.True(Math.Abs(client.LongestStall - 11.4) < 0.001, "the stall the mod noted");
            Check.Equal(2, client.ExceptionCount, "errors in the minute before");
            Check.Equal("System.NullReferenceException: Object reference not set to an instance of an object @ Kingmaker.UI.Something.Update", client.Exceptions[0].Key, "what threw");
            Check.Equal(2, client.Exceptions[0].Value, "how often");
            Check.Equal(7290001, client.EndedAtTick, "tick from the header");
            Check.True(!client.PreviousRun, "this run");
            Check.Equal<string?>("14:46:37", client.LastTime, "last line");
            Check.True(!client.Lines.Exists(l => l.Contains("SomethingMuchEarlier")), "an end of some earlier session is not listed");
        }

        public static void TestTheHostsLogSaysItOnlyHeardAboutIt()
        {
            LogFindings host = SessionEndReport.Read(HostLog);

            Check.True(host.PlayerLeft, "the room reported the player gone");
            Check.Equal<string?>(null, host.DisconnectCause, "the host itself was not disconnected");
            Check.Equal<string?>("StopPlayingIfLastPlayer", host.StopReason, "why the host stopped");
            Check.Equal(0, host.ExceptionCount, "errors that follow from the player leaving are not counted as leading up to it");
            Check.True(Math.Abs(host.SilenceBefore - 11.197) < 0.01, "how long the log had been silent");
        }

        public static void TestTheReportSaysWhichSideDroppedAndWhy()
        {
            LogFindings host = SessionEndReport.Read(HostLog);
            LogFindings client = SessionEndReport.Read(ClientLog);
            var journal = new List<TraceEvent>();
            for (int tick = 7289000; tick <= 7290000; tick += 10)
            {
                journal.Add(new TraceEvent { Tick = tick, Kind = TraceKind.Rng, Flags = TraceFlags.InTick, Text = "RuleSystem " + tick.ToString("x8") });
            }

            var hostJournal = new TraceJournal { Version = "0.6.1", Events = journal, From = 7284780, Until = 7290003 };
            var clientJournal = new TraceJournal { Version = "0.6.1", Events = new List<TraceEvent>(journal), From = 7284780, Until = 7290001 };
            TraceVerdict verdict = TraceCompare.Run(hostJournal, clientJournal);

            string report = SessionEndReport.Render(host, client, verdict, hostJournal, clientJournal, "SwardeN", "Friend", 7284780, Translations.English);
            Check.True(report.Contains("Friend lost the connection to the network server at 14:46:36. Cause in its log: ClientTimeout"), "who and why");
            Check.True(report.Contains("it stopped getting answers from the server"), "the cause is explained");
            Check.True(report.Contains("the game of Friend did not run for 11.4 s"), "the stall");
            Check.True(report.Contains("enough for the server to drop the connection"), "and what it means");
            Check.True(report.Contains("SwardeN learnt from the server that the player had left at 04:46:46"), "the host's side");
            Check.True(report.Contains("The session did not break off because of a desync"), "the journals agree");
            Check.True(report.Contains("The host's journal ends at tick 7290003, the client's at tick 7290001"), "where each journal ends");

            string russian = SessionEndReport.Render(host, client, verdict, hostJournal, clientJournal, "SwardeN", "Друг", 7284780, Translations.For("ruRU"));
            Check.True(russian.Contains("КАК ЗАКОНЧИЛАСЬ КООПЕРАТИВНАЯ СЕССИЯ"), "russian title");
            Check.True(russian.Contains("Друг: соединение с сетевым сервером потеряно в 14:46:36. Причина по логу: ClientTimeout"), "russian conclusion");
            Check.True(SessionEndReport.Headline(host, client, "SwardeN", "Friend", Translations.English).Contains("ClientTimeout"), "log headline");

            string withoutJournals = SessionEndReport.Render(host, client, null, null, null, "SwardeN", "Friend", 7284780, Translations.English);
            Check.True(withoutJournals.Contains("There are no journals of both machines to compare"), "no journals is said, not guessed around");
        }

        public static void TestADivergenceBeforeTheBreakIsShownAsSuch()
        {
            var hostEvents = new List<TraceEvent>();
            var clientEvents = new List<TraceEvent>();
            for (int tick = 100; tick <= 200; tick += 10)
            {
                hostEvents.Add(new TraceEvent { Tick = tick, Kind = TraceKind.Rng, Flags = TraceFlags.InTick, Text = "RuleSystem " + tick.ToString("x8") });
                clientEvents.Add(new TraceEvent { Tick = tick, Kind = TraceKind.Rng, Flags = TraceFlags.InTick, Text = "RuleSystem " + (tick + (tick >= 150 ? 1 : 0)).ToString("x8") });
            }

            var hostJournal = new TraceJournal { Version = "0.6.1", Events = hostEvents, From = 100, Until = 210 };
            var clientJournal = new TraceJournal { Version = "0.6.1", Events = clientEvents, From = 100, Until = 205 };
            string report = SessionEndReport.Render(
                SessionEndReport.Read(HostLog), SessionEndReport.Read(ClientLog), TraceCompare.Run(hostJournal, clientJournal), hostJournal, clientJournal,
                "SwardeN", "Friend", 100, Translations.English);

            Check.True(report.Contains("The simulations had already diverged before the session ended"), "said in the summary");
            Check.True(report.Contains("EVENT JOURNALS UP TO THE END OF THE SESSION"), "the journal report follows under its own title");
            Check.True(report.Contains("FIRST DIFFERENCE IN THE SIMULATION: tick 150, 55 ticks (2.8 s) before the session ended"), "counted back from the end of the session");
            Check.True(!report.Contains("The game noticed the desync"), "and not called a desync the game noticed");
        }

        public static void TestALogThatJustStopsIsCalledThat()
        {
            string log = SessionEndReport.Header(7284780, -1, previousRun: true, version: "0.6.1") + "\n"
                + "[17.11.2026 14:46:20:100 - AI][Message]: [ START TURN ]: UnitEntity[ArgentaCompanion]\n"
                + "[17.11.2026 14:46:33:512 - Default][Message]: Apply ability effect to [Target: unit 'UnitEntity[ArgentaCompanion]']\n"
                + "\n===== Player-prev.log =====\nSome engine output without a time\n";
            LogFindings client = SessionEndReport.Read(log);

            Check.True(client.PreviousRun, "previous run");
            Check.Equal<string?>(null, client.DisconnectCause, "no cause");
            Check.Equal<string?>("14:46:33", client.LastTime, "where it stops");
            string report = SessionEndReport.Render(SessionEndReport.Read(HostLog), client, null, null, null, "SwardeN", "Friend", 7284780, Translations.English);
            Check.True(report.Contains("has no record of a lost connection: it simply stops at 14:46:33"), "said plainly");
            Check.True(report.Contains("log of its previous run of the game"), "and where the log came from");

            LogFindings crashed = SessionEndReport.Read(log + "Crash!!!\nSymInit: Symbol-SearchPath: ...\n");
            Check.True(crashed.Crashed, "the engine's crash banner");
            Check.True(SessionEndReport.Render(null, crashed, null, null, null, "SwardeN", "Friend", 7284780, Translations.English)
                .Contains("The game of Friend crashed"), "is the conclusion");
        }

        public static void TestTheLastEndInATailIsTheOneThatCounts()
        {
            string twice = HostLog.Replace("04:46:", "04:39:").Replace("reason=StopPlayingIfLastPlayer", "reason=TheFirstTime") + HostLog;
            LogFindings host = SessionEndReport.Read(twice);

            Check.Equal<string?>("04:46:46", host.EndTime, "the later end");
            Check.Equal<string?>("StopPlayingIfLastPlayer", host.StopReason, "its reason");
            Check.True(!host.Lines.Exists(l => l.Contains("TheFirstTime")), "the earlier end, seven minutes before, is left out");
            Check.Equal(0, SessionEndReport.Read(null).Lines.Count, "no log, no findings");
        }

        public static void TestTheExcerptIsCutAroundTheEndAndNotAtTheTailOfTheLog()
        {
            // What the host's log really looked like: a megabyte of errors in the second after the player left.
            var log = new System.Text.StringBuilder();
            for (int i = 0; i < 3000; i++)
            {
                log.Append("[17.11.2026 04:40:00:000 - AI][Message]: early line ").Append(i).Append('\n');
            }

            log.Append(HostLog);
            for (int i = 0; i < 6000; i++)
            {
                log.Append("[17.11.2026 04:46:46:900 - Default][Exception]: \nSystem.NullReferenceException: storm\n   at Kingmaker.UI.Models.UnitSettings.MechanicActionBarSlot.IsDisabled() (in :0)\n");
            }

            string excerpt = SessionEndReport.Excerpt(log.ToString(), before: 20000, after: 4000);

            Check.True(excerpt.Length < 30000, "bounded: " + excerpt.Length);
            Check.True(excerpt.Contains("[OnPlayerLeftRoom] '76561198061815814'"), "the end itself is in it");
            Check.True(excerpt.Contains("[ START TURN ]: UnitEntity[ArgentaCompanion]"), "and what led up to it");
            Check.True(excerpt.StartsWith("[... ", StringComparison.Ordinal) && excerpt.Contains("characters of earlier log left out"), "what was cut before is said");
            Check.True(excerpt.Contains("characters of later log left out"), "and after");
            Check.True(!excerpt.Contains("early line 0\n"), "the far past is not");

            LogFindings host = SessionEndReport.Read(excerpt);
            Check.True(host.PlayerLeft, "the findings come out of the excerpt");
            Check.Equal<string?>("04:46:46", host.EndTime, "with the right time");
            Check.Equal(0, host.ExceptionCount, "and the storm that followed is not counted as leading up to the end");
            Check.True(host.Lines.Exists(l => l == "04:46:46:626  [Net] [NetGame.StopPlaying] shouldLeave=True, reason=StopPlayingIfLastPlayer"), "lines read as time, channel, text");

            string noEnd = SessionEndReport.Excerpt("line one\nline two\nline three\n", before: 10, after: 6);
            Check.True(noEnd.EndsWith("line three\n", StringComparison.Ordinal) && !noEnd.Contains("line one"), "a log without an end keeps its tail");
        }

        public static void TestAnEarlierSessionsEndInAPreviousRunIsNotTakenForThisOne()
        {
            string log = SessionEndReport.Header(7284780, -1, previousRun: true, version: "0.6.1") + "\n"
                + "[17.11.2026 14:20:00:000 - Net][Message]: PhotonManager.OnDisconnected() cause=DisconnectByClientLogic\n"
                + "[17.11.2026 14:20:00:001 - Net][Message]: [NetGame.StopPlaying] shouldLeave=True, reason=NetLobbyVM\n"
                + "[17.11.2026 14:46:20:100 - AI][Message]: [ START TURN ]: UnitEntity[ArgentaCompanion]\n"
                + "[17.11.2026 14:46:33:512 - Default][Message]: Apply ability effect\n";
            LogFindings client = SessionEndReport.Read(log);

            Check.Equal<string?>(null, client.DisconnectCause, "the lobby that was closed twenty-six minutes earlier is not this session's end");
            Check.Equal<string?>(null, client.EndTime, "this session has no recorded end");

            string quit = log + "[17.11.2026 14:46:40:000 - Net][Message]: PhotonManager.OnDisconnected() cause=ApplicationQuit\n";
            Check.Equal<string?>("ApplicationQuit", SessionEndReport.Read(quit).DisconnectCause, "an end at the very end of the log is");
        }

        public static void TestPreviousRunUsesTheSameCutoffForExcerptAndDiagnosis()
        {
            string start = SessionEndReport.Header(9, 17, previousRun: true, "0.8.0") + "\r\n"
                + "[17.11.2026 23:59:50:000 - Net][Message]: OnDisconnected() cause=ClientTimeout\r\n"
                + new string('x', 200) + "\r\n";
            string boundary = start + "[18.11.2026 00:00:05:000 - Net][Message]: last line\r\n";
            string stale = boundary.Replace("05:000", "05:001");

            Check.Equal("ClientTimeout", SessionEndReport.Read(boundary).DisconnectCause, "exactly fifteen seconds");
            Check.True(SessionEndReport.Excerpt(boundary, 30, 70, previousRun: true).Contains("OnDisconnected"),
                "include the disconnect at the cutoff");
            Check.True(SessionEndReport.Read(stale).DisconnectCause == null, "the earlier session is stale");
            Check.True(!SessionEndReport.Excerpt(stale, 30, 70, previousRun: true).Contains("OnDisconnected"),
                "excerpt ends at the last line instead");
        }

        public static void TestRejoinWindowRetainsTheFirstStopAndTheExplicitDisconnectCause()
        {
            const string log = "[17.11.2026 13:00:00:000 - Net][Message]: the connection broke (ClientTimeout)\n"
                + "[17.11.2026 13:03:10:000 - Net][Message]: [NetGame.StopPlaying] reason=Lost\n"
                + "[17.11.2026 13:03:11:000 - Net][Message]: OnDisconnected() cause=ServerTimeout\n"
                + "[17.11.2026 13:03:15:000 - Net][Message]: [NetGame.StopPlaying] reason=Cleanup\n";
            LogFindings findings = SessionEndReport.Read(log);
            Check.Equal("13:00:00", findings.EndTime, "a rejoin attempt can span 195 seconds");
            Check.Equal("ServerTimeout", findings.DisconnectCause, "network callback overrides the earlier hint");
            Check.Equal("Lost", findings.StopReason, "the second stop only describes cleanup");

            findings = SessionEndReport.Read(log.Replace("13:03:15:000", "13:03:15:001"));
            Check.Equal("13:03:11", findings.EndTime, "other end markers have a five-second window");
        }

        public static void TestExceptionWindowIncludesExactlyOneMinuteBeforeMidnight()
        {
            const string log = "[17.11.2026 23:58:59:999 - Default][Exception]:\nTooEarly\n   at A.Old()\n"
                + "[17.11.2026 23:59:00:000 - Default][Exception]:\nAtLimit\n   at A.Record()\n"
                + "[18.11.2026 00:00:00:000 - Net][Message]: [OnPlayerLeftRoom] 2\n"
                + "[18.11.2026 00:00:00:001 - Default][Exception]:\nTooLate\n   at A.After()\n";
            LogFindings findings = SessionEndReport.Read(log);
            Check.Equal(1, findings.ExceptionCount, "one in the preceding minute");
            Check.Equal("AtLimit @ A.Record", findings.Exceptions[0].Key, "exception at the boundary");
        }

        public static void TestASessionTheHostEndedItselfIsNotCalledADrop()
        {
            string hostLog =
                "[17.11.2026 05:30:00:000 - Net][Message]: [NetGame.StopPlaying] shouldLeave=True, reason=LoadMainMenuCoroutine\n"
                + "[17.11.2026 05:30:00:010 - Net][Message]: PhotonManager.OnDisconnected() cause=DisconnectByClientLogic\n"
                + "[17.11.2026 05:30:00:050 - SyncGuard][Message]: Left the room.\n";
            string report = SessionEndReport.Render(SessionEndReport.Read(hostLog), null, null, null, null, "SwardeN", "Friend", 100, Translations.English);

            Check.True(report.Contains("SwardeN lost the connection to the network server at 05:30:00: DisconnectByClientLogic (the game left the room itself)"), "the host left on purpose");
            Check.True(report.Contains("The log of Friend has not arrived yet"), "and the client's side is still to come");

            string stopped = SessionEndReport.Render(
                SessionEndReport.Read("[17.11.2026 05:30:00:000 - Net][Message]: [NetGame.StopPlaying] shouldLeave=True, reason=NetLobbyVM\n"),
                null, null, null, null, "SwardeN", "Friend", 100, Translations.English);
            Check.True(stopped.Contains("The game of SwardeN stopped the session itself at 05:30:00, reason: NetLobbyVM."), "a stop without a disconnect line");
        }

        public static void TestSessionEndFilesTravelLikeTheOthers()
        {
            byte[] content = { 1, 2, 3, 4, 5 };
            foreach (FileKind kind in new[] { FileKind.SessionLog, FileKind.SessionTrace, FileKind.Update, FileKind.SharedSave })
            {
                List<byte[]> parts = FileCodec.Encode(7284780, kind, 9, content);
                Check.True(FileCodec.TryDecode(parts[0], parts[0].Length, out FilePart? part), "decodes " + kind);
                Check.Equal(kind, part!.Kind, "kind");
                Check.Equal(7284780, part.Tick, "the tick the session started at");
            }

            byte[] unknown = FileCodec.Encode(1, FileKind.SessionTrace, 9, content)[0];
            unknown[Wire.HeaderSize + 4] = 8;
            Check.True(!FileCodec.TryDecode(unknown, unknown.Length, out _), "a kind this version does not know is refused");
        }
    }
}
