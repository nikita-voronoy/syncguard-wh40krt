using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Kingmaker;
using Kingmaker.AI;
using Kingmaker.AreaLogic.TimeSurvival;
using Kingmaker.Code.UI.MVVM;
using Kingmaker.Code.UI.MVVM.VM.MessageBox;
using Kingmaker.Controllers.Combat;
using Kingmaker.Controllers.SpaceCombat;
using Kingmaker.Controllers.TurnBased;
using Kingmaker.ElementsSystem.ContextData;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Persistence;
using Kingmaker.GameCommands;
using Kingmaker.GameModes;
using Kingmaker.Mechanics.Damage;
using Kingmaker.Networking;
using Kingmaker.RuleSystem;
using Kingmaker.RuleSystem.Rules.Damage;
using Kingmaker.UI.Common;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Buffs;
using Kingmaker.UnitLogic.Commands;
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
    internal static class SpaceCombatSkipFix
    {
        public const string Id = "space.skip-combat/1";

        /// <summary>ASCII <c>"SGSW"</c> (1,397,183,319): synchronized Auto-Victory command key.</summary>
        public const uint AutoWinSignalKey = 0x53475357u;

        /// <summary>ASCII <c>"SGSF"</c> (1,397,183,302): synchronized Manual-Fight release key.</summary>
        public const uint FightSignalKey = 0x53475346u;

        private enum PendingChoice
        {
            None = 0,
            Fight = 1,
            AutoWin = 2,
        }

        private static readonly List<BaseUnitEntity> TargetsBuffer = new List<BaseUnitEntity>();
        private static readonly List<Buff> BuffsBuffer = new List<Buff>();
        private static readonly HashSet<string> FirstPassDone = new HashSet<string>(StringComparer.Ordinal);

        private static AccessTools.FieldRef<TimeSurvival, int>? _roundsLeftField;
        private static bool _installed;
        private static bool _negotiatedActive;

        private static object? _promptedAreaState;
        private static object? _awaitingChoiceAreaState;
        private static object? _decidedAreaState;
        private static object? _autoWinAreaState;
        private static bool _dialogOpen;
        private static PendingChoice _pendingChoice;

        private static bool HasAnyBattleState =>
            _promptedAreaState != null
            || _awaitingChoiceAreaState != null
            || _decidedAreaState != null
            || _autoWinAreaState != null
            || _dialogOpen
            || _pendingChoice != PendingChoice.None;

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
            _promptedAreaState = null;
            _awaitingChoiceAreaState = null;
            _decidedAreaState = null;
            _autoWinAreaState = null;
            _dialogOpen = false;
            _pendingChoice = PendingChoice.None;
            FirstPassDone.Clear();
            TargetsBuffer.Clear();
            BuffsBuffer.Clear();
        }

        public static void Reset()
        {
            _installed = false;
            _negotiatedActive = false;
            Forget();
        }

        /// <summary>Called once per Unity frame from <see cref="Main"/> outside <c>Game.Tick()</c>.</summary>
        public static void EveryFrame()
        {
            if (!EffectiveActive)
            {
                if (HasAnyBattleState)
                {
                    Forget();
                }

                return;
            }

            if (TickScope.Inside || !Game.HasInstance)
            {
                return;
            }

            Game? game = Game.Instance;
            if (game == null)
            {
                return;
            }

            LoadingProcess? loading = LoadingProcess.Instance;
            if (loading == null)
            {
                return;
            }

            if (loading.IsLoadingInProcess)
            {
                if (HasAnyBattleState)
                {
                    Forget();
                }

                return;
            }

            if (loading.IsAnyLoadingScreenActive)
            {
                return;
            }

            if (!(game.CurrentlyLoadedArea is BlueprintSpaceCombatArea))
            {
                if (HasAnyBattleState)
                {
                    Forget();
                }

                return;
            }

            AreaPersistentState? areaState = game.LoadedAreaState;
            if (areaState == null)
            {
                return;
            }

            if (_pendingChoice != PendingChoice.None
                && !ContextData<GameCommandContext>.Current
                && !ContextData<UnitCommandContext>.Current)
            {
                FlushPendingChoice(game, areaState);
                return;
            }

            RootUIContext? uiContext = RootUIContext.Instance;
            if (_dialogOpen)
            {
                if (!ReferenceEquals(areaState, _promptedAreaState)
                    || uiContext?.CommonVM == null
                    || !uiContext.IsMessageWindowShow)
                {
                    // Disposed externally (e.g. CommonVM.ForceDisposeAllFullscreen on mode switch) without invoking onClose.
                    _dialogOpen = false;
                    if (!ReferenceEquals(areaState, _decidedAreaState))
                    {
                        _promptedAreaState = null;
                    }
                }

                return;
            }

            if (ReferenceEquals(areaState, _promptedAreaState) || ReferenceEquals(areaState, _decidedAreaState))
            {
                return;
            }

            if (GameApi.InRoom && (!GameApi.IsHost || !GameApi.IsPlaying))
            {
                return;
            }

            if (uiContext == null || uiContext.IsLoadingScreen || uiContext.CommonVM == null)
            {
                return;
            }

            if (!IsReadyForSpaceCombatAction(game))
            {
                return;
            }

            StarshipEntity? playerShip = game.Player?.PlayerShip;
            if (playerShip == null || !playerShip.IsInCombat)
            {
                return;
            }

            if (game.TurnController != null && game.TurnController.CombatRound > 1)
            {
                // Mid-battle save load (CombatRound 2+): do not nag a battle the player already chose to fight.
                _promptedAreaState = areaState;
                _decidedAreaState = areaState;
                return;
            }

            if (!HasHostileInCombat(game, playerShip)
                || ContextData<GameCommandContext>.Current
                || ContextData<UnitCommandContext>.Current)
            {
                return;
            }

            OpenPrompt(areaState, uiContext);
        }

        private static void OpenPrompt(AreaPersistentState areaState, RootUIContext uiContext)
        {
            _promptedAreaState = areaState;
            _dialogOpen = true;

            string text = L10n.T(
                "Fight normally or skip this space battle? Auto-Victory defeats enemies, repairs damage from this battle and keeps the rewards.",
                "Провести бой или пропустить его? Автопобеда уничтожит врагов, устранит полученные в этом бою повреждения корабля и сохранит награды.");
            string autoWinLabel = L10n.T("Auto-Victory", "Автопобеда");
            string fightLabel = L10n.T("Fight", "Провести бой");

            UIUtility.ShowMessageBox(
                text,
                DialogMessageBoxBase.BoxType.Dialog,
                button =>
                {
                    _dialogOpen = false;
                    if (!Game.HasInstance || Game.Instance == null || !ReferenceEquals(Game.Instance.LoadedAreaState, areaState))
                    {
                        _pendingChoice = PendingChoice.None;
                        return;
                    }

                    _pendingChoice = button == DialogMessageBoxBase.BoxButton.Yes
                        ? PendingChoice.AutoWin
                        : PendingChoice.Fight;
                },
                null,
                autoWinLabel,
                fightLabel);

            if (!uiContext.IsMessageWindowShow)
            {
                // CommonVM dropped HandleOpen (e.g. transitional UI frame); retry cleanly on a subsequent frame.
                _dialogOpen = false;
                _promptedAreaState = null;
            }
        }

        private static void FlushPendingChoice(Game game, AreaPersistentState areaState)
        {
            PendingChoice choice = _pendingChoice;
            _pendingChoice = PendingChoice.None;

            if (!ReferenceEquals(areaState, _promptedAreaState))
            {
                return;
            }

            try
            {
                uint key = choice == PendingChoice.AutoWin ? AutoWinSignalKey : FightSignalKey;
                game.GameCommandQueue.AddCommand(new SignalGameCommand(key));
                Log.Info("[" + Id + "] " + (choice == PendingChoice.AutoWin
                    ? "space battle auto-victory chosen; sent synchronized command."
                    : "manual space battle chosen; releasing combat turn hold."));
            }
            catch (Exception e)
            {
                _promptedAreaState = null; // Offer the choice again instead of holding the turn forever.
                Log.Error("[" + Id + "] could not dispatch space-combat choice command", e);
            }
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

            if (EffectiveActive)
            {
                if (key == AutoWinSignalKey)
                {
                    ExecuteAutoVictory();
                }
                else
                {
                    ExecuteManualFightStart();
                }
            }

            return false;
        }

        private static void ExecuteManualFightStart()
        {
            if (!Game.HasInstance)
            {
                return;
            }

            Game? game = Game.Instance;
            if (game == null || !(game.CurrentlyLoadedArea is BlueprintSpaceCombatArea))
            {
                return;
            }

            AreaPersistentState? areaState = game.LoadedAreaState;
            if (areaState == null)
            {
                return;
            }

            _awaitingChoiceAreaState = null;
            _decidedAreaState = areaState;
            _promptedAreaState = areaState;

            TurnController? turnController = game.TurnController;
            if (turnController != null && (turnController.IsAiTurn || AiBrainController.AutoCombat))
            {
                // Refresh TurnStartTime identically on all peers so AiBrainController's 40 s timeout starts from now.
                turnController.CurrentUnit?.GetBrainOptional()?.Init();
            }
        }

        private static void ExecuteAutoVictory()
        {
            if (!Game.HasInstance)
            {
                return;
            }

            Game? game = Game.Instance;
            if (game == null || !(game.CurrentlyLoadedArea is BlueprintSpaceCombatArea))
            {
                return;
            }

            AreaPersistentState? areaState = game.LoadedAreaState;
            if (areaState == null)
            {
                return;
            }

            _awaitingChoiceAreaState = null;
            _decidedAreaState = areaState;
            _promptedAreaState = areaState;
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

            if (!(game.CurrentlyLoadedArea is BlueprintSpaceCombatArea))
            {
                if (_awaitingChoiceAreaState != null || _decidedAreaState != null || _autoWinAreaState != null)
                {
                    _awaitingChoiceAreaState = null;
                    _decidedAreaState = null;
                    _autoWinAreaState = null;
                    FirstPassDone.Clear();
                }

                return;
            }

            AreaPersistentState? areaState = game.LoadedAreaState;
            if (areaState == null || !IsReadyForSpaceCombatAction(game))
            {
                return;
            }

            StarshipEntity? playerShip = game.Player?.PlayerShip;
            if (playerShip == null || !playerShip.IsInCombat)
            {
                return;
            }

            if (!ReferenceEquals(areaState, _decidedAreaState) && !ReferenceEquals(areaState, _awaitingChoiceAreaState))
            {
                if (game.TurnController != null && game.TurnController.CombatRound > 1)
                {
                    _decidedAreaState = areaState;
                }
                else if (HasHostileInCombat(game, playerShip))
                {
                    _awaitingChoiceAreaState = areaState;
                }
            }

            if (_autoWinAreaState == null || !ReferenceEquals(areaState, _autoWinAreaState))
            {
                return;
            }

            if (!HasHostileInCombat(game, playerShip))
            {
                return;
            }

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
