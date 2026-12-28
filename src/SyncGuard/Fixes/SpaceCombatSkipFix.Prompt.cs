using System;
using Kingmaker;
using Kingmaker.Code.UI.MVVM;
using Kingmaker.Code.UI.MVVM.VM.MessageBox;
using Kingmaker.ElementsSystem.ContextData;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Persistence;
using Kingmaker.GameCommands;
using Kingmaker.Networking;
using Kingmaker.UI.Common;
using Kingmaker.UnitLogic.Commands;
using SyncGuard.Core;
using SyncGuard.Logic;
using Warhammer.SpaceCombat.Blueprints;

namespace SyncGuard.Fixes
{
    internal static partial class SpaceCombatSkipFix
    {
        private static SpaceBattlePrompt? _prompt;

        private static bool CanChooseHere => !GameApi.InRoom || (GameApi.IsHost && GameApi.IsPlaying);

        private static bool InCommand =>
            ContextData<GameCommandContext>.Current || ContextData<UnitCommandContext>.Current;

        /// <summary>Called once per Unity frame from <see cref="Main"/> outside <c>Game.Tick()</c>.</summary>
        public static void EveryFrame()
        {
            if (!EffectiveActive)
            {
                ForgetIfNeeded();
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

            AreaPersistentState? areaState = UpdateBattleArea(game);
            if (areaState == null || HandleExistingPrompt(game, areaState))
            {
                return;
            }

            if (ReferenceEquals(areaState, _decidedAreaState) || !CanChooseHere)
            {
                return;
            }

            TryOpenPrompt(game, areaState);
        }

        private static AreaPersistentState? UpdateBattleArea(Game game)
        {
            LoadingProcess? loading = LoadingProcess.Instance;
            if (loading == null)
            {
                return null;
            }

            // A real load replaces the battle. A temporary overlay only hides its dialog.
            if (loading.IsLoadingInProcess)
            {
                ForgetIfNeeded();
                return null;
            }
            if (loading.IsAnyLoadingScreenActive)
            {
                return null;
            }
            if (game.CurrentlyLoadedArea is not BlueprintSpaceCombatArea)
            {
                ForgetIfNeeded();
                return null;
            }

            return game.LoadedAreaState;
        }

        private static void ForgetIfNeeded()
        {
            if (_prompt != null || HasTurnState)
            {
                Forget();
            }
        }

        private static bool HandleExistingPrompt(Game game, AreaPersistentState areaState)
        {
            SpaceBattlePrompt? prompt = _prompt;
            if (prompt == null)
            {
                return false;
            }

            if (prompt.HasAnswer && !InCommand)
            {
                if (prompt.TakeAnswer(areaState) is SpaceBattleChoice choice)
                {
                    SendChoice(game, choice);
                }

                return true;
            }

            if (!prompt.IsOpen)
            {
                // Keep the dialog closed until our synchronized command comes back.
                return prompt.IsFor(areaState);
            }

            RootUIContext? ui = RootUIContext.Instance;
            if (!prompt.IsFor(areaState) || ui?.CommonVM == null || !ui.IsMessageWindowShow)
            {
                // A mode switch can dispose the window without calling onClose. Retry next frame.
                _prompt = null;
            }

            return true;
        }

        private static void TryOpenPrompt(Game game, AreaPersistentState areaState)
        {
            RootUIContext? ui = RootUIContext.Instance;
            if (ui == null || ui.IsLoadingScreen || ui.CommonVM == null)
            {
                return;
            }

            StarshipEntity? playerShip = ActivePlayerShip(game);
            if (playerShip == null)
            {
                return;
            }

            if (PastOpeningRound(game))
            {
                // A mid-battle save already contains the player's decision to fight.
                _decidedAreaState = areaState;
                return;
            }

            if (HasHostileInCombat(game, playerShip) && !InCommand)
            {
                OpenPrompt(areaState, ui);
            }
        }

        private static void OpenPrompt(AreaPersistentState areaState, RootUIContext ui)
        {
            var prompt = new SpaceBattlePrompt(areaState);
            _prompt = prompt;
            Translations strings = L10n.Current;
            UIUtility.ShowMessageBox(
                strings.Get(SpaceBattleText.Prompt),
                DialogMessageBoxBase.BoxType.Dialog,
                button =>
                {
                    Game? game = Game.HasInstance ? Game.Instance : null;
                    SpaceBattleChoice choice = button == DialogMessageBoxBase.BoxButton.Yes
                        ? SpaceBattleChoice.AutoWin
                        : SpaceBattleChoice.Fight;
                    prompt.Close(game == null ? null : game.LoadedAreaState, choice);
                },
                null,
                strings.Get(SpaceBattleText.AutoVictory),
                strings.Get(SpaceBattleText.Fight));

            if (prompt.IsOpen && !ui.IsMessageWindowShow)
            {
                // CommonVM dropped the request on a transitional UI frame.
                _prompt = null;
            }
        }

        private static void SendChoice(Game game, SpaceBattleChoice choice)
        {
            try
            {
                bool autoWin = choice == SpaceBattleChoice.AutoWin;
                game.GameCommandQueue.AddCommand(new SignalGameCommand(autoWin ? AutoWinSignalKey : FightSignalKey));
                Log.Info("[" + Id + "] " + (autoWin
                    ? "space battle auto-victory chosen; sent synchronized command."
                    : "manual space battle chosen; releasing combat turn hold."));
            }
            catch (Exception e)
            {
                _prompt = null; // Offer the choice again instead of holding the turn forever.
                Log.Error("[" + Id + "] could not dispatch space-combat choice command", e);
            }
        }
    }
}
