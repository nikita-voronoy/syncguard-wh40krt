using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Kingmaker;
using Kingmaker.Blueprints.Area;
using Kingmaker.Controllers;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Persistence.Scenes;
using Kingmaker.Enums;
using Kingmaker.Pathfinding;
using Kingmaker.UnitLogic.Abilities.Blueprints;
using Kingmaker.View.MapObjects;
using Kingmaker.View.MapObjects.SriptZones;
using Kingmaker.View.Mechanics.Entities;
using Pathfinding;
using SyncGuard.Core;
using UnityEngine;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// Area-effect patterns (e.g. Bloodletter <c>ManifestationMomentum_AbilityAreaEffect</c>) trace LoS
    /// through <see cref="CustomGridGraph"/>, whose cover tags and walkability come from destructible cover
    /// <see cref="GridNavmeshModifier"/>s. Five timing and stale-cache defects make peers disagree on
    /// <see cref="ScriptZonePattern"/> and <c>AreaEffectEntity.m_UnitsInside</c>:
    ///
    ///   1. <see cref="SceneLoader.ScanNavMesh"/> runs before <c>MatchLightAndAudioScenesCoroutine</c> updates
    ///      <see cref="Physics.RebuildBroadphaseRegions"/> for the incoming area's bounds;
    ///   2. <see cref="GraphUpdateRouter"/> queues updates in <c>ScheduledGuos</c>/<c>Disabled</c> until a
    ///      render <c>Update()</c>, and reads reactivated <see cref="GridNavmeshModifier"/> colliders without
    ///      toggling colliders or calling <see cref="Physics.SyncTransforms"/>;
    ///   3. <c>SceneLoader.MatchStateWithSceneCoroutine</c> yields frames by wall-clock <c>Stopwatch</c>
    ///      (200 ms), so fast vs. slow machines flush cover GUOs before or after <see cref="AreaEffectView"/>
    ///      builds its pattern;
    ///   4. In combat, <see cref="DestructibleEntityView.ChangeStage"/> defers navmesh stage updates behind a
    ///      wall-clock <c>Task.Delay</c> in <c>DestructionStagesViewManager.SwitchStages</c>;
    ///   5. <see cref="AreaEffectView.UpdatePatternIfNecessary"/> never invalidates
    ///      <c>m_LastAppliedPatternRadius</c> when the grid graph updates, and ground-targeted area effects
    ///      (<c>!m_OnUnit</c>) never refresh their pattern from <see cref="AreaEffectEntity.UpdatePosition"/>.
    /// </summary>
    internal static class AreaEffectPatternFix
    {
        public const string Id = "sim.area-effect-pattern/2";

        private sealed class EpochBox
        {
            public int Version = int.MinValue;
            public int AttemptedVersion = int.MinValue;
        }

        private const int LoggedLimit = 5;

        private static bool _active;
        private static bool _subscribed;
        private static int _logged;
        private static int _navmeshEpoch = 1;
        private static ConditionalWeakTable<AreaEffectView, EpochBox> _viewEpochs = new ConditionalWeakTable<AreaEffectView, EpochBox>();

        [ThreadStatic]
        private static bool _flushing;

        private static AccessTools.FieldRef<UnityEngine.Object, IntPtr>? _unityCachedPtrRef;
        private static List<GraphUpdateObject>? _scheduledGuos;
        private static List<Bounds>? _disabledBounds;
        private static Action? _routerUpdateAll;
        private static Func<AstarPath, bool>? _isInsideWorkItem;
        private static AccessTools.FieldRef<GridNavmeshModifier, Collider[]?>? _modifierCollidersRef;
        private static AccessTools.FieldRef<DestructibleEntityView, int>? _pendingVisualSwapsRef;
        private static FieldInfo? _pendingNavmeshStageField;
        private static MethodInfo? _applyNavmeshModifierMethod;
        private static MethodInfo? _matchStaticSceneActiveStatusMethod;
        private static AccessTools.FieldRef<AreaEffectView, int>? _lastAppliedPatternRadiusRef;
        private static AccessTools.FieldRef<AreaEffectEntity, bool>? _forceUpdateRef;
        private static AccessTools.FieldRef<AreaEffectEntity, bool>? _onUnitRef;
        private static readonly OnScanDelegate GraphsUpdatedHandler = OnGraphsUpdated;

        internal static int CurrentGraphEpoch
        {
            get
            {
                int epoch = unchecked(_navmeshEpoch + GraphParamsMechanicsCache.GraphVersionIndex);
                return epoch == int.MinValue ? 1 : epoch;
            }
        }

        public static bool Install()
        {
            _unityCachedPtrRef = AccessTools.DeclaredField(typeof(UnityEngine.Object), "m_CachedPtr") != null
                ? AccessTools.FieldRefAccess<UnityEngine.Object, IntPtr>("m_CachedPtr")
                : null;

            _scheduledGuos = AccessTools.DeclaredField(typeof(GraphUpdateRouter), "ScheduledGuos")?.GetValue(null) as List<GraphUpdateObject>;
            _disabledBounds = AccessTools.DeclaredField(typeof(GraphUpdateRouter), "Disabled")?.GetValue(null) as List<Bounds>;

            MethodInfo? updateAllMethod = AccessTools.DeclaredMethod(typeof(GraphUpdateRouter), "UpdateAll", Type.EmptyTypes);
            _routerUpdateAll = updateAllMethod != null ? Delegate.CreateDelegate(typeof(Action), updateAllMethod, throwOnBindFailure: false) as Action : null;

            MethodInfo? insideGetter = AccessTools.DeclaredPropertyGetter(typeof(AstarPath), "IsInsideWorkItem");
            _isInsideWorkItem = insideGetter != null ? Delegate.CreateDelegate(typeof(Func<AstarPath, bool>), insideGetter, throwOnBindFailure: false) as Func<AstarPath, bool> : null;

            _modifierCollidersRef = AccessTools.DeclaredField(typeof(GridNavmeshModifier), "m_Colliders") != null
                ? AccessTools.FieldRefAccess<GridNavmeshModifier, Collider[]?>("m_Colliders")
                : null;

            _pendingVisualSwapsRef = AccessTools.DeclaredField(typeof(DestructibleEntityView), "m_PendingVisualSwaps") != null
                ? AccessTools.FieldRefAccess<DestructibleEntityView, int>("m_PendingVisualSwaps")
                : null;

            _pendingNavmeshStageField = AccessTools.DeclaredField(typeof(DestructibleEntityView), "m_PendingNavmeshStage");
            _applyNavmeshModifierMethod = AccessTools.DeclaredMethod(typeof(DestructibleEntityView), "ApplyNavmeshModifier");
            _matchStaticSceneActiveStatusMethod = AccessTools.DeclaredMethod(
                typeof(SceneLoader),
                "MatchStaticSceneActiveStatus",
                new[] { typeof(BlueprintAreaPart) });

            _lastAppliedPatternRadiusRef = AccessTools.DeclaredField(typeof(AreaEffectView), "m_LastAppliedPatternRadius") != null
                ? AccessTools.FieldRefAccess<AreaEffectView, int>("m_LastAppliedPatternRadius")
                : null;

            _forceUpdateRef = AccessTools.DeclaredField(typeof(AreaEffectEntity), "m_ForceUpdate") != null
                ? AccessTools.FieldRefAccess<AreaEffectEntity, bool>("m_ForceUpdate")
                : null;

            _onUnitRef = AccessTools.DeclaredField(typeof(AreaEffectEntity), "m_OnUnit") != null
                ? AccessTools.FieldRefAccess<AreaEffectEntity, bool>("m_OnUnit")
                : null;

            MethodInfo? updateAreaInit = ResolveExplicitUpdateAreaInit();

            if (_unityCachedPtrRef == null
                || _scheduledGuos == null
                || _disabledBounds == null
                || _routerUpdateAll == null
                || _isInsideWorkItem == null
                || _modifierCollidersRef == null
                || _pendingVisualSwapsRef == null
                || _pendingNavmeshStageField == null
                || _applyNavmeshModifierMethod == null
                || _matchStaticSceneActiveStatusMethod == null
                || _lastAppliedPatternRadiusRef == null
                || _forceUpdateRef == null
                || _onUnitRef == null
                || updateAreaInit == null)
            {
                Log.Warn("[" + Id + "] required reflection member missing; fix stays off.");
                return false;
            }

            bool ok = SafePatcher.Prefix(
                    Id,
                    AccessTools.DeclaredMethod(typeof(SceneLoader), "ScanNavMesh", Type.EmptyTypes),
                    AccessTools.Method(typeof(AreaEffectPatternFix), nameof(BeforeScanNavMesh)))
                && SafePatcher.Prefix(
                    Id,
                    AccessTools.DeclaredMethod(typeof(GraphUpdateRouter), "OnEnable", new[] { typeof(NavmeshClipper) }),
                    AccessTools.Method(typeof(AreaEffectPatternFix), nameof(BeforeRouterOnEnable)))
                && SafePatcher.Prefix(
                    Id,
                    updateAreaInit,
                    AccessTools.Method(typeof(AreaEffectPatternFix), nameof(BeforeUpdateAreaInit)))
                && SafePatcher.Postfix(
                    Id,
                    AccessTools.DeclaredMethod(typeof(DestructibleEntityView), nameof(DestructibleEntityView.ChangeStage), new[] { typeof(DestructionStage), typeof(bool) }),
                    AccessTools.Method(typeof(AreaEffectPatternFix), nameof(AfterChangeStage)))
                && SafePatcher.Prefix(
                    Id,
                    AccessTools.DeclaredMethod(typeof(AreaEffectsController), nameof(AreaEffectsController.Tick), Type.EmptyTypes),
                    AccessTools.Method(typeof(AreaEffectPatternFix), nameof(BeforeControllerTick)))
                && SafePatcher.Prefix(
                    Id,
                    AccessTools.DeclaredMethod(typeof(AreaEffectEntity), nameof(AreaEffectEntity.UpdateViewAndUnits), Type.EmptyTypes),
                    AccessTools.Method(typeof(AreaEffectPatternFix), nameof(BeforeUpdateViewAndUnits)))
                && SafePatcher.PrefixAndPostfix(
                    Id,
                    AccessTools.DeclaredMethod(typeof(AreaEffectView), nameof(AreaEffectView.UpdatePatternIfNecessary), new[] { typeof(BlueprintAbilityAreaEffect) }),
                    AccessTools.Method(typeof(AreaEffectPatternFix), nameof(BeforeUpdatePattern)),
                    AccessTools.Method(typeof(AreaEffectPatternFix), nameof(AfterUpdatePattern)));

            if (ok && !_subscribed)
            {
                AstarPath.OnGraphsUpdated = (OnScanDelegate)Delegate.Combine(AstarPath.OnGraphsUpdated, GraphsUpdatedHandler);
                _subscribed = true;
            }

            return ok;
        }

        public static void SetActive(bool active)
        {
            if (active && !_active)
            {
                _logged = 0;
                _navmeshEpoch = _navmeshEpoch >= int.MaxValue - 1 ? 1 : _navmeshEpoch + 1;
                _viewEpochs = new ConditionalWeakTable<AreaEffectView, EpochBox>();
            }

            _active = active;
        }

        public static void Reset()
        {
            _active = false;
            _flushing = false;
            if (_subscribed)
            {
                AstarPath.OnGraphsUpdated = (OnScanDelegate?)Delegate.Remove(AstarPath.OnGraphsUpdated, GraphsUpdatedHandler);
                _subscribed = false;
            }

            _navmeshEpoch = 1;
            _viewEpochs = new ConditionalWeakTable<AreaEffectView, EpochBox>();
        }

        private static bool IsUnityAlive(UnityEngine.Object? obj)
        {
            return obj is not null && _unityCachedPtrRef != null && _unityCachedPtrRef(obj) != IntPtr.Zero;
        }

        private static bool IsLoadedAreaNavmesh()
        {
            if (!Game.HasInstance)
            {
                return true;
            }

            BlueprintArea? area = Game.Instance?.CurrentlyLoadedArea;
            return area != null && area.IsNavmeshArea;
        }

        private static MethodInfo? ResolveExplicitUpdateAreaInit()
        {
            MethodInfo? ifaceMethod = AccessTools.DeclaredMethod(typeof(IUpdatableGraph), nameof(IUpdatableGraph.UpdateAreaInit), new[] { typeof(GraphUpdateObject) });
            if (ifaceMethod == null)
            {
                return null;
            }

            InterfaceMapping map = typeof(CustomGridGraph).GetInterfaceMap(typeof(IUpdatableGraph));
            for (int i = 0; i < map.InterfaceMethods.Length; i++)
            {
                if (map.InterfaceMethods[i] == ifaceMethod)
                {
                    return map.TargetMethods[i];
                }
            }

            return null;
        }

        private static void OnGraphsUpdated(AstarPath? script)
        {
            _ = script;
            if (!_active)
            {
                return;
            }

            _navmeshEpoch = _navmeshEpoch >= int.MaxValue - 1 ? 1 : _navmeshEpoch + 1;
            if (_forceUpdateRef == null || !Game.HasInstance)
            {
                return;
            }

            var areaEffects = Game.Instance?.State?.AreaEffects;
            if (areaEffects == null)
            {
                return;
            }

            foreach (AreaEffectEntity? ae in areaEffects)
            {
                if (ae != null && ae.Blueprint is { IsAllArea: false })
                {
                    _forceUpdateRef(ae) = true;
                    AreaEffectView? view = ae.View;
                    if (view is not null && IsUnityAlive(view) && _lastAppliedPatternRadiusRef != null)
                    {
                        _lastAppliedPatternRadiusRef(view) = int.MinValue;
                    }
                }
            }
        }

        private static void FlushPendingGraphUpdates(bool forceRouterCheck)
        {
            if (_flushing)
            {
                return;
            }

            AstarPath? astar = AstarPath.active;
            if (astar is null || !IsUnityAlive(astar) || astar.isScanning || (_isInsideWorkItem != null && _isInsideWorkItem(astar)))
            {
                return;
            }

            NavGraph[]? graphs = astar.data?.graphs;
            if (graphs == null || graphs.Length == 0)
            {
                return;
            }

            _flushing = true;
            try
            {
                bool hasPendingRouter = (_scheduledGuos != null && _scheduledGuos.Count > 0)
                    || (_disabledBounds != null && _disabledBounds.Count > 0);

                if ((forceRouterCheck || hasPendingRouter) && _routerUpdateAll != null)
                {
                    _routerUpdateAll();
                }

                if (astar.IsAnyGraphUpdateQueued)
                {
                    Physics.SyncTransforms();
                    astar.FlushGraphUpdates();
                }
                else if (astar.IsAnyGraphUpdateInProgress)
                {
                    Physics.SyncTransforms();
                    astar.FlushWorkItems();
                }
            }
            finally
            {
                _flushing = false;
            }
        }

        private static void BeforeScanNavMesh(SceneLoader? __instance)
        {
            if (!_active)
            {
                return;
            }

            BlueprintAreaPart? part = __instance?.CurrentlyLoadedAreaPart ?? (Game.HasInstance ? Game.Instance?.CurrentlyLoadedAreaPart : null);
            if (__instance != null && part != null && _matchStaticSceneActiveStatusMethod != null)
            {
                // LoadAreaCoroutine calls MatchStaticSceneActiveStatus(null) just before scanning, enabling every
                // part's static scene; MatchLightAndAudioScenesCoroutine runs concurrently and later calls it with
                // the real part, disabling the other parts. If that lands in the middle of the frame-yielding scan,
                // the machines can scan different collider sets and get different navmesh nodes. Apply the final
                // part state first so the concurrent call is a no-op and the scan sees the same scene either way.
                try
                {
                    _matchStaticSceneActiveStatusMethod.Invoke(__instance, new object[] { part });
                }
                catch (Exception e)
                {
                    if (_logged < LoggedLimit)
                    {
                        _logged++;
                        Log.Warn("[" + Id + "] could not pin static scene state before ScanNavMesh: " + e.GetType().Name + ": " + e.Message);
                    }
                }
            }

            AreaPartBounds? bounds = part?.Bounds;
            if (bounds is not null && IsUnityAlive(bounds))
            {
                Physics.RebuildBroadphaseRegions(bounds.MaxBounds, 10);
                Physics.SyncTransforms();
            }
        }

        private static void BeforeRouterOnEnable(NavmeshClipper? clipper)
        {
            if (!_active || clipper is not GridNavmeshModifier modifier || !IsUnityAlive(modifier) || _modifierCollidersRef == null)
            {
                return;
            }

            Collider[]? colliders = _modifierCollidersRef(modifier);
            if (colliders != null)
            {
                foreach (Collider? col in colliders)
                {
                    if (col is not null && IsUnityAlive(col))
                    {
                        // Mirror GridNavmeshModifier.ForceUpdateColliderBounds: all colliders, including disabled
                        // ones, are toggled and restored so their bounds are fresh before the graph is read.
                        bool wasEnabled = col.enabled;
                        col.enabled = false;
                        col.enabled = true;
                        col.enabled = wasEnabled;
                    }
                }
            }

            Physics.SyncTransforms();
        }

        private static void BeforeUpdateAreaInit()
        {
            if (!_active)
            {
                return;
            }

            Physics.SyncTransforms();
        }

        private static void AfterChangeStage(DestructibleEntityView? __instance, bool onLoad)
        {
            if (!_active || __instance is null || !IsUnityAlive(__instance) || _pendingVisualSwapsRef == null || _pendingNavmeshStageField == null || _applyNavmeshModifierMethod == null)
            {
                return;
            }

            if (_pendingVisualSwapsRef(__instance) > 0)
            {
                object? pending = _pendingNavmeshStageField.GetValue(__instance);
                _pendingNavmeshStageField.SetValue(__instance, null);
                _pendingVisualSwapsRef(__instance) = 0;
                try
                {
                    _applyNavmeshModifierMethod.Invoke(__instance, new[] { pending });
                }
                catch (Exception e)
                {
                    if (_logged < LoggedLimit)
                    {
                        _logged++;
                        Log.Warn("[" + Id + "] could not apply pending navmesh stage immediately: " + e.GetType().Name + ": " + e.Message);
                    }
                }
            }

            if (!onLoad)
            {
                FlushPendingGraphUpdates(forceRouterCheck: false);
            }
        }

        private static void BeforeControllerTick()
        {
            if (!_active)
            {
                return;
            }

            FlushPendingGraphUpdates(forceRouterCheck: true);
        }

        private static void BeforeUpdateViewAndUnits(AreaEffectEntity? __instance)
        {
            if (!_active || __instance == null || _lastAppliedPatternRadiusRef == null || _forceUpdateRef == null || _onUnitRef == null || !IsLoadedAreaNavmesh())
            {
                return;
            }

            BlueprintAbilityAreaEffect? bp = __instance.Blueprint;
            AreaEffectView? view = __instance.View;
            if (bp == null || bp.IsAllArea || view is null || !IsUnityAlive(view))
            {
                return;
            }

            EpochBox box = _viewEpochs.GetOrCreateValue(view);
            int epoch = CurrentGraphEpoch;
            if (box.Version != epoch && box.AttemptedVersion != epoch)
            {
                _lastAppliedPatternRadiusRef(view) = int.MinValue;
                _forceUpdateRef(__instance) = true;
                if (!_onUnitRef(__instance))
                {
                    view.UpdatePatternIfNecessary(bp);
                }
            }
        }

        private static void BeforeUpdatePattern(AreaEffectView? __instance, out bool __state)
        {
            __state = false;
            if (!_active || __instance is null || !IsUnityAlive(__instance) || _lastAppliedPatternRadiusRef == null || !IsLoadedAreaNavmesh())
            {
                return;
            }

            // All-area effects use ScriptZoneAllArea, which has no pattern to rebuild; without this check every
            // call would reset the radius and never mark the epoch as applied.
            if (__instance.Shape is not ScriptZonePattern)
            {
                return;
            }

            FlushPendingGraphUpdates(forceRouterCheck: false);

            EpochBox box = _viewEpochs.GetOrCreateValue(__instance);
            int epoch = CurrentGraphEpoch;
            if (box.Version == epoch || box.AttemptedVersion == epoch)
            {
                return;
            }

            // Record the attempt before the original runs. If it cannot build a pattern this tick
            // (ApplicationNodeExists stays false), AfterUpdatePattern does not advance Version, but this
            // prevents resetting the radius and retrying the full rebuild every tick of the same epoch.
            box.AttemptedVersion = epoch;
            _lastAppliedPatternRadiusRef(__instance) = int.MinValue;
            __state = true;
        }

        private static void AfterUpdatePattern(AreaEffectView? __instance, bool __state)
        {
            if (!_active || !__state || __instance is null || !IsUnityAlive(__instance))
            {
                return;
            }

            if (__instance.Shape is ScriptZonePattern pattern && IsUnityAlive(pattern) && pattern.ApplicationNodeExists)
            {
                EpochBox box = _viewEpochs.GetOrCreateValue(__instance);
                box.Version = CurrentGraphEpoch;
                box.AttemptedVersion = box.Version;
            }
        }
    }
}
