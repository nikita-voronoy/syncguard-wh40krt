using System;
using System.Linq;
using System.Reflection;

internal static partial class Program
{
    private static void NexusEdition(Assembly mod)
    {
        Console.WriteLine("Nexus edition: manual file replacement and optional sharing");
        var absent = new[] { "Net.GitHubUpdates", "Net.Updater", "Core.UpdateKey", "Logic.GitHubRelease",
            "Logic.UpdatePlan", "Logic.LegacyRollback", "Logic.UpdatePackage", "Setup.InstallerCore", "Setup.UpdateBackup" };
        Expect(absent.All(name => mod.GetType("SyncGuard." + name) == null),
            "no update client, package installer or lobby updater in the assembly");
        const BindingFlags all = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Expect(!mod.GetReferencedAssemblies().Any(a => a.Name.StartsWith("UnityEngine.UnityWebRequest", StringComparison.Ordinal)
                || a.Name == "System.Net.Http")
            && mod.GetType("SyncGuard.Core.SettingsMenu", true).GetMethod("DrawUpdates", all) == null
            && mod.GetType("SyncGuard.Net.Features", true).GetField("UpdateAccept", all) == null,
            "no web client dependencies, update menu or peer package handshake");
        Type settings = mod.GetType("SyncGuard.Core.Settings", true);
        object defaults = Activator.CreateInstance(settings);
        bool Enabled(string field) => (bool)settings.GetField(field).GetValue(defaults);
        Expect(new[] { "CheckGitHub", "InstallGitHub", "AcceptUpdates", "ShareUpdates", "LockVersion" }
            .All(name => settings.GetField(name) == null), "no updater settings");
        Expect(new[] { "ShareSaves", "ShareDigests", "SendToHost", "CollectOnHost", "Preflight" }
            .All(name => !Enabled(name)), "optional sharing is off in a new installation");
        Expect(Enabled("HotReload") && Enabled("Fixes") && Enabled("FastSaveTransfer")
            && mod.GetType("SyncGuard.Core.HotReload", true).GetMethod("Check") != null,
            "manual file reload, negotiated fixes and game save transfer remain available");

        var exchange = settings.GetProperty("ExchangeModLists", BindingFlags.Instance | BindingFlags.NonPublic);
        Expect(!(bool)exchange.GetValue(defaults), "no exchange of code mod lists before opting in");
        settings.GetField("Preflight").SetValue(defaults, true);
        Expect((bool)exchange.GetValue(defaults), "opting into the lobby comparison enables the exchange");

        Type fileKind = mod.GetType("SyncGuard.Logic.FileKind", true);
        Type codec = mod.GetType("SyncGuard.Logic.FileCodec", true);
        bool Accepted(byte kind)
        {
            var parts = (System.Collections.Generic.List<byte[]>)codec.GetMethod("Encode").Invoke(null,
                new object[] { 12, Enum.ToObject(fileKind, kind), 1, new byte[] { 1 }, 32 });
            return (bool)codec.GetMethod("TryDecode").Invoke(null, new object[] { parts[0], parts[0].Length, null });
        }
        Expect(!Accepted(6) && Accepted(5) && Accepted(7), "rejects peer mod packages and retains the existing wire numbers");
    }
}
