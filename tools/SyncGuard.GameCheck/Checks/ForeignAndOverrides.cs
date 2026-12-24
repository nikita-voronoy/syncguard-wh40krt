using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Kingmaker.Blueprints;
using Kingmaker.ElementsSystem.ContextData;
using Kingmaker.RuleSystem.Rules;
using Kingmaker.UnitLogic;

internal static partial class Program
{
    // ---------------------------------------------------------------- what ToyBox 1.7.34 does

    private static bool _changePolicy = true;
    private static bool _multiplyStats;
    private static bool _forceStacks;
    private static bool _flipCondition;

    private sealed class ProbeBlueprint : SimpleBlueprint
    {
    }

    private sealed class ProbeCondition : Kingmaker.ElementsSystem.Condition
    {
        public bool Answer = true;

        protected override bool CheckCondition() => Answer;

        protected override string GetConditionCaption() => "Probe";
    }

    private static void ForeignConditionCheck(Kingmaker.ElementsSystem.Condition __instance, ref bool __result)
    {
        if (__instance?.Owner == null)
        {
            return;
        }

        // Exact ToyBox Romance.Condition_Check_Patch.Postfix line 140: reads __instance.AssetGuid before any toggle check.
        _ = (__instance.Owner.AssetGuid, __instance.AssetGuid);
        if (_flipCondition)
        {
            __result = !__result;
        }
    }

    private static void ForeignPolicy(ref AttackHitPolicyType __result)
    {
        if (_changePolicy)
        {
            __result = AttackHitPolicyType.AutoHit;
            _changePolicy = false;
        }
    }

    private static void ForeignModifiedValue(ref int __result)
    {
        if (_multiplyStats)
        {
            __result = (int)Math.Round(__result * 1.2);
        }
    }

    private static void ForeignPermanentValue(ref int __result)
    {
        if (_multiplyStats)
        {
            __result = (int)Math.Round(__result * 1.2);
        }
    }

    private static void ForeignStacks(ref bool __result)
    {
        if (_forceStacks)
        {
            __result = true;
        }
    }

    private static int ForeignLevel(PartUnitProgression progression)
    {
        return int.MinValue;
    }

    private static IEnumerable<CodeInstruction> ForeignRespec(IEnumerable<CodeInstruction> code)
    {
        MethodInfo gameLevel = AccessTools.Method(typeof(BlueprintUnit), nameof(BlueprintUnit.GetDefaultLevel));
        foreach (CodeInstruction ci in code)
        {
            if (ci.Calls(gameLevel))
            {
                yield return new CodeInstruction(OpCodes.Pop);
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                ci.operand = AccessTools.Method(typeof(Program), nameof(ForeignLevel));
            }

            yield return ci;
        }
    }

    private static void ForeignPatches()
    {
        var foreign = new Harmony("0ToyBox0");
        foreign.Patch(AccessTools.DeclaredPropertyGetter(typeof(AttackHitPolicyContextData), "Current"),
            postfix: new HarmonyMethod(typeof(Program).GetMethod(nameof(ForeignPolicy), BindingFlags.NonPublic | BindingFlags.Static)));
        foreign.Patch(AccessTools.DeclaredPropertyGetter(typeof(Kingmaker.EntitySystem.Stats.ModifiableValue), "ModifiedValue"),
            postfix: new HarmonyMethod(typeof(Program).GetMethod(nameof(ForeignModifiedValue), BindingFlags.NonPublic | BindingFlags.Static)));
        foreign.Patch(AccessTools.DeclaredPropertyGetter(typeof(Kingmaker.EntitySystem.Stats.ModifiableValue), "PermanentValue"),
            postfix: new HarmonyMethod(typeof(Program).GetMethod(nameof(ForeignPermanentValue), BindingFlags.NonPublic | BindingFlags.Static)));
        foreign.Patch(AccessTools.DeclaredPropertyGetter(typeof(Kingmaker.EntitySystem.Stats.ModifiableValue.Modifier), "Stacks"),
            postfix: new HarmonyMethod(typeof(Program).GetMethod(nameof(ForeignStacks), BindingFlags.NonPublic | BindingFlags.Static)));
        foreign.Patch(AccessTools.Method(typeof(PartUnitProgression), nameof(PartUnitProgression.Respec)),
            transpiler: new HarmonyMethod(typeof(Program).GetMethod(nameof(ForeignRespec), BindingFlags.NonPublic | BindingFlags.Static)));
        foreign.Patch(AccessTools.DeclaredMethod(typeof(Kingmaker.ElementsSystem.Condition), nameof(Kingmaker.ElementsSystem.Condition.Check),
                new[] { typeof(Kingmaker.ElementsSystem.ConditionsChecker), typeof(Kingmaker.ElementsSystem.Interfaces.IConditionDebugContext) }),
            postfix: new HarmonyMethod(typeof(Program).GetMethod(nameof(ForeignConditionCheck), BindingFlags.NonPublic | BindingFlags.Static)));
        Console.WriteLine("another mod's patches applied (hit policy postfix, stat multiplier postfix, modifier stacks postfix, Condition.Check postfix, Respec transpiler)");
    }

    // ---------------------------------------------------------------- the checks

    private static void HitPolicy(Assembly mod)
    {
        Console.WriteLine("sim.hit-policy");
        Type fix = mod.GetType("SyncGuard.Fixes.HitPolicyFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null), "installs");
        fix.GetMethod("SetActive").Invoke(null, new object[] { true });
        _changePolicy = true;
        Expect(AttackHitPolicyContextData.Current == AttackHitPolicyType.Default, "in a room the game's own answer comes back");
        fix.GetMethod("SetActive").Invoke(null, new object[] { false });
        _changePolicy = true;
        Expect(AttackHitPolicyContextData.Current == AttackHitPolicyType.AutoHit, "outside a room the other mod is left alone");
    }

    private static void StatOverride(Assembly mod)
    {
        Console.WriteLine("sim.stat-override");
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        Type fix = mod.GetType("SyncGuard.Fixes.StatOverrideFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null), "installs");

        var stat = (Kingmaker.EntitySystem.Stats.ModifiableValue)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(
            typeof(Kingmaker.EntitySystem.Stats.ModifiableValue));
        typeof(Kingmaker.EntitySystem.Stats.ModifiableValue).GetField("<ModifiedValue>k__BackingField", any).SetValue(stat, 375);
        typeof(Kingmaker.EntitySystem.Stats.ModifiableValue).GetField("<PermanentValue>k__BackingField", any).SetValue(stat, 200);

        var modifier = new Kingmaker.EntitySystem.Stats.ModifiableValue.Modifier
        {
            ModDescriptor = Kingmaker.Enums.ModifierDescriptor.Difficulty,
            StackMode = Kingmaker.EntitySystem.Stats.ModifiableValue.StackMode.Default,
        };

        _multiplyStats = true;
        _forceStacks = true;
        fix.GetMethod("SetActive").Invoke(null, new object[] { true });
        Expect(stat.ModifiedValue == 375, "in a room 375 HP stays 375 despite a 1.2x stat multiplier");
        Expect(stat.PermanentValue == 200, "in a room 200 PermanentValue stays 200 despite a 1.2x stat multiplier");
        Expect(!modifier.Stacks, "in a room Difficulty modifier stays non-stacking despite forced stacking");

        fix.GetMethod("SetActive").Invoke(null, new object[] { false });
        Expect(stat.ModifiedValue == 450, "outside a room the 1.2x stat multiplier (450 HP) is left alone");
        Expect(stat.PermanentValue == 240, "outside a room the 1.2x PermanentValue multiplier (240) is left alone");
        Expect(modifier.Stacks, "outside a room forced stacking is left alone");
        _multiplyStats = false;
        _forceStacks = false;
    }

    private static void MapHighlightHash(Assembly mod)
    {
        Console.WriteLine("hash.map-highlight");
        const BindingFlags any = BindingFlags.NonPublic | BindingFlags.Static;
        Type fix = mod.GetType("SyncGuard.Fixes.MapHighlightHashFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null), "installs on MapObjectEntity.GetHash128");
        Expect(AccessTools.Method(typeof(Kingmaker.Items.ItemsEntityFactory), "CreateItemCopy",
            new[] { typeof(Kingmaker.Items.ItemEntity), typeof(int) }) != null, "finds ItemsEntityFactory.CreateItemCopy for combat-log isolation");

        // UnityEngine.Hash128.Append calls a native Unity icall unavailable outside UnityPlayer.dll;
        // verify BeforeHash / FinallyHash state masking and restoration directly.
        var entity = (Kingmaker.EntitySystem.Entities.MapObjectEntity)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(
            typeof(Kingmaker.EntitySystem.Entities.MapObjectEntity));
        MethodInfo before = fix.GetMethod("BeforeHash", any);
        MethodInfo after = fix.GetMethod("FinallyHash", any);

        entity.WasHighlightedOnReveal = true;
        fix.GetMethod("SetActive").Invoke(null, new object[] { false });
        object[] argsOff = { entity, false };
        before.Invoke(null, argsOff);
        Expect(entity.WasHighlightedOnReveal && !(bool)argsOff[1], "outside an active session WasHighlightedOnReveal is untouched");

        fix.GetMethod("SetActive").Invoke(null, new object[] { true });
        object[] argsOn = { entity, false };
        before.Invoke(null, argsOn);
        bool maskedDuringHash = !entity.WasHighlightedOnReveal && (bool)argsOn[1];
        after.Invoke(null, new object[] { entity, argsOn[1], null });
        Expect(maskedDuringHash && entity.WasHighlightedOnReveal,
            "with the fix WasHighlightedOnReveal is cleared during GetHash128 and restored right after");
        fix.GetMethod("SetActive").Invoke(null, new object[] { false });
    }

    private static void Respec(Assembly mod)
    {
        Console.WriteLine("sync.respec (the game's own reset)");
        Type pristine = mod.GetType("SyncGuard.Fixes.PristineRespec", true);
        Expect((bool)pristine.GetMethod("Install").Invoke(null, new object[] { "check" }), "a copy of the game's Respec() is made although another mod rewrote it");
        MethodInfo standIn = pristine.GetMethod("GameRespec", BindingFlags.NonPublic | BindingFlags.Static);
        try
        {
            standIn.Invoke(null, new object[] { null });
            Expect(false, "the copy runs");
        }
        catch (TargetInvocationException e)
        {
            Expect(!(e.InnerException is NotImplementedException), "the stand-in now holds the game's code (called with no unit it fails with "
                + e.InnerException.GetType().Name + ", not with its own placeholder)");
        }

        bool asksGame = false;
        foreach (CodeInstruction ci in PatchProcessor.GetOriginalInstructions(AccessTools.Method(typeof(PartUnitProgression), nameof(PartUnitProgression.Respec))))
        {
            asksGame |= ci.Calls(AccessTools.Method(typeof(BlueprintUnit), nameof(BlueprintUnit.GetDefaultLevel)));
        }

        Expect(asksGame, "the code copied asks the blueprint for the starting level, as shipped");
    }

    // Runs the game's own coroutine of a weather effect up to its wait, and looks at how long it means to wait.
    private static void WeatherFade(Assembly mod)
    {
        Console.WriteLine("sim.weather-fade");
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Type fix = mod.GetType("SyncGuard.Fixes.WeatherFadeFix", true);
        Type vfx = typeof(Owlcat.Runtime.Visual.Effects.WeatherSystem.VFXWeatherSystem);
        Type effectType = typeof(Kingmaker.UnitLogic.FactLogic.RunWeatherEffect);
        try
        {
            Expect((bool)fix.GetMethod("Install").Invoke(null, null), "finds the step of the weather effect's coroutine");

            // The picture's weather system: the simulation last asked for heavy weather, this machine happens to show 0.83.
            object system = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(vfx);
            var asked = new Owlcat.Runtime.Visual.Effects.WeatherSystem.InclemencyDependentSystem();
            asked.SetInclemency(Owlcat.Runtime.Visual.Effects.WeatherSystem.InclemencyType.Heavy);
            vfx.GetField("<SystemForWeatherController>k__BackingField", any).SetValue(system, asked);
            vfx.GetField("<Instance>k__BackingField", any).SetValue(null, system);
            FieldInfo shown = vfx.GetField("m_CurrentWeatherIntensity", any);

            // A weather controller with no weather of its own: telling it to clear does nothing.
            Type controller = typeof(Kingmaker.Controllers.WeatherController);
            controller.GetField("<Instance>k__BackingField", any).SetValue(null, System.Runtime.Serialization.FormatterServices.GetUninitializedObject(controller));

            MethodInfo fade = effectType.GetMethod("FadeCoroutine", any);
            Func<float> wait = () =>
            {
                shown.SetValue(system, 0.83f);
                object effect = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(effectType);
                var steps = (System.Collections.IEnumerator)fade.Invoke(effect, new object[] { 10f, 5f, null, null });
                steps.MoveNext();
                object inner = steps.Current;
                return (float)inner.GetType().GetField("seconds", any).GetValue(inner);
            };

            fix.GetMethod("SetActive").Invoke(null, new object[] { false });
            Expect(Math.Abs(wait() - 8.3f) < 0.001f, "without the fix the wait follows what this machine shows (0.83 x 10 s)");

            fix.GetMethod("SetActive").Invoke(null, new object[] { true });
            float fallback = wait();
            Expect(Math.Abs(fallback - 7.5f) < 0.001f, "with the fix and no intensity ranges it follows the weather asked for (heavy: 0.75 x 10 s), got " + fallback);
            Expect(Math.Abs((float)shown.GetValue(system) - 0.83f) < 0.0001f, "the picture has its own intensity back after the step");

            // An area's profile with its ranges: heavy weather is shown between 0.6 and 0.8.
            Type profileType = typeof(Owlcat.Runtime.Visual.Effects.WeatherSystem.WeatherProfile);
            object profile = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(profileType);
            profileType.GetField("m_InclemencyIntensityRanges", any).SetValue(profile, new Owlcat.Runtime.Visual.Effects.WeatherSystem.WeatherMinMaxArray
            {
                MinValues = new[] { 0f, 0.1f, 0.3f, 0.6f, 0.9f },
                MaxValues = new[] { 0f, 0.3f, 0.5f, 0.8f, 1f },
            });
            vfx.GetField("m_Profile", any).SetValue(system, profile);
            float agreed = wait();
            Expect(Math.Abs(agreed - 7f) < 0.001f, "with the fix it follows the middle of the range of the weather asked for (0.7 x 10 s), got " + agreed);

            // Another machine shows another intensity and still waits the same.
            shown.SetValue(system, 0.61f);
            object other = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(effectType);
            var otherSteps = (System.Collections.IEnumerator)fade.Invoke(other, new object[] { 10f, 5f, null, null });
            otherSteps.MoveNext();
            Expect(Math.Abs((float)otherSteps.Current.GetType().GetField("seconds", any).GetValue(otherSteps.Current) - 7f) < 0.001f
                && Math.Abs((float)shown.GetValue(system) - 0.61f) < 0.0001f, "a machine that shows 0.61 waits the same 7 s and keeps its picture");
        }
        catch (Exception e)
        {
            Exception inner = e is TargetInvocationException && e.InnerException != null ? e.InnerException : e;
            Expect(false, "the weather effect could be run here: " + inner.GetType().Name + ": " + inner.Message.Split('\n')[0]);
        }
        finally
        {
            fix.GetMethod("SetActive").Invoke(null, new object[] { false });
            vfx.GetField("<Instance>k__BackingField", any).SetValue(null, null);
        }
    }

    private static void Pause(Assembly mod)
    {
        Console.WriteLine("sim.pause-screen");
        Type fix = mod.GetType("SyncGuard.Fixes.PauseScreenFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null), "finds the pause step and the pause switch");
    }

    private static void ConditionOverride(Assembly mod)
    {
        Console.WriteLine("sim.condition-override");
        Type fix = mod.GetType("SyncGuard.Fixes.ConditionOverrideFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null), "installs on Element.AssetGuid, Condition.Check and romance CheckCondition methods");

        var owner = new ProbeBlueprint { name = "LeaderKeepFightingLong_MobAbility", AssetGuid = "bcdadfb215b34b07a13b7b37bb2016b5" };
        var unnamed = new ProbeCondition { name = string.Empty, Owner = owner, Answer = true };
        var named = new ProbeCondition { name = "$ProbeCondition$11111111-2222-3333-4444-555555555555", Owner = owner, Answer = true };

        _flipCondition = true;
        fix.GetMethod("SetActive").Invoke(null, new object[] { true });
        Expect(unnamed.AssetGuid == string.Empty, "in a room an unnamed Element returns an empty AssetGuid instead of throwing");
        Expect(named.AssetGuid == "11111111-2222-3333-4444-555555555555", "in a room a named Element keeps its AssetGuid");
        Expect(unnamed.Check(), "in a room Condition.Check on an unnamed condition succeeds and returns the game's own true despite foreign flip");

        fix.GetMethod("SetActive").Invoke(null, new object[] { false });
        Expect(!named.Check(), "outside a room another mod's Condition.Check override is left alone");
        bool threwOutside = false;
        try
        {
            _ = unnamed.Check();
        }
        catch (ArgumentOutOfRangeException)
        {
            threwOutside = true;
        }
        Expect(threwOutside, "outside a room Element.AssetGuid behaves exactly as shipped");
        _flipCondition = false;
    }

    private static void MovementOverride(Assembly mod)
    {
        Console.WriteLine("sim.movement-override");
        const BindingFlags any = BindingFlags.NonPublic | BindingFlags.Static;
        Type fix = mod.GetType("SyncGuard.Fixes.MovementOverrideFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null), "installs on PartMovable.ModifiedSpeedMps and UnitHelper move-command builders");

        MethodInfo beforeSpeed = fix.GetMethod("BeforeSpeed", any);
        MethodInfo firstSpeed = fix.GetMethod("FirstSpeed", any);
        MethodInfo lastSpeed = fix.GetMethod("LastSpeed", any);
        MethodInfo finallySpeed = fix.GetMethod("FinallySpeed", any);

        MethodInfo beforeCmd = fix.GetMethod("BeforeCmd", any);
        MethodInfo firstCmd = fix.GetMethod("FirstCmd", any);
        MethodInfo lastCmd = fix.GetMethod("LastCmd", any);
        MethodInfo finallyCmd = fix.GetMethod("FinallyCmd", any);

        fix.GetMethod("SetActive").Invoke(null, new object[] { true });
        object[] sState = { 0 };
        beforeSpeed.Invoke(null, sState);
        firstSpeed.Invoke(null, new object[] { 6.0f });
        object[] sLast = { null, 9.0f };
        lastSpeed.Invoke(null, sLast);
        finallySpeed.Invoke(null, new object[] { null, sState[0] });
        Expect(Math.Abs((float)sLast[1] - 6.0f) < 1e-5f, "in a room 6.0 m/s stays 6.0 m/s despite a 1.5x movement multiplier");

        var cmd = (Kingmaker.UnitLogic.Commands.UnitMoveToParams)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(
            typeof(Kingmaker.UnitLogic.Commands.UnitMoveToParams));
        cmd.OverrideSpeed = null;
        object[] cState = { 0 };
        beforeCmd.Invoke(null, cState);
        firstCmd.Invoke(null, new object[] { cmd });
        cmd.OverrideSpeed = 5.0f;
        lastCmd.Invoke(null, new object[] { null, cmd });
        finallyCmd.Invoke(null, new object[] { null, cState[0] });
        Expect(cmd.OverrideSpeed == null, "in a room null OverrideSpeed stays null despite foreign OverrideSpeed = 5");

        fix.GetMethod("SetActive").Invoke(null, new object[] { false });
        object[] sStateOff = { 0 };
        beforeSpeed.Invoke(null, sStateOff);
        firstSpeed.Invoke(null, new object[] { 6.0f });
        object[] sLastOff = { null, 9.0f };
        lastSpeed.Invoke(null, sLastOff);
        finallySpeed.Invoke(null, new object[] { null, sStateOff[0] });
        Expect(Math.Abs((float)sLastOff[1] - 9.0f) < 1e-5f, "outside a room the 1.5x movement multiplier is left alone");
    }

    private static void PauseRotate(Assembly mod)
    {
        Console.WriteLine("sim.pause-rotate");
        Type fix = mod.GetType("SyncGuard.Fixes.PauseRotateFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null), "installs on AbstractUnitEntity.ForceRotateToDesired");
    }

    private static void AnimationExit(Assembly mod)
    {
        Console.WriteLine("sim.anim-exit");
        Type fix = mod.GetType("SyncGuard.Fixes.AnimationExitFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null), "installs on WarhammerBuffLoopAction.SwitchToExit and UnitAnimationActionStun.SwitchToExit");

        var buffAction = (Kingmaker.Visual.Animation.Kingmaker.Actions.WarhammerBuffLoopAction)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.Visual.Animation.Kingmaker.Actions.WarhammerBuffLoopAction));
        var stunAction = (Kingmaker.Visual.Animation.Kingmaker.Actions.UnitAnimationActionStun)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.Visual.Animation.Kingmaker.Actions.UnitAnimationActionStun));

        Type buffHandleDataType = typeof(Kingmaker.Visual.Animation.Kingmaker.Actions.WarhammerBuffLoopAction)
            .GetNestedType("HandleData", BindingFlags.NonPublic);
        Type stunHandleDataType = typeof(Kingmaker.Visual.Animation.Kingmaker.Actions.UnitAnimationActionStun)
            .GetNestedType("HandleData", BindingFlags.NonPublic);

        var h1 = (Kingmaker.Visual.Animation.Kingmaker.UnitAnimationActionHandle)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.Visual.Animation.Kingmaker.UnitAnimationActionHandle));
        h1.ActionData = Activator.CreateInstance(buffHandleDataType, nonPublic: true);

        var h2 = (Kingmaker.Visual.Animation.Kingmaker.UnitAnimationActionHandle)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.Visual.Animation.Kingmaker.UnitAnimationActionHandle));
        h2.ActionData = Activator.CreateInstance(stunHandleDataType, nonPublic: true);

        fix.GetMethod("SetActive").Invoke(null, new object[] { true });
        buffAction.SwitchToExit(h1);
        stunAction.SwitchToExit(h2);
        Expect(h1.IsReleased && h1.ActionData == null, "in a room an interrupted buff-loop handle without ActiveAnimation releases cleanly instead of throwing");
        Expect(h2.IsReleased && h2.ActionData == null, "in a room an interrupted stun handle without ActiveAnimation releases cleanly instead of throwing");

        fix.GetMethod("SetActive").Invoke(null, new object[] { false });
        var h3 = (Kingmaker.Visual.Animation.Kingmaker.UnitAnimationActionHandle)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.Visual.Animation.Kingmaker.UnitAnimationActionHandle));
        h3.ActionData = Activator.CreateInstance(buffHandleDataType, nonPublic: true);
        bool threw = false;
        try
        {
            buffAction.SwitchToExit(h3);
        }
        catch (NullReferenceException)
        {
            threw = true;
        }
        Expect(threw, "outside a room WarhammerBuffLoopAction.SwitchToExit behaves as shipped");
    }
}
