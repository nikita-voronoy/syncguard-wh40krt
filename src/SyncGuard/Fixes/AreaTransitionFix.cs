using System;
using System.Reflection;
using HarmonyLib;
using Kingmaker;
using Kingmaker.AreaLogic.Cutscenes;
using Kingmaker.Controllers;
using Kingmaker.ElementsSystem.ContextData;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Entities.Base;
using Kingmaker.EntitySystem.Interfaces;
using Kingmaker.GameCommands;
using Kingmaker.Mechanics.Entities;
using Kingmaker.Networking;
using Kingmaker.Networking.Player;
using Kingmaker.PubSubSystem;
using Kingmaker.PubSubSystem.Core;
using Kingmaker.UI.Common;
using Kingmaker.UnitLogic.Commands;
using Kingmaker.UnitLogic.Commands.Base;
using Kingmaker.Utility;
using Kingmaker.View.MapObjects;
using SyncGuard.Core;
using UnityEngine;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// Eliminates two coupled sources of area-transition, elevator, and cutscene-anchor divergence:
    ///
    /// <list type="number">
    ///   <item><see cref="AreaTransitionGroupCommand.OnAction"/> evaluates
    ///     <c>MassLootHelper.CanLootZone() &amp;&amp; TransitionPart.AreaEnterPoint?.Area != Game.Instance.CurrentlyLoadedArea</c>.
    ///     On intra-area elevators (<c>AreaEnterPoint == null</c>, e.g. AstropathicChapel and Medicare lifts),
    ///     <c>null != CurrentlyLoadedArea</c> is <c>true</c>, and <c>MassLootHelper.CanLootZone()</c> reads
    ///     unsynchronized local <c>IsRevealed</c> state on corpses/drops. When <c>CanLootZone()</c> differs
    ///     between machines (or is <c>true</c> on the machine that does not control <c>MainCharacter</c>, where
    ///     <c>LootContextVM.HandleZoneLootInteraction</c> immediately returns), one machine executes an
    ///     unsynchronized <c>AreaTransitionPartGameCommand(isPlayerCommand: false)</c> while the other either
    ///     waits on a loot window or drops the transition completely.</item>
    ///   <item><c>CutscenePlayerData.CheckIsAnyAnchorActive</c> and
    ///     <c>SleepingUnitsController.ShouldBeSleeping</c> read <see cref="Entity.IsInFogOfWar"/>, which is
    ///     driven by local GPU / render-pass <c>FogOfWarCulling</c> (and altered by visual mods such as
    ///     EnhancedGraphics or FogOfWar toggles), making machines disagree on which background cutscenes pause
    ///     and which units are awake.</item>
    /// </list>
    ///
    /// With this negotiated fix active:
    /// <list type="bullet">
    ///   <item>Intra-area transitions (<c>AreaEnterPoint == null</c> or same area) never trigger zone-exit loot,
    ///     and a single authoritative machine (the active controller of <c>MainCharacter</c>, or the host if
    ///     none) either opens the zone-exit loot prompt or dispatches one synchronized
    ///     <c>AreaTransitionPartGameCommand(isPlayerCommand: true)</c> for the whole room.</item>
    ///   <item>Cutscene anchor activation and unit sleeping evaluate deterministic visibility
    ///     (<see cref="Entity.AlwaysRevealedInFogOfWar"/>, <see cref="Entity.IsInCameraFrustumDeterministic"/>,
    ///     and Owlcat's 24.2 m party/ship range) instead of local GPU fog-of-war culling.</item>
    /// </list>
    /// </summary>
    internal static class AreaTransitionFix
    {
        public const string Id = "sync.area-transition/1";

        private struct FogState
        {
            public bool Masked;
            public bool Saved;
        }

        private static bool _active;
        private static AccessTools.FieldRef<GroupCommand, BaseUnitEntity[]>? _unitsField;
        private static AccessTools.FieldRef<Entity, bool>? _fogField;

        public static bool Install()
        {
            try
            {
                _unitsField = AccessTools.FieldRefAccess<GroupCommand, BaseUnitEntity[]>("Units");
                _fogField = AccessTools.FieldRefAccess<Entity, bool>("m_IsInFogOfWar");
            }
            catch (Exception e)
            {
                Log.Warn("[" + Id + "] required backing field not found (" + e.Message + "); the fix stays off.");
                return false;
            }

            bool transitionOk = SafePatcher.Prefix(
                Id,
                AccessTools.DeclaredMethod(typeof(AreaTransitionGroupCommand), "OnAction"),
                AccessTools.Method(typeof(AreaTransitionFix), nameof(BeforeTransitionOnAction)));

            bool anchorOk = SafePatcher.Prefix(
                Id,
                AccessTools.DeclaredMethod(typeof(CutscenePlayerData), "CheckIsAnyAnchorActive"),
                AccessTools.Method(typeof(AreaTransitionFix), nameof(BeforeCheckIsAnyAnchorActive)));

            bool sleepOk = SafePatcher.PrefixAndFinalizer(
                Id,
                AccessTools.DeclaredMethod(typeof(SleepingUnitsController), "ShouldBeSleeping", new[] { typeof(AbstractUnitEntity) }),
                AccessTools.Method(typeof(AreaTransitionFix), nameof(BeforeShouldBeSleeping)),
                AccessTools.Method(typeof(AreaTransitionFix), nameof(FinallyShouldBeSleeping)));

            return transitionOk && anchorOk && sleepOk;
        }

        public static void SetActive(bool active)
        {
            _active = active;
        }

        private static bool BeforeTransitionOnAction(AreaTransitionGroupCommand? __instance, ref AbstractUnitCommand.ResultType __result)
        {
            if (!_active || __instance == null || !Game.HasInstance)
            {
                return true;
            }

            Game? game = Game.Instance;
            if (game == null)
            {
                return true;
            }

            Entity? targetEntity = __instance.Target?.Entity;
            AreaTransitionPart? transition = targetEntity?.GetOptional<AreaTransitionPart>();
            if (transition == null)
            {
                return true;
            }

            BaseUnitEntity[]? units = _unitsField!(__instance);
            BaseUnitEntity? executor = units != null && units.Length > 0 ? units[0] : null;
            bool leavingArea = transition.AreaEnterPoint != null && transition.AreaEnterPoint.Area != game.CurrentlyLoadedArea;
            bool canSendSynced = GameApi.IsPlaying
                && !ContextData<GameCommandContext>.Current
                && !ContextData<UnitCommandContext>.Current;

            if (!canSendSynced)
            {
                if (!leavingArea)
                {
                    AreaTransitionGroupCommand.ExecuteTransition(transition, isPlayerCommand: false, executor);
                    __result = AbstractUnitCommand.ResultType.Success;
                    return false;
                }

                return true;
            }

            BaseUnitEntity? mainChar = game.Player?.MainCharacterEntity;
            PhotonActorNumber ownerActor = mainChar != null ? mainChar.GetPlayer() : PhotonActorNumber.Invalid;
            NetPlayer ownerNet = ownerActor.IsValid ? ownerActor.ToNetPlayer(NetPlayer.Empty) : NetPlayer.Empty;
            bool ownerConnected = ownerActor.IsValid
                && (!GameApi.TryGetPhotonPlayer(ownerActor.ActorNumber, out Photon.Realtime.Player? photonOwner)
                    || (photonOwner != null && !photonOwner.IsInactive));
            bool someoneControlsMain = mainChar != null
                && ownerConnected
                && !ownerNet.IsEmpty
                && mainChar.IsDirectlyControllable(ownerNet);
            bool isAuthoritative = someoneControlsMain
                ? (ownerNet.Equals(NetworkingManager.LocalNetPlayer) && mainChar!.IsMyNetRole())
                : GameApi.IsHost;

            if (!isAuthoritative)
            {
                __result = AbstractUnitCommand.ResultType.Success;
                return false;
            }

            if (leavingArea && !transition.Settings.SuppressLoot && someoneControlsMain && MassLootHelper.CanLootZone())
            {
                EventBus.RaiseEvent(game.Player!.MainCharacter.ToIBaseUnitEntity(), (ILootInteractionHandler e) =>
                {
                    e.HandleZoneLootInteraction(transition);
                });
            }
            else
            {
                AreaTransitionGroupCommand.ExecuteTransition(transition, isPlayerCommand: true, executor);
            }

            __result = AbstractUnitCommand.ResultType.Success;
            return false;
        }

        private static bool BeforeCheckIsAnyAnchorActive(CutscenePlayerData? __instance, ref bool __result)
        {
            if (!_active || __instance == null)
            {
                return true;
            }

            if (!ReferenceEquals(__instance.Cutscene, null) && __instance.Cutscene != null && __instance.Cutscene.Sleepless)
            {
                __result = true;
                return false;
            }

            bool hasInGameAnchor = false;
            foreach (EntityRef anchor in __instance.Anchors)
            {
                IEntity? entity = anchor.Entity;
                if (entity == null || !entity.IsInGame)
                {
                    continue;
                }

                if (entity.Suppressed)
                {
                    __result = false;
                    return false;
                }

                if (IsDeterministicallyRevealed(entity))
                {
                    __result = true;
                    return false;
                }

                hasInGameAnchor = true;
            }

            __result = !hasInGameAnchor;
            return false;
        }

        private static void BeforeShouldBeSleeping(AbstractUnitEntity? unit, ref FogState __state)
        {
            if (!_active || unit == null || _fogField == null)
            {
                return;
            }

            ref bool fogRef = ref _fogField(unit);
            bool saved = fogRef;
            bool deterministicInFog = DeterministicFog.IsInFog(unit);

            if (saved != deterministicInFog)
            {
                __state = new FogState { Masked = true, Saved = saved };
                fogRef = deterministicInFog;
            }
        }

        private static Exception? FinallyShouldBeSleeping(AbstractUnitEntity? unit, Exception? __exception, FogState __state)
        {
            if (__state.Masked && unit != null && _fogField != null)
            {
                _fogField(unit) = __state.Saved;
            }

            return __exception;
        }

        private static bool IsDeterministicallyRevealed(IEntity entity)
        {
            if (entity is Entity fullEntity && !DeterministicFog.IsInFog(fullEntity))
            {
                return true;
            }

            return DeterministicFog.IsWithinPartyOrShipRange(entity.Position);
        }
    }
}
