using System.Reflection;
using HarmonyLib;
using Kingmaker.View;
using Kingmaker.Visual.Animation.Kingmaker;
using Kingmaker.Visual.Animation.Kingmaker.Actions;
using SyncGuard.Core;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// <c>AnimationManager.AddAnimationClip</c> refuses to create a playable when
    /// <c>handle != m_CurrentAction &amp;&amp; !handle.DontReleaseOnInterrupt &amp;&amp; !handle.IsAdditive</c>,
    /// returning early with <c>handle.ActiveAnimation == null</c>.
    ///
    /// In <see cref="WarhammerBuffLoopAction.OnStart"/>, <c>handle.ActionData</c> is assigned before
    /// <c>TryPlayAnimation</c>; when the handle was already interrupted on one player's machine (because
    /// animation scheduling and culling depend on local camera visibility and asset timing),
    /// <c>StartInternal</c> catches the resulting <see cref="System.NullReferenceException"/> and leaves
    /// <c>ActionData != null</c> with <c>ActiveAnimation == null</c>. Later, when simulation removes the
    /// buff during <c>UnitUseAbility</c>, <see cref="WarhammerBuffLoopAction.SwitchToExit"/> and
    /// <see cref="UnitAnimationActionStun.SwitchToExit"/> dereference <c>handle.Manager</c> and
    /// <c>handle.ActiveAnimation</c> without null checks — throwing an uncaught
    /// <see cref="System.NullReferenceException"/> that aborts <c>UnitUseAbility</c> on that machine only.
    ///
    /// While in a co-op room, an interrupted or unstarted buff-loop / stun handle whose clip never
    /// became active releases cleanly on exit instead of throwing into simulation. Because a healthy
    /// handle with a live <c>ActiveAnimation</c> runs unmodified, this repair needs no agreement.
    /// </summary>
    internal static class AnimationExitFix
    {
        public const string Id = "sim.anim-exit/1";

        private static bool _active;

        public static bool Install()
        {
            MethodInfo? buffExit = AccessTools.DeclaredMethod(
                typeof(WarhammerBuffLoopAction),
                nameof(WarhammerBuffLoopAction.SwitchToExit),
                new[] { typeof(UnitAnimationActionHandle) });
            MethodInfo? stunExit = AccessTools.DeclaredMethod(
                typeof(UnitAnimationActionStun),
                nameof(UnitAnimationActionStun.SwitchToExit),
                new[] { typeof(UnitAnimationActionHandle) });

            bool buffOk = SafePatcher.Prefix(Id, buffExit, AccessTools.Method(typeof(AnimationExitFix), nameof(BeforeBuffLoopExit)));
            bool stunOk = SafePatcher.Prefix(Id, stunExit, AccessTools.Method(typeof(AnimationExitFix), nameof(BeforeStunExit)));
            return buffOk && stunOk;
        }

        public static void SetActive(bool active)
        {
            _active = active;
        }

        private static bool BeforeBuffLoopExit(UnitAnimationActionHandle? handle)
        {
            if (!_active || handle == null || handle.ActionData == null)
            {
                return true;
            }

            UnitAnimationManager? manager = handle.Manager;
            bool hasLiveManager = !ReferenceEquals(manager, null) && manager != null;
            if (hasLiveManager && handle.ActiveAnimation != null)
            {
                return true;
            }

            handle.ActionData = null;
            handle.Release();
            if (hasLiveManager
                && (manager!.BuffLoopAction == handle || !manager.HasLiveBuffLoopAction)
                && handle.Unit is UnitEntityView unitView
                && unitView.HandsEquipment != null)
            {
                unitView.HandsEquipment.UpdateVisibility(unitView.IsVisible);
            }

            return false;
        }

        private static bool BeforeStunExit(UnitAnimationActionHandle? handle)
        {
            if (!_active || handle == null || handle.ActionData == null)
            {
                return true;
            }

            UnitAnimationManager? manager = handle.Manager;
            bool hasLiveManager = !ReferenceEquals(manager, null) && manager != null;
            bool hasLiveAction = !ReferenceEquals(handle.Action, null) && handle.Action != null;
            bool blockedOnInterrupt = !hasLiveManager
                || !hasLiveAction
                || (handle != manager!.CurrentAction && !handle.DontReleaseOnInterrupt && !handle.IsAdditive);
            if (hasLiveManager && (handle.ActiveAnimation != null || !blockedOnInterrupt))
            {
                return true;
            }

            handle.ActionData = null;
            handle.Release();
            return false;
        }
    }
}
