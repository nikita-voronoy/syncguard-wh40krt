using System;
using System.Reflection;
using HarmonyLib;
using Kingmaker.Designers.EventConditionActionSystem.Conditions;
using Kingmaker.ElementsSystem;
using Kingmaker.ElementsSystem.Interfaces;
using SyncGuard.Compat;
using SyncGuard.Core;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// Blueprint abilities, dialogs and etudes branch on <see cref="Condition.Check(ConditionsChecker, IConditionDebugContext)"/>.
    /// Two things go wrong when only one player in a co-op session runs a mod that hooks conditions (seen live
    /// in TaintedStreets with ToyBox 1.7.34 on the host only, all cheats off):
    ///
    ///   1. ToyBox's postfix on <c>Condition.Check</c> unconditionally reads <c>__instance.AssetGuid</c> before
    ///      checking whether any romance toggle is enabled. Many nested conditions serialized in
    ///      <c>blueprints-pack.bbp</c> (for example <c>ContextConditionTargetIsYourself</c> inside
    ///      <c>LeaderKeepFightingLong_MobAbility</c>) have <c>Owner != null</c> and <c>name == ""</c>. Unlike
    ///      <see cref="Element.AssetGuidShort"/>, <see cref="Element.AssetGuid"/> calls
    ///      <c>name.IndexOf("$", 1, Ordinal)</c> without guarding against an empty or null <c>name</c>, throwing
    ///      <see cref="ArgumentOutOfRangeException"/>. <c>AbilityExecutionProcess.Tick</c> catches the exception
    ///      and aborts the ability on the ToyBox machine before <c>ContextActionStartAdditionalTurn</c> runs,
    ///      while the unmodified peer gives the rebel ally a full extra turn — four consecutive combat desyncs.
    ///   2. If a romance or dialog condition override is enabled on one machine only, postfixes on
    ///      <c>Condition.Check</c> or on specific <c>CheckCondition</c> overrides flip the branch result locally.
    ///
    /// While this machine is in a co-op room:
    ///   - <see cref="Element.AssetGuid"/> returns <c>""</c> when <c>name</c> is null or empty (matching
    ///     <see cref="Element.AssetGuidShort"/>), so unnamed elements never crash foreign postfixes;
    ///   - <c>Condition.Check</c> and the romance <c>CheckCondition</c> overrides return the game's own answer
    ///     whatever another mod's postfix made of it.
    ///
    /// Outside a room nothing is touched. On a machine without condition-patching mods this changes nothing, so
    /// it needs no agreement between players.
    /// </summary>
    internal static class ConditionOverrideFix
    {
        public const string Id = "sim.condition-override/1";

        private const int LoggedLimit = 5;
        private const int MaxDepth = 64;

        private static bool _active;
        private static int _logged;
        private static long _corrected;
        private static MethodInfo? _conditionCheck;

        [ThreadStatic]
        private static int _depth;

        [ThreadStatic]
        private static ulong _bits;

        /// <summary>How many times another mod's condition answer was replaced by the game's own since start-up.</summary>
        public static long Corrected => _corrected;

        public static bool Install()
        {
            MethodInfo? assetGuidGetter = AccessTools.DeclaredPropertyGetter(typeof(Element), nameof(Element.AssetGuid));
            if (assetGuidGetter != null && assetGuidGetter.ReturnType != typeof(string))
            {
                assetGuidGetter = null;
            }

            bool guidOk = SafePatcher.Prefix(
                Id,
                assetGuidGetter,
                AccessTools.Method(typeof(ConditionOverrideFix), nameof(BeforeElementAssetGuid)));

            _conditionCheck = AccessTools.DeclaredMethod(
                typeof(Condition),
                nameof(Condition.Check),
                new[] { typeof(ConditionsChecker), typeof(IConditionDebugContext) });

            bool checkOk = WrapBoolMethod(_conditionCheck);

            // ToyBox's Romance patches also hook these five CheckCondition() methods directly inside Condition.Check.
            bool subOk = WrapBoolMethod(AccessTools.DeclaredMethod(typeof(PcFemale), "CheckCondition"))
                && WrapBoolMethod(AccessTools.DeclaredMethod(typeof(PcMale), "CheckCondition"))
                && WrapBoolMethod(AccessTools.DeclaredMethod(typeof(EtudeStatus), "CheckCondition"))
                && WrapBoolMethod(AccessTools.DeclaredMethod(typeof(FlagInRange), "CheckCondition"))
                && WrapBoolMethod(AccessTools.DeclaredMethod(typeof(RomanceLocked), "CheckCondition"));

            return guidOk && checkOk && subOk;
        }

        public static void SetActive(bool active)
        {
            if (active && !_active)
            {
                _logged = 0;
            }

            _active = active;
        }

        private static bool WrapBoolMethod(MethodInfo? target)
        {
            if (target != null && target.ReturnType != typeof(bool))
            {
                target = null;
            }

            return SafePatcher.PostfixWrap(
                Id,
                target,
                AccessTools.Method(typeof(ConditionOverrideFix), nameof(BeforeBool)),
                AccessTools.Method(typeof(ConditionOverrideFix), nameof(FirstBool)),
                AccessTools.Method(typeof(ConditionOverrideFix), nameof(LastBool)),
                AccessTools.Method(typeof(ConditionOverrideFix), nameof(FinallyBool)));
        }

        private static bool BeforeElementAssetGuid(Element? __instance, ref string __result)
        {
            if (!_active || __instance == null || !string.IsNullOrEmpty(__instance.name))
            {
                return true;
            }

            __result = string.Empty;
            return false;
        }

        private static void BeforeBool(out int __state)
        {
            __state = _depth;
        }

        private static void FirstBool(bool __result)
        {
            if (!_active)
            {
                return;
            }

            int d = _depth;
            if (d < MaxDepth)
            {
                if (__result)
                {
                    _bits |= 1UL << d;
                }
                else
                {
                    _bits &= ~(1UL << d);
                }
            }

            _depth = d + 1;
        }

        private static void LastBool(Condition? __instance, MethodBase __originalMethod, ref bool __result)
        {
            if (!_active || _depth <= 0)
            {
                return;
            }

            int d = --_depth;
            if (d >= MaxDepth)
            {
                return;
            }

            bool own = ((_bits >> d) & 1UL) != 0;
            if (__result == own)
            {
                return;
            }

            bool changed = __result;
            __result = own;
            _corrected++;
            if (_logged < LoggedLimit)
            {
                _logged++;
                try
                {
                    string others = PatchAudit.OthersOn(__originalMethod ?? _conditionCheck);
                    string target = __instance != null
                        ? (__instance.Owner != null ? __instance.Owner.name + "/" + __instance.GetType().Name : __instance.GetType().Name)
                        : "?";
                    Log.Warn("[" + Id + "] another mod changed condition " + target + " on this machine: "
                        + changed + " where the game says " + own + ". The game's own answer was put back."
                        + (others.Length > 0 ? " Patched by: " + others + "." : string.Empty)
                        + (_logged == LoggedLimit ? " (Further cases in this room are counted, not logged.)" : string.Empty));
                }
                catch (Exception e)
                {
                    Log.Debug("[" + Id + "] could not format condition override warning: " + e.Message);
                }
            }
        }

        private static Exception? FinallyBool(Exception? __exception, int __state)
        {
            _depth = __state;
            return __exception;
        }
    }
}
