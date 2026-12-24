using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Kingmaker.Blueprints;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.UnitLogic;
using SyncGuard.Core;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// The game's own talent reset, run down to a level that is given instead of worked out
    /// on the spot.
    ///
    /// PartUnitProgression.Respec() takes a character's levels off one at a time, from the top,
    /// until the character level is no higher than what its blueprint says it starts with
    /// (BlueprintUnit.GetDefaultLevel()). Another mod can rewrite that method on its machine
    /// (ToyBox replaces the question about the starting level with its own answer: 0, 15 or 35),
    /// and then the same reset command leaves different characters on different machines.
    ///
    /// Here is a copy of the method as the game shipped it, which no other mod's rewriting
    /// touches, and a way to give it the level to stop at: while the copy runs, the question
    /// about the starting level is answered with that level. So every machine that runs this
    /// takes off the same levels with the same code, whatever else is installed on it.
    ///
    /// One step the game's loop does not finish by itself: the very first level. The game never
    /// goes below a character's starting level, so its loop takes the last career level off like
    /// any other and then asks which career comes next. There is none, and the question ends
    /// the loop with an exception, one step before the level number is lowered. That last step
    /// is done here. (ToyBox ends its own loop at the same point and in the same state.)
    /// </summary>
    internal static class PristineRespec
    {
        private static bool _tried;
        private static bool _ready;
        private static bool _boundOn;
        private static int _bound;
        private static BlueprintUnit? _boundFor;
        private static Func<PartUnitProgression, int>? _getLevel;
        private static Action<PartUnitProgression, int>? _setLevel;

        /// <summary>The copy exists and the level to stop at can be given.</summary>
        public static bool Ready => _ready;

        /// <summary>The game method the copy was taken from.</summary>
        public static MethodInfo? Target { get; private set; }

        public static bool Install(string feature)
        {
            if (_tried)
            {
                return _ready;
            }

            _tried = true;
            try
            {
                // public void PartUnitProgression.Respec()
                Target = AccessTools.Method(typeof(PartUnitProgression), nameof(PartUnitProgression.Respec));

                // private int PartUnitProgression.m_CharacterLevel { get; set; }
                MethodInfo? getLevel = AccessTools.PropertyGetter(typeof(PartUnitProgression), "m_CharacterLevel");
                MethodInfo? setLevel = AccessTools.PropertySetter(typeof(PartUnitProgression), "m_CharacterLevel");
                if (getLevel == null || setLevel == null || getLevel.ReturnType != typeof(int))
                {
                    Log.Warn("[" + feature + "] the character level of a unit is not kept where it was in this game version; resets stay as the game does them.");
                    return false;
                }

                _getLevel = (Func<PartUnitProgression, int>)Delegate.CreateDelegate(typeof(Func<PartUnitProgression, int>), getLevel);
                _setLevel = (Action<PartUnitProgression, int>)Delegate.CreateDelegate(typeof(Action<PartUnitProgression, int>), setLevel);

                // public int BlueprintUnit.GetDefaultLevel()
                MethodInfo? defaultLevel = AccessTools.Method(typeof(BlueprintUnit), nameof(BlueprintUnit.GetDefaultLevel));
                bool bound = SafePatcher.OriginalCopy(feature, defaultLevel, AccessTools.Method(typeof(PristineRespec), nameof(GameDefaultLevel)))
                    && SafePatcher.PostfixAfterOthers(
                        feature,
                        defaultLevel,
                        AccessTools.Method(typeof(PristineRespec), nameof(AfterGetDefaultLevel)));
                _ready = bound && SafePatcher.OriginalCopy(feature, Target, AccessTools.Method(typeof(PristineRespec), nameof(GameRespec)));
            }
            catch (Exception e)
            {
                Log.Error("[" + feature + "] the game's own reset could not be prepared", e);
                _ready = false;
            }

            return _ready;
        }

        public static void Reset()
        {
            _tried = false;
            _ready = false;
            _boundOn = false;
            _boundFor = null;
        }

        /// <summary>The level the unmodified game resets this character to.</summary>
        public static int GameLevel(BaseUnitEntity unit)
        {
            int defaultLevel = _ready ? GameDefaultLevel(unit.Blueprint) : unit.Blueprint.GetDefaultLevel();
            return Math.Min(unit.Progression.CharacterLevel, defaultLevel);
        }

        /// <summary>
        /// Takes the character's levels off, from the top, until its level is no higher than
        /// <paramref name="level"/> (0 takes off everything). Does nothing to a character that is
        /// already there.
        /// </summary>
        public static void ResetTo(PartUnitProgression progression, int level)
        {
            if (!_ready)
            {
                throw new InvalidOperationException("the game's own reset is not available");
            }

            if (!HasCareer(progression))
            {
                // Nothing above level 0 to take off, and the game's loop starts by asking for a career.
                return;
            }

            // The game's loop asks for the starting level once, at its beginning, of the blueprint of
            // the unit it works on. That one question is answered with the level given here.
            _bound = level;
            _boundFor = progression.Owner.Blueprint;
            _boundOn = true;
            try
            {
                GameRespec(progression);
            }
            catch (InvalidOperationException) when (!HasCareer(progression))
            {
                // The loop took off the last career level, asked for the next career and found none:
                // everything but lowering the level number is done.
                _setLevel!(progression, _getLevel!(progression) - 1);
            }
            finally
            {
                _boundOn = false;
                _boundFor = null;
            }
        }

        public static bool HasCareer(PartUnitProgression progression)
        {
            foreach ((Kingmaker.UnitLogic.Progression.Paths.BlueprintCareerPath Blueprint, int Rank) _ in progression.AllCareerPaths)
            {
                return true;
            }

            return false;
        }

        // Replaced, when the mod starts, by the game's BlueprintUnit.GetDefaultLevel() as shipped.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int GameDefaultLevel(BlueprintUnit blueprint)
        {
            throw new NotImplementedException("the copy of GetDefaultLevel was not made");
        }

        // Replaced, when the mod starts, by the game's PartUnitProgression.Respec() as shipped.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void GameRespec(PartUnitProgression progression)
        {
            throw new NotImplementedException("the copy of the game's reset was not made");
        }

        private static void AfterGetDefaultLevel(BlueprintUnit __instance, ref int __result)
        {
            if (_boundOn && ReferenceEquals(__instance, _boundFor))
            {
                _boundOn = false;
                __result = _bound;
            }
        }
    }
}
