using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using HarmonyLib;
using Kingmaker.Networking;
using Kingmaker.Utility.UnityExtensions;
using Newtonsoft.Json.Linq;

internal static partial class Program
{
    // Optional: GameCheck.exe SyncGuard.dll sharedsave. Under the game's embedded Mono
    // make MonoPosixHelper.dll from MonoBleedingEdge/EmbedRuntime available to DeflateStream.
    private static int SharedSavePreview(Assembly mod)
    {
        Console.WriteLine("save.share: synthetic archive through the game's send and receive packers");
        string folder = Path.Combine(Path.GetTempPath(), "SyncGuard.GameCheck-" + Guid.NewGuid().ToString("N"));
        PropertyInfo root = typeof(ApplicationPaths).GetProperty(nameof(ApplicationPaths.persistentDataPath));
        if (root == null || root.GetValue(null) != null || Directory.Exists(folder))
        {
            Console.WriteLine("FAIL: expected an offline process and a fresh temporary root");
            return 1;
        }

        // The normal stash initializer cleans A* directories and opens a Unity history file.
        // Redirect the root AND block that initializer. Only the real path validation needs a folder.
        Directory.CreateDirectory(folder);
        var harmony = new Harmony("SyncGuard.GameCheck.SharedSave");
        try
        {
            root.SetValue(null, folder);
            Type manager = typeof(SavePacker).Assembly.GetType("Kingmaker.EntitySystem.Persistence.AreaDataStashDirectoryManager", true);
            MethodInfo init = manager.GetMethod("Init", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
            MethodInfo stub = typeof(Program).GetMethod(nameof(UseTemporaryStash), BindingFlags.NonPublic | BindingFlags.Static);
            if (ApplicationPaths.persistentDataPath != folder || init == null || init.ReturnType != typeof(void)
                || harmony.Patch(init, prefix: new HarmonyMethod(stub)) == null
                || Harmony.GetPatchInfo(init)?.Prefixes.Any(p => p.PatchMethod == stub) != true)
            {
                Console.WriteLine("FAIL: unable to isolate the game's stash, skipping the receive packer");
                return 1;
            }

            CheckSharedArchive(mod, Path.Combine(folder, "synthetic.zks"));
            Console.WriteLine(_failed == 0 ? "ALL OK" : _failed + " FAILED");
            return _failed == 0 ? 0 : 1;
        }
        catch (Exception e)
        {
            Console.WriteLine("FAIL: " + e);
            return 1;
        }
        finally
        {
            harmony.UnpatchAll(harmony.Id);
            root.SetValue(null, null);
            File.Delete(Path.Combine(folder, "synthetic.zks"));
            Directory.Delete(folder);
        }
    }

    private static bool UseTemporaryStash(object __instance)
    {
        __instance.GetType().GetProperty("Folder").SetValue(__instance, ApplicationPaths.persistentDataPath);
        return false;
    }

    private static void CheckLocalImport(Assembly mod, string folder, string cache)
    {
        Type importer = mod.GetType("SyncGuard.Net.LocalSaveImport", true);
        Type storeType = mod.GetType("SyncGuard.Logic.SaveStore", true);
        object store = Activator.CreateInstance(storeType, cache);
        object codec = Activator.CreateInstance(mod.GetType("SyncGuard.Logic.DeflateCodec", true));
        int notices = 0;
        Action<string> log = _ => notices++;
        void Import() => importer.GetMethod("ImportNewest").Invoke(null, new[] { folder, cache, store, codec, log });

        Import();
        Expect(File.Exists(Path.Combine(cache, "own-save.txt")), "the local slot seeds the transfer cache");
        Import();
        Expect(notices == 1, "an unchanged slot is imported once");
        storeType.GetMethod("Clear").Invoke(store, null);
        Import();
        Expect(notices == 2 && Directory.GetFiles(cache, "*.sgo").Length == 1,
            "a marker left after cache eviction cannot suppress the next import");
    }

    private static byte[] TransferSharedSave(Assembly mod, ArraySegment<byte> payload, string folder)
    {
        const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
        Type transfer = mod.GetType("SyncGuard.Net.SaveTransfer", true);
        Type holdings = mod.GetType("SyncGuard.Logic.SaveHoldings", true);
        FieldInfo store = transfer.GetField("_store", hidden);
        MethodInfo pack = transfer.GetMethod("PackShared", hidden);
        MethodInfo unpack = transfer.GetMethod("UnpackShared", hidden);
        var peers = Array.CreateInstance(holdings, 1);
        peers.SetValue(Activator.CreateInstance(holdings), 0);

        string cache = Path.Combine(folder, "cache");
        Directory.CreateDirectory(cache);
        try
        {
            CheckLocalImport(mod, folder, Path.Combine(cache, "local"));
            store.SetValue(null, Activator.CreateInstance(store.FieldType, Path.Combine(cache, "sender")));
            Expect(pack.Invoke(null, new object[] { payload, peers, false, 1 }) == null,
                "a tight budget lets the caller retry without previews");
            object result = pack.Invoke(null, new object[] { payload, peers, false, int.MaxValue });
            if (result == null)
            {
                throw new InvalidOperationException("Expected a difference package for the synthetic save.");
            }

            byte[] package = (byte[])result.GetType().GetProperty("Package").GetValue(result);

            store.SetValue(null, Activator.CreateInstance(store.FieldType, Path.Combine(cache, "receiver")));
            object[] args = { package, null };
            byte[] restored = (byte[])unpack.Invoke(null, args);
            Expect(args[1] != null, "the receiver rebuilt a difference package");
            object[] whole = { restored, null };
            Expect(ReferenceEquals(unpack.Invoke(null, whole), restored) && whole[1] == null,
                "a whole game archive passes through unchanged");

            Array.Resize(ref package, package.Length - 1);
            bool refused = false;
            try
            {
                unpack.Invoke(null, new object[] { package, null });
            }
            catch (TargetInvocationException e) when (e.InnerException is InvalidDataException)
            {
                refused = true;
            }

            Expect(refused, "the receiver refuses a truncated difference package");
            Expect(!(bool)transfer.GetProperty("Busy").GetValue(null), "success and failure release all workers");
            return restored;
        }
        finally
        {
            store.SetValue(null, null);
            Directory.Delete(cache, recursive: true);
        }
    }

    private static void CheckSharedArchive(Assembly mod, string path)
    {
        // Two different, valid grayscale PNGs. No texture creation or live rendering is needed.
        byte[] small = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAgAAAAICAAAAADhZOFXAAAADklEQVR4nGNohwIGyhgAv4QhwcVrJB4AAAAASUVORK5CYII=");
        byte[] large = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAABAAAAAMCAAAAABOjGJdAAAAD0lEQVR4nGO4iAYYhq4AAHjunMGQUNrZAAAAAElFTkSuQmCC");
        byte[] player = Encoding.UTF8.GetBytes("{\"GameId\":\"test\"}");
        using (var file = new FileStream(path, FileMode.CreateNew))
        using (var zip = new ZipArchive(file, ZipArchiveMode.Create))
        {
            void Write(string name, byte[] bytes)
            {
                using Stream entry = zip.CreateEntry(name).Open();
                entry.Write(bytes, 0, bytes.Length);
            }

            Write("header.json", Encoding.UTF8.GetBytes("{\"Name\":\"Slot\",\"SaveId\":\"source\",\"GameId\":\"test\",\"Type\":\"Quick\",\"PartyPortraits\":[]}"));
            Write("player.json", player);
            Write("header.png", small);
            Write("highres.png", large);
        }

        Type archive = mod.GetType("SyncGuard.Logic.SharedSaveArchive", true);
        object pictures;
        ArraySegment<byte> session;
        using (var file = File.OpenRead(path))
        using (var source = new ZipArchive(file, ZipArchiveMode.Read))
        {
            session = SavePacker.RepackSaveToSend(path, null, false);
            pictures = archive.GetMethod("Read").Invoke(null, new object[] { source });
        }
        using (var original = new ZipArchive(new MemoryStream(session.Array, session.Offset, session.Count), ZipArchiveMode.Read))
        {
            Expect(original.GetEntry("header.png") == null && original.GetEntry("highres.png") == null,
                "control: the session packer strips both previews");
        }

        const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
        var shared = (ArraySegment<byte>)archive.GetMethod("Attach", hidden).Invoke(pictures, new object[] { session, true });
        byte[] restored = TransferSharedSave(mod, shared, Path.GetDirectoryName(path));
        byte[] received = SavePacker.RepackReceivedSave(restored);
        MethodInfo rename = mod.GetType("SyncGuard.Net.SharedSave", true).GetMethod("Rename", BindingFlags.Static | BindingFlags.NonPublic);
        byte[] copy = (byte[])rename.Invoke(null, new object[] { received, "Peer: Slot" });

        // Reuse the temporary path as a receiver slot. First publish the old, pictureless
        // copy, then overwrite it with the corrected archive using the game's Mono runtime.
        MethodInfo publish = archive.GetMethod("Publish", BindingFlags.Static | BindingFlags.Public);
        File.Delete(path);
        byte[] previous = SavePacker.RepackReceivedSave(session.ToArray());
        publish.Invoke(null, new object[] { path, previous });
        Expect(File.ReadAllBytes(path).SequenceEqual(previous), "first publish creates the local slot");
        publish.Invoke(null, new object[] { path, copy });
        Expect(File.ReadAllBytes(path).SequenceEqual(copy) && Directory.GetFiles(Path.GetDirectoryName(path)).Length == 1,
            "replacing the slot on disk publishes the new archive and leaves no temporary file");

        using var input = File.OpenRead(path);
        using var result = new ZipArchive(input, ZipArchiveMode.Read);
        byte[] Read(string name)
        {
            using Stream entry = result.Entries.Single(e => e.FullName == name).Open();
            using var buffer = new MemoryStream();
            entry.CopyTo(buffer);
            return buffer.ToArray();
        }

        Expect(Read("header.png").SequenceEqual(small) && Read("highres.png").SequenceEqual(large),
            "both original PNGs survive the receive packer and rename exactly once");
        Expect(Read("player.json").SequenceEqual(player), "unrelated save data is intact");
        JObject header = JObject.Parse(Encoding.UTF8.GetString(Read("header.json")));
        Expect((string)header["Name"] == "Peer: Slot" && (string)header["Type"] == "Manual"
            && (string)header["GameId"] == "test" && Guid.TryParseExact((string)header["SaveId"], "N", out _),
            "a received quicksave becomes a separate manual save of the same campaign");
    }
}
