using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.Serialization;
using HarmonyLib;
using Kingmaker;
using Kingmaker.Blueprints;
using Kingmaker.Blueprints.Area;
using Kingmaker.Designers.EventConditionActionSystem.ContextData;
using Kingmaker.ElementsSystem.ContextData;
using Kingmaker.EntitySystem.Persistence;
using Kingmaker.GameCommands;
using Kingmaker.GameCommands.Contexts;
using Kingmaker.Networking;

internal static partial class Program
{
    private static bool _playingHost;
    private static BlueprintAreaEnterPoint _hostDestination;

    private static bool SimulatePlayingHost(ref bool __result)
    {
        __result = _playingHost;
        return false;
    }

    private static bool ResolveHostDestination(BlueprintReferenceBase __instance, ref BlueprintScriptableObject __result)
    {
        if (__instance is not BlueprintAreaEnterPointReference)
        {
            return true;
        }

        __result = __instance.Guid == _hostDestination.AssetGuid ? _hostDestination : null;
        return false;
    }

    private static void HostAreaLoad(Assembly mod)
    {
        Console.WriteLine("sync.host-area-load");
        var snapshot = new Kingmaker.Networking.Hash.HashableState
        {
            signalService = new Kingmaker.Signals.SignalService.SignalServiceState { SignalKeyCounter = 9 }
        };
        snapshot.signalService.Signals.AddRange(new uint[] { 6, 7, 8, 9 });
        var lines = new List<string>();
        AccessTools.Method(mod.GetType("SyncGuard.Diagnostics.DesyncObserver", true), "DescribeTravel")
            .Invoke(null, new object[] { lines, snapshot });
        Expect(lines.Count == 1 && lines[0].Contains("signal: 9, pending: 6, 7, 8, 9"),
            "a report can show the last local signal before a peer sends key 10, even without a loaded player");

        Type fix = mod.GetType("SyncGuard.Fixes.HostAreaLoadFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null), "installs on the public Game.LoadArea overload");
        MethodInfo prefix = AccessTools.Method(fix, "BeforeLoadArea");
        MethodInfo active = fix.GetMethod("SetActive");
        var game = (Game)FormatterServices.GetUninitializedObject(typeof(Game));
        var queue = new GameCommandQueue();
        AccessTools.Field(typeof(Game), "GameCommandQueue").SetValue(game, queue);
        _hostDestination = new BlueprintAreaEnterPoint { AssetGuid = "0123456789abcdef0123456789abcdef" };
        var harmony = new Harmony("SyncGuard.GameCheck.HostAreaLoad");
        try
        {
            // Stub only the live session and blueprint lookup. Use the game's actual
            // command factory and queue, without starting the Unity loading coroutine.
            harmony.Patch(AccessTools.Method(fix, "PlayingHost"),
                prefix: new HarmonyMethod(typeof(Program), nameof(SimulatePlayingHost)));
            harmony.Patch(AccessTools.Method(typeof(BlueprintReferenceBase), nameof(BlueprintReferenceBase.GetBlueprint)),
                prefix: new HarmonyMethod(typeof(Program), nameof(ResolveHostDestination)));
            bool RunsLocally(Action callback = null) => (bool)prefix.Invoke(null,
                new object[] { game, _hostDestination, AutoSaveMode.BeforeExit, callback });

            active.Invoke(null, new object[] { true });
            Expect(RunsLocally(), "outside a live co-op host session the original call runs");
            _playingHost = true;
            Expect(RunsLocally(() => { }), "a callback stays with the original call");
            Type tick = mod.GetType("SyncGuard.Core.TickScope", true);
            AccessTools.Method(tick, "Enter").Invoke(null, null);
            try
            {
                Expect(RunsLocally(), "scenario loads during Game.Tick are not redirected");
            }
            finally
            {
                AccessTools.Method(tick, "Leave").Invoke(null, new object[] { null });
            }
            using (ContextData<InteractingUnitData>.Request())
            {
                Expect(RunsLocally(), "scripted interaction actions proceed outside the simulation tick too");
            }
            using (ContextData<GameCommandContext>.Request())
            {
                Expect(RunsLocally(), "executing the synchronized command cannot enqueue it again");
            }
            using (ContextData<UnitCommandContext>.Request())
            {
                Expect(RunsLocally(), "an existing unit command proceeds without redirection");
            }
            Expect(queue.Count == 0 && !RunsLocally() && queue.Count == 1
                && queue.ContainsCommand<LoadAreaGameCommand>(command => command.IsSynchronized
                    && ((BlueprintAreaEnterPointReference)AccessTools.Field(typeof(LoadAreaGameCommand), "m_EnterPoint")
                        .GetValue(command)).Guid == _hostDestination.AssetGuid
                    && (AutoSaveMode)AccessTools.Field(typeof(LoadAreaGameCommand), "m_AutoSaveMode").GetValue(command) == AutoSaveMode.BeforeExit),
                "one host request queues one synchronized load of the requested destination and autosave mode");
            queue.Clear();
            Expect(!RunsLocally() && queue.Count == 0, "a second click in flight cannot queue a duplicate");
            var load = new LoadAreaGameCommand(_hostDestination.ToReference<BlueprintAreaEnterPointReference>(), AutoSaveMode.BeforeExit);
            using (ContextData<GameCommandPlayer>.Request().Setup(load, NetPlayer.Empty))
            {
                Expect(RunsLocally(), "the command executes normally and clears the in-flight request");
            }
            queue.AddCommand(load);
            Expect(!RunsLocally() && queue.Count == 1, "an already scheduled native load is not duplicated");
            queue.Clear();
            var missing = new BlueprintAreaEnterPoint { AssetGuid = "00000000000000000000000000000000" };
            Expect(!(bool)prefix.Invoke(null, new object[] { game, missing, AutoSaveMode.None, null }) && queue.Count == 0,
                "an unresolvable destination cannot start a host-only load");
            Expect(!RunsLocally() && queue.Count == 1, "a failed command does not suppress the next valid request");
            queue.Clear();
            active.Invoke(null, new object[] { false });
            Expect(RunsLocally(), "disabled repair leaves the host window alone");
            active.Invoke(null, new object[] { true });
            Expect(!RunsLocally() && queue.Count == 1, "leaving a room clears the pending request");
        }
        finally
        {
            active.Invoke(null, new object[] { false });
            harmony.UnpatchAll(harmony.Id);
            _hostDestination = null;
            _playingHost = false;
        }
    }
}
