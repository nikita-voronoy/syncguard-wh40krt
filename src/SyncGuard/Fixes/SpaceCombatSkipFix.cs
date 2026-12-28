using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Kingmaker;
using Kingmaker.AI;
using Kingmaker.AreaLogic.TimeSurvival;
using Kingmaker.Controllers.Combat;
using Kingmaker.Controllers.SpaceCombat;
using Kingmaker.Controllers.TurnBased;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Persistence;
using Kingmaker.GameCommands;
using Kingmaker.GameModes;
using Kingmaker.Mechanics.Damage;
using Kingmaker.Networking;
using Kingmaker.RuleSystem;
using Kingmaker.RuleSystem.Rules.Damage;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Buffs;
using Kingmaker.UnitLogic.Mechanics.Damage;
using SyncGuard.Core;
using Warhammer.SpaceCombat.Blueprints;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// Prompts upon entering a space battle whether to fight manually or take an automatic victory,
    /// while preserving full co-op lockstep synchronization, enemy ship XP/Scrap/Trophy rewards
    /// (<c>SpaceCombatReward.HandleUnitDeath</c>), area completion XP/rewards
    /// (<c>ExitSpaceCombatController</c> &amp; <c>WarhammerSpaceCombatEndTrigger</c>), multi-wave
    /// <see cref="TimeSurvival"/> battles, and 1-HP story cutscenes/dialogs.
    ///
    /// <list type="bullet">
    ///   <item>In co-op, negotiated via <see cref="FixRegistry"/> (<c>space.skip-combat/1</c>) so it is
    ///     active only when every player in the room has it; only the host opens the modal prompt
    ///     (in space combat <c>UINetUtility.IsControlMainCharacter()</c> is true on every client, so
    ///     <see cref="GameApi.IsHost"/> is the unique decision maker). Also works in solo play.</item>
    ///   <item><c>Game.DoStartMode(GameModeType.Pause)</c> forbids manual pause over
    ///     <c>GameModeType.SpaceCombat</c>. Instead, on Round 1 (<c>TurnController.CombatRound &lt;= 1</c>)
    ///     all machines deterministically hold <see cref="AiBrainController.Tick"/> and
    ///     <see cref="MeteorStreamController.Tick"/> until the host's synchronized
    ///     <see cref="SignalGameCommand"/> (<see cref="FightSignalKey"/> or <see cref="AutoWinSignalKey"/>)
    ///     arrives, so enemy starships never shoot while the prompt is on screen.</item>
    ///   <item>Choosing <b>Auto-Victory</b> dispatches <see cref="SignalGameCommand"/> with
    ///     <see cref="AutoWinSignalKey"/>, which executes on the exact same lockstep simulation tick on
    ///     every machine without touching <c>SignalService</c>. Pass 1 deals lethal direct damage from
    ///     <c>PlayerShip</c> without stripping <c>Immortality</c> so 1-HP story triggers and
    ///     <c>StarshipKillTrigger</c> fire normally; if no cutscene or dialog takes over, Pass 2 clears
    ///     remaining combat invulnerability buffs/immortality on subsequent simulation ticks (also
    ///     covering scripted reinforcement waves).</item>
    /// </list>
    /// </summary>
    internal static partial class SpaceCombatSkipFix
    {
        public const string Id = "space.skip-combat/1";

        /// <summary>ASCII <c>"SGSW"</c> (1,397,183,319): synchronized Auto-Victory command key.</summary>
        public const uint AutoWinSignalKey = 0x53475357u;

        /// <summary>ASCII <c>"SGSF"</c> (1,397,183,302): synchronized Manual-Fight release key.</summary>
        public const uint FightSignalKey = 0x53475346u;

        private static readonly List<BaseUnitEntity> TargetsBuffer = new List<BaseUnitEntity>();
        private static readonly List<Buff> BuffsBuffer = new List<Buff>();
        private static readonly HashSet<string> FirstPassDone = new HashSet<string>(StringComparer.Ordinal);

        private static AccessTools.FieldRef<TimeSurvival, int>? _roundsLeftField;
        private static bool _installed;
        private static bool _negotiatedActive;

        private static AreaPersistentState? _awaitingChoiceAreaState;
        private static AreaPersistentState? _decidedAreaState;
        private static AreaPersistentState? _autoWinAreaState;

        private static bool HasTurnState =>
            _awaitingChoiceAreaState != null || _decidedAreaState != null || _autoWinAreaState != null;

        private static bool EffectiveActive =>
            _installed
            && Main.Settings.Fixes
            && Main.Settings.AskSkipSpaceCombat
            && (!GameApi.InRoom || _negotiatedActive);

        public static bool Install()
        {
            try
            {
                _roundsLeftField = AccessTools.FieldRefAccess<TimeSurvival, int>("<RoundsLeft>k__BackingField");
            }
            catch (Exception e)
            {
                Log.Warn("[" + Id + "] TimeSurvival.RoundsLeft backing field not found (" + e.Message + "); the feature stays off.");
                return false;
            }

            MethodInfo? holdPrefix = AccessTools.Method(typeof(SpaceCombatSkipFix), nameof(BeforeAiOrMeteorTick));

            bool signalOk = SafePatcher.Prefix(
                Id,
                AccessTools.DeclaredMethod(typeof(SignalGameCommand), "ExecuteInternal"),
                AccessTools.Method(typeof(SpaceCombatSkipFix), nameof(BeforeSignalExecute)));

            bool turnOk = SafePatcher.Postfix(
                Id,
                AccessTools.DeclaredMethod(typeof(TurnController), nameof(TurnController.Tick)),
                AccessTools.Method(typeof(SpaceCombatSkipFix), nameof(AfterTurnControllerTick)));

            bool aiOk = SafePatcher.Prefix(
                Id,
                AccessTools.DeclaredMethod(typeof(AiBrainController), nameof(AiBrainController.Tick)),
                holdPrefix);

            bool meteorOk = SafePatcher.Prefix(
                Id,
                AccessTools.DeclaredMethod(typeof(MeteorStreamController), nameof(MeteorStreamController.Tick)),
                holdPrefix);

            _installed = signalOk && turnOk && aiOk && meteorOk;
            return _installed;
        }

        public static void SetActive(bool active)
        {
            _negotiatedActive = active;
            if (!active && GameApi.InRoom)
            {
                Forget();
            }
        }

        public static void Forget()
        {
            _prompt = null;
            ClearTurnState();
            TargetsBuffer.Clear();
            BuffsBuffer.Clear();
        }

        // Leaving space combat during a game tick should not touch a Unity message box.
        private static void ClearTurnState()
        {
            _awaitingChoiceAreaState = null;
            _decidedAreaState = null;
            _autoWinAreaState = null;
            FirstPassDone.Clear();
        }

        public static void Reset()
        {
            _installed = false;
            _negotiatedActive = false;
            Forget();
        }

        private static bool BeforeAiOrMeteorTick()
        {
            if (_awaitingChoiceAreaState == null || !EffectiveActive || !Game.HasInstance)
            {
                return true;
            }

            Game? game = Game.Instance;
            if (game != null
                && ReferenceEquals(game.LoadedAreaState, _awaitingChoiceAreaState)
                && IsReadyForSpaceCombatAction(game))
            {
                return false;
            }

            return true;
        }

        private static bool BeforeSignalExecute(SignalGameCommand? __instance)
        {
            if (__instance == null)
            {
                return true;
            }

            uint key = __instance.Key;
            if (key != AutoWinSignalKey && key != FightSignalKey)
            {
                return true;
            }

            // Always consume our private keys, even if the switch was disabled in transit.
            if (EffectiveActive)
            {
                ExecuteChoice(key);
            }

            return false;
        }

        private static void ExecuteChoice(uint key)
        {
            Game? game = Game.HasInstance ? Game.Instance : null;
            if (game == null || game.CurrentlyLoadedArea is not BlueprintSpaceCombatArea)
            {
                return;
            }

            AreaPersistentState? areaState = game.LoadedAreaState;
            if (areaState == null)
            {
                return;
            }

            // The synchronized command releases the hold on every peer at the same tick.
            _awaitingChoiceAreaState = null;
            _decidedAreaState = areaState;
            _prompt = null;
            if (key == AutoWinSignalKey)
            {
                ExecuteAutoVictory(game, areaState);
            }
            else
            {
                RestartAiTimer(game);
            }
        }

        private static void RestartAiTimer(Game game)
        {
            TurnController? turnController = game.TurnController;
            if (turnController != null && (turnController.IsAiTurn || AiBrainController.AutoCombat))
            {
                // Refresh TurnStartTime identically on all peers so AiBrainController's 40 s timeout starts from now.
                turnController.CurrentUnit?.GetBrainOptional()?.Init();
            }
        }

        private static void ExecuteAutoVictory(Game game, AreaPersistentState areaState)
        {
            _autoWinAreaState = areaState;
            FirstPassDone.Clear();

            try
            {
                StarshipEntity? playerShip = game.Player?.PlayerShip;
                if (playerShip == null)
                {
                    return;
                }

                PartUnitCombatState? combatState = playerShip.GetCombatStateOptional();
                if (combatState != null && combatState.DamageReceivedInCurrentFight > 0)
                {
                    playerShip.Health.HealDamage(combatState.DamageReceivedInCurrentFight);
                }

                CompleteTimeSurvival(areaState);
                DefeatActiveEnemies(game, playerShip);
                Log.Info("[" + Id + "] executed synchronized space-combat auto-victory in " + GameApi.AreaText + ".");
            }
            catch (Exception e)
            {
                Log.Error("[" + Id + "] error while executing space-combat auto-victory", e);
            }
        }

        private static void AfterTurnControllerTick()
        {
            if (!EffectiveActive || !Game.HasInstance)
            {
                return;
            }

            Game? game = Game.Instance;
            if (game == null)
            {
                return;
            }

            if (game.CurrentlyLoadedArea is not BlueprintSpaceCombatArea)
            {
                if (HasTurnState)
                {
                    ClearTurnState();
                }

                return;
            }

            AreaPersistentState? areaState = game.LoadedAreaState;
            if (areaState == null)
            {
                return;
            }

            StarshipEntity? playerShip = ActivePlayerShip(game);
            if (playerShip == null)
            {
                return;
            }

            UpdateTurnHold(game, areaState, playerShip);
            if (ReferenceEquals(areaState, _autoWinAreaState) && HasHostileInCombat(game, playerShip))
            {
                FinishWave(game, areaState, playerShip);
            }
        }

        private static bool PastOpeningRound(Game game) =>
            game.TurnController != null && game.TurnController.CombatRound > 1;

        private static StarshipEntity? ActivePlayerShip(Game game)
        {
            if (!IsReadyForSpaceCombatAction(game))
            {
                return null;
            }

            StarshipEntity? ship = game.Player?.PlayerShip;
            return ship != null && ship.IsInCombat ? ship : null;
        }

        private static void UpdateTurnHold(Game game, AreaPersistentState areaState, StarshipEntity playerShip)
        {
            if (ReferenceEquals(areaState, _decidedAreaState) || ReferenceEquals(areaState, _awaitingChoiceAreaState))
            {
                return;
            }

            if (PastOpeningRound(game))
            {
                _decidedAreaState = areaState;
            }
            else if (HasHostileInCombat(game, playerShip))
            {
                _awaitingChoiceAreaState = areaState;
            }
        }

        private static void FinishWave(Game game, AreaPersistentState areaState, StarshipEntity playerShip)
        {
            try
            {
                CompleteTimeSurvival(areaState);
                DefeatActiveEnemies(game, playerShip);
            }
            catch (Exception e)
            {
                Log.Error("[" + Id + "] error while finishing space-combat wave", e);
            }
        }

        private static void CompleteTimeSurvival(AreaPersistentState areaState)
        {
            var areaEntity = areaState.Area;
            if (areaEntity?.Facts?.List == null || _roundsLeftField == null)
            {
                return;
            }

            foreach (EntityFact fact in areaEntity.Facts.List)
            {
                fact?.CallComponentsWithRuntime<TimeSurvival>((survival, runtime) =>
                {
                    TimeSurvival.SavableData data = runtime.RequestSavableData<TimeSurvival.SavableData>();
                    data.IsEnded = true;
                    if (!survival.UnlimitedTime)
                    {
                        data.RoundsSurvived = survival.RoundsToSurvive;
                        _roundsLeftField(survival) = 0;
                    }
                });
            }
        }

        private static void DefeatActiveEnemies(Game game, StarshipEntity playerShip)
        {
            TargetsBuffer.Clear();
            foreach (BaseUnitEntity? unit in game.State.AllBaseUnits)
            {
                if (IsActiveHostile(unit, playerShip))
                {
                    TargetsBuffer.Add(unit!);
                }
            }

            for (int i = 0; i < TargetsBuffer.Count; i++)
            {
                if (!IsReadyForSpaceCombatAction(game))
                {
                    // A 1-HP or death trigger started a story cutscene or dialog: let it take over cleanly.
                    TargetsBuffer.Clear();
                    return;
                }

                BaseUnitEntity enemy = TargetsBuffer[i];
                if (!IsActiveHostile(enemy, playerShip))
                {
                    continue;
                }

                bool secondPass = !FirstPassDone.Add(enemy.UniqueId);
                if (secondPass)
                {
                    StripCombatProtections(enemy);
                }

                DealLethalDamage(playerShip, enemy, secondPass);
            }

            TargetsBuffer.Clear();
        }

        private static void StripCombatProtections(BaseUnitEntity enemy)
        {
            BuffsBuffer.Clear();
            foreach (Buff? buff in enemy.Buffs.Enumerable)
            {
                if (buff != null && !buff.StayOnDeath)
                {
                    BuffsBuffer.Add(buff);
                }
            }

            for (int i = 0; i < BuffsBuffer.Count; i++)
            {
                enemy.Facts.Remove(BuffsBuffer[i]);
            }

            BuffsBuffer.Clear();
            enemy.Features.Immortality.ReleaseAll();
        }

        private static void DealLethalDamage(StarshipEntity playerShip, BaseUnitEntity enemy, bool forceKillFallback)
        {
            int hpLeft = Math.Max(1, enemy.Health.HitPointsLeft);
            int lethal = hpLeft < int.MaxValue / 2 ? hpLeft * 2 : hpLeft;

            Rulebook.Trigger(new RuleDealDamage(playerShip, enemy, new DamageData(DamageType.Direct, lethal))
            {
                IsIgnorePeacefulZone = true,
                DisableFxAndSound = true,
            });

            if (forceKillFallback && enemy.Health.HitPointsLeft > 0)
            {
                // Self-initiated RuleDealDamage bypasses CommandTargetUntargetable when an untargetable feature remained.
                Rulebook.Trigger(new RuleDealDamage(enemy, enemy, new DamageData(DamageType.Direct, lethal))
                {
                    IsIgnorePeacefulZone = true,
                    DisableFxAndSound = true,
                });
                enemy.LifeState.MarkedForDeath = true;
            }
        }

        private static bool IsReadyForSpaceCombatAction(Game game)
        {
            return game.IsModeActive(GameModeType.SpaceCombat)
                && !game.IsModeActive(GameModeType.Cutscene)
                && !game.IsModeActive(GameModeType.Dialog)
                && !game.IsModeActive(GameModeType.GameOver);
        }

        private static bool HasHostileInCombat(Game game, StarshipEntity playerShip)
        {
            foreach (BaseUnitEntity? unit in game.State.AllBaseUnits)
            {
                if (IsActiveHostile(unit, playerShip))
                {
                    return true;
                }
            }

            return false;
        }

        private static bool IsActiveHostile(BaseUnitEntity? unit, StarshipEntity playerShip)
        {
            if (unit == null
                || ReferenceEquals(unit, playerShip)
                || !unit.IsInGame
                || !unit.IsInCombat
                || unit.LifeState.IsDead)
            {
                return false;
            }

            return unit.IsPlayerEnemy || unit.CombatGroup.IsEnemy(playerShip);
        }
    }
}
