using System;
using System.Collections.Generic;
using HarmonyLib;
using Kingmaker;
using Kingmaker.ElementsSystem.ContextData;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Persistence;
using Kingmaker.GameCommands;
using Kingmaker.GameCommands.Contexts;
using Kingmaker.Networking;
using Kingmaker.UnitLogic;
using Kingmaker.Utility.StatefulRandom;
using SyncGuard.Core;
using SyncGuard.Logic;
using SyncGuard.Net;
using UnityEngine;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// The game resets a character's talents in one place: FinishRespecGameCommand, which every
    /// machine executes on the same tick. It calls PartUnitProgression.Respec(), which takes
    /// levels off until the character is back at the level its blueprint starts with.
    ///
    /// Two ways other mods break this, both seen live with ToyBox 1.7.34 on one machine:
    ///
    ///   1. its "Respec" button calls Respec() directly, on that machine only;
    ///   2. its "Respec from Level 0/15/35" rewrites Respec() itself, so the same command takes
    ///      a character down to level 0 on that machine and to its starting level on the other
    ///      (Jae and Kibellah, 2026-11-18: two desyncs within twenty minutes).
    ///
    /// This fix, while a co-op session runs:
    ///
    ///   - carries out every reset command with a copy of the game's Respec() as shipped
    ///     (PristineRespec), down to a level known to every machine: the game's own, unless a
    ///     plan for that command says otherwise. Another mod's rewriting of Respec() no longer
    ///     takes part;
    ///   - turns a reset that a mod starts from its window into the game's command. If that mod
    ///     wants to go deeper than the game would (to level 0), it first tells every machine how
    ///     deep (a plan), and the command is sent only when all have confirmed. If someone cannot
    ///     take part, or does not answer, the reset goes to the game's depth or does not happen,
    ///     and the log says which.
    ///
    /// Carrying out the command as the unmodified game does needs no agreement; plans are used
    /// only when every other player announces them.
    /// </summary>
    internal static class RespecSyncFix
    {
        public const string Id = "sync.respec/2";

        private static readonly RespecOutbox Outbox = new RespecOutbox();
        private static readonly RespecInbox Inbox = new RespecInbox();
        private static readonly Dictionary<int, int> IssuerOfActor = new Dictionary<int, int>();

        private static bool _active;
        private static bool _insideCommand;
        private static bool _pristine;
        private static bool _plansReady;

        /// <summary>This copy can agree on the depth of a reset with other copies.</summary>
        public static bool PlansOffered => _plansReady && Main.Settings.Fixes && Main.Settings.FixRespec;

        public static bool Install()
        {
            // Without knowing whether a call comes from the game's update there is no telling a mod's call from the game's own.
            if (!TickScope.Install())
            {
                return false;
            }

            // protected override void FinishRespecGameCommand.ExecuteInternal()
            bool command = SafePatcher.PrefixAndFinalizer(
                Id,
                AccessTools.Method(typeof(FinishRespecGameCommand), "ExecuteInternal"),
                AccessTools.Method(typeof(RespecSyncFix), nameof(BeforeCommand)),
                AccessTools.Method(typeof(RespecSyncFix), nameof(AfterCommand)));
            if (!command)
            {
                return false;
            }

            // public void PartUnitProgression.Respec()
            bool respec = SafePatcher.Prefix(
                Id,
                AccessTools.Method(typeof(PartUnitProgression), nameof(PartUnitProgression.Respec)),
                AccessTools.Method(typeof(RespecSyncFix), nameof(BeforeRespec)));

            _pristine = respec && PristineRespec.Install(Id);
            _plansReady = _pristine;
            if (respec && !_pristine)
            {
                Log.Warn("[" + Id + "] resets are redirected to the game's command, but carried out by whatever Respec() is on this machine.");
            }

            ModChannel.Received -= OnMessage;
            ModChannel.Received += OnMessage;
            return respec;
        }

        public static void SetActive(bool active)
        {
            _active = active;
            _insideCommand = false;
            if (!active)
            {
                Forget();
            }
        }

        /// <summary>A save is loaded for everyone: commands of the session before it will not come.</summary>
        public static void Forget()
        {
            _insideCommand = false;
            Outbox.Reset();
            Inbox.Reset();
            IssuerOfActor.Clear();
        }

        public static void Reset()
        {
            ModChannel.Received -= OnMessage;
            _insideCommand = false;
            Forget();
            PristineRespec.Reset();
            _pristine = false;
            _plansReady = false;
        }

        /// <summary>Twice a second: plans that everyone confirmed go out as commands, plans nobody answered are given up.</summary>
        public static void Poll()
        {
            if (Outbox.Count == 0)
            {
                return;
            }

            foreach (RespecPlan plan in Outbox.TakeReady())
            {
                Send(plan);
            }

            foreach (RespecPlan plan in Outbox.TakeExpired(Time.realtimeSinceStartup))
            {
                byte[] cancel = RespecPlanNote.Encode(WireMessage.RespecCancel, plan.Id);
                foreach (int actor in OtherActors())
                {
                    ModChannel.Send(actor, cancel);
                }

                Log.Warn("[" + Id + "] not every player confirmed the depth of the talent reset in time; the reset was not made. It can be started again.");
            }
        }

        // ---------------------------------------------------------------- the command, on every machine

        private static void BeforeCommand()
        {
            _insideCommand = true;
        }

        private static Exception? AfterCommand(Exception? __exception)
        {
            _insideCommand = false;
            return __exception;
        }

        // Returns false to skip the call: the reset arrives through the command, or has been made here.
        private static bool BeforeRespec(PartUnitProgression __instance)
        {
            if (!_active)
            {
                return true;
            }

            try
            {
                BaseUnitEntity unit = __instance.Owner;
                if (unit == null || unit.IsPreview || ContextData<UnitHelper.PreviewUnit>.Current)
                {
                    // Level-up previews are private copies; resetting one is nobody else's business.
                    return true;
                }

                if (_insideCommand)
                {
                    return !CarryOut(__instance, unit);
                }

                if (TickScope.Inside || !GameApi.IsPlaying || LoadingProcess.Instance.IsLoadingInProcess || !IsSharedUnit(unit))
                {
                    return true;
                }

                Redirect(__instance, unit);
                return false;
            }
            catch (Exception e)
            {
                Log.Error("[" + Id + "] could not handle a talent reset; it runs as the caller asked", e);
                return true;
            }
        }

        // The reset of a command: the game's code, to the depth every machine knows.
        private static bool CarryOut(PartUnitProgression progression, BaseUnitEntity unit)
        {
            if (!_pristine)
            {
                return false;
            }

            NetPlayer issuer = GameCommandPlayer.GetPlayerOrEmpty();
            int level = PristineRespec.GameLevel(unit);
            RespecPlan? plan = null;
            if (!issuer.IsEmpty && Inbox.TryTake(issuer.Index, unit.UniqueId, out plan))
            {
                level = plan!.Level;
            }

            int before = progression.CharacterLevel;
            PristineRespec.ResetTo(progression, level);
            Log.Info("[" + Id + "] talent reset of " + unit.CharacterName + ": level " + before + " -> " + progression.CharacterLevel
                + (plan != null ? " (depth agreed by all players)" : " (the game's depth)") + ".");
            return true;
        }

        // ---------------------------------------------------------------- a reset started by a mod's window

        private static void Redirect(PartUnitProgression progression, BaseUnitEntity unit)
        {
            if (Outbox.IsWaiting(unit.UniqueId))
            {
                Log.Info("[" + Id + "] a talent reset of " + unit.CharacterName + " is already waiting for the other players.");
                return;
            }

            int gameLevel = PristineRespec.GameLevel(unit);
            int wanted = _pristine ? WantedLevel(unit, gameLevel) : gameLevel;
            if (wanted >= gameLevel)
            {
                SendCommand(unit, "at the game's depth");
                return;
            }

            List<int> others = OtherActors();
            foreach (int actor in others)
            {
                if (!PeerRegistry.Has(actor, Features.RespecPlan))
                {
                    Log.Warn("[" + Id + "] another mod asked to reset " + unit.CharacterName + " to level " + wanted + ", but not every player can agree on that depth (SyncGuard 0.6.9 or newer). The reset goes to the game's depth, level "
                        + gameLevel + ", for everyone.");
                    SendCommand(unit, "at the game's depth");
                    return;
                }
            }

            int self = NetworkingManager.LocalNetPlayer.Index;
            if (self <= 0 || others.Count == 0)
            {
                SendCommand(unit, "at the game's depth");
                return;
            }

            RespecPlan plan = Outbox.Begin(self, unit.UniqueId, wanted, others, Time.realtimeSinceStartup);
            byte[] message = plan.Encode();
            foreach (int actor in others)
            {
                ModChannel.Send(actor, message);
            }

            Log.Info("[" + Id + "] another mod asked to reset " + unit.CharacterName + " to level " + wanted + " (the game would stop at " + gameLevel
                + "). The other players are told the depth first; the game's command follows when all have confirmed.");
            Poll();
        }

        private static void Send(RespecPlan plan)
        {
            BaseUnitEntity? unit = FindShared(plan.Unit);
            if (unit == null)
            {
                return;
            }

            Inbox.Add(plan);
            SendCommand(unit, "to level " + plan.Level + ", agreed by all players");
        }

        private static void SendCommand(BaseUnitEntity unit, string how)
        {
            Game.Instance.GameCommandQueue.FinishRespec(unit, forFree: true);
            Log.Info("[" + Id + "] a talent reset of " + unit.CharacterName + " was started by a mod outside the game's update. It goes to all players as the game's respec command, " + how + ".");
        }

        /// <summary>
        /// How deep this machine's Respec() goes, rewritten by whatever mod: tried on a private copy
        /// of the character, which the interface makes the same way for its own screens.
        /// </summary>
        private static int WantedLevel(BaseUnitEntity unit, int gameLevel)
        {
            BaseUnitEntity? copy = null;
            try
            {
                using (ContextData<DisableStatefulRandomContext>.Request())
                {
                    using (ContextData<UnitHelper.PreviewUnit>.Request())
                    {
                        copy = unit.CreatePreview(createView: false);
                        if (copy == null)
                        {
                            return gameLevel;
                        }

                        copy.Progression.Respec();
                        return Math.Max(0, copy.Progression.CharacterLevel);
                    }
                }
            }
            catch (Exception e)
            {
                Log.Warn("[" + Id + "] could not find out how deep the reset of " + unit.CharacterName + " was meant to go (" + e.Message + "); the game's depth is used.");
                return gameLevel;
            }
            finally
            {
                try
                {
                    copy?.Dispose();
                }
                catch (Exception)
                {
                    // A copy that cannot be disposed of is the interface's kind of leak, not the game's.
                }
            }
        }

        // ---------------------------------------------------------------- messages

        private static void OnMessage(int actor, WireMessage type, byte[] framed)
        {
            try
            {
                if (type == WireMessage.RespecPlan && RespecPlan.TryDecode(framed, framed.Length, out RespecPlan? plan))
                {
                    if (FindShared(plan!.Unit) == null)
                    {
                        return;
                    }

                    NetPlayer expected = new PhotonActorNumber(actor).ToNetPlayer(NetPlayer.Empty);
                    if (!expected.IsEmpty && expected.Index != plan.Issuer)
                    {
                        return;
                    }

                    IssuerOfActor[actor] = plan.Issuer;
                    Inbox.Add(plan);
                    ModChannel.Send(actor, RespecPlanNote.Encode(WireMessage.RespecConfirm, plan.Id));
                    Log.Info("[" + Id + "] another player will reset a character to level " + plan.Level + "; the reset will be made to that depth here too.");
                }
                else if (type == WireMessage.RespecConfirm && RespecPlanNote.TryDecode(framed, framed.Length, type, out int confirmed))
                {
                    Outbox.Confirm(confirmed, actor);
                }
                else if (type == WireMessage.RespecCancel && RespecPlanNote.TryDecode(framed, framed.Length, type, out int cancelled)
                    && IssuerOfActor.TryGetValue(actor, out int issuer))
                {
                    Inbox.Cancel(issuer, cancelled);
                }
            }
            catch (Exception e)
            {
                Log.Error("[" + Id + "] a message about a talent reset could not be handled", e);
            }
        }

        private static List<int> OtherActors()
        {
            var actors = new List<int>();
            foreach (PlayerRef player in SessionWatcher.Snapshot)
            {
                if (!player.IsLocal && !player.IsInactive)
                {
                    actors.Add(player.Actor);
                }
            }

            return actors;
        }

        private static BaseUnitEntity? FindShared(string id)
        {
            foreach (BaseUnitEntity known in Game.Instance.Player.AllCrossSceneUnits)
            {
                if (known.UniqueId == id)
                {
                    return known;
                }
            }

            return null;
        }

        // The command names the unit by id, so the unit has to be one every machine knows: the party and the companions in reserve.
        private static bool IsSharedUnit(BaseUnitEntity unit)
        {
            foreach (BaseUnitEntity known in Game.Instance.Player.AllCrossSceneUnits)
            {
                if (ReferenceEquals(known, unit))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
