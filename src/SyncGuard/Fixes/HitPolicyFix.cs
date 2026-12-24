using System;
using System.Reflection;
using HarmonyLib;
using Kingmaker.ElementsSystem.ContextData;
using Kingmaker.RuleSystem.Rules;
using SyncGuard.Compat;
using SyncGuard.Core;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// The rules ask one property how an attack is to be resolved: roll as usual, hit without
    /// rolling, or miss without rolling (AttackHitPolicyContextData.Current). The game sets it
    /// from the ability being delivered, the same on every machine. It is read by the attack
    /// roll, by the roll that decides which way each shot of a burst scatters, and by attacks
    /// in cutscenes. "Hit without rolling" skips the dice, so a machine that gets a different
    /// answer draws a different number of values from the synchronized random stream.
    ///
    /// Another mod can change the answer on its machine only. Seen live with ToyBox 1.7.34,
    /// all of its cheats off: its patch on this property forces "hit without rolling" whenever
    /// a flag of its own is set, and that flag starts out set. So the first time the rules ask
    /// after the game is launched, that machine alone is told "hit without rolling". The first
    /// burst of the evening (Argenta, eighteen shots) sent its first shot down the main line
    /// without the roll on the machine with ToyBox and rolled it on the other; every later
    /// draw of the stream differed, and the game reported a desync six ticks on. The same had
    /// happened in the morning, after the game had been started anew.
    ///
    /// While this machine is in a co-op room, the rules get the game's own answer whatever
    /// another mod made of it: this postfix runs after everyone else's and puts back what the
    /// game's own scope says. A cheat that forces hits through this property therefore does
    /// nothing in co-op (it could only work there as a desync). Outside a room nothing is
    /// touched. On a machine where no other mod changes the property this does nothing at all,
    /// so it needs no agreement between players.
    /// </summary>
    internal static class HitPolicyFix
    {
        public const string Id = "sim.hit-policy/1";

        private const int LoggedLimit = 5;

        private static bool _active;
        private static int _logged;
        private static long _corrected;
        private static MethodInfo? _getter;

        /// <summary>How many times another mod's answer was replaced by the game's own since the game started.</summary>
        public static long Corrected => _corrected;

        public static bool Install()
        {
            // public new static AttackHitPolicyType AttackHitPolicyContextData.Current { get; }
            // It hides ContextData<AttackHitPolicyContextData>.Current, which returns the scope itself.
            _getter = AccessTools.DeclaredPropertyGetter(typeof(AttackHitPolicyContextData), nameof(AttackHitPolicyContextData.Current));
            if (_getter != null && _getter.ReturnType != typeof(AttackHitPolicyType))
            {
                _getter = null;
            }

            return SafePatcher.PostfixAfterOthers(Id, _getter, AccessTools.Method(typeof(HitPolicyFix), nameof(AfterCurrent)));
        }

        public static void SetActive(bool active)
        {
            if (active && !_active)
            {
                // A new room: say again what is found there.
                _logged = 0;
            }

            _active = active;
        }

        private static void AfterCurrent(ref AttackHitPolicyType __result)
        {
            if (!_active)
            {
                return;
            }

            AttackHitPolicyType own = Own();
            if (__result == own)
            {
                return;
            }

            AttackHitPolicyType changed = __result;
            __result = own;
            _corrected++;
            if (_logged < LoggedLimit)
            {
                _logged++;
                string others = PatchAudit.OthersOn(_getter);
                Log.Warn("[" + Id + "] another mod changed how an attack is resolved on this machine: " + changed + " where the game says " + own
                    + ". The game's own answer was put back, so this machine rolls like the others."
                    + (others.Length > 0 ? " Patched by: " + others + "." : string.Empty)
                    + (_logged == LoggedLimit ? " (Further cases in this room are counted, not logged.)" : string.Empty));
            }
        }

        /// <summary>What the game itself says: the policy of the innermost scope it has open, or the default outside any.</summary>
        private static AttackHitPolicyType Own()
        {
            try
            {
                AttackHitPolicyContextData? scope = ContextData<AttackHitPolicyContextData>.Current;
                return scope != null ? scope.Policy : AttackHitPolicyType.Default;
            }
            catch (Exception)
            {
                return AttackHitPolicyType.Default;
            }
        }
    }
}
