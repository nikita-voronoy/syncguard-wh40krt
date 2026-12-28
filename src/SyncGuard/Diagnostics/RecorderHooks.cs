using System;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using HarmonyLib;
using Kingmaker;
using Kingmaker.Blueprints.Items.Ecnchantments;
using Kingmaker.ElementsSystem.ContextData;
using Kingmaker.EntitySystem;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Entities.Base;
using Kingmaker.EntitySystem.Stats;
using Kingmaker.EntitySystem.Stats.Base;
using Kingmaker.Enums;
using Kingmaker.GameCommands;
using Kingmaker.Mechanics.Entities;
using Kingmaker.PubSubSystem.Core;
using Kingmaker.UnitLogic;
using Kingmaker.UnitLogic.Abilities;
using Kingmaker.Utility.GuidUtility;
using Kingmaker.Utility.Random;
using Kingmaker.Utility.StatefulRandom;
using SyncGuard.Core;
using SyncGuard.Fixes;
using SyncGuard.Logic;

namespace SyncGuard.Diagnostics
{
    /// <summary>
    /// Where the recorder listens. Each place is one through which everything of its kind
    /// passes; none of them changes what the game does.
    ///
    ///   Rand.Get                                   every value of every random stream
    ///   Uuid.CreateGuid                            every id (one event, not its sixteen draws)
    ///   EntityFact.Attach / Detach                 buffs, talents and other facts
    ///                                              (two patches on Attach: before, to know that an id is
    ///                                              being drawn for a fact; after, to write the fact down)
    ///   ModifiableValue.AddModifier / PrepareForRemoval    stat modifiers
    ///   SceneEntitiesState.AddEntityData / RemoveEntityData    entities entering and leaving the game state
    ///   GameCommand.Execute                        commands
    ///   rule hooks (the game's own extension point, no patch)   rules, after they ran
    ///
    /// Copies of characters that the interface makes for itself are not part of the shared
    /// game and are left out, and so is every draw made while the game's random-number
    /// isolation is on and no synchronized stream moves.
    /// </summary>
    internal static class RecorderHooks
    {
        private const string Feature = "trace";

        /// <summary>The number of places listed above.</summary>
        public const int Wanted = 11;

        /// <summary>A stream that was not recognised is looked at again after this many ticks: its owner may be new.</summary>
        private const int RecheckTicks = 40;

        private const int MaxRuleValues = 16;

        // An event is a line of text, and most of a line is names that never change: of the unit, of its
        // type, of a stat. They are put together once. A unit's name is kept for half a minute at most
        // and checked against the unit each time it is used, so the table neither holds on to a unit the
        // game has let go of nor ever says anything the unit itself would not.
        private const int MaxStreams = 4096;
        private const int MaxLabels = 1024;
        private const int LabelFrames = 1800;
        private const int LowestNumber = -128;

        private static readonly Dictionary<Rand, Stream> Streams = new Dictionary<Rand, Stream>(new ByReference<Rand>());
        private static readonly Dictionary<Type, RuleShape> Rules = new Dictionary<Type, RuleShape>();
        private static readonly Dictionary<object, Named> Labels = new Dictionary<object, Named>(new ByReference<object>());
        private static readonly Dictionary<Type, string> TypeNames = new Dictionary<Type, string>();
        private static readonly Dictionary<int, string> StatNames = new Dictionary<int, string>();
        private static readonly Dictionary<int, string> DescriptorNames = new Dictionary<int, string>();
        private static readonly string?[] Numbers = new string?[384];
        private static int _labelFrames;

        private static RuleListener? _rules;
        private static int _insideGuid;
        private static bool _drawingFactId;
        private static int _acting;

        private sealed class Stream
        {
            public string? Name;
            public int CheckedAtTick;
        }

        private sealed class RuleShape
        {
            public bool Acts;
            public string Name = string.Empty;
            public string[] Names = Array.Empty<string>();
            public FieldInfo[] Fields = Array.Empty<FieldInfo>();

            /// <summary>The field that holds the ability the rule is about, if it has one.</summary>
            public FieldInfo? Ability;
        }

        private sealed class Named
        {
            public readonly string? Id;
            public readonly object? Blueprint;
            public readonly string Text;

            public Named(string? id, object? blueprint, string text)
            {
                Id = id;
                Blueprint = blueprint;
                Text = text;
            }
        }

        // A stream or an entity is told apart by identity, whatever it defines as equality.
        private sealed class ByReference<T> : IEqualityComparer<T>
            where T : class
        {
            public bool Equals(T x, T y)
            {
                return ReferenceEquals(x, y);
            }

            public int GetHashCode(T obj)
            {
                return RuntimeHelpers.GetHashCode(obj);
            }
        }

        public static int Installed { get; private set; }

        public static void Install()
        {
            if (Installed > 0)
            {
                return;
            }

            if (!TickScope.Install())
            {
                Log.Warn("[" + Feature + "] the game's update could not be followed; the event recorder stays off.");
                return;
            }

            int count = InstallPatches();
            if (SubscribeToRules())
            {
                count++;
            }

            Installed = count;
        }

        private static int InstallPatches()
        {
            int count = Postfix(Target(typeof(Rand), nameof(Rand.Get)), nameof(AfterDraw));

            // Count the ID once while suppressing its individual random draws.
            // Leave the draw scope even if game code throws.
            MethodBase? createGuid = Target(typeof(Uuid), nameof(Uuid.CreateGuid));
            count += PrefixAndFinalizer(createGuid, nameof(BeforeGuid), nameof(FinallyGuid));
            count += Postfix(createGuid, nameof(AfterGuid));

            MethodBase? attach = Target(typeof(EntityFact), nameof(EntityFact.Attach), typeof(EntityFactsManager));
            count += PrefixAndFinalizer(attach, nameof(BeforeAttach), nameof(AfterAttach));
            count += Prefix(Target(typeof(EntityFact), nameof(EntityFact.Detach)), nameof(BeforeDetach));

            Type modifier = typeof(ModifiableValue.Modifier);
            count += Postfix(Target(typeof(ModifiableValue), "AddModifier", modifier), nameof(AfterAddModifier));
            count += Prefix(Target(typeof(ModifiableValue), "PrepareForRemoval", modifier), nameof(BeforeRemoveModifier));

            count += Postfix(
                Target(typeof(SceneEntitiesState), nameof(SceneEntitiesState.AddEntityData), typeof(Entity)),
                nameof(AfterAddEntity));
            count += Postfix(
                Target(typeof(SceneEntitiesState), nameof(SceneEntitiesState.RemoveEntityData), typeof(Entity)),
                nameof(AfterRemoveEntity));
            count += Prefix(Target(typeof(GameCommand), nameof(GameCommand.Execute)), nameof(BeforeCommand));
            return count;
        }

        private static bool SubscribeToRules()
        {
            try
            {
                _rules = new RuleListener();
                EventBus.Subscribe(_rules);
                return true;
            }
            catch (Exception e)
            {
                _rules = null;
                Log.Error("[" + Feature + "] could not listen to the game's rules", e);
                return false;
            }
        }

        public static void Uninstall()
        {
            try
            {
                if (_rules != null)
                {
                    EventBus.Unsubscribe(_rules);
                }
            }
            catch (Exception e)
            {
                Log.Debug("Could not stop listening to rules: " + e.Message);
            }

            _rules = null;
            Installed = 0;
            Forget();
        }

        /// <summary>Drops what was learnt about random streams and units; they are recognised again when they next turn up.</summary>
        public static void Forget()
        {
            Streams.Clear();
            Labels.Clear();
            _labelFrames = 0;
        }

        public static void BeginTick()
        {
            _insideGuid = 0;
            _drawingFactId = false;
            _acting = 0;
            if (++_labelFrames >= LabelFrames)
            {
                _labelFrames = 0;
                Labels.Clear();
            }
        }

        /// <summary>A name both machines give to the same entity: its type, blueprint and the start of its id.</summary>
        public static string Label(object? entity)
        {
            if (entity is MechanicEntity mechanic)
            {
                string? id = mechanic.UniqueId;
                object? blueprint = mechanic.Blueprint;
                if (Recorder.On && Labels.TryGetValue(mechanic, out Named? known) && ReferenceEquals(known.Id, id) && ReferenceEquals(known.Blueprint, blueprint))
                {
                    return known.Text;
                }

                string text = TypeName(mechanic.GetType()) + "[" + (mechanic.Blueprint?.name ?? "?") + "]#" + Short(id);

                // Only while recording on the main thread: that is when the table is emptied regularly.
                if (Recorder.On)
                {
                    if (Labels.Count >= MaxLabels)
                    {
                        Labels.Clear();
                    }

                    Labels[mechanic] = new Named(id, blueprint, text);
                }

                return text;
            }

            return entity is Entity other ? TypeName(other.GetType()) + "#" + Short(other.UniqueId) : "-";
        }

        private static string TypeName(Type type)
        {
            if (!TypeNames.TryGetValue(type, out string? name))
            {
                TypeNames[type] = name = type.Name;
            }

            return name;
        }

        private static string Name(StatType stat)
        {
            if (!StatNames.TryGetValue((int)stat, out string? name))
            {
                StatNames[(int)stat] = name = stat.ToString();
            }

            return name;
        }

        private static string Name(ModifierDescriptor descriptor)
        {
            if (!DescriptorNames.TryGetValue((int)descriptor, out string? name))
            {
                DescriptorNames[(int)descriptor] = name = descriptor.ToString();
            }

            return name;
        }

        private static string Number(int value)
        {
            int index = value - LowestNumber;
            if ((uint)index >= (uint)Numbers.Length)
            {
                return value.ToString(CultureInfo.InvariantCulture);
            }

            return Numbers[index] ??= value.ToString(CultureInfo.InvariantCulture);
        }

        private static int Prefix(MethodBase? target, string hook) =>
            SafePatcher.Prefix(Feature, target, Mine(hook)) ? 1 : 0;

        private static int Postfix(MethodBase? target, string hook) =>
            SafePatcher.Postfix(Feature, target, Mine(hook)) ? 1 : 0;

        private static int PrefixAndFinalizer(MethodBase? target, string before, string finallyHook) =>
            SafePatcher.PrefixAndFinalizer(Feature, target, Mine(before), Mine(finallyHook)) ? 1 : 0;

        // An omitted params array selects the parameterless overload.
        private static MethodBase? Target(Type type, string name, params Type[] parameters)
        {
            try
            {
                return AccessTools.Method(type, name, parameters);
            }
            catch (Exception e)
            {
                Log.Debug("[" + Feature + "] " + type.Name + "." + name + " could not be resolved: " + e.Message);
                return null;
            }
        }

        private static MethodInfo Mine(string name)
        {
            return AccessTools.Method(typeof(RecorderHooks), name);
        }

        private static string Short(string? id)
        {
            return id == null ? "?" : id.Length > 8 ? id.Substring(0, 8) : id;
        }

        // An entity of the shared game, as opposed to a copy the interface keeps for itself, a part of
        // one, or something made while one is being put together.
        private static bool Shared(object? owner)
        {
            return owner is Entity entity && !PreviewLeakFix.IsCopy(entity) && !PreviewLeakFix.CopyInTheMaking
                && ContextData<UnitHelper.PreviewUnit>.Current == null;
        }

        // ---- random streams and ids

        private static void AfterDraw(Rand __instance, uint __result)
        {
            if (!Recorder.On || _insideGuid > 0 || Recorder.Quiet > 0 || Recorder.Isolated)
            {
                return;
            }

            long probe = Perf.Draws.Begin();
            try
            {
                if (!Streams.TryGetValue(__instance, out Stream? stream))
                {
                    if (Streams.Count >= MaxStreams)
                    {
                        Streams.Clear();
                    }

                    Streams[__instance] = stream = new Stream { Name = NameOf(__instance), CheckedAtTick = Recorder.LastTick };
                }
                else if (stream.Name == null && Recorder.LastTick - stream.CheckedAtTick > RecheckTicks)
                {
                    stream.Name = NameOf(__instance);
                    stream.CheckedAtTick = Recorder.LastTick;
                }

                if (stream.Name != null)
                {
                    Recorder.Add(
                        TraceKind.Rng, stream.Name + " " + __result.ToString("x8", CultureInfo.InvariantCulture), Recorder.Stack.Sample, stream.Name, TraceFlags.None);
                }
            }
            catch (Exception e)
            {
                Recorder.Fail(e);
            }

            Perf.Draws.End(probe);
        }

        // The name of a stream that is part of the shared state, or null for one that is not.
        private static string? NameOf(Rand rand)
        {
            foreach (StatefulRandom stream in PFStatefulRandom.Serializable)
            {
                if (stream != null && ReferenceEquals(stream.Rand, rand))
                {
                    return VisualStreamsMaskFix.IsMasked(stream) ? null : stream.Name;
                }
            }

            if (Game.HasInstance && Game.Instance.State != null)
            {
                foreach (AbstractUnitEntity unit in Game.Instance.State.AllUnits)
                {
                    if (unit?.Random != null && ReferenceEquals(unit.Random.Rand, rand))
                    {
                        return unit.IsPreview ? null : "own stream of " + Label(unit);
                    }
                }

                if (Game.Instance.State.Cutscenes != null)
                {
                    foreach (var cutscene in Game.Instance.State.Cutscenes)
                    {
                        if (cutscene?.Random != null && ReferenceEquals(cutscene.Random.Rand, rand))
                        {
                            return "cutscene " + Label(cutscene);
                        }
                    }
                }
            }

            return null;
        }

        private static void BeforeGuid(out bool __state)
        {
            __state = Recorder.On;
            if (__state)
            {
                _insideGuid++;
            }
        }

        private static Exception? FinallyGuid(bool __state, Exception? __exception)
        {
            if (__state && _insideGuid > 0)
            {
                _insideGuid--;
            }

            return __exception;
        }

        private static void AfterGuid(Uuid __instance, Guid __result)
        {
            if (!Recorder.On)
            {
                return;
            }

            bool forFact = _drawingFactId;
            _drawingFactId = false;

            if (Recorder.Quiet > 0 || Recorder.Isolated)
            {
                return;
            }

            long probe = Perf.Ids.Begin();
            try
            {
                // An id drawn for a fact's own UniqueId is explained by the fact written down when Attach
                // finishes; any subsequent id drawn inside OnAttach/Activate keeps its full stack.
                Recorder.Add(
                    TraceKind.Uuid, (__instance.Random?.Name ?? "?") + " " + __result.ToString("N").Substring(0, 12),
                    forFact ? Recorder.Stack.None : Recorder.Stack.Always, null, TraceFlags.None);
            }
            catch (Exception e)
            {
                Recorder.Fail(e);
            }

            Perf.Ids.End(probe);
        }

        // ---- facts

        private static void BeforeAttach(EntityFact __instance, out bool __state)
        {
            __state = false;
            if (!Recorder.On || __instance.Manager != null)
            {
                return;
            }

            __state = true;
            if (string.IsNullOrEmpty(__instance.UniqueId))
            {
                _drawingFactId = true;
            }
        }

        private static Exception? AfterAttach(EntityFact __instance, bool __state, Exception? __exception)
        {
            _drawingFactId = false;
            if (__state && Recorder.On)
            {
                RecordFact(TraceKind.FactAdd, __instance);
            }

            return __exception;
        }

        private static void BeforeDetach(EntityFact __instance)
        {
            if (Recorder.On && __instance.Manager != null)
            {
                RecordFact(TraceKind.FactRemove, __instance);
            }
        }

        private static void RecordFact(TraceKind kind, EntityFact fact)
        {
            long probe = Perf.Facts.Begin();
            try
            {
                object? owner = fact.Owner;
                bool shared = Shared(owner);
                if (!shared && (!TickScope.Inside || Recorder.Isolated || Recorder.Loading))
                {
                    // The interface doing its own work on its own copies: nobody else's business.
                    return;
                }

                // A copy that gains or loses a fact inside the simulation is reacting to the real game.
                string name = fact.Blueprint?.name ?? "?";
                object? caster = CasterOf(fact);
                Recorder.Add(
                    kind,
                    TypeName(fact.GetType()) + " " + name + " on " + Label(owner)
                        + (caster != null && !ReferenceEquals(caster, owner) ? " by " + Label(caster) : string.Empty)
                        + " #" + Short(fact.UniqueId),
                    shared ? Recorder.Stack.Sample : Recorder.Stack.Always,
                    name,
                    shared ? TraceFlags.None : TraceFlags.Copy);
            }
            catch (Exception e)
            {
                Recorder.Fail(e);
            }
            finally
            {
                Perf.Facts.End(probe);
            }
        }

        // Who applied a fact, if it says. An item enchantment has a context only while it is active, and
        // asking it at any other time throws; it is attached and detached while it is not (seen live: every
        // such event was lost, and enough of them switched the recorder off).
        private static object? CasterOf(EntityFact fact)
        {
            if (fact is ItemEnchantment && !fact.IsActive)
            {
                return null;
            }

            try
            {
                return fact.MaybeContext?.MaybeCaster;
            }
            catch (Exception)
            {
                return null;
            }
        }

        // ---- stat modifiers

        private static void AfterAddModifier(ModifiableValue __instance, ModifiableValue.Modifier __0)
        {
            if (Recorder.On)
            {
                RecordModifier(TraceKind.ModAdd, __instance, __0);
            }
        }

        private static void BeforeRemoveModifier(ModifiableValue __instance, ModifiableValue.Modifier __0)
        {
            if (Recorder.On)
            {
                RecordModifier(TraceKind.ModRemove, __instance, __0);
            }
        }

        private static void RecordModifier(TraceKind kind, ModifiableValue stat, ModifiableValue.Modifier? modifier)
        {
            long probe = Perf.Modifiers.Begin();
            try
            {
                // A load rebuilds every modifier of every unit: thousands of lines and no news.
                if (modifier == null || Recorder.Loading)
                {
                    return;
                }

                object? owner = stat.Owner;
                if (!Shared(owner))
                {
                    return;
                }

                string source = modifier.SourceFact?.Blueprint?.name
                    ?? (modifier.SourceItem != null ? "item " + modifier.SourceItem.Blueprint?.name : modifier.SourceComponent ?? Name(modifier.SourceStat));
                Recorder.Add(
                    kind,
                    Label(owner) + " " + Name(stat.Type) + " " + Number(modifier.ModValue)
                        + (modifier.ModPercentValue != 0 ? "/" + Number(modifier.ModPercentValue) + "%" : string.Empty)
                        + " " + Name(modifier.ModDescriptor) + " <- " + source,
                    Recorder.Stack.Sample,
                    source,
                    TraceFlags.None);
            }
            catch (Exception e)
            {
                Recorder.Fail(e);
            }
            finally
            {
                Perf.Modifiers.End(probe);
            }
        }

        // ---- entities and commands

        private static void AfterAddEntity(SceneEntitiesState __instance, Entity __0)
        {
            if (Recorder.On)
            {
                RecordEntity(TraceKind.EntityAdd, __instance, __0);
            }
        }

        private static void AfterRemoveEntity(SceneEntitiesState __instance, Entity __0)
        {
            if (Recorder.On)
            {
                RecordEntity(TraceKind.EntityRemove, __instance, __0);
            }
        }

        private static void RecordEntity(TraceKind kind, SceneEntitiesState state, Entity? entity)
        {
            long probe = Perf.Rest.Begin();
            try
            {
                if (Shared(entity))
                {
                    Recorder.Add(kind, Label(entity) + " in " + state.SceneName, stack: true);
                }
            }
            catch (Exception e)
            {
                Recorder.Fail(e);
            }

            Perf.Rest.End(probe);
        }

        private static void BeforeCommand(GameCommand __instance)
        {
            if (!Recorder.On)
            {
                return;
            }

            long probe = Perf.Rest.Begin();
            try
            {
                // Only commands that travel to the other players are part of the shared run. The rest
                // (a callback after this machine's save, for one) happen on one machine by design.
                // A command that went over the network is carried out with the player who sent it; one that
                // stays on this machine has no player. Some commands decide for themselves, on the machine
                // that makes them, whether they travel (colony screens, stopping the ship), so their type
                // says nothing.
                Kingmaker.GameCommands.Contexts.GameCommandPlayer? context = ContextData<Kingmaker.GameCommands.Contexts.GameCommandPlayer>.Current;
                bool everyone = context != null ? !context.Player.IsEmpty : __instance.IsSynchronized;
                string name = TypeName(__instance.GetType());
                if (__instance is SignalGameCommand signal)
                {
                    name += " key=" + signal.Key.ToString(CultureInfo.InvariantCulture);
                }

                Recorder.Add(
                    everyone ? TraceKind.Command : TraceKind.Note,
                    everyone ? name : "command of this machine only: " + name,
                    stack: false);
            }
            catch (Exception e)
            {
                Recorder.Fail(e);
            }

            Perf.Rest.End(probe);
        }

        // ---- rules

        // The interface asks rules for previews and tooltips all the time. A rule is recorded when it
        // rolls or performs something, and a calculation is recorded only when it feeds such a rule.
        private sealed class RuleListener : IRulebookEventAboutToTriggerHook, IRulebookEventDidTriggerHook
        {
            public void OnBeforeEventAboutToTrigger(IRulebookEvent rule)
            {
                if (!Recorder.On || rule == null)
                {
                    return;
                }

                long probe = Perf.Rules.Begin();
                try
                {
                    if (ShapeOf(rule.GetType()).Acts)
                    {
                        _acting++;
                    }
                }
                catch (Exception e)
                {
                    // Nothing of the recorder's may reach the game's rules.
                    Recorder.Fail(e);
                }

                Perf.Rules.End(probe);
            }

            public void OnAfterEventDidTrigger(IRulebookEvent rule)
            {
                if (!Recorder.On || rule == null)
                {
                    return;
                }

                long probe = Perf.Rules.Begin();
                try
                {
                    Type type = rule.GetType();
                    RuleShape shape = ShapeOf(type);
                    bool wanted = shape.Acts || _acting > 0;
                    if (shape.Acts && _acting > 0)
                    {
                        _acting--;
                    }

                    if (!wanted || Recorder.Isolated || !Shared(rule.Initiator))
                    {
                        return;
                    }

                    object? target = rule.GetRuleTarget();
                    var text = new StringBuilder(shape.Name);
                    text.Append(' ').Append(Label(rule.Initiator));
                    if (target != null && !ReferenceEquals(target, rule.Initiator))
                    {
                        text.Append(" -> ").Append(Label(target));
                    }

                    // Which ability: "RulePerformAbility" alone does not say what was used. Both are plain fields.
                    if (shape.Ability != null && shape.Ability.GetValue(rule) is AbilityData ability && ability.Blueprint != null)
                    {
                        text.Append(" [").Append(ability.Blueprint.name).Append(']');
                    }

                    text.Append(" {");
                    for (int i = 0; i < shape.Fields.Length; i++)
                    {
                        if (i > 0)
                        {
                            text.Append(',');
                        }

                        text.Append(shape.Names[i]).Append('=')
                            .Append(Convert.ToString(shape.Fields[i].GetValue(rule), CultureInfo.InvariantCulture));
                    }

                    text.Append('}');
                    Recorder.Add(shape.Acts ? TraceKind.Roll : TraceKind.Calc, text.ToString(), stack: false);
                }
                catch (Exception e)
                {
                    Recorder.Fail(e);
                }
                finally
                {
                    Perf.Rules.End(probe);
                }
            }
        }

        // What a rule type is and which plain numbers it holds: the fields behind its simple
        // properties, and its public fields. Reading a field runs none of the game's code.
        private static RuleShape ShapeOf(Type type)
        {
            if (Rules.TryGetValue(type, out RuleShape? shape))
            {
                return shape;
            }

            string name = type.Name;
            shape = new RuleShape
            {
                Name = name,
                Acts = name.StartsWith("RuleRoll", StringComparison.Ordinal) || name.StartsWith("RulePerform", StringComparison.Ordinal)
                    || name.StartsWith("RuleDeal", StringComparison.Ordinal) || name.StartsWith("RuleHeal", StringComparison.Ordinal),
            };

            var found = new SortedDictionary<string, FieldInfo>(StringComparer.Ordinal);
            for (Type? level = type; level != null && level != typeof(object) && level.Name != "RulebookEvent"; level = level.BaseType)
            {
                const BindingFlags declared = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                foreach (FieldInfo field in level.GetFields(declared))
                {
                    if (shape.Ability == null && field.FieldType == typeof(AbilityData))
                    {
                        shape.Ability = field;
                    }

                    if (!IsPlain(field.FieldType))
                    {
                        continue;
                    }

                    string? shown = null;
                    if (field.Name.StartsWith("<", StringComparison.Ordinal) && field.Name.EndsWith(">k__BackingField", StringComparison.Ordinal))
                    {
                        shown = field.Name.Substring(1, field.Name.Length - 17);
                    }
                    else if (field.IsPublic)
                    {
                        shown = field.Name;
                    }

                    if (shown != null && !found.ContainsKey(shown))
                    {
                        found[shown] = field;
                    }
                }
            }

            var names = new List<string>();
            var fields = new List<FieldInfo>();
            foreach (KeyValuePair<string, FieldInfo> entry in found)
            {
                if (names.Count >= MaxRuleValues)
                {
                    break;
                }

                names.Add(entry.Key);
                fields.Add(entry.Value);
            }

            shape.Names = names.ToArray();
            shape.Fields = fields.ToArray();
            Rules[type] = shape;
            return shape;
        }

        private static bool IsPlain(Type type)
        {
            return type == typeof(int) || type == typeof(bool) || type == typeof(float) || type.IsEnum;
        }
    }
}
