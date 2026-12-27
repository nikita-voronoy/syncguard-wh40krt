using System;
using HarmonyLib;
using Kingmaker;
using Kingmaker.AreaLogic.Cutscenes;
using Kingmaker.Blueprints.Area;
using Kingmaker.Controllers;
using Kingmaker.Designers.EventConditionActionSystem.ContextData;
using Kingmaker.ElementsSystem.ContextData;
using Kingmaker.EntitySystem.Persistence;
using Kingmaker.GameCommands;
using Kingmaker.GameCommands.Contexts;
using Kingmaker.Networking;
using SyncGuard.Core;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// A mod window can call Game.LoadArea directly. Only the host then enters
    /// LoadingProcessCommandsLogic.WaitTickCommandsEnd and registers its ready signal.
    /// Use the same synchronized command as the game's map buttons. The command itself
    /// calls LoadArea on every machine, inside Game.Tick. It cannot carry a callback.
    /// </summary>
    internal static class HostAreaLoadFix
    {
        public const string Id = "sync.host-area-load/1";

        private static bool _active;
        private static int? _sentAt;

        public static bool Install()
        {
            return TickScope.Install() && SafePatcher.Prefix(
                Id,
                AccessTools.DeclaredMethod(typeof(Game), nameof(Game.LoadArea),
                    new[] { typeof(BlueprintAreaEnterPoint), typeof(AutoSaveMode), typeof(Action) }),
                AccessTools.Method(typeof(HostAreaLoadFix), nameof(BeforeLoadArea)));
        }

        public static void SetActive(bool active)
        {
            _active = active;
            _sentAt = null;
        }

        private static bool BeforeLoadArea(Game __instance, BlueprintAreaEnterPoint areaEnterPoint, AutoSaveMode autoSaveMode, Action? callback)
        {
            if (!_active || callback != null || areaEnterPoint is null)
            {
                return true;
            }

            if (ContextData<GameCommandPlayer>.Current?.Command is LoadAreaGameCommand)
            {
                _sentAt = null;
                return true;
            }

            if (TickScope.Inside || CutscenePlayerDataScope.Current != null
                || ContextData<MechanicEntityData>.Current != null || ContextData<InteractingUnitData>.Current != null
                || ContextData<GameCommandContext>.Current != null || ContextData<UnitCommandContext>.Current != null
                || !PlayingHost(__instance))
            {
                return true;
            }

            // The next queue tick collects the command, the following packet carries it,
            // and the game can delay execution by MaxDelay more ticks. A second click
            // during that window would start another load before the first one finishes.
            try
            {
                int tick = GameApi.CurrentTick;
                GameCommandQueue queue = __instance.GameCommandQueue;
                if ((_sentAt is int sent && tick >= sent && tick - sent <= TimeSpeedController.MaxDelay + 2)
                    || queue.ContainsCommand<LoadAreaGameCommand>())
                {
                    Log.Warn("[" + Id + "] skipped the request for " + areaEnterPoint.AssetGuid + " because another area load is pending.");
                    return false;
                }

                queue.LoadArea(areaEnterPoint, autoSaveMode);
                _sentAt = tick;
                Log.Info("[" + Id + "] queued a synchronized load of " + areaEnterPoint.AssetGuid + " from the host outside the game tick.");
            }
            catch (Exception e)
            {
                Log.Error("[" + Id + "] could not queue the area load. The host stays with the party.", e);
            }

            return false;
        }

        private static bool PlayingHost(Game game)
        {
            return GameApi.IsPlaying && GameApi.IsHost && GameApi.OthersConnected
                && Game.HasInstance && ReferenceEquals(game, Game.Instance)
                && game.CurrentlyLoadedArea != null && !LoadingProcess.Instance.IsLoadingInProcess;
        }
    }
}
