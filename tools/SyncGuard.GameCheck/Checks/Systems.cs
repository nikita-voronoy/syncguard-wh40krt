using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Kingmaker.Blueprints;
using Kingmaker.Blueprints.Area;
using Kingmaker.ElementsSystem.ContextData;
using Kingmaker.RuleSystem.Rules;
using Kingmaker.UnitLogic;

internal static partial class Program
{
    private static void VirtualPosition(Assembly mod)
    {
        Console.WriteLine("sim.virtual-pos");
        const BindingFlags any = BindingFlags.NonPublic | BindingFlags.Static;
        Type fix = mod.GetType("SyncGuard.Fixes.VirtualPositionFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null), "installs on simulation ticks, starship hit-location, VirtualPositionController, charge cache and single-node blocker");

        MethodInfo setHologram = AccessTools.DeclaredPropertySetter(
            typeof(Kingmaker.UnitLogic.UnitPredictionManager),
            nameof(Kingmaker.UnitLogic.UnitPredictionManager.RealHologramPosition));
        MethodInfo enterSim = fix.GetMethod("EnterSimStep", any);
        MethodInfo leaveSim = fix.GetMethod("LeaveSimStep", any);
        MethodInfo beforeHit = fix.GetMethod("BeforeStarshipHitLocation", any);
        MethodInfo finallyHit = fix.GetMethod("FinallyStarshipHitLocation", any);
        MethodInfo beforePartial = fix.GetMethod("BeforeFindPartialCachedPath", any);
        MethodInfo beforeBlock = fix.GetMethod("BeforeBlockerBlock", any);
        Type stateType = fix.GetNestedType("HologramState", BindingFlags.NonPublic);

        var pos = new UnityEngine.Vector3(12f, 0f, 34f);
        setHologram.Invoke(null, new object[] { (UnityEngine.Vector3?)pos });

        fix.GetMethod("SetActive").Invoke(null, new object[] { true });
        object[] uiState = { Activator.CreateInstance(stateType) };
        beforeHit.Invoke(null, uiState);
        Expect(Kingmaker.UnitLogic.UnitPredictionManager.RealHologramPosition == pos,
            "outside simulation steps UI hover predictions still see RealHologramPosition");

        enterSim.Invoke(null, null);
        try
        {
            object[] simState = { Activator.CreateInstance(stateType) };
            beforeHit.Invoke(null, simState);
            bool clearedInSim = !Kingmaker.UnitLogic.UnitPredictionManager.RealHologramPosition.HasValue;
            finallyHit.Invoke(null, new object[] { null, simState[0] });
            Expect(clearedInSim && Kingmaker.UnitLogic.UnitPredictionManager.RealHologramPosition == pos,
                "inside a simulation step RealHologramPosition is masked to null and restored afterwards");
        }
        finally
        {
            leaveSim.Invoke(null, new object[] { null });
            setHologram.Invoke(null, new object[] { null });
        }

        object[] partialArgs = { null };
        bool runPartialWhenOn = (bool)beforePartial.Invoke(null, partialArgs);
        Expect(!runPartialWhenOn && partialArgs[0] == null, "FindPartialCachedPath is bypassed so charge paths are never sliced across different targets");

        var crowdUnit = (Kingmaker.Mechanics.Entities.LightweightUnitEntity)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.Mechanics.Entities.LightweightUnitEntity));
        var realUnit = (Kingmaker.EntitySystem.Entities.UnitEntity)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.EntitySystem.Entities.UnitEntity));
        var crowdBlocker = new Kingmaker.Pathfinding.WarhammerSingleNodeBlocker(crowdUnit);
        var realBlocker = new Kingmaker.Pathfinding.WarhammerSingleNodeBlocker(realUnit);
        var dummyNode = (Pathfinding.GraphNode)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.Pathfinding.CustomGridNode));
        Expect(!(bool)beforeBlock.Invoke(null, new object[] { crowdBlocker, dummyNode })
            && (bool)beforeBlock.Invoke(null, new object[] { realBlocker, dummyNode }),
            "decorative LightweightUnitEntity crowd blockers are skipped while real combat units block normally");

        Patches overwatchPatches = Harmony.GetPatchInfo(
            AccessTools.DeclaredMethod(typeof(Kingmaker.Controllers.Units.OverwatchController), nameof(Kingmaker.Controllers.Units.OverwatchController.Tick)));
        Expect(overwatchPatches != null && overwatchPatches.Prefixes.Count > 0 && overwatchPatches.Finalizers.Count > 0,
            "OverwatchController.Tick is bracketed as a simulation step");

        fix.GetMethod("SetActive").Invoke(null, new object[] { false });
    }

    private static void AreaTransition(Assembly mod)
    {
        Console.WriteLine("sync.area-transition");
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Type fix = mod.GetType("SyncGuard.Fixes.AreaTransitionFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null), "installs on AreaTransitionGroupCommand.OnAction, CutscenePlayerData.CheckIsAnyAnchorActive and SleepingUnitsController.ShouldBeSleeping");

        var unit = (Kingmaker.EntitySystem.Entities.UnitEntity)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.EntitySystem.Entities.UnitEntity));
        FieldInfo fogField = typeof(Kingmaker.EntitySystem.Entities.Base.Entity).GetField("m_IsInFogOfWar", any);
        FieldInfo inGameField = typeof(Kingmaker.EntitySystem.Entities.Base.Entity).GetField("m_IsInGame", any);
        FieldInfo idField = typeof(Kingmaker.EntitySystem.Entities.Base.Entity).GetField("<UniqueId>k__BackingField", any);
        idField.SetValue(unit, "probe-anchor-unit");
        unit.Proxy = new Kingmaker.EntitySystem.Entities.Base.EntityServiceProxy("probe-anchor-unit") { Entity = unit };
        inGameField.SetValue(unit, true);
        unit.IsInCameraFrustumDeterministic = true;
        fogField.SetValue(unit, true);

        MethodInfo beforeSleep = fix.GetMethod("BeforeShouldBeSleeping", BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo finallySleep = fix.GetMethod("FinallyShouldBeSleeping", BindingFlags.NonPublic | BindingFlags.Static);
        Type fogStateType = fix.GetNestedType("FogState", BindingFlags.NonPublic);

        fix.GetMethod("SetActive").Invoke(null, new object[] { false });
        object[] offState = { unit, Activator.CreateInstance(fogStateType) };
        beforeSleep.Invoke(null, offState);
        Expect((bool)fogField.GetValue(unit), "when inactive m_IsInFogOfWar is untouched");

        fix.GetMethod("SetActive").Invoke(null, new object[] { true });
        object[] onState = { unit, Activator.CreateInstance(fogStateType) };
        beforeSleep.Invoke(null, onState);
        bool awakeDuringCheck = !(bool)fogField.GetValue(unit);
        finallySleep.Invoke(null, new object[] { unit, null, onState[1] });
        Expect(awakeDuringCheck && (bool)fogField.GetValue(unit),
            "during ShouldBeSleeping an on-camera unit ignores stale local GPU m_IsInFogOfWar and restores it right after");

        var offScreenUnit = (Kingmaker.Mechanics.Entities.LightweightUnitEntity)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.Mechanics.Entities.LightweightUnitEntity));
        idField.SetValue(offScreenUnit, "probe-offscreen-unit");
        offScreenUnit.Proxy = new Kingmaker.EntitySystem.Entities.Base.EntityServiceProxy("probe-offscreen-unit") { Entity = offScreenUnit };
        inGameField.SetValue(offScreenUnit, true);
        offScreenUnit.IsInCameraFrustumDeterministic = false;
        fogField.SetValue(offScreenUnit, false);
        object[] offCamState = { offScreenUnit, Activator.CreateInstance(fogStateType) };
        beforeSleep.Invoke(null, offCamState);
        bool sleepingDuringCheck = (bool)fogField.GetValue(offScreenUnit);
        finallySleep.Invoke(null, new object[] { offScreenUnit, null, offCamState[1] });
        Expect(sleepingDuringCheck && !(bool)fogField.GetValue(offScreenUnit),
            "during ShouldBeSleeping an off-camera out-of-range unit ignores a local FoW-disable override and restores it right after");

        var player = (Kingmaker.AreaLogic.Cutscenes.CutscenePlayerData)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.AreaLogic.Cutscenes.CutscenePlayerData));
        typeof(Kingmaker.AreaLogic.Cutscenes.CutscenePlayerData).GetField("Anchors", any)
            .SetValue(player, new List<Kingmaker.EntitySystem.Entities.Base.EntityRef> { new Kingmaker.EntitySystem.Entities.Base.EntityRef(unit) });
        MethodInfo beforeAnchor = fix.GetMethod("BeforeCheckIsAnyAnchorActive", BindingFlags.NonPublic | BindingFlags.Static);
        object[] anchorArgs = { player, false };
        bool runOrigAnchor = (bool)beforeAnchor.Invoke(null, anchorArgs);
        Expect(!runOrigAnchor && (bool)anchorArgs[1],
            "CheckIsAnyAnchorActive treats an on-camera anchor as active even when local GPU m_IsInFogOfWar is true");

        typeof(Kingmaker.AreaLogic.Cutscenes.CutscenePlayerData).GetField("Anchors", any)
            .SetValue(player, new List<Kingmaker.EntitySystem.Entities.Base.EntityRef> { new Kingmaker.EntitySystem.Entities.Base.EntityRef(offScreenUnit) });
        object[] offAnchorArgs = { player, true };
        bool runOrigOffAnchor = (bool)beforeAnchor.Invoke(null, offAnchorArgs);
        Expect(!runOrigOffAnchor && !(bool)offAnchorArgs[1],
            "CheckIsAnyAnchorActive treats an off-camera out-of-range anchor as inactive even when local FoW was forced false");

        var locator = (Kingmaker.View.LocatorEntity)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.View.LocatorEntity));
        idField.SetValue(locator, "probe-locator-anchor");
        locator.Proxy = new Kingmaker.EntitySystem.Entities.Base.EntityServiceProxy("probe-locator-anchor") { Entity = locator };
        inGameField.SetValue(locator, true);
        locator.IsInCameraFrustumDeterministic = false;
        typeof(Kingmaker.AreaLogic.Cutscenes.CutscenePlayerData).GetField("Anchors", any)
            .SetValue(player, new List<Kingmaker.EntitySystem.Entities.Base.EntityRef> { new Kingmaker.EntitySystem.Entities.Base.EntityRef(locator) });
        object[] locatorArgs = { player, false };
        bool runOrigLocator = (bool)beforeAnchor.Invoke(null, locatorArgs);
        Expect(!runOrigLocator && (bool)locatorArgs[1],
            "CheckIsAnyAnchorActive keeps non-FoW anchors (LocatorEntity, IsAffectedByFogOfWar == false) active even off-camera");

        fix.GetMethod("SetActive").Invoke(null, new object[] { false });
    }

    private static void EntityReveal(Assembly mod)
    {
        Console.WriteLine("sim.entity-reveal");
        const BindingFlags any = BindingFlags.NonPublic | BindingFlags.Static;
        Type fix = mod.GetType("SyncGuard.Fixes.EntityRevealFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null),
            "installs on EntityVisibilityForPlayerController.Update");

        var unit = (Kingmaker.Mechanics.Entities.LightweightUnitEntity)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.Mechanics.Entities.LightweightUnitEntity));
        FieldInfo fogField = typeof(Kingmaker.EntitySystem.Entities.Base.Entity).GetField("m_IsInFogOfWar", any | BindingFlags.Instance);
        MethodInfo before = fix.GetMethod("BeforeUpdate", any);
        MethodInfo finallyUpdate = fix.GetMethod("FinallyUpdate", any);
        Type stateType = fix.GetNestedType("FogState", BindingFlags.NonPublic);

        fix.GetMethod("SetActive").Invoke(null, new object[] { false });
        unit.IsInCameraFrustumDeterministic = false;
        fogField.SetValue(unit, false);
        object[] offState = { unit, Activator.CreateInstance(stateType) };
        before.Invoke(null, offState);
        Expect(!(bool)fogField.GetValue(unit), "when inactive m_IsInFogOfWar is untouched");

        fix.GetMethod("SetActive").Invoke(null, new object[] { true });
        object[] staleState = { unit, Activator.CreateInstance(stateType) };
        before.Invoke(null, staleState);
        bool maskedToFog = (bool)fogField.GetValue(unit);
        finallyUpdate.Invoke(null, new object[] { unit, null, staleState[1] });
        Expect(maskedToFog && !(bool)fogField.GetValue(unit),
            "off-camera out-of-range entity ignores stale local fog=false while deciding visibility and restores it right after");

        unit.IsInCameraFrustumDeterministic = true;
        fogField.SetValue(unit, true);
        object[] onCamState = { unit, Activator.CreateInstance(stateType) };
        before.Invoke(null, onCamState);
        bool maskedToClear = !(bool)fogField.GetValue(unit);
        finallyUpdate.Invoke(null, new object[] { unit, null, onCamState[1] });
        Expect(maskedToClear && (bool)fogField.GetValue(unit),
            "on-camera entity ignores stale local fog=true while deciding visibility and restores it right after");
        fix.GetMethod("SetActive").Invoke(null, new object[] { false });
    }

    private static void SpaceCombatSkip(Assembly mod)
    {
        Console.WriteLine("space.skip-combat");
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Type fix = mod.GetType("SyncGuard.Fixes.SpaceCombatSkipFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null),
            "installs on SignalGameCommand.ExecuteInternal, TurnController.Tick, AiBrainController.Tick and MeteorStreamController.Tick");

        MethodInfo beforeSignal = fix.GetMethod("BeforeSignalExecute", BindingFlags.NonPublic | BindingFlags.Static);
        uint autoWinKey = (uint)fix.GetField("AutoWinSignalKey", any).GetValue(null);
        uint fightKey = (uint)fix.GetField("FightSignalKey", any).GetValue(null);

        var ordinarySignal = new Kingmaker.GameCommands.SignalGameCommand(1u);
        var autoWinSignal = new Kingmaker.GameCommands.SignalGameCommand(autoWinKey);
        var fightSignal = new Kingmaker.GameCommands.SignalGameCommand(fightKey);
        Expect((bool)beforeSignal.Invoke(null, new object[] { ordinarySignal }),
            "ordinary SignalGameCommand keys pass straight through to SignalService");
        Expect(!(bool)beforeSignal.Invoke(null, new object[] { autoWinSignal })
            && !(bool)beforeSignal.Invoke(null, new object[] { fightSignal }),
            "magic AutoWinSignalKey and FightSignalKey are intercepted cleanly before SignalService");

        Expect(AccessTools.PropertyGetter(typeof(Kingmaker.Controllers.TurnBased.TurnController), nameof(Kingmaker.Controllers.TurnBased.TurnController.CombatRound)) != null,
            "TurnController.CombatRound per-battle round counter exists");

        var survival = (Kingmaker.AreaLogic.TimeSurvival.TimeSurvival)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.AreaLogic.TimeSurvival.TimeSurvival));
        typeof(Kingmaker.AreaLogic.TimeSurvival.TimeSurvival).GetField("<RoundsLeft>k__BackingField", any).SetValue(survival, 5);
        var roundsRef = (AccessTools.FieldRef<Kingmaker.AreaLogic.TimeSurvival.TimeSurvival, int>)
            fix.GetField("_roundsLeftField", any).GetValue(null);
        roundsRef(survival) = 0;
        Expect(survival.RoundsLeft == 0, "TimeSurvival.RoundsLeft backing field ref clears survival countdown cleanly");
    }

    private static void ErrorPath(Assembly mod)
    {
        Console.WriteLine("sim.error-path");
        const BindingFlags any = BindingFlags.NonPublic | BindingFlags.Static;
        Type fix = mod.GetType("SyncGuard.Fixes.ErrorPathFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null), "installs on UnitMovementAgentBase.StartMovingWithPath");

        MethodInfo after = fix.GetMethod("AfterStartMoving", any);
        FieldInfo emptyField = fix.GetField("EmptyPoints", any);
        var empty = (List<UnityEngine.Vector3>)emptyField.GetValue(null);
        var errPath = Kingmaker.Pathfinding.ForcedPath.ErrorPath;
        Expect(errPath != null && errPath.error && errPath.vectorPath == null, "ForcedPath.ErrorPath starts with error=true and vectorPath=null");
        errPath.vectorPath = empty;
        after.Invoke(null, new object[] { null, errPath, true });
        Expect(errPath.vectorPath == null, "finalizer restores ForcedPath.ErrorPath.vectorPath back to null");
    }

    private static void VendorStart(Assembly mod)
    {
        Console.WriteLine("sync.vendor-start");
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Type fix = mod.GetType("SyncGuard.Fixes.VendorStartSyncFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null),
            "installs on FactionVendorInformationVM.StartTrade and StartTradingGameCommand..ctor");

        FieldInfo sInstanceField = typeof(Kingmaker.Game).GetField("s_Instance", any);
        object prevInstance = sInstanceField.GetValue(null);

        var game = (Kingmaker.Game)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.Game));
        var queue = new Kingmaker.GameCommands.GameCommandQueue();
        var state = (Kingmaker.EntitySystem.PersistentState)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(
            typeof(Kingmaker.EntitySystem.PersistentState));
        var areaState = (Kingmaker.EntitySystem.AreaPersistentState)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(
            typeof(Kingmaker.EntitySystem.AreaPersistentState));
        typeof(Kingmaker.EntitySystem.AreaPersistentState).GetField("Settings", any)
            .SetValue(areaState, new Kingmaker.EntitySystem.RuntimeAreaSettings());
        state.LoadedAreaState = areaState;
        typeof(Kingmaker.Game).GetField("GameCommandQueue", any).SetValue(game, queue);
        typeof(Kingmaker.Game).GetField("State", any).SetValue(game, state);

        var vm = (Kingmaker.Code.UI.MVVM.VM.ServiceWindows.CharacterInfo.Sections.FactionsReputation.FactionVendorInformationVM)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(
                typeof(Kingmaker.Code.UI.MVVM.VM.ServiceWindows.CharacterInfo.Sections.FactionsReputation.FactionVendorInformationVM));

        try
        {
            sInstanceField.SetValue(null, game);

            fix.GetMethod("SetActive").Invoke(null, new object[] { false });
            vm.StartTrade();
            Expect(queue.ContainsCommand<Kingmaker.GameCommands.StartTradingGameCommand>(c => !c.IsSynchronized),
                "outside a room FactionVendorInformationVM.StartTrade queues local-only StartTradingGameCommand when CapitalPartyMode is false");
            var cmdOff = new Kingmaker.GameCommands.StartTradingGameCommand(null, isSynchronized: false);
            Expect(!cmdOff.IsSynchronized, "outside a room StartTradingGameCommand(isSynchronized: false) stays local-only");

            queue.Clear();
            fix.GetMethod("SetActive").Invoke(null, new object[] { true });
            vm.StartTrade();
            Expect(queue.ContainsCommand<Kingmaker.GameCommands.StartTradingGameCommand>(c => c.IsSynchronized),
                "in a room FactionVendorInformationVM.StartTrade queues synchronized StartTradingGameCommand when CapitalPartyMode is false");
            var cmdOn = new Kingmaker.GameCommands.StartTradingGameCommand(null, isSynchronized: false);
            Expect(cmdOn.IsSynchronized, "in a room StartTradingGameCommand promotes isSynchronized to true");
        }
        finally
        {
            fix.GetMethod("SetActive").Invoke(null, new object[] { false });
            sInstanceField.SetValue(null, prevInstance);
        }
    }

    private static void CheckAreaScanBounds(Type fix, FieldInfo cachedPtr)
    {
        // The embedded Mono has no Unity scene or physics engine. Use the game's bounds objects,
        // with the cabin outside the bridge's physics region as in a multi-part ship area.
        BlueprintAreaPart Part(float x)
        {
            var part = (BlueprintAreaPart)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(BlueprintAreaPart));
            part.Bounds = (AreaPartBounds)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(AreaPartBounds));
            cachedPtr.SetValue(part.Bounds, new IntPtr(1));
            part.Bounds.DefaultBounds = new UnityEngine.Bounds(
                new UnityEngine.Vector3(x, 0, 0), new UnityEngine.Vector3(60, 20, 60));
            return part;
        }

        MethodInfo scan = fix.GetMethod("ScanBounds", BindingFlags.NonPublic | BindingFlags.Static);
        UnityEngine.Bounds? Region(params BlueprintAreaPart[] parts) =>
            (UnityEngine.Bounds?)scan.Invoke(null, new object[] { parts });

        BlueprintAreaPart bridge = Part(0);
        BlueprintAreaPart cabin = Part(135);
        BlueprintAreaPart destroyed = Part(500);
        cachedPtr.SetValue(destroyed.Bounds, IntPtr.Zero);
        Expect(!Region(null, destroyed).HasValue, "missing and unloaded parts supply no physics region");
        Expect(Region(cabin).Value.Equals(cabin.Bounds.MaxBounds), "a lone offset part does not expand to world zero");
        UnityEngine.Bounds combined = Region(bridge, cabin, destroyed).Value;
        Expect(combined.min.x == -30 && combined.max.x == 165 && combined.min.z == -30 && combined.max.z == 30,
            "the scan covers the bridge and cabin floor (143.78, 0, -14.21) before the first part switch");
        Expect(Region(cabin, null, bridge).Value.Equals(combined), "entering through the cabin covers the same two parts");
    }

    private static void AreaEffectPattern(Assembly mod)
    {
        Console.WriteLine("sim.area-effect-pattern");
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Type fix = mod.GetType("SyncGuard.Fixes.AreaEffectPatternFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null),
            "installs on SceneLoader.ScanNavMesh, GraphUpdateRouter.OnEnable, CustomGridGraph.UpdateAreaInit, DestructibleEntityView.ChangeStage, AreaEffectsController.Tick, AreaEffectEntity.UpdateViewAndUnits and AreaEffectView.UpdatePatternIfNecessary");

        FieldInfo cachedPtrField = typeof(UnityEngine.Object).GetField("m_CachedPtr", any);
        CheckAreaScanBounds(fix, cachedPtrField);
        Type devType = typeof(Kingmaker.View.Mechanics.Entities.DestructibleEntityView);
        var dev = (Kingmaker.View.Mechanics.Entities.DestructibleEntityView)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(devType);
        FieldInfo swapsField = devType.GetField("m_PendingVisualSwaps", any);
        FieldInfo stageField = devType.GetField("m_PendingNavmeshStage", any);
        MethodInfo afterChangeStage = fix.GetMethod("AfterChangeStage", BindingFlags.NonPublic | BindingFlags.Static);

        Type aeViewType = typeof(Kingmaker.View.MapObjects.AreaEffectView);
        var aeView = (Kingmaker.View.MapObjects.AreaEffectView)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(aeViewType);
        FieldInfo radiusField = aeViewType.GetField("m_LastAppliedPatternRadius", any);

        PropertyInfo epochProp = fix.GetProperty("CurrentGraphEpoch", any);
        MethodInfo onGraphsUpdated = fix.GetMethod("OnGraphsUpdated", BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo beforeUpdatePattern = fix.GetMethod("BeforeUpdatePattern", BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo afterUpdatePattern = fix.GetMethod("AfterUpdatePattern", BindingFlags.NonPublic | BindingFlags.Static);
        FieldInfo shapeField = typeof(Kingmaker.View.MapObjects.AreaEffectView).GetField("m_Shape", any);
        FieldInfo patternNodeField = typeof(Kingmaker.View.MapObjects.SriptZones.ScriptZonePattern).GetField("m_PatternApplicationNode", any);
        object allAreaShape = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(
            typeof(Kingmaker.View.MapObjects.SriptZones.ScriptZoneAllArea));
        object scriptZoneShape = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(
            typeof(Kingmaker.View.MapObjects.SriptZones.ScriptZonePattern));

        try
        {
            fix.GetMethod("SetActive").Invoke(null, new object[] { true });
            swapsField.SetValue(dev, 2);
            stageField.SetValue(dev, null);
            cachedPtrField.SetValue(dev, IntPtr.Zero);
            afterChangeStage.Invoke(null, new object[] { dev, true });
            Expect((int)swapsField.GetValue(dev) == 2,
                "destroyed DestructibleEntityView (m_CachedPtr == 0) is skipped safely");

            cachedPtrField.SetValue(dev, new IntPtr(1));
            fix.GetMethod("SetActive").Invoke(null, new object[] { false });
            afterChangeStage.Invoke(null, new object[] { dev, true });
            Expect((int)swapsField.GetValue(dev) == 2, "outside an active session pending visual navmesh swap is untouched");

            fix.GetMethod("SetActive").Invoke(null, new object[] { true });
            afterChangeStage.Invoke(null, new object[] { dev, true });
            Expect((int)swapsField.GetValue(dev) == 0 && stageField.GetValue(dev) == null,
                "when active pending visual navmesh swap is cleared and applied immediately without waiting for Task.Delay");

            radiusField.SetValue(aeView, 30);
            cachedPtrField.SetValue(aeView, IntPtr.Zero);
            int epochBefore = (int)epochProp.GetValue(null);
            onGraphsUpdated.Invoke(null, new object[] { null });
            int epochAfter = (int)epochProp.GetValue(null);
            Expect(epochAfter != epochBefore, "OnGraphsUpdated advances CurrentGraphEpoch when active");

            object[] destroyedArgs = { aeView, false };
            beforeUpdatePattern.Invoke(null, destroyedArgs);
            Expect(!(bool)destroyedArgs[1] && (int)radiusField.GetValue(aeView) == 30,
                "destroyed AreaEffectView (m_CachedPtr == 0) is skipped safely");

            cachedPtrField.SetValue(aeView, new IntPtr(1));
            radiusField.SetValue(aeView, 30);
            shapeField.SetValue(aeView, allAreaShape);
            object[] allAreaArgs = { aeView, false };
            beforeUpdatePattern.Invoke(null, allAreaArgs);
            Expect(!(bool)allAreaArgs[1] && (int)radiusField.GetValue(aeView) == 30,
                "BeforeUpdatePattern leaves ScriptZoneAllArea effects untouched instead of retrying every call");

            shapeField.SetValue(aeView, scriptZoneShape);
            object[] liveArgs = { aeView, false };
            beforeUpdatePattern.Invoke(null, liveArgs);
            Expect((bool)liveArgs[1] && (int)radiusField.GetValue(aeView) == int.MinValue,
                "BeforeUpdatePattern resets m_LastAppliedPatternRadius on live ScriptZonePattern view when graph epoch changes");

            cachedPtrField.SetValue(scriptZoneShape, new IntPtr(1));
            patternNodeField.SetValue(scriptZoneShape, System.Runtime.Serialization.FormatterServices.GetUninitializedObject(
                typeof(Kingmaker.Pathfinding.CustomGridNode)));
            afterUpdatePattern.Invoke(null, new object[] { aeView, true });
            radiusField.SetValue(aeView, 30);
            object[] appliedArgs = { aeView, false };
            beforeUpdatePattern.Invoke(null, appliedArgs);
            Expect(!(bool)appliedArgs[1] && (int)radiusField.GetValue(aeView) == 30,
                "AfterUpdatePattern marks the graph epoch applied once the pattern has an application node");

            onGraphsUpdated.Invoke(null, new object[] { null });
            patternNodeField.SetValue(scriptZoneShape, null);
            object[] firstAttemptArgs = { aeView, false };
            beforeUpdatePattern.Invoke(null, firstAttemptArgs);
            object[] repeatAttemptArgs = { aeView, false };
            beforeUpdatePattern.Invoke(null, repeatAttemptArgs);
            Expect((bool)firstAttemptArgs[1] && !(bool)repeatAttemptArgs[1],
                "BeforeUpdatePattern does not force another rebuild in the same epoch after a failed attempt");
        }
        finally
        {
            fix.GetMethod("SetActive").Invoke(null, new object[] { false });
        }
    }
}
