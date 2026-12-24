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

internal static class Program
{
    private static int _failed;

    private static int Main(string[] args)
    {
        Assembly mod = Assembly.LoadFrom(args.Length > 0 ? args[0] : "SyncGuard.dll");
        Console.WriteLine("mod: " + mod.GetName().Version);
        if (args.Length > 1 && args[1] == "jit")
        {
            return Jit(mod);
        }

        ForeignPatches();
        HitPolicy(mod);
        StatOverride(mod);
        ConditionOverride(mod);
        MovementOverride(mod);
        PauseRotate(mod);
        AnimationExit(mod);
        VirtualPosition(mod);
        AreaTransition(mod);
        EntityReveal(mod);
        SpaceCombatSkip(mod);
        ErrorPath(mod);
        VendorStart(mod);
        AreaEffectPattern(mod);
        MapHighlightHash(mod);
        Respec(mod);
        Pause(mod);
        WeatherFade(mod);
        SafePatcherRollback(mod);
        Console.WriteLine("rng.idle-variants");
        Type idle = mod.GetType("SyncGuard.Fixes.IdleVariantsFix", true);
        Expect((bool)idle.GetMethod("Install").Invoke(null, null), "finds the idle-variant step");
        Console.WriteLine("sync.ship-weapon");
        Type ship = mod.GetType("SyncGuard.Fixes.ShipWeaponSlotFix", true);
        Expect((bool)ship.GetMethod("Install").Invoke(null, null), "finds the weapons panel button and the weapon index");
        Console.WriteLine("save.share / resync.auto");
        Type shared = mod.GetType("SyncGuard.Net.SharedSave", true);
        shared.GetMethod("Install").Invoke(null, null);
        Expect((bool)shared.GetField("_installed", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null), "finds the moment a save is written");
        Type dialog = mod.GetType("SyncGuard.Recovery.ResyncDialog", true);
        dialog.GetMethod("Install").Invoke(null, null);
        Expect((bool)dialog.GetField("_installed", BindingFlags.NonPublic | BindingFlags.Static).GetValue(null), "finds the game's desync dialog");
        Console.WriteLine("net.rejoin");
        Type pm = typeof(Kingmaker.Networking.PhotonManager);
        Expect(AccessTools.Method(pm, "CreateRoom", new[] { typeof(Photon.Realtime.EnterRoomParams) }) != null
            && AccessTools.Method(pm, "Photon.Realtime.IConnectionCallbacks.OnDisconnected") != null
            && AccessTools.Method(pm, "Photon.Realtime.IInRoomCallbacks.OnPlayerLeftRoom") != null
            && AccessTools.Method(pm, "Photon.Realtime.IInRoomCallbacks.OnPlayerEnteredRoom") != null, "room creation, the disconnect and the player left/entered callbacks exist");
        Expect(AccessTools.Method(pm, "Photon.Realtime.IMatchmakingCallbacks.OnJoinRoomFailed") != null
            && AccessTools.Method(pm, "GetActorNumbersAtStart") != null
            && AccessTools.Field(pm, "m_LoadBalancingClient") != null, "the refused-join callback, the list of players for a load and the network client exist");
        Type lbc = typeof(Photon.Realtime.LoadBalancingClient);
        Expect(AccessTools.Method(lbc, "ReconnectAndRejoin") != null && AccessTools.Method(lbc, "ReconnectToMaster") != null
            && AccessTools.Method(lbc, "OpRejoinRoom", new[] { typeof(string) }) != null
            && AccessTools.Method(lbc, "OpLeaveRoom", new[] { typeof(bool), typeof(bool) }) != null, "the ways back into a room, and the way out of it for good, exist");
        Expect(AccessTools.Method(typeof(Kingmaker.Networking.CommandNetManager), "OnCommandsReceived") != null
            && AccessTools.Method(typeof(Kingmaker.Networking.MessageNetManager), "OnMessage") != null
            && AccessTools.Method(typeof(Kingmaker.Controllers.RealTimeController), "NextTickCommandsReady") != null
            && AccessTools.Method(typeof(Kingmaker.Networking.NetGameFsm.NetGame), "StartGame", new[] { typeof(Kingmaker.EntitySystem.Persistence.SaveInfoKey), typeof(Action) }) != null,
            "the game's tick-message handler, lockstep readiness gate and StartGame exist");
        Console.WriteLine("  (patching them needs the game running: PhotonManager cannot be initialised outside Unity)");
        Console.WriteLine("net.rejoin: tick messages");
        Type resend = mod.GetType("SyncGuard.Net.TickResend", true);
        try { resend.GetMethod("Install").Invoke(null, null); } catch (Exception e) { Console.WriteLine("  " + (e.InnerException ?? e).Message.Split('\n')[0]); }
        Console.WriteLine("  installed here: " + resend.GetProperty("Installed").GetValue(null) + " (the message send itself is on PhotonManager, which needs the game)");

        // 0.6.18 held back the game's own tick messages it took for copies, and both games stood still.
        // Whatever the mod hangs on the three places a player's tick enters the game may only look.
        MethodBase[] entries =
        {
            AccessTools.Method(typeof(Kingmaker.GameCommands.GameCommandQueue), "PushCommandsForPlayer"),
            AccessTools.Method(typeof(Kingmaker.Controllers.Units.UnitCommandBuffer), "PushCommandsForPlayer"),
            AccessTools.Method(typeof(Kingmaker.Controllers.Net.SynchronizedDataController), "PushDataForPlayer"),
        };
        int looking = 0;
        bool holding = false;
        foreach (MethodBase entry in entries)
        {
            Patches info = entry == null ? null : Harmony.GetPatchInfo(entry);
            if (info == null)
            {
                continue;
            }

            foreach (Patch patch in info.Prefixes)
            {
                if (patch.PatchMethod.DeclaringType.Assembly != mod)
                {
                    continue;
                }

                looking++;
                holding |= patch.PatchMethod.ReturnType != typeof(void);
            }
        }

        Expect(entries[0] != null && entries[1] != null && entries[2] != null && !holding,
            "nothing of the mod can hold back a player's tick on its way into the game (" + looking + " place(s) watched)");
        Console.WriteLine("roles.remember");
        Expect(AccessTools.Method(typeof(Kingmaker.Code.UI.MVVM.View.LoadingScreen.LoadingScreenBaseView), "DestroyViewImplementation") != null,
            "the moment the loading screen closes exists");
        Console.WriteLine("  (patching it needs the game running: its body touches PhotonManager, which cannot be initialised outside Unity)");
        Console.WriteLine(_failed == 0 ? "ALL OK" : _failed + " FAILED");
        return _failed == 0 ? 0 : 1;
    }

    private static void Expect(bool ok, string what)
    {
        if (!ok)
        {
            _failed++;
        }

        Console.WriteLine((ok ? "  ok   " : "  FAIL ") + what);
    }

    private static void RollbackPrefix()
    {
    }

    private static void SafePatcherRollback(Assembly mod)
    {
        Console.WriteLine("safe-patcher rollback");
        Type patcher = mod.GetType("SyncGuard.Core.SafePatcher", true);
        MethodInfo prefix = patcher.GetMethod("Prefix", BindingFlags.Public | BindingFlags.Static);
        MethodInfo target = typeof(Kingmaker.Game).GetProperty(nameof(Kingmaker.Game.IsPaused)).GetMethod;
        MethodInfo marker = typeof(Program).GetMethod(nameof(RollbackPrefix), BindingFlags.NonPublic | BindingFlags.Static);

        Expect((bool)prefix.Invoke(null, new object[] { "test.rollback", target, marker }),
            "applies the first patch of a feature");
        bool second = (bool)prefix.Invoke(null, new object[] { "test.rollback", null, marker });
        Patches info = Harmony.GetPatchInfo(target);
        bool left = info != null && info.Prefixes.Any(p => p.PatchMethod == marker);
        Expect(!second && !left, "a missing later target rolls back earlier patches of the same feature");
    }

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

    private static void VirtualPosition(Assembly mod)
    {
        Console.WriteLine("sim.virtual-pos");
        const BindingFlags any = BindingFlags.NonPublic | BindingFlags.Static;
        Type fix = mod.GetType("SyncGuard.Fixes.VirtualPositionFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null), "installs on simulation ticks, starship hit-location, VirtualPositionController, charge cache and single-node blocker");

        MethodInfo setHologram = AccessTools.DeclaredPropertySetter(
            typeof(Kingmaker.UnitLogic.UnitPredictionManager),
            nameof(Kingmaker.UnitLogic.UnitPredictionManager.RealHologramPosition));
        MethodInfo enterSim = fix.GetMethod("EnterSimStep", any);
        MethodInfo leaveSim = fix.GetMethod("LeaveSimStep", any);
        MethodInfo beforeHit = fix.GetMethod("BeforeStarshipHitLocation", any);
        MethodInfo finallyHit = fix.GetMethod("FinallyStarshipHitLocation", any);
        MethodInfo beforePartial = fix.GetMethod("BeforeFindPartialCachedPath", any);
        MethodInfo beforeBlock = fix.GetMethod("BeforeBlockerBlock", any);
        Type stateType = fix.GetNestedType("HologramState", BindingFlags.NonPublic);

        var pos = new UnityEngine.Vector3(12f, 0f, 34f);
        setHologram.Invoke(null, new object[] { (UnityEngine.Vector3?)pos });

        fix.GetMethod("SetActive").Invoke(null, new object[] { true });
        object[] uiState = { Activator.CreateInstance(stateType) };
        beforeHit.Invoke(null, uiState);
        Expect(Kingmaker.UnitLogic.UnitPredictionManager.RealHologramPosition == pos,
            "outside simulation steps UI hover predictions still see RealHologramPosition");

        enterSim.Invoke(null, null);
        try
        {
            object[] simState = { Activator.CreateInstance(stateType) };
            beforeHit.Invoke(null, simState);
            bool clearedInSim = !Kingmaker.UnitLogic.UnitPredictionManager.RealHologramPosition.HasValue;
            finallyHit.Invoke(null, new object[] { null, simState[0] });
            Expect(clearedInSim && Kingmaker.UnitLogic.UnitPredictionManager.RealHologramPosition == pos,
                "inside a simulation step RealHologramPosition is masked to null and restored afterwards");
        }
        finally
        {
            leaveSim.Invoke(null, new object[] { null });
            setHologram.Invoke(null, new object[] { null });
        }

        object[] partialArgs = { null };
        bool runPartialWhenOn = (bool)beforePartial.Invoke(null, partialArgs);
        Expect(!runPartialWhenOn && partialArgs[0] == null, "FindPartialCachedPath is bypassed so charge paths are never sliced across different targets");

        var crowdUnit = (Kingmaker.Mechanics.Entities.LightweightUnitEntity)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.Mechanics.Entities.LightweightUnitEntity));
        var realUnit = (Kingmaker.EntitySystem.Entities.UnitEntity)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.EntitySystem.Entities.UnitEntity));
        var crowdBlocker = new Kingmaker.Pathfinding.WarhammerSingleNodeBlocker(crowdUnit);
        var realBlocker = new Kingmaker.Pathfinding.WarhammerSingleNodeBlocker(realUnit);
        var dummyNode = (Pathfinding.GraphNode)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.Pathfinding.CustomGridNode));
        Expect(!(bool)beforeBlock.Invoke(null, new object[] { crowdBlocker, dummyNode })
            && (bool)beforeBlock.Invoke(null, new object[] { realBlocker, dummyNode }),
            "decorative LightweightUnitEntity crowd blockers are skipped while real combat units block normally");

        Patches overwatchPatches = Harmony.GetPatchInfo(
            AccessTools.DeclaredMethod(typeof(Kingmaker.Controllers.Units.OverwatchController), nameof(Kingmaker.Controllers.Units.OverwatchController.Tick)));
        Expect(overwatchPatches != null && overwatchPatches.Prefixes.Count > 0 && overwatchPatches.Finalizers.Count > 0,
            "OverwatchController.Tick is bracketed as a simulation step");

        fix.GetMethod("SetActive").Invoke(null, new object[] { false });
    }

    private static void AreaTransition(Assembly mod)
    {
        Console.WriteLine("sync.area-transition");
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Type fix = mod.GetType("SyncGuard.Fixes.AreaTransitionFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null), "installs on AreaTransitionGroupCommand.OnAction, CutscenePlayerData.CheckIsAnyAnchorActive and SleepingUnitsController.ShouldBeSleeping");

        var unit = (Kingmaker.EntitySystem.Entities.UnitEntity)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.EntitySystem.Entities.UnitEntity));
        FieldInfo fogField = typeof(Kingmaker.EntitySystem.Entities.Base.Entity).GetField("m_IsInFogOfWar", any);
        FieldInfo inGameField = typeof(Kingmaker.EntitySystem.Entities.Base.Entity).GetField("m_IsInGame", any);
        FieldInfo idField = typeof(Kingmaker.EntitySystem.Entities.Base.Entity).GetField("<UniqueId>k__BackingField", any);
        idField.SetValue(unit, "probe-anchor-unit");
        unit.Proxy = new Kingmaker.EntitySystem.Entities.Base.EntityServiceProxy("probe-anchor-unit") { Entity = unit };
        inGameField.SetValue(unit, true);
        unit.IsInCameraFrustumDeterministic = true;
        fogField.SetValue(unit, true);

        MethodInfo beforeSleep = fix.GetMethod("BeforeShouldBeSleeping", BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo finallySleep = fix.GetMethod("FinallyShouldBeSleeping", BindingFlags.NonPublic | BindingFlags.Static);
        Type fogStateType = fix.GetNestedType("FogState", BindingFlags.NonPublic);

        fix.GetMethod("SetActive").Invoke(null, new object[] { false });
        object[] offState = { unit, Activator.CreateInstance(fogStateType) };
        beforeSleep.Invoke(null, offState);
        Expect((bool)fogField.GetValue(unit), "when inactive m_IsInFogOfWar is untouched");

        fix.GetMethod("SetActive").Invoke(null, new object[] { true });
        object[] onState = { unit, Activator.CreateInstance(fogStateType) };
        beforeSleep.Invoke(null, onState);
        bool awakeDuringCheck = !(bool)fogField.GetValue(unit);
        finallySleep.Invoke(null, new object[] { unit, null, onState[1] });
        Expect(awakeDuringCheck && (bool)fogField.GetValue(unit),
            "during ShouldBeSleeping an on-camera unit ignores stale local GPU m_IsInFogOfWar and restores it right after");

        var offScreenUnit = (Kingmaker.Mechanics.Entities.LightweightUnitEntity)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.Mechanics.Entities.LightweightUnitEntity));
        idField.SetValue(offScreenUnit, "probe-offscreen-unit");
        offScreenUnit.Proxy = new Kingmaker.EntitySystem.Entities.Base.EntityServiceProxy("probe-offscreen-unit") { Entity = offScreenUnit };
        inGameField.SetValue(offScreenUnit, true);
        offScreenUnit.IsInCameraFrustumDeterministic = false;
        fogField.SetValue(offScreenUnit, false);
        object[] offCamState = { offScreenUnit, Activator.CreateInstance(fogStateType) };
        beforeSleep.Invoke(null, offCamState);
        bool sleepingDuringCheck = (bool)fogField.GetValue(offScreenUnit);
        finallySleep.Invoke(null, new object[] { offScreenUnit, null, offCamState[1] });
        Expect(sleepingDuringCheck && !(bool)fogField.GetValue(offScreenUnit),
            "during ShouldBeSleeping an off-camera out-of-range unit ignores a local FoW-disable override and restores it right after");

        var player = (Kingmaker.AreaLogic.Cutscenes.CutscenePlayerData)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.AreaLogic.Cutscenes.CutscenePlayerData));
        typeof(Kingmaker.AreaLogic.Cutscenes.CutscenePlayerData).GetField("Anchors", any)
            .SetValue(player, new List<Kingmaker.EntitySystem.Entities.Base.EntityRef> { new Kingmaker.EntitySystem.Entities.Base.EntityRef(unit) });
        MethodInfo beforeAnchor = fix.GetMethod("BeforeCheckIsAnyAnchorActive", BindingFlags.NonPublic | BindingFlags.Static);
        object[] anchorArgs = { player, false };
        bool runOrigAnchor = (bool)beforeAnchor.Invoke(null, anchorArgs);
        Expect(!runOrigAnchor && (bool)anchorArgs[1],
            "CheckIsAnyAnchorActive treats an on-camera anchor as active even when local GPU m_IsInFogOfWar is true");

        typeof(Kingmaker.AreaLogic.Cutscenes.CutscenePlayerData).GetField("Anchors", any)
            .SetValue(player, new List<Kingmaker.EntitySystem.Entities.Base.EntityRef> { new Kingmaker.EntitySystem.Entities.Base.EntityRef(offScreenUnit) });
        object[] offAnchorArgs = { player, true };
        bool runOrigOffAnchor = (bool)beforeAnchor.Invoke(null, offAnchorArgs);
        Expect(!runOrigOffAnchor && !(bool)offAnchorArgs[1],
            "CheckIsAnyAnchorActive treats an off-camera out-of-range anchor as inactive even when local FoW was forced false");

        var locator = (Kingmaker.View.LocatorEntity)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.View.LocatorEntity));
        idField.SetValue(locator, "probe-locator-anchor");
        locator.Proxy = new Kingmaker.EntitySystem.Entities.Base.EntityServiceProxy("probe-locator-anchor") { Entity = locator };
        inGameField.SetValue(locator, true);
        locator.IsInCameraFrustumDeterministic = false;
        typeof(Kingmaker.AreaLogic.Cutscenes.CutscenePlayerData).GetField("Anchors", any)
            .SetValue(player, new List<Kingmaker.EntitySystem.Entities.Base.EntityRef> { new Kingmaker.EntitySystem.Entities.Base.EntityRef(locator) });
        object[] locatorArgs = { player, false };
        bool runOrigLocator = (bool)beforeAnchor.Invoke(null, locatorArgs);
        Expect(!runOrigLocator && (bool)locatorArgs[1],
            "CheckIsAnyAnchorActive keeps non-FoW anchors (LocatorEntity, IsAffectedByFogOfWar == false) active even off-camera");

        fix.GetMethod("SetActive").Invoke(null, new object[] { false });
    }

    private static void EntityReveal(Assembly mod)
    {
        Console.WriteLine("sim.entity-reveal");
        const BindingFlags any = BindingFlags.NonPublic | BindingFlags.Static;
        Type fix = mod.GetType("SyncGuard.Fixes.EntityRevealFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null),
            "installs on EntityVisibilityForPlayerController.Update");

        var unit = (Kingmaker.Mechanics.Entities.LightweightUnitEntity)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.Mechanics.Entities.LightweightUnitEntity));
        FieldInfo fogField = typeof(Kingmaker.EntitySystem.Entities.Base.Entity).GetField("m_IsInFogOfWar", any | BindingFlags.Instance);
        MethodInfo before = fix.GetMethod("BeforeUpdate", any);
        MethodInfo finallyUpdate = fix.GetMethod("FinallyUpdate", any);
        Type stateType = fix.GetNestedType("FogState", BindingFlags.NonPublic);

        fix.GetMethod("SetActive").Invoke(null, new object[] { false });
        unit.IsInCameraFrustumDeterministic = false;
        fogField.SetValue(unit, false);
        object[] offState = { unit, Activator.CreateInstance(stateType) };
        before.Invoke(null, offState);
        Expect(!(bool)fogField.GetValue(unit), "when inactive m_IsInFogOfWar is untouched");

        fix.GetMethod("SetActive").Invoke(null, new object[] { true });
        object[] staleState = { unit, Activator.CreateInstance(stateType) };
        before.Invoke(null, staleState);
        bool maskedToFog = (bool)fogField.GetValue(unit);
        finallyUpdate.Invoke(null, new object[] { unit, null, staleState[1] });
        Expect(maskedToFog && !(bool)fogField.GetValue(unit),
            "off-camera out-of-range entity ignores stale local fog=false while deciding visibility and restores it right after");

        unit.IsInCameraFrustumDeterministic = true;
        fogField.SetValue(unit, true);
        object[] onCamState = { unit, Activator.CreateInstance(stateType) };
        before.Invoke(null, onCamState);
        bool maskedToClear = !(bool)fogField.GetValue(unit);
        finallyUpdate.Invoke(null, new object[] { unit, null, onCamState[1] });
        Expect(maskedToClear && (bool)fogField.GetValue(unit),
            "on-camera entity ignores stale local fog=true while deciding visibility and restores it right after");
        fix.GetMethod("SetActive").Invoke(null, new object[] { false });
    }

    private static void SpaceCombatSkip(Assembly mod)
    {
        Console.WriteLine("space.skip-combat");
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Type fix = mod.GetType("SyncGuard.Fixes.SpaceCombatSkipFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null),
            "installs on SignalGameCommand.ExecuteInternal, TurnController.Tick, AiBrainController.Tick and MeteorStreamController.Tick");

        MethodInfo beforeSignal = fix.GetMethod("BeforeSignalExecute", BindingFlags.NonPublic | BindingFlags.Static);
        uint autoWinKey = (uint)fix.GetField("AutoWinSignalKey", any).GetValue(null);
        uint fightKey = (uint)fix.GetField("FightSignalKey", any).GetValue(null);

        var ordinarySignal = new Kingmaker.GameCommands.SignalGameCommand(1u);
        var autoWinSignal = new Kingmaker.GameCommands.SignalGameCommand(autoWinKey);
        var fightSignal = new Kingmaker.GameCommands.SignalGameCommand(fightKey);
        Expect((bool)beforeSignal.Invoke(null, new object[] { ordinarySignal }),
            "ordinary SignalGameCommand keys pass straight through to SignalService");
        Expect(!(bool)beforeSignal.Invoke(null, new object[] { autoWinSignal })
            && !(bool)beforeSignal.Invoke(null, new object[] { fightSignal }),
            "magic AutoWinSignalKey and FightSignalKey are intercepted cleanly before SignalService");

        Expect(AccessTools.PropertyGetter(typeof(Kingmaker.Controllers.TurnBased.TurnController), nameof(Kingmaker.Controllers.TurnBased.TurnController.CombatRound)) != null,
            "TurnController.CombatRound per-battle round counter exists");

        var survival = (Kingmaker.AreaLogic.TimeSurvival.TimeSurvival)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.AreaLogic.TimeSurvival.TimeSurvival));
        typeof(Kingmaker.AreaLogic.TimeSurvival.TimeSurvival).GetField("<RoundsLeft>k__BackingField", any).SetValue(survival, 5);
        var roundsRef = (AccessTools.FieldRef<Kingmaker.AreaLogic.TimeSurvival.TimeSurvival, int>)
            fix.GetField("_roundsLeftField", any).GetValue(null);
        roundsRef(survival) = 0;
        Expect(survival.RoundsLeft == 0, "TimeSurvival.RoundsLeft backing field ref clears survival countdown cleanly");
    }

    private static void ErrorPath(Assembly mod)
    {
        Console.WriteLine("sim.error-path");
        const BindingFlags any = BindingFlags.NonPublic | BindingFlags.Static;
        Type fix = mod.GetType("SyncGuard.Fixes.ErrorPathFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null), "installs on UnitMovementAgentBase.StartMovingWithPath");

        MethodInfo after = fix.GetMethod("AfterStartMoving", any);
        FieldInfo emptyField = fix.GetField("EmptyPoints", any);
        var empty = (List<UnityEngine.Vector3>)emptyField.GetValue(null);
        var errPath = Kingmaker.Pathfinding.ForcedPath.ErrorPath;
        Expect(errPath != null && errPath.error && errPath.vectorPath == null, "ForcedPath.ErrorPath starts with error=true and vectorPath=null");
        errPath.vectorPath = empty;
        after.Invoke(null, new object[] { null, errPath, true });
        Expect(errPath.vectorPath == null, "finalizer restores ForcedPath.ErrorPath.vectorPath back to null");
    }

    private static void VendorStart(Assembly mod)
    {
        Console.WriteLine("sync.vendor-start");
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Type fix = mod.GetType("SyncGuard.Fixes.VendorStartSyncFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null),
            "installs on FactionVendorInformationVM.StartTrade and StartTradingGameCommand..ctor");

        FieldInfo sInstanceField = typeof(Kingmaker.Game).GetField("s_Instance", any);
        object prevInstance = sInstanceField.GetValue(null);

        var game = (Kingmaker.Game)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Kingmaker.Game));
        var queue = new Kingmaker.GameCommands.GameCommandQueue();
        var state = (Kingmaker.EntitySystem.PersistentState)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(
            typeof(Kingmaker.EntitySystem.PersistentState));
        var areaState = (Kingmaker.EntitySystem.AreaPersistentState)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(
            typeof(Kingmaker.EntitySystem.AreaPersistentState));
        typeof(Kingmaker.EntitySystem.AreaPersistentState).GetField("Settings", any)
            .SetValue(areaState, new Kingmaker.EntitySystem.RuntimeAreaSettings());
        state.LoadedAreaState = areaState;
        typeof(Kingmaker.Game).GetField("GameCommandQueue", any).SetValue(game, queue);
        typeof(Kingmaker.Game).GetField("State", any).SetValue(game, state);

        var vm = (Kingmaker.Code.UI.MVVM.VM.ServiceWindows.CharacterInfo.Sections.FactionsReputation.FactionVendorInformationVM)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(
                typeof(Kingmaker.Code.UI.MVVM.VM.ServiceWindows.CharacterInfo.Sections.FactionsReputation.FactionVendorInformationVM));

        try
        {
            sInstanceField.SetValue(null, game);

            fix.GetMethod("SetActive").Invoke(null, new object[] { false });
            vm.StartTrade();
            Expect(queue.ContainsCommand<Kingmaker.GameCommands.StartTradingGameCommand>(c => !c.IsSynchronized),
                "outside a room FactionVendorInformationVM.StartTrade queues local-only StartTradingGameCommand when CapitalPartyMode is false");
            var cmdOff = new Kingmaker.GameCommands.StartTradingGameCommand(null, isSynchronized: false);
            Expect(!cmdOff.IsSynchronized, "outside a room StartTradingGameCommand(isSynchronized: false) stays local-only");

            queue.Clear();
            fix.GetMethod("SetActive").Invoke(null, new object[] { true });
            vm.StartTrade();
            Expect(queue.ContainsCommand<Kingmaker.GameCommands.StartTradingGameCommand>(c => c.IsSynchronized),
                "in a room FactionVendorInformationVM.StartTrade queues synchronized StartTradingGameCommand when CapitalPartyMode is false");
            var cmdOn = new Kingmaker.GameCommands.StartTradingGameCommand(null, isSynchronized: false);
            Expect(cmdOn.IsSynchronized, "in a room StartTradingGameCommand promotes isSynchronized to true");
        }
        finally
        {
            fix.GetMethod("SetActive").Invoke(null, new object[] { false });
            sInstanceField.SetValue(null, prevInstance);
        }
    }

    private static void AreaEffectPattern(Assembly mod)
    {
        Console.WriteLine("sim.area-effect-pattern");
        const BindingFlags any = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Type fix = mod.GetType("SyncGuard.Fixes.AreaEffectPatternFix", true);
        Expect((bool)fix.GetMethod("Install").Invoke(null, null),
            "installs on SceneLoader.ScanNavMesh, GraphUpdateRouter.OnEnable, CustomGridGraph.UpdateAreaInit, DestructibleEntityView.ChangeStage, AreaEffectsController.Tick, AreaEffectEntity.UpdateViewAndUnits and AreaEffectView.UpdatePatternIfNecessary");

        FieldInfo cachedPtrField = typeof(UnityEngine.Object).GetField("m_CachedPtr", any);
        Type devType = typeof(Kingmaker.View.Mechanics.Entities.DestructibleEntityView);
        var dev = (Kingmaker.View.Mechanics.Entities.DestructibleEntityView)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(devType);
        FieldInfo swapsField = devType.GetField("m_PendingVisualSwaps", any);
        FieldInfo stageField = devType.GetField("m_PendingNavmeshStage", any);
        MethodInfo afterChangeStage = fix.GetMethod("AfterChangeStage", BindingFlags.NonPublic | BindingFlags.Static);

        Type aeViewType = typeof(Kingmaker.View.MapObjects.AreaEffectView);
        var aeView = (Kingmaker.View.MapObjects.AreaEffectView)
            System.Runtime.Serialization.FormatterServices.GetUninitializedObject(aeViewType);
        FieldInfo radiusField = aeViewType.GetField("m_LastAppliedPatternRadius", any);

        PropertyInfo epochProp = fix.GetProperty("CurrentGraphEpoch", any);
        MethodInfo onGraphsUpdated = fix.GetMethod("OnGraphsUpdated", BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo beforeUpdatePattern = fix.GetMethod("BeforeUpdatePattern", BindingFlags.NonPublic | BindingFlags.Static);
        MethodInfo afterUpdatePattern = fix.GetMethod("AfterUpdatePattern", BindingFlags.NonPublic | BindingFlags.Static);
        FieldInfo shapeField = typeof(Kingmaker.View.MapObjects.AreaEffectView).GetField("m_Shape", any);
        FieldInfo patternNodeField = typeof(Kingmaker.View.MapObjects.SriptZones.ScriptZonePattern).GetField("m_PatternApplicationNode", any);
        object allAreaShape = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(
            typeof(Kingmaker.View.MapObjects.SriptZones.ScriptZoneAllArea));
        object scriptZoneShape = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(
            typeof(Kingmaker.View.MapObjects.SriptZones.ScriptZonePattern));

        try
        {
            fix.GetMethod("SetActive").Invoke(null, new object[] { true });
            swapsField.SetValue(dev, 2);
            stageField.SetValue(dev, null);
            cachedPtrField.SetValue(dev, IntPtr.Zero);
            afterChangeStage.Invoke(null, new object[] { dev, true });
            Expect((int)swapsField.GetValue(dev) == 2,
                "destroyed DestructibleEntityView (m_CachedPtr == 0) is skipped safely");

            cachedPtrField.SetValue(dev, new IntPtr(1));
            fix.GetMethod("SetActive").Invoke(null, new object[] { false });
            afterChangeStage.Invoke(null, new object[] { dev, true });
            Expect((int)swapsField.GetValue(dev) == 2, "outside an active session pending visual navmesh swap is untouched");

            fix.GetMethod("SetActive").Invoke(null, new object[] { true });
            afterChangeStage.Invoke(null, new object[] { dev, true });
            Expect((int)swapsField.GetValue(dev) == 0 && stageField.GetValue(dev) == null,
                "when active pending visual navmesh swap is cleared and applied immediately without waiting for Task.Delay");

            radiusField.SetValue(aeView, 30);
            cachedPtrField.SetValue(aeView, IntPtr.Zero);
            int epochBefore = (int)epochProp.GetValue(null);
            onGraphsUpdated.Invoke(null, new object[] { null });
            int epochAfter = (int)epochProp.GetValue(null);
            Expect(epochAfter != epochBefore, "OnGraphsUpdated advances CurrentGraphEpoch when active");

            object[] destroyedArgs = { aeView, false };
            beforeUpdatePattern.Invoke(null, destroyedArgs);
            Expect(!(bool)destroyedArgs[1] && (int)radiusField.GetValue(aeView) == 30,
                "destroyed AreaEffectView (m_CachedPtr == 0) is skipped safely");

            cachedPtrField.SetValue(aeView, new IntPtr(1));
            radiusField.SetValue(aeView, 30);
            shapeField.SetValue(aeView, allAreaShape);
            object[] allAreaArgs = { aeView, false };
            beforeUpdatePattern.Invoke(null, allAreaArgs);
            Expect(!(bool)allAreaArgs[1] && (int)radiusField.GetValue(aeView) == 30,
                "BeforeUpdatePattern leaves ScriptZoneAllArea effects untouched instead of retrying every call");

            shapeField.SetValue(aeView, scriptZoneShape);
            object[] liveArgs = { aeView, false };
            beforeUpdatePattern.Invoke(null, liveArgs);
            Expect((bool)liveArgs[1] && (int)radiusField.GetValue(aeView) == int.MinValue,
                "BeforeUpdatePattern resets m_LastAppliedPatternRadius on live ScriptZonePattern view when graph epoch changes");

            cachedPtrField.SetValue(scriptZoneShape, new IntPtr(1));
            patternNodeField.SetValue(scriptZoneShape, System.Runtime.Serialization.FormatterServices.GetUninitializedObject(
                typeof(Kingmaker.Pathfinding.CustomGridNode)));
            afterUpdatePattern.Invoke(null, new object[] { aeView, true });
            radiusField.SetValue(aeView, 30);
            object[] appliedArgs = { aeView, false };
            beforeUpdatePattern.Invoke(null, appliedArgs);
            Expect(!(bool)appliedArgs[1] && (int)radiusField.GetValue(aeView) == 30,
                "AfterUpdatePattern marks the graph epoch applied once the pattern has an application node");

            onGraphsUpdated.Invoke(null, new object[] { null });
            patternNodeField.SetValue(scriptZoneShape, null);
            object[] firstAttemptArgs = { aeView, false };
            beforeUpdatePattern.Invoke(null, firstAttemptArgs);
            object[] repeatAttemptArgs = { aeView, false };
            beforeUpdatePattern.Invoke(null, repeatAttemptArgs);
            Expect((bool)firstAttemptArgs[1] && !(bool)repeatAttemptArgs[1],
                "BeforeUpdatePattern does not force another rebuild in the same epoch after a failed attempt");
        }
        finally
        {
            fix.GetMethod("SetActive").Invoke(null, new object[] { false });
        }
    }



    private static int Jit(Assembly mod)
    {
        int ok = 0;
        var problems = new SortedDictionary<string, int>(StringComparer.Ordinal);
        Type[] types;
        try
        {
            types = mod.GetTypes();
        }
        catch (ReflectionTypeLoadException e)
        {
            types = Array.FindAll(e.Types, t => t != null);
        }

        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (Type type in types)
        {
            if (type.ContainsGenericParameters)
            {
                continue;
            }

            var methods = new List<MethodBase>();
            try
            {
                methods.AddRange(type.GetMethods(all));
                methods.AddRange(type.GetConstructors(all));
            }
            catch (Exception e)
            {
                problems[e.GetType().Name + ": " + e.Message.Split('\n')[0] + "  @ type " + type.FullName] = 1;
                continue;
            }

            foreach (MethodBase method in methods)
            {
                if (method.IsAbstract || method.ContainsGenericParameters)
                {
                    continue;
                }

                try
                {
                    method.MethodHandle.GetFunctionPointer();
                    ok++;
                }
                catch (Exception e)
                {
                    if (e is MissingMethodException || e is MissingFieldException || e is InvalidProgramException)
                    {
                        _failed++;
                    }

                    problems[e.GetType().Name + ": " + e.Message.Split('\n')[0] + "  @ " + type.FullName + "." + method.Name] = 1;
                }
            }
        }

        Console.WriteLine("compiled: " + ok + ", could not be compiled here: " + problems.Count);
        foreach (string key in problems.Keys)
        {
            Console.WriteLine("  " + (key.Length > 220 ? key.Substring(0, 220) : key));
        }

        return _failed == 0 ? 0 : 1;
    }
}
