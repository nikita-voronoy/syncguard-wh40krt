using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Kingmaker.Pathfinding;
using Kingmaker.View;
using SyncGuard.Core;
using UnityEngine;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// When pathfinding fails (for example, clicking an unreachable point while paused),
    /// <see cref="ForcedPath.Construct(Pathfinding.Path)"/> returns <see cref="ForcedPath.ErrorPath"/> (and network
    /// deserialization produces an equivalent <see cref="ForcedPath"/> with <c>CompleteState = Error</c>), whose
    /// <c>vectorPath</c> field is <c>null</c>.
    ///
    /// <see cref="UnitMovementAgentBase"/>.<c>StartMovingWithPath</c> has an explicit <c>!path.error</c> branch that
    /// calls <c>Unit.OnPathNotFound()</c> and returns, <c>ObstaclePathfinder.PathAroundStandingObstacles</c> checks
    /// <c>path.error</c> first, and <c>UnitMovementAgentShip</c> checks <c>path?.vectorPath == null</c> — yet
    /// <c>UnitMovementAgentBase.StartMovingWithPath</c> dereferences <c>path.vectorPath.Count</c> before reaching
    /// <c>!path.error</c>. That throws <see cref="NullReferenceException"/> out of <c>UnitMoveTo.OnStart()</c> before
    /// <c>AbstractUnitCommand.Start()</c> marks the command started, so the command retries <c>OnStart()</c> and
    /// throws every subsequent simulation tick.
    ///
    /// Because fixing this changes whether <c>Unit.OnPathNotFound()</c> and <c>HandleUnitCommandDidAct</c> run on an
    /// error path, it is negotiated (<c>local: false</c>) and active only when every player in the session has it.
    /// The empty list is lent only for the duration of <c>StartMovingWithPath</c> and cleared in the finalizer so
    /// <see cref="ForcedPath.ErrorPath"/> and <c>ListPool&lt;Vector3&gt;</c> are never polluted.
    /// </summary>
    internal static class ErrorPathFix
    {
        public const string Id = "sim.error-path/1";

        private static readonly List<Vector3> EmptyPoints = new List<Vector3>(0);

        private static bool _active;

        public static bool Install()
        {
            MethodInfo? target = AccessTools.DeclaredMethod(
                typeof(UnitMovementAgentBase),
                "StartMovingWithPath",
                new[] { typeof(ForcedPath), typeof(bool), typeof(bool) });
            return SafePatcher.PrefixAndFinalizer(
                Id,
                target,
                AccessTools.Method(typeof(ErrorPathFix), nameof(BeforeStartMoving)),
                AccessTools.Method(typeof(ErrorPathFix), nameof(AfterStartMoving)));
        }

        public static void SetActive(bool active)
        {
            _active = active;
        }

        private static void BeforeStartMoving(UnitMovementAgentBase? __instance, ForcedPath? __0, out bool __state)
        {
            __state = false;
            if (!_active || __0 == null || !__0.error || __0.vectorPath != null)
            {
                return;
            }

            if (__instance?.Unit?.EntityData?.Commands == null)
            {
                return;
            }

            __0.vectorPath = EmptyPoints;
            __state = true;
        }

        private static Exception? AfterStartMoving(Exception? __exception, ForcedPath? __0, bool __state)
        {
            if (__state && __0 != null && ReferenceEquals(__0.vectorPath, EmptyPoints))
            {
                __0.vectorPath = null;
            }

            return __exception;
        }
    }
}
