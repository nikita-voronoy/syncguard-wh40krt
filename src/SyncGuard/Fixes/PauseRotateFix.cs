using System.Reflection;
using HarmonyLib;
using Kingmaker;
using Kingmaker.Mechanics.Entities;
using Kingmaker.View.Mechanics.Entities;
using Kingmaker.Visual.Animation;
using SyncGuard.Core;
using UnityEngine;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// When a unit turns instantaneously (<see cref="AbstractUnitEntity.ForceRotateToDesired"/>, called from
    /// <c>AbstractUnitCommand.OnRun</c>, jumps, teleports and ladders), game 1.6.1.514 runs:
    ///
    /// <code>
    ///   if (isPaused &amp;&amp; View.IsVisible)
    ///       View.IkController.GrounderIk.ResetPosition();
    /// </code>
    ///
    /// Unlike <c>UnitMoveController</c> (which writes <c>view.IkController?.GrounderIk?.ResetPosition()</c>),
    /// <c>ForceRotateToDesired</c> omits the null checks even though non-biped units (such as familiars and
    /// servo-skulls) and rigs without grounder IK have <c>IkController == null</c> or <c>GrounderIk == null</c>.
    /// Because <c>View.IsVisible</c> depends on each player's local camera, issuing a group command while paused
    /// throws <see cref="System.NullReferenceException"/> inside <c>UnitCommandBuffer.Tick</c> only on the machine
    /// whose camera sees that unit — aborting the remaining party members' commands (seen live on Kibellah, Argenta
    /// and Idira in LowerTunnels and TaintedStreets) and skipping <c>m_UnitCommandsInProcess.Clear()</c>.
    ///
    /// While in a co-op room, when <c>isPaused &amp;&amp; View.IsVisible</c> and <c>IkController</c> or
    /// <c>GrounderIk</c> is missing, this prefix performs the orientation and transform rotation without the null
    /// <c>GrounderIk</c> dereference — matching what the unmodified game already does whenever the camera is
    /// elsewhere or through <c>UnitMoveController</c>. It therefore needs no agreement between players.
    /// </summary>
    internal static class PauseRotateFix
    {
        public const string Id = "sim.pause-rotate/1";

        private static bool _active;

        public static bool Install()
        {
            MethodInfo? target = AccessTools.DeclaredMethod(
                typeof(AbstractUnitEntity),
                nameof(AbstractUnitEntity.ForceRotateToDesired));
            return SafePatcher.Prefix(Id, target, AccessTools.Method(typeof(PauseRotateFix), nameof(BeforeForceRotate)));
        }

        public static void SetActive(bool active)
        {
            _active = active;
        }

        private static bool BeforeForceRotate(AbstractUnitEntity? __instance)
        {
            if (!_active || __instance == null)
            {
                return true;
            }

            Game? game = Game.Instance;
            if (game == null || !game.IsPaused)
            {
                return true;
            }

            AbstractUnitEntityView? view = __instance.View;
            if (view == null || !view.IsVisible)
            {
                return true;
            }

            IKController? ik = view.IkController;
            if (ik != null && ik.GrounderIk != null)
            {
                return true;
            }

            __instance.SetOrientation(__instance.DesiredOrientation);
            Transform? viewTransform = view.ViewTransform;
            if (viewTransform != null)
            {
                viewTransform.rotation = Quaternion.Euler(0f, __instance.Orientation, 0f);
            }

            return false;
        }
    }
}
