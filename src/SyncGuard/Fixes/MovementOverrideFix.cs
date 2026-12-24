using System;
using System.Reflection;
using HarmonyLib;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Commands.Base;
using Kingmaker.UnitLogic.Parts;
using SyncGuard.Compat;
using SyncGuard.Core;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// Unit movement speed in real time and turn-based combat comes from <see cref="PartMovable.ModifiedSpeedMps"/>
    /// unless a command carries an explicit <see cref="UnitCommandParams.OverrideSpeed"/>. Another mod on one
    /// player's machine can alter both:
    ///
    ///   - ToyBox's <c>Movement.PartMoveablePatch</c> multiplies <see cref="PartMovable.ModifiedSpeedMps"/> for
    ///     player-party units whenever <c>partyMovementSpeedMultiplier != 1</c> (which diverges as soon as a peer
    ///     without ToyBox issues a move command whose <c>OverrideSpeed</c> is null);
    ///   - ToyBox's <c>Movement.UnitHelperPatch</c> overwrites <c>OverrideSpeed</c> in
    ///     <c>UnitHelper.CreateMoveCommandUnit</c>, <c>CreateMoveCommandParamsRT</c>, and — unconditionally even
    ///     when <c>partyMovementSpeedMultiplier == 1</c> — <c>CreateMoveCommandShip</c> (<c>OverrideSpeed = 5</c>,
    ///     diverging on AI ship moves in space combat).
    ///
    /// While this machine is in a co-op room, those methods return the game's own speed and <c>OverrideSpeed</c>
    /// whatever another mod's postfix made of them. Outside a room nothing is touched. On a machine without a
    /// movement-patching mod this changes nothing, so it needs no agreement between players.
    /// </summary>
    internal static class MovementOverrideFix
    {
        public const string Id = "sim.movement-override/1";

        private const int LoggedLimit = 5;
        private const int MaxDepth = 32;

        private static bool _active;
        private static int _logged;
        private static long _corrected;
        private static MethodInfo? _speedGetter;

        [ThreadStatic]
        private static int _speedDepth;

        [ThreadStatic]
        private static float[]? _speedStack;

        [ThreadStatic]
        private static int _cmdDepth;

        [ThreadStatic]
        private static float?[]? _cmdStack;

        /// <summary>How many times another mod's speed answer was replaced by the game's own since start-up.</summary>
        public static long Corrected => _corrected;

        public static bool Install()
        {
            _speedGetter = AccessTools.DeclaredPropertyGetter(typeof(PartMovable), nameof(PartMovable.ModifiedSpeedMps));
            if (_speedGetter != null && _speedGetter.ReturnType != typeof(float))
            {
                _speedGetter = null;
            }

            bool speedOk = SafePatcher.PostfixWrap(
                Id,
                _speedGetter,
                AccessTools.Method(typeof(MovementOverrideFix), nameof(BeforeSpeed)),
                AccessTools.Method(typeof(MovementOverrideFix), nameof(FirstSpeed)),
                AccessTools.Method(typeof(MovementOverrideFix), nameof(LastSpeed)),
                AccessTools.Method(typeof(MovementOverrideFix), nameof(FinallySpeed)));

            bool cmdUnitOk = WrapCommandFactory(AccessTools.DeclaredMethod(typeof(UnitHelper), "CreateMoveCommandUnit"));
            bool cmdShipOk = WrapCommandFactory(AccessTools.DeclaredMethod(typeof(UnitHelper), "CreateMoveCommandShip"));
            bool cmdRtOk = WrapCommandFactory(AccessTools.DeclaredMethod(typeof(UnitHelper), nameof(UnitHelper.CreateMoveCommandParamsRT)));

            return speedOk && cmdUnitOk && cmdShipOk && cmdRtOk;
        }

        public static void SetActive(bool active)
        {
            if (active && !_active)
            {
                _logged = 0;
            }

            _active = active;
        }

        private static bool WrapCommandFactory(MethodInfo? target)
        {
            if (target != null && !typeof(UnitCommandParams).IsAssignableFrom(target.ReturnType))
            {
                target = null;
            }

            return SafePatcher.PostfixWrap(
                Id,
                target,
                AccessTools.Method(typeof(MovementOverrideFix), nameof(BeforeCmd)),
                AccessTools.Method(typeof(MovementOverrideFix), nameof(FirstCmd)),
                AccessTools.Method(typeof(MovementOverrideFix), nameof(LastCmd)),
                AccessTools.Method(typeof(MovementOverrideFix), nameof(FinallyCmd)));
        }

        private static void BeforeSpeed(out int __state)
        {
            __state = _speedDepth;
        }

        private static void FirstSpeed(float __result)
        {
            if (!_active)
            {
                return;
            }

            int d = _speedDepth;
            if (d < MaxDepth)
            {
                _speedStack ??= new float[MaxDepth];
                _speedStack[d] = __result;
            }

            _speedDepth = d + 1;
        }

        private static void LastSpeed(PartMovable? __instance, ref float __result)
        {
            if (!_active || _speedDepth <= 0)
            {
                return;
            }

            int d = --_speedDepth;
            if (d >= MaxDepth || _speedStack == null)
            {
                return;
            }

            float own = _speedStack[d];
            if (__result == own)
            {
                return;
            }

            float changed = __result;
            __result = own;
            _corrected++;
            if (_logged < LoggedLimit)
            {
                _logged++;
                try
                {
                    string others = PatchAudit.OthersOn(_speedGetter);
                    string owner = __instance?.Owner?.ToString() ?? "?";
                    Log.Warn("[" + Id + "] another mod changed movement speed on " + owner + " on this machine: "
                        + changed + " where the game says " + own + ". The game's own speed was put back."
                        + (others.Length > 0 ? " Patched by: " + others + "." : string.Empty)
                        + (_logged == LoggedLimit ? " (Further cases in this room are counted, not logged.)" : string.Empty));
                }
                catch (Exception e)
                {
                    Log.Debug("[" + Id + "] could not format speed override warning: " + e.Message);
                }
            }
        }

        private static Exception? FinallySpeed(Exception? __exception, int __state)
        {
            _speedDepth = __state;
            return __exception;
        }

        private static void BeforeCmd(out int __state)
        {
            __state = _cmdDepth;
        }

        private static void FirstCmd(UnitCommandParams? __result)
        {
            if (!_active)
            {
                return;
            }

            int d = _cmdDepth;
            if (d < MaxDepth)
            {
                _cmdStack ??= new float?[MaxDepth];
                _cmdStack[d] = __result?.OverrideSpeed;
            }

            _cmdDepth = d + 1;
        }

        private static void LastCmd(MethodBase __originalMethod, UnitCommandParams? __result)
        {
            if (!_active || _cmdDepth <= 0)
            {
                return;
            }

            int d = --_cmdDepth;
            if (d >= MaxDepth || _cmdStack == null || __result == null)
            {
                return;
            }

            float? own = _cmdStack[d];
            if (__result.OverrideSpeed == own)
            {
                return;
            }

            float? changed = __result.OverrideSpeed;
            __result.OverrideSpeed = own;
            _corrected++;
            if (_logged < LoggedLimit)
            {
                _logged++;
                try
                {
                    string others = PatchAudit.OthersOn(__originalMethod);
                    Log.Warn("[" + Id + "] another mod changed OverrideSpeed in " + (__originalMethod?.Name ?? "CreateMoveCommand")
                        + " on this machine: " + (changed?.ToString() ?? "null") + " where the game says " + (own?.ToString() ?? "null")
                        + ". The game's own value was put back."
                        + (others.Length > 0 ? " Patched by: " + others + "." : string.Empty)
                        + (_logged == LoggedLimit ? " (Further cases in this room are counted, not logged.)" : string.Empty));
                }
                catch (Exception e)
                {
                    Log.Debug("[" + Id + "] could not format speed override warning: " + e.Message);
                }
            }
        }

        private static Exception? FinallyCmd(Exception? __exception, int __state)
        {
            _cmdDepth = __state;
            return __exception;
        }
    }
}
