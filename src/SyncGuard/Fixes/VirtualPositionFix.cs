using System;
using System.Reflection;
using HarmonyLib;
using Kingmaker;
using Kingmaker.AI;
using Kingmaker.Controllers;
using Kingmaker.Controllers.TurnBased;
using Kingmaker.Controllers.Units;
using Kingmaker.ElementsSystem.ContextData;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.GameCommands;
using Kingmaker.Mechanics.Entities;
using Kingmaker.Networking;
using Kingmaker.Pathfinding;
using Kingmaker.PubSubSystem.Core;
using Kingmaker.RuleSystem.Rules.Starships;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Abilities.Components.TargetCheckers;
using Kingmaker.UnitLogic.Commands;
using Kingmaker.UnitLogic.Commands.Base;
using Kingmaker.View;
using Pathfinding;
using SyncGuard.Core;
using UnityEngine;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// Isolates deterministic combat simulation from local mouse-hover UI predictions, broken cross-target
    /// charge path slicing, and non-serialized decorative crowd blockers:
    ///
    /// <list type="number">
    ///   <item><see cref="RuleStarshipCalculateHitLocation.OnTrigger"/> reads the static UI hover field
    ///     <see cref="UnitPredictionManager.RealHologramPosition"/> whenever any player has a move hologram
    ///     on screen, shifting starship hit sectors (Fore/Port/Starboard/Aft) during real firing.</item>
    ///   <item><see cref="VirtualPositionController"/> and
    ///     <see cref="AbilityTargetEmptyCell.IsVirtualPositionBlockingCell"/> expose each machine's local,
    ///     unsynchronized mouse-hover <c>VirtualPosition</c> and <c>VirtualRotation</c> during simulation
    ///     command and ability validation.</item>
    ///   <item><c>TurnBasedPathfindingService.FindPartialCachedPath</c> slices an earlier cached
    ///     <see cref="WarhammerPathCharge"/> computed for a different hovered cell or target entity
    ///     without re-evaluating <c>WarhammerPathChargeMetricCostProvider</c> for the actual destination,
    ///     making charge path nodes depend on where the player swept the mouse before clicking.</item>
    ///   <item><see cref="WarhammerSingleNodeBlocker.Block"/> registers non-serialized decorative
    ///     <see cref="LightweightUnitEntity"/> crowd actors into <see cref="WarhammerBlockManager"/> as
    ///     <c>BlockType.Enemy</c>.</item>
    /// </list>
    ///
    /// Negotiated across all players so every machine switches together at load time while keeping UI
    /// hover previews and exact-destination path caching active outside simulation steps.
    /// </summary>
    internal static class VirtualPositionFix
    {
        public const string Id = "sim.virtual-pos/1";

        private struct HologramState
        {
            public bool Masked;
            public Vector3? Saved;
        }

        private static bool _active;

        [ThreadStatic]
        private static int _simStepDepth;

        private static Action<Vector3?>? _setRealHologramPosition;

        private static bool InSimulationStep =>
            _simStepDepth > 0
            || ContextData<GameCommandContext>.Current
            || ContextData<UnitCommandContext>.Current;

        public static bool Install()
        {
            MethodInfo? hologramSetter = AccessTools.DeclaredPropertySetter(
                typeof(UnitPredictionManager),
                nameof(UnitPredictionManager.RealHologramPosition));
            if (hologramSetter == null)
            {
                Log.Warn("[" + Id + "] UnitPredictionManager.RealHologramPosition setter not found; the fix stays off.");
                return false;
            }

            try
            {
                _setRealHologramPosition = (Action<Vector3?>)Delegate.CreateDelegate(typeof(Action<Vector3?>), hologramSetter);
            }
            catch (Exception e)
            {
                Log.Warn("[" + Id + "] could not bind RealHologramPosition setter (" + e.Message + "); the fix stays off.");
                return false;
            }

            MethodInfo? enterStep = AccessTools.Method(typeof(VirtualPositionFix), nameof(EnterSimStep));
            MethodInfo? leaveStep = AccessTools.Method(typeof(VirtualPositionFix), nameof(LeaveSimStep));

            MethodInfo? abilityTick =
                AccessTools.DeclaredMethod(typeof(AbilityExecutionController), "Kingmaker.Controllers.Interfaces.IControllerTick.Tick")
                ?? AccessTools.DeclaredMethod(typeof(AbilityExecutionController), "Tick");
            MethodInfo? moveTick =
                AccessTools.DeclaredMethod(typeof(UnitMoveController), "Kingmaker.Controllers.Interfaces.IControllerTick.Tick")
                ?? AccessTools.DeclaredMethod(typeof(UnitMoveController), "Tick");

            bool scopes =
                SafePatcher.PrefixAndFinalizer(Id, AccessTools.DeclaredMethod(typeof(GameCommandQueue), nameof(GameCommandQueue.Tick)), enterStep, leaveStep)
                && SafePatcher.PrefixAndFinalizer(Id, AccessTools.DeclaredMethod(typeof(UnitCommandBuffer), nameof(UnitCommandBuffer.Tick)), enterStep, leaveStep)
                && SafePatcher.PrefixAndFinalizer(Id, AccessTools.DeclaredMethod(typeof(UnitCommandController), "TickOnUnit"), enterStep, leaveStep)
                && SafePatcher.PrefixAndFinalizer(Id, abilityTick, enterStep, leaveStep)
                && SafePatcher.PrefixAndFinalizer(Id, AccessTools.DeclaredMethod(typeof(TurnController), nameof(TurnController.Tick)), enterStep, leaveStep)
                && SafePatcher.PrefixAndFinalizer(Id, AccessTools.DeclaredMethod(typeof(AiBrainController), nameof(AiBrainController.Tick)), enterStep, leaveStep)
                && SafePatcher.PrefixAndFinalizer(Id, AccessTools.DeclaredMethod(typeof(OverwatchController), nameof(OverwatchController.Tick)), enterStep, leaveStep)
                && SafePatcher.PrefixAndFinalizer(Id, AccessTools.DeclaredMethod(typeof(BuffsController), nameof(BuffsController.Tick)), enterStep, leaveStep)
                && SafePatcher.PrefixAndFinalizer(Id, AccessTools.DeclaredMethod(typeof(AreaEffectsController), nameof(AreaEffectsController.Tick)), enterStep, leaveStep)
                && SafePatcher.PrefixAndFinalizer(Id, moveTick, enterStep, leaveStep);

            bool hitLoc = SafePatcher.PrefixAndFinalizer(
                Id,
                AccessTools.DeclaredMethod(typeof(RuleStarshipCalculateHitLocation), nameof(RuleStarshipCalculateHitLocation.OnTrigger), new[] { typeof(RulebookEventContext) }),
                AccessTools.Method(typeof(VirtualPositionFix), nameof(BeforeStarshipHitLocation)),
                AccessTools.Method(typeof(VirtualPositionFix), nameof(FinallyStarshipHitLocation)));

            bool tryVirtPos = SafePatcher.Prefix(
                Id,
                AccessTools.DeclaredMethod(typeof(VirtualPositionController), nameof(VirtualPositionController.TryGetVirtualPosition), new[] { typeof(MechanicEntity), typeof(Vector3).MakeByRefType() }),
                AccessTools.Method(typeof(VirtualPositionFix), nameof(BeforeTryGetVirtualPosition)));

            bool virtRot = SafePatcher.Prefix(
                Id,
                AccessTools.DeclaredMethod(typeof(VirtualPositionController), nameof(VirtualPositionController.GetDesiredRotation), new[] { typeof(MechanicEntity) }),
                AccessTools.Method(typeof(VirtualPositionFix), nameof(BeforeGetDesiredRotation)));

            bool emptyCell = SafePatcher.Prefix(
                Id,
                AccessTools.DeclaredMethod(typeof(AbilityTargetEmptyCell), nameof(AbilityTargetEmptyCell.IsVirtualPositionBlockingCell), new[] { typeof(CustomGridNodeBase) }),
                AccessTools.Method(typeof(VirtualPositionFix), nameof(BeforeIsVirtualPositionBlockingCell)));

            bool partialCharge = SafePatcher.Prefix(
                Id,
                AccessTools.DeclaredMethod(
                    typeof(TurnBasedPathfindingService),
                    "FindPartialCachedPath",
                    new[] { typeof(UnitMovementAgentBase), typeof(Vector3), typeof(Vector3), typeof(bool) }),
                AccessTools.Method(typeof(VirtualPositionFix), nameof(BeforeFindPartialCachedPath)));

            bool crowdBlocker = SafePatcher.Prefix(
                Id,
                AccessTools.DeclaredMethod(typeof(WarhammerSingleNodeBlocker), nameof(WarhammerSingleNodeBlocker.Block), new[] { typeof(GraphNode) }),
                AccessTools.Method(typeof(VirtualPositionFix), nameof(BeforeBlockerBlock)));

            return scopes && hitLoc && tryVirtPos && virtRot && emptyCell && partialCharge && crowdBlocker;
        }

        public static void SetActive(bool active)
        {
            _active = active;
        }

        public static void Reset()
        {
            _active = false;
            _simStepDepth = 0;
        }

        private static void EnterSimStep()
        {
            _simStepDepth++;
        }

        private static Exception? LeaveSimStep(Exception? __exception)
        {
            if (_simStepDepth > 0)
            {
                _simStepDepth--;
            }

            return __exception;
        }

        private static void BeforeStarshipHitLocation(ref HologramState __state)
        {
            if (!_active || !InSimulationStep || _setRealHologramPosition == null)
            {
                return;
            }

            Vector3? current = UnitPredictionManager.RealHologramPosition;
            if (!current.HasValue)
            {
                return;
            }

            __state = new HologramState { Masked = true, Saved = current };
            _setRealHologramPosition(null);
        }

        private static Exception? FinallyStarshipHitLocation(Exception? __exception, HologramState __state)
        {
            if (__state.Masked && _setRealHologramPosition != null)
            {
                _setRealHologramPosition(__state.Saved);
            }

            return __exception;
        }

        private static bool BeforeTryGetVirtualPosition(ref Vector3 virtualPosition, ref bool __result)
        {
            if (!_active || !InSimulationStep)
            {
                return true;
            }

            virtualPosition = Vector3.zero;
            __result = false;
            return false;
        }

        private static bool BeforeGetDesiredRotation(MechanicEntity? entity, ref Vector3 __result)
        {
            if (!_active || !InSimulationStep)
            {
                return true;
            }

            __result = entity != null ? entity.Forward : Vector3.forward;
            return false;
        }

        private static bool BeforeIsVirtualPositionBlockingCell(ref bool __result)
        {
            if (!_active)
            {
                return true;
            }

            if (InSimulationStep
                || (Game.HasInstance && Game.Instance?.VirtualPositionController?.CurrentUnit?.GetCommandsOptional()?.Current != null))
            {
                __result = false;
                return false;
            }

            return true;
        }

        private static bool BeforeFindPartialCachedPath(ref WarhammerPathCharge? __result)
        {
            if (!_active)
            {
                return true;
            }

            __result = null;
            return false;
        }

        private static bool BeforeBlockerBlock(WarhammerSingleNodeBlocker? __instance, GraphNode? node)
        {
            if (!_active || __instance == null || node == null)
            {
                return true;
            }

            return !(__instance.OwnerUnit is LightweightUnitEntity);
        }
    }
}
