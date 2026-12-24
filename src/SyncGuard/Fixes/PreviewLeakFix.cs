using System;
using System.Reflection;
using HarmonyLib;
using Kingmaker.ElementsSystem;
using Kingmaker.ElementsSystem.ContextData;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Entities.Base;
using Kingmaker.EntitySystem.Interfaces;
using Kingmaker.GameCommands;
using Kingmaker.Items;
using Kingmaker.PubSubSystem.Core;
using Kingmaker.PubSubSystem.Core.Interfaces;
using Kingmaker.UnitLogic;
using Kingmaker.Utility;
using SyncGuard.Core;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// The interface keeps private copies of characters to compute what it shows: one behind
    /// item tooltips (CalculatorUnitPair, a copy of the character selected in this player's
    /// interface, made again whenever that selection changes), one per level-up screen, one
    /// per planned level-up. All are made by UnitHelper.Copy(preview: true).
    ///
    /// A copy is subscribed to the game's events like any unit (UnitHelper.CopyInternal ends
    /// with Subscribe()). So everything on it that listens to "something happened in the
    /// game" hears what happens to the real units, inside the simulation, and reacts. Which
    /// copies exist depends on what each player has selected, hovered and opened, so no two
    /// machines agree on it. Seen live in game 1.6.1.514:
    ///
    ///   - every ally of an eagle's master carries a hidden marker buff whose trigger
    ///     (ExtraTurnWithReasonTrigger) gives the unit that takes an extra turn a bonus buff.
    ///     The marker on one player's copy fired too and applied the bonus to the real
    ///     Abelard a second time, on that machine only;
    ///   - at the start of a fight UnitPartPetOwner.HandleBeginPreparationTurn ran for the
    ///     copies of pet owners as well: once on the host, three times on the client, each
    ///     time on whatever pet the copy's reference resolved to. On the same tick the client
    ///     took two ids more than the host from the synchronized id stream, and every buff
    ///     created after that got a different id on the two machines.
    ///
    /// This fix does three things:
    ///
    ///   1. a copy does not listen to the game's global events. Right after anything that
    ///      belongs to a copy subscribes, its global subscriptions (events of any unit, rules
    ///      of any unit) are taken back, with the game's own unsubscribe methods. What is
    ///      bound to the copy itself stays: events about the copy, and rules in which the copy
    ///      is the initiator or the target, which the interface needs for its numbers;
    ///   2. a fact attached to a copy gets an id of its own instead of the next id of the
    ///      synchronized stream;
    ///   3. a fact that belongs to a copy may not run its actions on a unit of the real game.
    ///
    /// The first two are on whenever the mod runs, in a session or not: a copy made before a
    /// session starts must not come into it listening. They change nothing but what this
    /// machine's interface copies hear and how their facts are numbered, so the fix needs no
    /// agreement between players.
    /// </summary>
    internal static class PreviewLeakFix
    {
        public const string Id = "sim.preview-leak/3";

        private const int LoggedLimit = 20;

        private static bool _active;
        private static bool _installed;
        private static int _logged;
        private static int _copyDepth;
        private static long _taken;
        private static bool _failed;
        private static Action<ISubscriber, ISubscriptionProxy?>? _unsubscribeGlobal;
        private static Action<IGlobalRulebookSubscriber, ISubscriptionProxy?>? _unsubscribeGlobalRules;
        private static Action<EntityFact, string>? _setFactId;

        /// <summary>How many global subscriptions of copies were taken back since the game started.</summary>
        public static long Taken => _taken;

        private static bool Filtering => _installed && !_failed && Main.Settings.Fixes && Main.Settings.FixPreviewLeak;

        public static bool Install()
        {
            // public virtual void EntityFact.RunActionInContext(ActionList actions, ITargetWrapper target = null)
            // Buff and Feature override it and call this one.
            bool actions = SafePatcher.Prefix(
                Id,
                AccessTools.Method(typeof(EntityFact), nameof(EntityFact.RunActionInContext), new[] { typeof(ActionList), typeof(ITargetWrapper) }),
                AccessTools.Method(typeof(PreviewLeakFix), nameof(BeforeRunActions)));

            try
            {
                // private static void EventBus.UnsubscribeGlobal(ISubscriber subscriber, ISubscriptionProxy proxy)
                // private static void RulebookEventBus.Unsubscribe(IGlobalRulebookSubscriber subscriber, ISubscriptionProxy proxy)
                MethodInfo? global = AccessTools.Method(typeof(EventBus), "UnsubscribeGlobal", new[] { typeof(ISubscriber), typeof(ISubscriptionProxy) });
                MethodInfo? rules = AccessTools.Method(typeof(RulebookEventBus), "Unsubscribe", new[] { typeof(IGlobalRulebookSubscriber), typeof(ISubscriptionProxy) });
                MethodInfo? setId = AccessTools.PropertySetter(typeof(EntityFact), nameof(EntityFact.UniqueId));
                if (global != null && rules != null)
                {
                    _unsubscribeGlobal = (Action<ISubscriber, ISubscriptionProxy?>)Delegate.CreateDelegate(typeof(Action<ISubscriber, ISubscriptionProxy?>), global);
                    _unsubscribeGlobalRules = (Action<IGlobalRulebookSubscriber, ISubscriptionProxy?>)Delegate.CreateDelegate(
                        typeof(Action<IGlobalRulebookSubscriber, ISubscriptionProxy?>), rules);
                }

                if (setId != null)
                {
                    _setFactId = (Action<EntityFact, string>)Delegate.CreateDelegate(typeof(Action<EntityFact, string>), setId);
                }
            }
            catch (Exception e)
            {
                Log.Error("[" + Id + "] the game's unsubscribe methods could not be bound", e);
            }

            // public static IDisposable EventBus.Subscribe(object subscriber): the one door every subscription
            // goes through, and too large for the JIT to inline (its two small private helpers are not).
            bool listening = _unsubscribeGlobal != null && _unsubscribeGlobalRules != null && SafePatcher.Postfix(
                Id,
                AccessTools.Method(typeof(EventBus), nameof(EventBus.Subscribe), new[] { typeof(object) }),
                AccessTools.Method(typeof(PreviewLeakFix), nameof(AfterSubscribe)));

            // public static BaseUnitEntity UnitHelper.Copy(this BaseUnitEntity unit, bool createView, bool preview, bool copyItems, bool forceEnableBuffs)
            bool copying = listening && SafePatcher.PrefixAndFinalizer(
                Id,
                AccessTools.Method(typeof(UnitHelper), nameof(UnitHelper.Copy), new[] { typeof(BaseUnitEntity), typeof(bool), typeof(bool), typeof(bool), typeof(bool) }),
                AccessTools.Method(typeof(PreviewLeakFix), nameof(BeforeCopy)),
                AccessTools.Method(typeof(PreviewLeakFix), nameof(AfterCopy)));

            // public static ItemEntity ItemsEntityFactory.CreateItemCopy(ItemEntity item, int count)
            // Called only by combat-log threads to build tooltip copies without setting PreviewItem.
            bool itemCopying = listening && SafePatcher.PrefixAndFinalizer(
                Id,
                AccessTools.Method(typeof(ItemsEntityFactory), nameof(ItemsEntityFactory.CreateItemCopy), new[] { typeof(ItemEntity), typeof(int) }),
                AccessTools.Method(typeof(PreviewLeakFix), nameof(BeforeItemCopy)),
                AccessTools.Method(typeof(PreviewLeakFix), nameof(AfterCopy)));

            // public void EntityFact.Attach(EntityFactsManager manager)
            bool ids = _setFactId != null && SafePatcher.Prefix(
                Id,
                AccessTools.Method(typeof(EntityFact), nameof(EntityFact.Attach), new[] { typeof(EntityFactsManager) }),
                AccessTools.Method(typeof(PreviewLeakFix), nameof(BeforeAttach)));

            if (!listening || !copying || !itemCopying || !ids)
            {
                Log.Warn("[" + Id + "] only part of the fix could be set up (global events: " + listening + ", copies in the making: " + copying
                    + ", log item copies: " + itemCopying + ", fact ids: " + ids + ").");
            }

            _installed = listening;
            return actions && listening;
        }

        public static void SetActive(bool active)
        {
            _active = active;
            _logged = 0;
        }

        /// <summary>Called when the game's update begins: a copy is never in the making across frames.</summary>
        public static void NewFrame()
        {
            _copyDepth = 0;
        }

        public static void Reset()
        {
            _installed = false;
            _copyDepth = 0;
        }

        // Everything that subscribes while a preview copy is being put together belongs to it: its facts,
        // its items, its pet.
        private static void BeforeCopy(bool __2, out bool __state)
        {
            __state = __2 && Filtering;
            if (__state)
            {
                _copyDepth++;
            }
        }

        private static void BeforeItemCopy(out bool __state)
        {
            __state = Filtering;
            if (__state)
            {
                _copyDepth++;
            }
        }

        private static Exception? AfterCopy(Exception? __exception, bool __state)
        {
            if (__state && _copyDepth > 0)
            {
                _copyDepth--;
            }

            return __exception;
        }

        private static void AfterSubscribe(object __0)
        {
            if (__0 == null || !Filtering)
            {
                return;
            }

            long probe = Perf.Subscriptions.Begin();
            try
            {
                // The same two cases EventBus.Subscribe itself distinguishes.
                if (__0 is ISubscriptionProxy proxy)
                {
                    ISubscriber? behind = proxy.GetSubscriber();
                    if (behind != null && BelongsToCopy(behind, proxy))
                    {
                        TakeBack(behind, proxy);
                    }
                }

                if ((__0 is ISubscriber || __0 is IGlobalRulebookSubscriber) && BelongsToCopy(__0, null))
                {
                    TakeBack(__0, null);
                }
            }
            catch (Exception e)
            {
                // Better no fix than a subscription system in an unknown state.
                _failed = true;
                Log.Error("[" + Id + "] could not take a copy off the game's global events; this part of the fix is off until the game restarts", e);
            }

            Perf.Subscriptions.End(probe);
        }

        // Global events and the rules of all units; both removals do nothing for what was never subscribed.
        private static void TakeBack(object subscriber, ISubscriptionProxy? proxy)
        {
            if (subscriber is ISubscriber events)
            {
                _unsubscribeGlobal!(events, proxy);
            }

            if (subscriber is IGlobalRulebookSubscriber rules)
            {
                _unsubscribeGlobalRules!(rules, proxy);
            }

            _taken++;
        }

        private static bool BelongsToCopy(object subscriber, ISubscriptionProxy? proxy)
        {
            if (InPreviewScope())
            {
                return true;
            }

            IEntity? entity = proxy?.GetSubscribingEntity();
            if (entity == null)
            {
                switch (subscriber)
                {
                    case Entity itself:
                        entity = itself;
                        break;
                    case EntityPart part:
                        entity = part.Owner;
                        break;
                    case EntityFact fact:
                        entity = fact.Owner;
                        break;
                    case EntityFactComponent component:
                        entity = component.Fact?.Owner;
                        break;
                    case IEntitySubscriber bound:
                        entity = bound.GetSubscribingEntity();
                        break;
                }
            }

            return IsCopy(entity);
        }

        /// <summary>True while a preview unit or tooltip/log preview item is being constructed or evaluated.</summary>
        public static bool CopyInTheMaking => InPreviewScope();

        private static bool InPreviewScope()
        {
            return _copyDepth > 0
                || ContextData<UnitHelper.PreviewUnit>.Current != null
                || ContextData<GameCommandHelper.PreviewItem>.Current != null;
        }

        /// <summary>A preview unit, anything it owns, or the pet of one (a pet is made before it is told whose it is).</summary>
        public static bool IsCopy(IEntity? entity)
        {
            if (!(entity is Entity real))
            {
                return false;
            }

            if (real.IsPreview)
            {
                return true;
            }

            return real is BaseUnitEntity unit && unit.Master != null && unit.Master.IsPreview;
        }

        // A fact that is attached without an id takes the next id of the synchronized stream. On a copy
        // it gets one of its own instead.
        private static void BeforeAttach(EntityFact __instance, EntityFactsManager __0)
        {
            if (!Filtering || __0 == null)
            {
                return;
            }

            long probe = Perf.FactIds.Begin();
            try
            {
                if (string.IsNullOrEmpty(__instance.UniqueId) && (InPreviewScope() || IsCopy(__0.Owner)))
                {
                    _setFactId!(__instance, Guid.NewGuid().ToString("N"));
                }
            }
            catch (Exception)
            {
                // The game then numbers the fact as it always did.
            }

            Perf.FactIds.End(probe);
        }

        // Returns false to skip the actions: a copy made for the interface was about to act on the real game.
        private static bool BeforeRunActions(EntityFact __instance, ITargetWrapper __1)
        {
            if (!_active)
            {
                return true;
            }

            long probe = Perf.FactActions.Begin();
            try
            {
                if (!IsCopy(__instance.Owner))
                {
                    return true;
                }

                ITargetWrapper? effective = __1 ?? __instance.MaybeContext?.MainTarget;
                if (effective?.IEntity is Entity target)
                {
                    if (ReferenceEquals(target, __instance.Owner) || IsCopy(target))
                    {
                        return true;
                    }

                    if (_logged < LoggedLimit)
                    {
                        _logged++;
                        Log.Info("[" + Id + "] '" + __instance.Blueprint?.name + "' on an interface copy of " + __instance.Owner
                            + " was about to act on " + target + ", a unit of the real game; skipped.");
                    }

                    return false;
                }

                // Targetless or point-targeted action on a preview copy: allowed while the UI is actively building or
                // evaluating a preview, blocked during real simulation where it could touch shared state or caster.
                if (InPreviewScope())
                {
                    return true;
                }

                if (_logged < LoggedLimit)
                {
                    _logged++;
                    Log.Info("[" + Id + "] '" + __instance.Blueprint?.name + "' on an interface copy of " + __instance.Owner
                        + " was about to run an action without a copy target during simulation; skipped.");
                }

                return false;
            }
            catch (Exception)
            {
                return true;
            }
            finally
            {
                Perf.FactActions.End(probe);
            }
        }
    }
}
