using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;

internal static partial class Program
{
    private static void RoomPlayerNames(Assembly mod)
    {
        Console.WriteLine("net.room: sender names");
        Type watcher = mod.GetType("SyncGuard.Net.SessionWatcher", true);
        Type player = mod.GetType("SyncGuard.Core.PlayerRef", true);
        var players = (IList)watcher.GetProperty("Snapshot").GetValue(null);
        MethodInfo label = AccessTools.Method(mod.GetType("SyncGuard.Diagnostics.Collector", true), "SenderLabel");
        MethodInfo name = AccessTools.Method(mod.GetType("SyncGuard.Net.SharedSave", true), "NameOf");

        object Peer(int actor, string nick) =>
            Activator.CreateInstance(player, actor, "user" + actor, nick, false, false);
        string ReportName(int actor) => (string)label.Invoke(null, new object[] { actor });
        string SaveName(int actor) => (string)name.Invoke(null, new object[] { actor });

        int before = players.Count;
        try
        {
            Expect(ReportName(17) == "actor17" && SaveName(17) == "player 17",
                "files still have a sender name after a peer leaves");
            players.Add(Peer(17, "Pilot"));
            Expect(ReportName(17) == "Pilot" && SaveName(17) == "Pilot", "a unique sender keeps their name");
            players.Add(Peer(21, "Pilot"));
            Expect(ReportName(17) == "Pilot_17" && ReportName(21) == "Pilot_21" && SaveName(21) == "Pilot",
                "only diagnostic files disambiguate equal names by actor");
            players.Add(Peer(31, ""));
            Expect(ReportName(31) == "#31" && SaveName(31) == "save", "a blank nickname keeps each format's fallback");
            players.Add(Peer(33, " Test\nPilot "));
            Expect(SaveName(33) == "Test Pilot", "save labels still remove newlines");
        }
        finally
        {
            while (players.Count > before)
            {
                players.RemoveAt(players.Count - 1);
            }
        }
    }
}
