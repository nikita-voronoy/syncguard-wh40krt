using System;
using System.Collections.Generic;
using Kingmaker;
using Kingmaker.EntitySystem.Persistence;
using Kingmaker.Networking;
using Kingmaker.Networking.NetGameFsm;
using Kingmaker.Settings;
using SyncGuard.Core;
using SyncGuard.Logic;
using UnityEngine;

namespace SyncGuard.Recovery
{
    /// <summary>
    /// Brings every player back to the host's state after a desync.
    ///
    /// This uses the game's own mechanism and adds no protocol: the host calls
    /// NetGame.StartGameWithoutSave(), the very call the game makes when a co-op session
    /// starts. The game then saves the host's current state, sends it to everyone and all
    /// players load it. Clients need nothing installed: they just follow the game's
    /// messages. It works whatever caused the desync, including another mod.
    ///
    /// What it cannot do: if the cause is still there after the load (an effect that starts
    /// anew on every load, a mod that changes game logic on one machine only), the session
    /// drifts apart again. Automatic resync therefore stops as soon as a resync has not held
    /// (ResyncGovernor has the rules) instead of reloading in a loop.
    /// </summary>
    internal static class Resync
    {
        private static readonly TimeSpan GiveUpAfter = TimeSpan.FromSeconds(90);

        private static readonly ResyncGovernor Governor = new ResyncGovernor();
        private static bool _requested;
        private static bool _requestIsAutomatic;
        private static DateTime _requestedAt;
        private static DateTime _notBefore;
        private static bool _patient;
        private static DateTime _nextWaitingNote;
        private static bool _saveListRefreshStarted;
        private static bool _saveListRefreshed;
        private static bool _saving;
        private static DateTime _savingSince;
        private static int _epoch;

        private static double Now => Time.realtimeSinceStartup;

        /// <summary>One line for the settings window.</summary>
        public static string Status { get; private set; } = string.Empty;

        /// <summary>Whether the host can resync at this moment, and if not, why.</summary>
        public static bool CanResyncNow(out string reason)
        {
            try
            {
                if (!GameApi.InRoom || GameApi.NetState != NetGame.State.Playing)
                {
                    reason = L10n.T("no co-op session is running", "нет идущей кооперативной сессии");
                    return false;
                }

                if (!GameApi.IsHost)
                {
                    reason = L10n.T("only the host can resync", "пересинхронизировать может только хост");
                    return false;
                }

                if (LoadingProcess.Instance.IsLoadingInProcess)
                {
                    reason = L10n.T("a loading is in progress", "идёт загрузка");
                    return false;
                }

                if (!PhotonManager.Instance.IsEnoughPlayersForGame)
                {
                    reason = L10n.T("not enough players", "недостаточно игроков");
                    return false;
                }

                // A player whose place the relay only keeps cannot answer: the load would end the session.
                if (!GameApi.OthersConnected)
                {
                    reason = L10n.T("no other player is connected right now", "сейчас не подключён ни один другой игрок");
                    return false;
                }

                if (SettingsRoot.Difficulty.OnlyOneSave.GetValue())
                {
                    reason = L10n.T("single-save difficulty is on", "включён режим одного сохранения");
                    return false;
                }

                // The game refuses to save during an AI turn, a unit's action, some dialogs and cutscenes.
                // Starting the resync then would leave the session waiting for a save that never comes.
                if (!Game.Instance.SaveManager.IsSaveAllowed(SaveInfo.SaveType.Coop))
                {
                    reason = L10n.T(
                        "the game cannot save right now (enemy turn, action in progress, dialog or cutscene)",
                        "игра сейчас не может сохраниться (ход противника, действие, диалог или катсцена)");
                    return false;
                }

                reason = string.Empty;
                return true;
            }
            catch (Exception e)
            {
                reason = e.Message;
                return false;
            }
        }

        /// <summary>
        /// A player who lost the connection is back after the game went on without them: everyone loads the
        /// host's state. There is no time limit: the host's game is running, the returned player waits for
        /// exactly this, and the moment the game can save does come.
        /// </summary>
        public static void RequestAfterRejoin()
        {
            if (GameApi.OnlyOneSave)
            {
                Log.Warn("[Resync] cannot resync after rejoin: single-save difficulty is on.");
                return;
            }

            _requested = true;
            _requestIsAutomatic = false;
            _patient = true;
            _saveListRefreshStarted = false;
            _saveListRefreshed = false;
            _requestedAt = DateTime.UtcNow;
            _notBefore = _requestedAt + TimeSpan.FromSeconds(2);
            _nextWaitingNote = _requestedAt + TimeSpan.FromSeconds(15);
            Log.Info("[Resync] a player is back after a broken connection: will resync at the next moment the game can save.");
        }

        /// <summary>Cancels any pending or in-flight resync save when another load takes over.</summary>
        public static void CancelPending()
        {
            _epoch++;
            _requested = false;
            _patient = false;
            _saving = false;
            _saveListRefreshStarted = false;
            _saveListRefreshed = false;
        }

        /// <summary>Whether this machine, as the host, will resync by itself after the next serious desync.</summary>
        public static bool WillResyncAutomatically
        {
            get
            {
                return Main.Settings.AutoResync && GameApi.IsHost && !GameApi.OnlyOneSave && Governor.WouldResync(Now);
            }
        }

        /// <summary>Called when the game reports a serious desync. Does nothing unless the option is on and this is the host.</summary>
        public static void OnSeriousDesync(int tick)
        {
            if (!Main.Settings.AutoResync || !GameApi.IsHost || GameApi.OnlyOneSave || _requested || _saving)
            {
                return;
            }

            ResyncDecision decision = Governor.OnSeriousDesync(Now);
            if (decision != ResyncDecision.Resync)
            {
                if (decision == ResyncDecision.StopDidNotHold)
                {
                    Log.Warn("[Resync] the desync came back within " + (int)ResyncGovernor.HoldSeconds + " s of play after an automatic resync (tick " + tick
                        + "): its cause is still there after the load, and loading again does not help. Automatic resync is paused until"
                        + " the session is left. See the desync reports (cause.txt) for what differs between players.");
                    HotReload.Notice(L10n.T(
                        "The desync came straight back after the reload. Automatic resync is paused for this session.",
                        "Десинк вернулся сразу после перезагрузки. Автопересинхронизация остановлена до конца сессии."));
                }
                else if (decision == ResyncDecision.StopTooMany)
                {
                    Log.Warn("[Resync] " + ResyncGovernor.MaxPerWindow + " automatic resyncs within " + (int)(ResyncGovernor.WindowSeconds / 60)
                        + " minutes did not hold. The cause is persistent; automatic resync is paused until the session"
                        + " is left. See the desync reports for what differs between players.");
                }

                Status = L10n.T(
                    "Automatic resync paused: the desync keeps coming back.",
                    "Автоматическая пересинхронизация приостановлена: десинк повторяется.");
                return;
            }

            _requested = true;
            _requestIsAutomatic = true;
            _patient = false;
            _saveListRefreshStarted = false;
            _saveListRefreshed = false;
            _requestedAt = DateTime.UtcNow;
            _notBefore = DateTime.MinValue;
            Log.Info("[Resync] serious desync at tick " + tick + ": will resync at the next moment the game can save.");
        }

        /// <summary>
        /// Runs from the mod's own update, never from inside a simulation tick or a desync
        /// handler: starting a reload from there would pull the state out from under the game.
        /// </summary>
        public static void Poll()
        {
            try
            {
                if (GameApi.NetState != NetGame.State.Playing || LoadingProcess.Instance.IsLoadingInProcess)
                {
                    Governor.Loading();
                }
                else
                {
                    Governor.Playing(Now);
                }
            }
            catch (Exception)
            {
                // The game's state cannot be asked right now; the next poll will.
            }

            if (_saving)
            {
                if (!GameApi.InRoom || !GameApi.IsHost)
                {
                    CancelPending();
                    return;
                }

                try
                {
                    if (DateTime.UtcNow - _savingSince > TimeSpan.FromSeconds(30) && !LoadingProcess.Instance.IsLoadingInProcess)
                    {
                        bool wasAuto = _requestIsAutomatic;
                        CancelPending();
                        Log.Warn("[Resync] coop save did not complete within 30 seconds; abandoning resync.");
                        if (wasAuto)
                        {
                            ResyncDialog.ShowAfterAll();
                        }
                    }
                }
                catch (Exception)
                {
                }

                return;
            }

            if (!_requested)
            {
                return;
            }

            if (!_patient && DateTime.UtcNow - _requestedAt > GiveUpAfter)
            {
                bool wasAuto = _requestIsAutomatic;
                CancelPending();
                Status = L10n.T("Resync abandoned: no safe moment came.", "Пересинхронизация отменена: не было подходящего момента.");
                Log.Warn("[Resync] abandoned: the game could not save for " + (int)GiveUpAfter.TotalSeconds + " seconds.");
                if (wasAuto)
                {
                    // The game's dialog was left out because this resync was coming. It did not come.
                    ResyncDialog.ShowAfterAll();
                }

                return;
            }

            if (DateTime.UtcNow < _notBefore)
            {
                return;
            }

            // Refresh the save list asynchronously BEFORE checking CanResyncNow + calling Game.SaveGame, so
            // there is zero async gap between IsSaveAllowed(Coop) and Game.SaveGame (avoiding the game's own
            // UploadAndStartLoadingState.CreateSave TOCTOU deadlock when IsSaveAllowed flips during await).
            if (!_saveListRefreshed)
            {
                try
                {
                    if (!GameApi.InRoom || !GameApi.IsHost)
                    {
                        CancelPending();
                        return;
                    }

                    SaveManager sm = Game.Instance.SaveManager;
                    if (!_saveListRefreshStarted)
                    {
                        _saveListRefreshStarted = true;
                        sm.UpdateSaveListAsync();
                    }

                    if (!sm.AreSavesUpToDate)
                    {
                        Status = L10n.T("Waiting to resync: refreshing save list…", "Ожидание пересинхронизации: обновляю список сохранений…");
                        return;
                    }

                    _saveListRefreshed = true;
                }
                catch (Exception)
                {
                    return;
                }
            }

            if (!CanResyncNow(out string reason))
            {
                Status = L10n.T("Waiting to resync: ", "Ожидание пересинхронизации: ") + reason;
                if (!GameApi.InRoom || !GameApi.IsHost || GameApi.OnlyOneSave)
                {
                    CancelPending(); // nothing to wait for
                }
                else if (_patient && DateTime.UtcNow >= _nextWaitingNote)
                {
                    _nextWaitingNote = DateTime.UtcNow + TimeSpan.FromSeconds(30);
                    Log.Info("[Resync] still waiting to bring the returned player back in: " + reason + ".");
                }

                return;
            }

            bool automatic = _requestIsAutomatic;
            _requested = false;
            try
            {
                SaveManager saveManager = Game.Instance.SaveManager;
                SaveInfo? saveInfo = null;
                foreach (SaveInfo existing in saveManager)
                {
                    if (SaveManager.IsCoopSave(existing))
                    {
                        saveInfo = existing;
                        break;
                    }
                }

                saveInfo ??= saveManager.CreateNewSave("net_save_4b31b8ad92353a02");
                saveInfo.Type = SaveInfo.SaveType.Coop;
                SaveInfoKey key = (SaveInfoKey)saveInfo;
                int epoch = ++_epoch;
                _saving = true;
                _savingSince = DateTime.UtcNow;

                Game.Instance.SaveGame(saveInfo, () => OnSaveReady(epoch, key, automatic));
                if (_saving && !LoadingProcess.Instance.IsLoadingInProcess)
                {
                    // SaveGame rejected the save synchronously without starting SaveRoutine.
                    _saving = false;
                    Status = L10n.T("The game declined to save for resync.", "Игра отказалась создать сохранение для пересинхронизации.");
                    Log.Warn("[Resync] SaveGame declined synchronously at tick " + GameApi.CurrentTick + ".");
                    if (automatic)
                    {
                        ResyncDialog.ShowAfterAll();
                    }

                    return;
                }

                Status = L10n.T("Resync started: saving the host's state…", "Пересинхронизация начата: сохраняю состояние хоста…");
                Log.Info("[Resync] " + (automatic ? "automatic" : "rejoin") + " resync saving host state at tick " + GameApi.CurrentTick + ".");
            }
            catch (Exception e)
            {
                _saving = false;
                Status = L10n.T("Resync failed: ", "Пересинхронизация не удалась: ") + e.Message;
                Log.Error("[Resync] failed to start", e);
                if (automatic)
                {
                    ResyncDialog.ShowAfterAll();
                }
            }
        }

        private static void OnSaveReady(int epoch, SaveInfoKey key, bool automatic)
        {
            if (epoch != _epoch)
            {
                return;
            }

            _saving = false;
            try
            {
                if (!GameApi.InRoom || !GameApi.IsHost || !GameApi.OthersConnected)
                {
                    Log.Info("[Resync] save finished, but no other connected players remain in the room.");
                    return;
                }

                bool started = PhotonManager.NetGame.StartGame(key);
                if (started && automatic)
                {
                    Governor.Started(Now);
                }

                Status = started
                    ? L10n.T("Resync started: sending the host's state.", "Пересинхронизация начата: рассылаю состояние хоста.")
                    : L10n.T("The game declined to start the resync.", "Игра отказалась начать пересинхронизацию.");
                Log.Info("[Resync] " + (automatic ? "automatic" : "rejoin") + " resync upload "
                    + (started ? "started at tick " + GameApi.CurrentTick : "was declined by the game") + ".");
                if (!started && automatic)
                {
                    ResyncDialog.ShowAfterAll();
                }
            }
            catch (Exception e)
            {
                Status = L10n.T("Resync failed: ", "Пересинхронизация не удалась: ") + e.Message;
                Log.Error("[Resync] failed to upload saved state", e);
                if (automatic)
                {
                    ResyncDialog.ShowAfterAll();
                }
            }
        }

        /// <summary>Leaving the room ends whatever made automatic resync give up.</summary>
        public static void Reset()
        {
            CancelPending();
            Governor.Reset();
            Status = string.Empty;
        }
    }
}
