using System;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Kingmaker;
using Kingmaker.EntitySystem.Persistence;
using Kingmaker.Networking;

internal static partial class Program
{
    private static void LoadAgreement(Assembly mod)
    {
        // Metadata only. Calling Install or invoking PhotonManager would require Unity.
        Console.WriteLine("load agreement (metadata and offline recipient selection)");
        Type coordinator = mod.GetType("SyncGuard.Fixes.FixCoordinator", true);
        Guid actual = typeof(Game).Module.ModuleVersionId;
        Expect(actual == new Guid("fbec8826-6309-47cd-b032-e97bcf69ae4a"),
            "reviewed 1.7.2.2549 Code.dll, actual MVID " + actual);

        bool Matches(Type owner, string name, Type result, params Type[] parameters)
        {
            BindingFlags flags = owner == coordinator
                ? BindingFlags.NonPublic | BindingFlags.Static
                : BindingFlags.Public | BindingFlags.Instance;
            MethodInfo method = owner.GetMethod(name, flags | BindingFlags.DeclaredOnly | BindingFlags.ExactBinding,
                null, parameters, null);
            return method != null && !method.IsGenericMethod && method.ReturnType == result;
        }

        FieldInfo sequence = coordinator.GetField("LastSequence", BindingFlags.Public | BindingFlags.Static);
        Expect(sequence != null && sequence.FieldType == typeof(int)
            && Array.Exists(sequence.GetCustomAttributes(false), a => a.GetType().Name == "SaveOnReloadAttribute"),
            "UMM can carry the sender sequence across a lobby reload");

        Type span = typeof(ReadOnlySpan<byte>);
        Expect(Matches(typeof(MessageNetManager), nameof(MessageNetManager.OnMessage), typeof(void),
                typeof(byte), typeof(int), span)
            && Matches(coordinator, "BeforeMessage", typeof(void), typeof(byte), typeof(int), span),
            "OnMessage accepts the code, sender and read-only packet span");

        Type download = typeof(Task<SaveNetManager.SaveReceiveData>);
        Expect(Matches(typeof(SaveNetManager), nameof(SaveNetManager.DownloadSave), download,
                typeof(PhotonActorNumber), typeof(CancellationToken))
            && Matches(coordinator, "BeforeDownload", typeof(bool), typeof(SaveNetManager),
                typeof(PhotonActorNumber), download.MakeByRefType()),
            "DownloadSave returns the receive task that the prefix can replace");

        Expect(Matches(typeof(Game), nameof(Game.LoadGameLocal), typeof(void), typeof(SaveInfo), typeof(Action))
            && Matches(coordinator, "BeforeLoad", typeof(void)),
            "LoadGameLocal accepts the save and callback");

        Type buffer = typeof(byte[]);
        Type integer = typeof(int);
        Type boolean = typeof(bool);
        Expect(Matches(typeof(PhotonManager), nameof(PhotonManager.SendMessageToOthers), boolean,
                typeof(byte), buffer, integer, integer)
            && Matches(coordinator, "BeforeBroadcast", boolean, typeof(byte), buffer.MakeByRefType(),
                integer.MakeByRefType(), integer.MakeByRefType(), boolean.MakeByRefType(), boolean.MakeByRefType())
            && Matches(coordinator, "AfterBroadcast", typeof(void), boolean, boolean),
            "SendMessageToOthers exposes the byte buffer, slice, boolean result and matching hook state");

        Type transfer = mod.GetType("SyncGuard.Net.SaveTransfer", true);
        MethodInfo select = transfer.GetMethod("SelectTargets", BindingFlags.NonPublic | BindingFlags.Static);
        Type peer = mod.GetType("SyncGuard.Logic.PeerCaps", true);
        object modern = Activator.CreateInstance(peer, 1, "1.0.0", new[] { "save.difference/2" });
        Array caps = Array.CreateInstance(peer, 2);
        caps.SetValue(modern, 0);
        caps.SetValue(modern, 1);
        Expect(select.Invoke(null, new object[] { 1, new[] { 1, 2 }, caps }) != null,
            "two capable players may exchange a save difference");
        Expect(select.Invoke(null, new object[] { 1, new[] { 1, 2, 3 }, caps }) == null,
            "a changed roster cannot reuse the earlier capabilities");
        caps.SetValue(null, 1);
        Expect(select.Invoke(null, new object[] { 1, new[] { 1, 3 }, caps }) == null,
            "a new unmodded recipient gets the native save");

        object brotli = Activator.CreateInstance(peer, 1, "1.0.0", new[] { "save.difference/2", "save.brotli/1" });
        caps.SetValue(brotli, 1);
        object recipients = select.Invoke(null, new object[] { 1, new[] { 1, 2 }, caps });
        PropertyInfo allBrotli = recipients.GetType().GetProperty("AllBrotli");
        Expect((bool)allBrotli.GetValue(recipients), "only remote actors count towards Brotli support");
        Expect(select.Invoke(null, new object[] { 2, new[] { 1, 3 }, caps }) == null,
            "a roster missing the sender cannot authorize a transfer");

        Array mixed = Array.CreateInstance(peer, 3);
        mixed.SetValue(modern, 0);
        mixed.SetValue(brotli, 1);
        mixed.SetValue(modern, 2);
        recipients = select.Invoke(null, new object[] { 1, new[] { 1, 2, 3 }, mixed });
        Expect(!(bool)allBrotli.GetValue(recipients), "one deflate-only receiver rules out Brotli for this save");
    }
}
