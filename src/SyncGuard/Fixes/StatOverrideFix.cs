using System;
using System.Reflection;
using HarmonyLib;
using Kingmaker.EntitySystem.Stats;
using Kingmaker.Enums;
using SyncGuard.Compat;
using SyncGuard.Core;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// A unit's stats (HitPoints, Toughness, Armour, Dodge, ...) are computed identically on every
    /// machine inside ModifiableValue.UpdateValue(), which stores the results in ModifiedValue's
    /// and PermanentValue's backing fields. Modifier stacking is decided by Modifier.StackMode and
    /// ModifierDescriptor.
    ///
    /// Another mod on one player's machine can override ModifiableValue.get_ModifiedValue,
    /// ModifiableValue.get_PermanentValue (for example ToyBox 1.7.34 / 2.0.24's EnemyStatMultiplierFeature),
    /// or ModifiableValue.Modifier.get_Stacks (forced modifier stacking). Seen live in QuarryWorld with
    /// ToyBox on one side only: every Mandrake had identical base stats and modifiers (375 HP) on both
    /// machines, yet ModifiableValue.get_ModifiedValue returned 450 (375 x 1.2), causing RuleDealDamage
    /// to diverge on the very first hit of every fight even immediately after an automatic state resync.
    ///
    /// While this machine is in a co-op room, all three getters return the game's own computed value
    /// whatever another mod made of them. Outside a room nothing is touched. On a machine where no
    /// other mod alters those getters this changes nothing at all, so it needs no agreement.
    /// </summary>
    internal static class StatOverrideFix
    {
        public const string Id = "sim.stat-override/2";

        private const int LoggedLimit = 5;

        private static bool _active;
        private static int _logged;
        private static long _corrected;
        private static AccessTools.FieldRef<ModifiableValue, int>? _modifiedValueField;
        private static AccessTools.FieldRef<ModifiableValue, int>? _permanentValueField;
        private static MethodInfo? _valueGetter;
        private static MethodInfo? _permanentGetter;
        private static MethodInfo? _stacksGetter;

        /// <summary>How many times another mod's stat answer was replaced by the game's own since the game started.</summary>
        public static long Corrected => _corrected;

        public static bool Install()
        {
            try
            {
                _modifiedValueField = AccessTools.FieldRefAccess<ModifiableValue, int>("<ModifiedValue>k__BackingField");
                _permanentValueField = AccessTools.FieldRefAccess<ModifiableValue, int>("<PermanentValue>k__BackingField");
            }
            catch (Exception e)
            {
                Log.Warn("[" + Id + "] ModifiableValue backing field was not found (" + e.Message + "); the fix stays off.");
                return false;
            }

            _valueGetter = AccessTools.DeclaredPropertyGetter(typeof(ModifiableValue), nameof(ModifiableValue.ModifiedValue));
            if (_valueGetter != null && _valueGetter.ReturnType != typeof(int))
            {
                _valueGetter = null;
            }

            _permanentGetter = AccessTools.DeclaredPropertyGetter(typeof(ModifiableValue), nameof(ModifiableValue.PermanentValue));
            if (_permanentGetter != null && _permanentGetter.ReturnType != typeof(int))
            {
                _permanentGetter = null;
            }

            _stacksGetter = AccessTools.DeclaredPropertyGetter(typeof(ModifiableValue.Modifier), nameof(ModifiableValue.Modifier.Stacks));
            if (_stacksGetter != null && _stacksGetter.ReturnType != typeof(bool))
            {
                _stacksGetter = null;
            }

            bool values = SafePatcher.PostfixAfterOthers(Id, _valueGetter, AccessTools.Method(typeof(StatOverrideFix), nameof(AfterModifiedValue)));
            bool permanent = SafePatcher.PostfixAfterOthers(Id, _permanentGetter, AccessTools.Method(typeof(StatOverrideFix), nameof(AfterPermanentValue)));
            bool stacks = SafePatcher.PostfixAfterOthers(Id, _stacksGetter, AccessTools.Method(typeof(StatOverrideFix), nameof(AfterStacks)));
            return values && permanent && stacks;
        }

        public static void SetActive(bool active)
        {
            if (active && !_active)
            {
                _logged = 0;
            }

            _active = active;
        }

        private static void AfterModifiedValue(ModifiableValue __instance, ref int __result)
        {
            if (!_active || __instance == null)
            {
                return;
            }

            int own = _modifiedValueField!(__instance);
            if (__result == own)
            {
                return;
            }

            int changed = __result;
            __result = own;
            _corrected++;
            if (_logged < LoggedLimit)
            {
                _logged++;
                try
                {
                    string others = PatchAudit.OthersOn(_valueGetter);
                    string owner = __instance.Owner?.ToString() ?? "?";
                    Log.Warn("[" + Id + "] another mod changed " + __instance.Type + " on " + owner + " on this machine: "
                        + changed + " where the game says " + own + ". The game's own value was put back, so this machine stays in sync."
                        + (others.Length > 0 ? " Patched by: " + others + "." : string.Empty)
                        + (_logged == LoggedLimit ? " (Further cases in this room are counted, not logged.)" : string.Empty));
                }
                catch (Exception e)
                {
                    Log.Debug("[" + Id + "] could not format ModifiedValue override warning: " + e.Message);
                }
            }
        }

        private static void AfterPermanentValue(ModifiableValue __instance, ref int __result)
        {
            if (!_active || __instance == null)
            {
                return;
            }

            int own = _permanentValueField!(__instance);
            if (__result == own)
            {
                return;
            }

            int changed = __result;
            __result = own;
            _corrected++;
            if (_logged < LoggedLimit)
            {
                _logged++;
                try
                {
                    string others = PatchAudit.OthersOn(_permanentGetter);
                    string owner = __instance.Owner?.ToString() ?? "?";
                    Log.Warn("[" + Id + "] another mod changed PermanentValue of " + __instance.Type + " on " + owner + " on this machine: "
                        + changed + " where the game says " + own + ". The game's own value was put back, so this machine stays in sync."
                        + (others.Length > 0 ? " Patched by: " + others + "." : string.Empty)
                        + (_logged == LoggedLimit ? " (Further cases in this room are counted, not logged.)" : string.Empty));
                }
                catch (Exception e)
                {
                    Log.Debug("[" + Id + "] could not format PermanentValue override warning: " + e.Message);
                }
            }
        }

        private static void AfterStacks(ModifiableValue.Modifier __instance, ref bool __result)
        {
            if (!_active || __instance == null)
            {
                return;
            }

            bool own = __instance.StackMode != ModifiableValue.StackMode.Default
                ? __instance.StackMode == ModifiableValue.StackMode.ForceStack
                : __instance.ModDescriptor.IsStackable();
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
                    string others = PatchAudit.OthersOn(_stacksGetter);
                    Log.Warn("[" + Id + "] another mod changed modifier stacking (" + __instance.ModDescriptor + ") on this machine: "
                        + changed + " where the game says " + own + ". The game's own rule was put back."
                        + (others.Length > 0 ? " Patched by: " + others + "." : string.Empty)
                        + (_logged == LoggedLimit ? " (Further cases in this room are counted, not logged.)" : string.Empty));
                }
                catch (Exception e)
                {
                    Log.Debug("[" + Id + "] could not format Stacks override warning: " + e.Message);
                }
            }
        }
    }
}
