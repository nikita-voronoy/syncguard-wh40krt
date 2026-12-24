using System;
using System.Reflection;
using HarmonyLib;
using Kingmaker.UnitLogic.FactLogic;
using Owlcat.Runtime.Visual.Effects.WeatherSystem;
using SyncGuard.Core;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// Some effects change the weather (RunWeatherEffect: the warp storms of a few story places). The
    /// change is done in two steps by a coroutine of the simulation: first the weather that is there
    /// is told to clear, then, after a wait, the effect's own weather is set. Setting it changes the
    /// player's weather state and draws from the Weather random stream; both are part of the state hash.
    ///
    /// The length of the wait is "the weather's current intensity times the fade speed", and that
    /// intensity is read from the picture: VFXWeatherSystem.CurrentWeatherIntensity, which the visual
    /// system picks with Unity's own random numbers inside the range of the current weather. No two
    /// machines pick the same. Seen live on 2026-11-20 in Vect's throne room: the client set the effect's
    /// weather at tick 8986604, the host had not yet, and the game reported a desync six ticks later.
    /// The effect starts again on every load, so every resync ran into it again within ten seconds.
    ///
    /// While this fix is active, the coroutine sees an intensity computed from what the simulation
    /// itself last told the weather to be: the middle of the intensity range of that weather. The
    /// value is the same on every machine, and so is the tick on which the effect's weather is set.
    /// The picture keeps its own intensity: it is put back as soon as the coroutine's step is over,
    /// and the visual system computes it anew every frame anyway. The effect may switch a moment
    /// earlier or later than the old weather has faded on screen; nothing else changes.
    ///
    /// Only the coroutine's own step is patched (it is called through an interface, so the patch
    /// always takes hold); the value is exchanged in the field it is read from, not at the read,
    /// which the JIT may have folded into the caller.
    ///
    /// It changes when the simulation does something, so it is active only when every player has it.
    /// </summary>
    internal static class WeatherFadeFix
    {
        public const string Id = "sim.weather-fade/1";

        private static AccessTools.FieldRef<VFXWeatherSystem, float>? _intensity;
        private static bool _active;
        private static int _noted;

        public static bool Install()
        {
            MethodInfo? step = Step();
            if (step == null)
            {
                return false;
            }

            _intensity = AccessTools.FieldRefAccess<VFXWeatherSystem, float>("m_CurrentWeatherIntensity");
            return SafePatcher.PrefixAndFinalizer(
                Id,
                step,
                AccessTools.Method(typeof(WeatherFadeFix), nameof(Before)),
                AccessTools.Method(typeof(WeatherFadeFix), nameof(After)));
        }

        public static void SetActive(bool active)
        {
            _active = active;
        }

        /// <summary>The intensity every machine agrees on: the middle of the range of the weather the simulation last asked for.</summary>
        public static float StandIn(VFXWeatherSystem system)
        {
            int level = (int)system.CurrentWeatherInclemency;
            WeatherMinMaxArray? ranges = system.Profile?.InclemencyIntensityRanges;
            float[]? low = ranges?.MinValues;
            float[]? high = ranges?.MaxValues;
            if (low != null && high != null && level >= 0 && level < low.Length && level < high.Length)
            {
                return (low[level] + high[level]) * 0.5f;
            }

            return level * 0.25f;
        }

        // private IEnumerator RunWeatherEffect.FadeCoroutine(float, float, InclemencyType?, Action): the step of its state machine.
        private static MethodInfo? Step()
        {
            foreach (Type nested in typeof(RunWeatherEffect).GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public))
            {
                if (nested.Name.StartsWith("<FadeCoroutine>", StringComparison.Ordinal))
                {
                    return AccessTools.Method(nested, "MoveNext");
                }
            }

            return null;
        }

        // Runs on every step of the coroutine. Only the first one reads the intensity, and on that one the
        // weather has not been told to clear yet, so the weather asked about is the one that is fading out.
        private static void Before(out float? __state)
        {
            __state = null;
            if (!_active || _intensity == null)
            {
                return;
            }

            try
            {
                VFXWeatherSystem system = VFXWeatherSystem.Instance;
                if ((object)system == null)
                {
                    return;
                }

                ref float shown = ref _intensity(system);
                float agreed = StandIn(system);
                __state = shown;
                if (_noted < 3 && Math.Abs(shown - agreed) > 0.0001f)
                {
                    _noted++;
                    Log.Info("[" + Id + "] a weather effect changes the weather: its wait is counted from intensity "
                        + agreed.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + " (weather " + system.CurrentWeatherInclemency
                        + "), not from the " + shown.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture) + " this machine happens to show.");
                }

                shown = agreed;
            }
            catch (Exception e)
            {
                __state = null;
                Log.Error("[" + Id + "] could not give the weather effect an agreed intensity", e);
            }
        }

        // A finalizer: the picture gets its own value back whether the step returned or threw.
        private static Exception? After(Exception? __exception, float? __state)
        {
            if (__state.HasValue && _intensity != null)
            {
                try
                {
                    VFXWeatherSystem system = VFXWeatherSystem.Instance;
                    if ((object)system != null)
                    {
                        _intensity(system) = __state.Value;
                    }
                }
                catch (Exception e)
                {
                    Log.Error("[" + Id + "] could not put the shown weather intensity back", e);
                }
            }

            return __exception;
        }
    }
}
