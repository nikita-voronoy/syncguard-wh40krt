using System;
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
    /// Saves the host's state and calls NetGame.StartGame with that save. Clients follow
    /// the normal game messages. ResyncGovernor stops automatic retries if the cause persists.
    /// </summary>
    internal static class Resync
    {
        private const string CoopSaveName = "net_save_4b31b8ad92353a02";
        private static readonly TimeSpan SaveTimeout = TimeSpan.FromSeconds(30);
        private static readonly ResyncGovernor Governor = new ResyncGovernor();

        // A rejoin can arrive while the game is still writing a previous save.
        private static ResyncRequest? _pending;
        private static ResyncRequest? _saving;
        private static DateTime _savingSince;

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
                    reason = L10n.Current.Get(ResyncText.NoSession);
                    return false;
                }

                if (!GameApi.IsHost)
                {
                    reason = L10n.Current.Get(ResyncText.HostOnly);
                    return false;
                }

                if (LoadingProcess.Instance.IsLoadingInProcess)
                {
                    reason = L10n.Current.Get(ResyncText.Loading);
                    return false;
                }

                if (!PhotonManager.Instance.IsEnoughPlayersForGame)
                {
                    reason = L10n.Current.Get(ResyncText.TooFewPlayers);
                    return false;
                }

                // A player whose place the relay only keeps cannot answer: the load would end the session.
                if (!GameApi.OthersConnected)
                {
                    reason = L10n.Current.Get(ResyncText.NoPeers);
                    return false;
                }

                if (SettingsRoot.Difficulty.OnlyOneSave.GetValue())
                {
                    reason = L10n.Current.Get(ResyncText.SingleSave);
                    return false;
                }

                // The game refuses to save during an AI turn, a unit's action, some dialogs and cutscenes.
                // Starting the resync then would leave the session waiting for a save that never comes.
                if (!Game.Instance.SaveManager.IsSaveAllowed(SaveInfo.SaveType.Coop))
                {
                    reason = L10n.Current.Get(ResyncText.CannotSave);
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
        /// A returning player needs the host's current state, even if the next save
        /// has to wait for a long cutscene.
        /// </summary>
        public static void RequestAfterRejoin()
        {
            if (GameApi.OnlyOneSave)
            {
                Log.Warn("[Resync] cannot resync after rejoin: single-save difficulty is on.");
                return;
            }

            _pending = ResyncRequest.AfterRejoin(DateTime.UtcNow);
            Log.Info("[Resync] a player is back after a broken connection: will resync at the next moment the game can save.");
        }

        /// <summary>Cancels any pending or in-flight resync save when another load takes over.</summary>
        public static void CancelPending()
        {
            _pending = null;
            _saving = null;
        }

        private static bool AutoResyncEnabled =>
            Main.Settings.AutoResync && GameApi.IsHost && !GameApi.OnlyOneSave;

        public static bool WillResyncAutomatically => AutoResyncEnabled && Governor.WouldResync(Now);

        public static void OnSeriousDesync(int tick)
        {
            if (!AutoResyncEnabled || _pending != null || _saving != null)
            {
                return;
            }

            ResyncDecision decision = Governor.OnSeriousDesync(Now);
            if (decision != ResyncDecision.Resync)
            {
                ReportPause(decision, tick);
                return;
            }

            _pending = ResyncRequest.AfterDesync(DateTime.UtcNow);
            Log.Info("[Resync] serious desync at tick " + tick + ": will resync at the next moment the game can save.");
        }

        private static void ReportPause(ResyncDecision decision, int tick)
        {
            Status = L10n.Current.Get(ResyncText.Paused);
            switch (decision)
            {
                case ResyncDecision.StopDidNotHold:
                    Log.Warn($"[Resync] Desync returned within {ResyncGovernor.HoldSeconds} s of play at tick {tick}. "
                        + "Automatic resync is paused until you leave the session. See cause.txt in the desync report.");
                    HotReload.Notice(L10n.Current.Get(ResyncText.DesyncReturned));
                    break;
                case ResyncDecision.StopTooMany:
                    Log.Warn($"[Resync] {ResyncGovernor.MaxPerWindow} automatic resyncs in "
                        + $"{ResyncGovernor.WindowSeconds / 60} minutes. Paused until you leave the session. "
                        + "See the desync reports for details.");
                    break;
            }
        }

        /// <summary>
        /// Run outside the simulation tick so a reload cannot replace state mid-tick.
        /// </summary>
        public static void Poll()
        {
            ObserveLoad();
            if (_saving != null)
            {
                CheckSaveTimeout(_saving);
                return;
            }

            ResyncRequest? request = _pending;
            if (request == null)
            {
                return;
            }

            DateTime now = DateTime.UtcNow;
            if (request.TimedOut(now))
            {
                CancelPending();
                Status = L10n.Current.Get(ResyncText.TimedOut);
                Log.Warn($"[Resync] abandoned: the game could not save for {ResyncRequest.TimeoutSeconds} seconds.");
                // The game suppressed its dialog while we were expecting a resync.
                ResyncDialog.ShowAfterAll();
                return;
            }

            if (request.WaitingForPlayer(now) || !EnsureSaveListReady(request))
            {
                return;
            }

            // Refresh before checking permission. An async gap between IsSaveAllowed
            // and SaveGame can leave the session waiting for a save the game refused.
            if (!CanResyncNow(out string reason))
            {
                WaitForSave(request, reason);
                return;
            }

            _pending = null;
            StartSave(request);
        }

        private static void ObserveLoad()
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
                // The next poll can retry after the mode switch.
            }
        }

        private static void CheckSaveTimeout(ResyncRequest request)
        {
            if (!GameApi.InRoom || !GameApi.IsHost)
            {
                CancelPending();
                return;
            }

            if (DateTime.UtcNow - _savingSince <= SaveTimeout)
            {
                return;
            }

            try
            {
                if (LoadingProcess.Instance.IsLoadingInProcess)
                {
                    return;
                }
            }
            catch (Exception)
            {
                // The loading controller can be unavailable during a mode change.
                return;
            }

            CancelPending();
            Log.Warn("[Resync] coop save did not complete within 30 seconds; abandoning resync.");
            if (request.Automatic)
            {
                ResyncDialog.ShowAfterAll();
            }
        }

        private static bool EnsureSaveListReady(ResyncRequest request)
        {
            if (request.SavesReady)
            {
                return true;
            }

            try
            {
                if (!GameApi.InRoom || !GameApi.IsHost)
                {
                    CancelPending();
                    return false;
                }

                SaveManager saves = Game.Instance.SaveManager;
                if (request.TryBeginRefresh())
                {
                    saves.UpdateSaveListAsync();
                }

                if (!saves.AreSavesUpToDate)
                {
                    Status = L10n.Current.Get(ResyncText.RefreshingSaves);
                    return false;
                }

                request.FinishRefresh();
                return true;
            }
            catch (Exception)
            {
                // SaveManager can disappear during a load. Check again on the next poll.
                return false;
            }
        }

        private static void WaitForSave(ResyncRequest request, string reason)
        {
            Status = L10n.Current.Format(ResyncText.Waiting, reason);
            if (!GameApi.InRoom || !GameApi.IsHost || GameApi.OnlyOneSave)
            {
                CancelPending();
            }
            else if (request.TakeWaitingNotice(DateTime.UtcNow))
            {
                Log.Info("[Resync] still waiting to bring the returned player back in. " + reason);
            }
        }

        private static SaveInfo CoopSave(SaveManager saves)
        {
            foreach (SaveInfo existing in saves)
            {
                if (SaveManager.IsCoopSave(existing))
                {
                    return existing;
                }
            }

            return saves.CreateNewSave(CoopSaveName);
        }

        private static void StartSave(ResyncRequest request)
        {
            bool automatic = request.Automatic;
            try
            {
                SaveInfo saveInfo = CoopSave(Game.Instance.SaveManager);
                saveInfo.Type = SaveInfo.SaveType.Coop;
                SaveInfoKey key = (SaveInfoKey)saveInfo;
                _saving = request;
                _savingSince = DateTime.UtcNow;

                Game.Instance.SaveGame(saveInfo, () => OnSaveReady(request, key));
                if (!ReferenceEquals(_saving, request))
                {
                    // A synchronous callback already set the final status.
                    return;
                }

                if (!LoadingProcess.Instance.IsLoadingInProcess)
                {
                    // SaveGame rejected the save synchronously without starting SaveRoutine.
                    _saving = null;
                    Status = L10n.Current.Get(ResyncText.SaveDeclined);
                    Log.Warn("[Resync] SaveGame declined synchronously at tick " + GameApi.CurrentTick + ".");
                    if (automatic)
                    {
                        ResyncDialog.ShowAfterAll();
                    }

                    return;
                }

                Status = L10n.Current.Get(ResyncText.Saving);
                Log.Info("[Resync] " + (automatic ? "automatic" : "rejoin") + " resync saving host state at tick " + GameApi.CurrentTick + ".");
            }
            catch (Exception e)
            {
                _saving = null;
                Status = L10n.Current.Format(ResyncText.Failed, e.Message);
                Log.Error("[Resync] failed to start", e);
                if (automatic)
                {
                    ResyncDialog.ShowAfterAll();
                }
            }
        }

        private static void OnSaveReady(ResyncRequest request, SaveInfoKey key)
        {
            // A later load or cancellation invalidates callbacks from an older save.
            if (!ReferenceEquals(_saving, request))
            {
                return;
            }

            bool automatic = request.Automatic;
            _saving = null;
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
                    ? L10n.Current.Get(ResyncText.Sending)
                    : L10n.Current.Get(ResyncText.Declined);
                Log.Info("[Resync] " + (automatic ? "automatic" : "rejoin") + " resync upload "
                    + (started ? "started at tick " + GameApi.CurrentTick : "was declined by the game") + ".");
                if (!started && automatic)
                {
                    ResyncDialog.ShowAfterAll();
                }
            }
            catch (Exception e)
            {
                Status = L10n.Current.Format(ResyncText.Failed, e.Message);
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
