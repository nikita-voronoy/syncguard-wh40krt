using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Kingmaker.Blueprints;
using Kingmaker.ElementsSystem.ContextData;
using Kingmaker.RuleSystem.Rules;
using Kingmaker.UnitLogic;

internal static partial class Program
{
    private static int _failed;

    private static int Main(string[] args)
    {
        Assembly mod = Assembly.LoadFrom(args.Length > 0 ? args[0] : "SyncGuard.dll");
        Console.WriteLine("mod: " + mod.GetName().Version);
        if (args.Length > 1 && args[1] == "jit")
        {
            return Jit(mod);
        }

        if (args.Length > 1 && args[1] == "sharedsave")
        {
            return SharedSavePreview(mod);
        }

        bool nexus = mod.GetType("SyncGuard.Net.GitHubUpdates") == null;
        if (args.Length > 1 && (args[1] == "nexus" || args[1] == "github"))
        {
            Expect(nexus == (args[1] == "nexus"), "the selected edition is " + args[1]);
        }

        ForeignPatches();
        HitPolicy(mod);
        StatOverride(mod);
        ConditionOverride(mod);
        MovementOverride(mod);
        PauseRotate(mod);
        AnimationExit(mod);
        VirtualPosition(mod);
        AreaTransition(mod);
        HostAreaLoad(mod);
        EntityReveal(mod);
        LoadAgreement(mod);
        FixRegistry(mod);
        if (nexus)
        {
            NexusEdition(mod);
        }
        else
        {
            GitHubUpdates(mod);
        }
        SettingsMenu(mod, nexus);
        Localization(mod);
        SpaceCombatSkip(mod);
        ProjectileLaunch(mod);
        ErrorPath(mod);
        VendorStart(mod);
        AreaEffectPattern(mod);
        MapHighlightHash(mod);
        Respec(mod);
        Pause(mod);
        WeatherFade(mod);
        SafePatcherRollback(mod);
        Console.WriteLine("rng.idle-variants");
        Type idle = mod.GetType("SyncGuard.Fixes.IdleVariantsFix", true);
        Expect((bool)idle.GetMethod("Install").Invoke(null, null), "finds the idle-variant step");
        Console.WriteLine("sync.ship-weapon");
        Type ship = mod.GetType("SyncGuard.Fixes.ShipWeaponSlotFix", true);
        Expect((bool)ship.GetMethod("Install").Invoke(null, null), "finds the weapons panel button and the weapon index");
        Console.WriteLine("save.share / resync.auto");
        Type shared = mod.GetType("SyncGuard.Net.SharedSave", true);
        shared.GetMethod("Install").Invoke(null, null);
        Expect((bool)shared.GetField("_installed", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null), "finds the moment a save is written");
        Type dialog = mod.GetType("SyncGuard.Recovery.ResyncDialog", true);
        dialog.GetMethod("Install").Invoke(null, null);
        Expect((bool)dialog.GetField("_installed", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null), "finds the game's desync dialog");
        Console.WriteLine("net.rejoin");
        Type pm = typeof(Kingmaker.Networking.PhotonManager);
        Expect(AccessTools.Method(pm, "CreateRoom", new[] { typeof(Photon.Realtime.EnterRoomParams) }) != null
            && AccessTools.Method(pm, "Photon.Realtime.IConnectionCallbacks.OnDisconnected") != null
            && AccessTools.Method(pm, "Photon.Realtime.IInRoomCallbacks.OnPlayerLeftRoom") != null
            && AccessTools.Method(pm, "Photon.Realtime.IInRoomCallbacks.OnPlayerEnteredRoom") != null, "room creation, the disconnect and the player left/entered callbacks exist");
        Expect(AccessTools.Method(pm, "Photon.Realtime.IMatchmakingCallbacks.OnJoinRoomFailed") != null
            && AccessTools.Method(pm, "GetActorNumbersAtStart") != null
            && AccessTools.Field(pm, "m_LoadBalancingClient") != null, "the refused-join callback, the list of players for a load and the network client exist");
        Type lbc = typeof(Photon.Realtime.LoadBalancingClient);
        Expect(AccessTools.Method(lbc, "ReconnectAndRejoin") != null && AccessTools.Method(lbc, "ReconnectToMaster") != null
            && AccessTools.Method(lbc, "OpRejoinRoom", new[] { typeof(string) }) != null
            && AccessTools.Method(lbc, "OpLeaveRoom", new[] { typeof(bool), typeof(bool) }) != null, "the ways back into a room, and the way out of it for good, exist");
        Expect(AccessTools.Method(typeof(Kingmaker.Networking.CommandNetManager), "OnCommandsReceived") != null
            && AccessTools.Method(typeof(Kingmaker.Networking.MessageNetManager), "OnMessage") != null
            && AccessTools.Method(typeof(Kingmaker.Controllers.RealTimeController), "NextTickCommandsReady") != null
            && AccessTools.Method(typeof(Kingmaker.Networking.NetGameFsm.NetGame), "StartGame", new[] { typeof(Kingmaker.EntitySystem.Persistence.SaveInfoKey), typeof(Action) }) != null,
            "the game's tick-message handler, lockstep readiness gate and StartGame exist");
        Console.WriteLine("  (patching them needs the game running: PhotonManager cannot be initialised outside Unity)");
        Console.WriteLine("net.rejoin: tick messages");
        Type resend = mod.GetType("SyncGuard.Net.TickResend", true);
        try
        {
            resend.GetMethod("Install").Invoke(null, null);
        }
        catch (Exception e)
        {
            Console.WriteLine("  " + (e.InnerException ?? e).Message.Split('\n')[0]);
        }
        Console.WriteLine("  installed here: " + resend.GetProperty("Installed").GetValue(null) + " (the message send itself is on PhotonManager, which needs the game)");

        // 0.6.18 held back the game's own tick messages it took for copies, and both games stood still.
        // Whatever the mod hangs on the three places a player's tick enters the game may only look.
        MethodBase[] entries =
        {
            AccessTools.Method(typeof(Kingmaker.GameCommands.GameCommandQueue), "PushCommandsForPlayer"),
            AccessTools.Method(typeof(Kingmaker.Controllers.Units.UnitCommandBuffer), "PushCommandsForPlayer"),
            AccessTools.Method(typeof(Kingmaker.Controllers.Net.SynchronizedDataController), "PushDataForPlayer"),
        };
        int looking = 0;
        bool holding = false;
        foreach (MethodBase entry in entries)
        {
            Patches info = entry == null ? null : Harmony.GetPatchInfo(entry);
            if (info == null)
            {
                continue;
            }

            foreach (Patch patch in info.Prefixes)
            {
                if (patch.PatchMethod.DeclaringType.Assembly != mod)
                {
                    continue;
                }

                looking++;
                holding |= patch.PatchMethod.ReturnType != typeof(void);
            }
        }

        Expect(entries[0] != null && entries[1] != null && entries[2] != null && !holding,
            "nothing of the mod can hold back a player's tick on its way into the game (" + looking + " place(s) watched)");
        Console.WriteLine("roles.remember");
        Expect(AccessTools.Method(typeof(Kingmaker.Code.UI.MVVM.View.LoadingScreen.LoadingScreenBaseView), "DestroyViewImplementation") != null,
            "the moment the loading screen closes exists");
        Console.WriteLine("  (patching it needs the game running: its body touches PhotonManager, which cannot be initialised outside Unity)");
        RecorderHooks(mod);
        Console.WriteLine(_failed == 0 ? "ALL OK" : _failed + " FAILED");
        return _failed == 0 ? 0 : 1;
    }

    private static void Expect(bool ok, string what)
    {
        if (!ok)
        {
            _failed++;
        }

        Console.WriteLine((ok ? "  ok   " : "  FAIL ") + what);
    }

    private static void RollbackPrefix()
    {
    }

    private static void SafePatcherRollback(Assembly mod)
    {
        Console.WriteLine("safe-patcher rollback");
        Type patcher = mod.GetType("SyncGuard.Core.SafePatcher", true);
        MethodInfo prefix = patcher.GetMethod("Prefix", BindingFlags.Public | BindingFlags.Static);
        MethodInfo target = typeof(Kingmaker.Game).GetProperty(nameof(Kingmaker.Game.IsPaused)).GetMethod;
        MethodInfo marker = typeof(Program).GetMethod(nameof(RollbackPrefix), BindingFlags.NonPublic | BindingFlags.Static);

        Expect((bool)prefix.Invoke(null, new object[] { "test.rollback", target, marker }),
            "applies the first patch of a feature");
        bool second = (bool)prefix.Invoke(null, new object[] { "test.rollback", null, marker });
        Patches info = Harmony.GetPatchInfo(target);
        bool left = info != null && info.Prefixes.Any(p => p.PatchMethod == marker);
        Expect(!second && !left, "a missing later target rolls back earlier patches of the same feature");
    }
    private static int Jit(Assembly mod)
    {
        int ok = 0;
        var problems = new SortedDictionary<string, int>(StringComparer.Ordinal);
        Type[] types;
        try
        {
            types = mod.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            types = Array.FindAll(e.Types, t => t != null);
        }

        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (Type type in types)
        {
            if (type.ContainsGenericParameters)
            {
                continue;
            }

            var methods = new List<MethodBase>();
            try
            {
                methods.AddRange(type.GetMethods(all));
                methods.AddRange(type.GetConstructors(all));
            }
            catch (Exception e)
            {
                problems[e.GetType().Name + ": " + e.Message.Split('\n')[0] + "  @ type " + type.FullName] = 1;
                continue;
            }

            foreach (MethodBase method in methods)
            {
                if (method.IsAbstract || method.ContainsGenericParameters)
                {
                    continue;
                }

                try
                {
                    method.MethodHandle.GetFunctionPointer();
                    ok++;
                }
                catch (Exception e)
                {
                    if (e is MissingMethodException || e is MissingFieldException || e is InvalidProgramException)
                    {
                        _failed++;
                    }

                    problems[e.GetType().Name + ": " + e.Message.Split('\n')[0] + "  @ " + type.FullName + "." + method.Name] = 1;
                }
            }
        }

        Console.WriteLine("compiled: " + ok + ", could not be compiled here: " + problems.Count);
        foreach (string key in problems.Keys)
        {
            Console.WriteLine("  " + (key.Length > 220 ? key.Substring(0, 220) : key));
        }

        return _failed == 0 ? 0 : 1;
    }
}
