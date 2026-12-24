using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Threading;
using Kingmaker;
using Kingmaker.Controllers;
using Kingmaker.ElementsSystem.ContextData;
using Kingmaker.EntitySystem.Persistence;
using Kingmaker.Utility.StatefulRandom;
using SyncGuard.Core;
using SyncGuard.Logic;

namespace SyncGuard.Diagnostics
{
    /// <summary>
    /// The flight recorder. While this machine is in a co-op room it keeps the most recent
    /// events that change what the players share: values drawn from synchronized random
    /// streams, ids, buffs and talents attached and removed, stat modifiers, entities entering
    /// and leaving the game state, executed commands, and the rules that roll or perform
    /// something, each with the network tick and, where it helps, the code that did it.
    ///
    /// Every event is marked with where it happened. In a simulation step, and while a save or
    /// an area loads, all machines must do the same, so the first place where two recordings
    /// differ is where the desync began. Anywhere else (the rest of the frame, a frame step of
    /// the game's update, a mod's window) the simulation never touches shared state, so a change
    /// made there on one machine only is a cause by itself.
    ///
    /// When the game detects a desync each machine saves its recording next to its report;
    /// the client's is sent to the host, and the host compares the two (CauseFinder).
    /// </summary>
    internal static class Recorder
    {
        private const int Capacity = 60000;
        private const int MaxSites = 20000;
        private const int TicksBetweenSnapshots = 120;
        /// <summary>
        /// This many events that could not be recorded within one minute is a recorder that has gone
        /// wrong; a few over an hour is a few events lost. (Up to 0.6.5 the count ran for as long as the
        /// game did, and a partner's journal stopped 36 minutes into a session over 25 item enchantments.)
        /// </summary>
        private const int MaxFailuresAMinute = 25;

        /// <summary>The game runs at most nine ticks in one frame; a larger jump is another save.</summary>
        private const int MaxTickStep = 16;

        // How many frames of the call stack are kept. This runtime finds frame N by walking N frames
        // from the top, so the cost grows with the square of the depth. An event of the simulation
        // needs to show which game code did it; an event from outside it needs to reach the mod or
        // the window that started it.
        private const int FramesInside = 14;
        private const int FramesOutside = 26;
        private const int DeepestFrame = 96;

        // Which events get their stack, and how much time that may take, is StackBudget's business.
        private const int FramesNear = 5;
        private static readonly StackBudget Stacks = new StackBudget(Stopwatch.Frequency);
        private static readonly List<string> Errors = new List<string>();

        private static readonly TraceRing Ring = new TraceRing(Capacity);
        private static readonly Dictionary<long, int> SiteIds = new Dictionary<long, int>();
        private static readonly List<string> SiteTexts = new List<string> { string.Empty };
        private static readonly MethodBase?[] Frames = new MethodBase?[FramesOutside];
        private static readonly Assembly Own = typeof(Recorder).Assembly;

        private static int _mainThread = -1;
        private static double _costAtStart;
        private static long _recorded;
        private static long _stacks;
        private static long _withoutStack;
        private static long _since = Stopwatch.GetTimestamp();
        private static int _lastTick = int.MinValue;
        private static int _lastSnapshotTick = int.MinValue;
        private static bool _frameBeganLoading;
        private static bool _partialStart;
        private static int _failures;
        private static int _failuresThisMinute;
        private static long _minuteStarted;
        private static int _stoppedAtTick = -1;
        private static bool _failed;

        /// <summary>The switch. Hooks ask <see cref="On"/>, which also keeps other threads out.</summary>
        public static bool Enabled;

        /// <summary>
        /// Above zero while a fix lets presentation code draw from a stream that it then puts back:
        /// those draws leave no trace in the shared state and must leave none here.
        /// </summary>
        public static int Quiet;

        /// <summary>Recording, and on the thread the game runs on: nothing here is safe to call from another.</summary>
        public static bool On => Enabled && Thread.CurrentThread.ManagedThreadId == _mainThread;

        /// <summary>The tick of the latest event or frame; zero before the first.</summary>
        public static int LastTick => Math.Max(0, _lastTick);

        public static bool Isolated => ContextData<DisableStatefulRandomContext>.Current != null;

        public static bool Loading
        {
            get
            {
                try
                {
                    return LoadingProcess.Instance.IsLoadingInProcess;
                }
                catch (Exception)
                {
                    return false;
                }
            }
        }

        /// <summary>Call from the thread the game runs on (the session watcher does, twice a second).</summary>
        public static void SetEnabled(bool wanted)
        {
            if (!wanted)
            {
                // Out of the room: whatever went wrong belongs to the session that is over.
                _failed = false;
            }

            bool on = wanted && !_failed;
            if (on == Enabled)
            {
                return;
            }

            if (on)
            {
                _mainThread = Thread.CurrentThread.ManagedThreadId;

                // Switched on in the middle of whatever is going on: the first tick is cut.
                Clear(partialStart: true);
                _since = Stopwatch.GetTimestamp();
                _costAtStart = Perf.JournalSeconds();
                _recorded = 0;
                _stacks = 0;
                _withoutStack = 0;
                _failures = 0;
                _failuresThisMinute = 0;
                _stoppedAtTick = -1;
                Errors.Clear();
            }
            else
            {
                // Nothing of the game's is held on to while nothing is recorded.
                RecorderHooks.Forget();
            }

            Enabled = on;
        }

        /// <summary>A save is about to load for everyone: what was recorded before cannot be lined up with what follows.</summary>
        public static void Reset()
        {
            Clear(partialStart: false);

            // And a recorder that had stopped itself gets to try again with the new load.
            _failed = false;
            _failuresThisMinute = 0;
            _stoppedAtTick = -1;
        }

        /// <summary>Called when the game's update begins, once per frame.</summary>
        public static void BeginTick()
        {
            long probe = Perf.FrameStart.Begin();

            // Whatever an exception left behind in the previous frame.
            Quiet = 0;
            RecorderHooks.BeginTick();
            Stacks.BeginFrame(Stopwatch.GetTimestamp());
            try
            {
                // The game treats a frame that began in a load as a load to its end.
                _frameBeganLoading = Loading;
                Follow(Game.HasInstance ? Game.Instance.RealTimeController.CurrentNetworkTick : 0);
            }
            catch (Exception e)
            {
                Fail(e);
            }

            Perf.FrameStart.End(probe);
        }

        /// <summary>Whether the code behind an event is written down with it.</summary>
        public enum Stack
        {
            /// <summary>No: the event says enough, or another event next to it carries the stack.</summary>
            None,

            /// <summary>If the allowance has room, and only for the first event with this key in a frame.</summary>
            Sample,

            /// <summary>
            /// Yes: an event of this sort is the thing to explain. It gets its nearest callers at least,
            /// and the whole stack if it is the first from that place in the frame.
            /// </summary>
            Always,
        }

        public static void Add(TraceKind kind, string text, bool stack)
        {
            Add(kind, text, stack ? Stack.Sample : Stack.None, null, TraceFlags.None);
        }

        /// <param name="sameAs">Events of one frame with the same key come from the same code; only the first is walked.</param>
        /// <param name="extra">Flags the caller knows and this method cannot.</param>
        public static void Add(TraceKind kind, string text, Stack stack, string? sameAs, TraceFlags extra)
        {
            if (!On)
            {
                return;
            }

            try
            {
                int tick = 0;
                bool simulation = true;
                if (Game.HasInstance)
                {
                    RealTimeController time = Game.Instance.RealTimeController;
                    tick = time.CurrentNetworkTick;
                    simulation = time.IsSimulationTick;
                }

                Follow(tick);

                bool inTick = TickScope.Inside;
                bool isolated = Isolated;
                bool loading = (inTick && _frameBeganLoading) || Loading;
                TraceFlags flags = extra;
                if (inTick)
                {
                    flags |= TraceFlags.InTick;
                }

                if (isolated)
                {
                    flags |= TraceFlags.Isolated;
                }

                if (loading)
                {
                    flags |= TraceFlags.Loading;
                }
                else if (inTick && !simulation)
                {
                    flags |= TraceFlags.Frame;
                }

                int site = 0;
                if (stack != Stack.None && !loading && Main.Settings.TraceStacks)
                {
                    // What happens outside the simulation proper is rare and is what a report ends up pointing at.
                    bool outside = !inTick || (flags & (TraceFlags.Isolated | TraceFlags.Frame | TraceFlags.Copy)) != 0;
                    site = stack == Stack.Always ? WalkUrgent() : WalkSampled(sameAs, outside);
                    if (site != 0)
                    {
                        _stacks++;
                    }
                    else
                    {
                        _withoutStack++;
                    }
                }

                Ring.Add(new TraceEvent { Tick = tick, Kind = kind, Flags = flags, Text = text, Site = site });
                _recorded++;
            }
            catch (Exception e)
            {
                Fail(e);
            }
        }

        // An event like many others.
        private static int WalkSampled(string? sameAs, bool outside)
        {
            if (!Stacks.Ordinary(sameAs))
            {
                return 0;
            }

            long started = Stopwatch.GetTimestamp();
            int site = Site(outside ? FramesOutside : FramesInside);
            long spent = Stopwatch.GetTimestamp() - started;
            Stacks.ChargeOrdinary(spent);
            Perf.StackWalk(spent);
            return site;
        }

        // An event that is the thing to explain: its nearest callers, and the whole stack if it is the
        // first from that place in the frame.
        private static int WalkUrgent()
        {
            if (!Stacks.Urgent)
            {
                return 0;
            }

            long started = Stopwatch.GetTimestamp();
            int site = Site(FramesNear);
            if (Stacks.Whole(site))
            {
                int whole = Site(FramesOutside);
                if (whole != 0)
                {
                    site = whole;
                }
            }

            long spent = Stopwatch.GetTimestamp() - started;
            Stacks.ChargeUrgent(spent);
            Perf.StackWalk(spent);
            return site;
        }

        /// <summary>
        /// The recorder must never take the game down with it. An event it cannot describe is skipped;
        /// if that happens many times within a minute the recorder stops until the next load or session,
        /// and the journal says at which tick it stopped.
        /// </summary>
        public static void Fail(Exception e)
        {
            if (_failed)
            {
                return;
            }

            _failures++;
            long now = Stopwatch.GetTimestamp();
            if (now - _minuteStarted > Stopwatch.Frequency * 60)
            {
                _minuteStarted = now;
                _failuresThisMinute = 0;
            }

            _failuresThisMinute++;
            if (Errors.Count < 6)
            {
                // With the journal, so that the machine that reads it sees what the other one could not record.
                string where = e.StackTrace ?? string.Empty;
                int cut = where.IndexOf('\n', Math.Min(where.Length, 1));
                cut = cut < 0 ? where.Length : where.IndexOf('\n', cut + 1) < 0 ? where.Length : where.IndexOf('\n', cut + 1);
                Errors.Add(e.GetType().Name + ": " + e.Message + " @ " + where.Substring(0, Math.Min(cut, 400)).Replace('\n', ' ').Replace('\r', ' ').Trim());
            }

            if (_failuresThisMinute >= MaxFailuresAMinute)
            {
                _failed = true;
                _stoppedAtTick = LastTick;
                Enabled = false;
                RecorderHooks.Forget();
                Log.Error("[Trace] the event recorder failed " + _failuresThisMinute + " times within a minute and stops at tick " + _stoppedAtTick
                    + " until the next load or session; the last error", e);
            }
            else if (_failures <= 3)
            {
                Log.Error("[Trace] an event could not be recorded", e);
            }
        }

        /// <summary>
        /// A copy of the recording for the desync the game reported for <paramref name="incidentTick"/>, or
        /// null if recording is off or a copy was taken moments ago (the earlier one is closer to the cause,
        /// unless <paramref name="force"/> is set for a serious desync).
        /// </summary>
        public static TraceJournal? SnapshotForIncident(int incidentTick, string machine, bool force = false)
        {
            // A recorder that stopped itself still holds what it recorded until then.
            if ((!Enabled && !_failed) || Ring.Count == 0)
            {
                return null;
            }

            // Counted in the ticks the game reports, so that every machine skips the same incidents.
            if (!force && _lastSnapshotTick != int.MinValue && incidentTick >= _lastSnapshotTick
                && incidentTick - _lastSnapshotTick < TicksBetweenSnapshots)
            {
                return null;
            }

            _lastSnapshotTick = incidentTick;
            return Snapshot(machine);
        }

        /// <summary>A copy of whatever has been recorded, or null if that is nothing.</summary>
        public static TraceJournal? Snapshot(string machine)
        {
            if (Ring.Count == 0)
            {
                return null;
            }

            var journal = new TraceJournal
            {
                Machine = machine,
                Version = Main.Version,
                Events = Ring.ToList(),
                Note = CostNote(),

                // Where the journal really ends. A recorder that stopped itself saw nothing after the tick
                // it stopped in, and that tick not to its end (the reader leaves the last tick out anyway).
                Until = _failed && _stoppedAtTick >= 0 ? _stoppedAtTick : GameApi.CurrentTick,
            };

            // A full ring has pushed out the beginning of its oldest tick.
            journal.From = journal.FirstTick + (_partialStart || Ring.Count >= Ring.Capacity ? 1 : 0);
            journal.Errors.AddRange(Errors);
            foreach (TraceEvent item in journal.Events)
            {
                if (item.Site > 0 && item.Site < SiteTexts.Count && !journal.Sites.ContainsKey(item.Site))
                {
                    journal.Sites[item.Site] = SiteTexts[item.Site];
                }
            }

            return journal;
        }

        private static void Clear(bool partialStart)
        {
            Ring.Clear();
            Quiet = 0;
            _frameBeganLoading = false;
            _partialStart = partialStart;
            _lastTick = int.MinValue;
            _lastSnapshotTick = int.MinValue;

            // Streams belong to units, and the units of another save are other units.
            RecorderHooks.Forget();
        }

        // Ticks only ever move forward, a few per frame. Anything else is another save or another game.
        private static void Follow(int tick)
        {
            if (_lastTick != int.MinValue && (tick < _lastTick || tick > _lastTick + MaxTickStep))
            {
                Clear(partialStart: false);
            }

            _lastTick = tick;
        }

        // Call stacks are timed one by one and the hooks on every 61st call (Perf), so the figure is
        // close, not exact.
        private static string CostNote()
        {
            double seconds = (Stopwatch.GetTimestamp() - _since) / (double)Stopwatch.Frequency;
            double cost = Math.Max(0, Perf.JournalSeconds() - _costAtStart);
            return "recording took about " + (cost * 1000).ToString("0", CultureInfo.InvariantCulture) + " ms of the last "
                + seconds.ToString("0", CultureInfo.InvariantCulture) + " s ("
                + (seconds > 0 ? cost / seconds * 100 : 0).ToString("0.000", CultureInfo.InvariantCulture) + "%); "
                + _recorded.ToString(CultureInfo.InvariantCulture) + " events, "
                + _stacks.ToString(CultureInfo.InvariantCulture) + " with a call stack, "
                + _withoutStack.ToString(CultureInfo.InvariantCulture) + " without one (the same kind of event earlier in the frame had it, or too many came at once)"
                + (_failures > 0 ? ", " + _failures.ToString(CultureInfo.InvariantCulture) + " events lost to errors" : string.Empty)
                + (_failed ? "; RECORDING STOPPED at tick " + _stoppedAtTick.ToString(CultureInfo.InvariantCulture) + " after too many errors in a minute, nothing later is in this journal" : string.Empty);
        }

        // The id of the code that is running now: the nearest frames of the call stack that are not this
        // mod's. Stacks repeat, so each distinct one is turned into text once.
        private static int Site(int maxFrames)
        {
            StackFrame[]? traceFrames = new StackTrace(1, false).GetFrames();
            if (traceFrames == null || traceFrames.Length == 0)
            {
                return 0;
            }

            long key = 17;
            int taken = 0;
            int limit = Math.Min(traceFrames.Length, DeepestFrame);
            for (int depth = 0; depth < limit && taken < maxFrames; depth++)
            {
                MethodBase? method = traceFrames[depth]?.GetMethod();
                if (method == null)
                {
                    continue;
                }

                Type? type = method.DeclaringType;
                if (type != null && ReferenceEquals(type.Assembly, Own))
                {
                    continue;
                }

                Frames[taken++] = method;
                key = unchecked(key * 1000003 + Identity(method));
            }

            if (taken == 0)
            {
                return 0;
            }

            if (SiteIds.TryGetValue(key, out int id))
            {
                return id;
            }

            if (SiteTexts.Count >= MaxSites)
            {
                return 0;
            }

            var text = new StringBuilder();
            for (int i = 0; i < taken; i++)
            {
                MethodBase method = Frames[i]!;
                if (i > 0)
                {
                    text.Append(" <- ");
                }

                Type? type = method.DeclaringType;
                if (type != null)
                {
                    text.Append(type.FullName).Append('.');
                }

                text.Append(method.Name);
            }

            id = SiteTexts.Count;
            SiteTexts.Add(text.ToString());
            SiteIds[key] = id;
            return id;
        }

        // One number per method that stays the same for as long as the game runs.
        private static long Identity(MethodBase method)
        {
            try
            {
                return method.MethodHandle.Value.ToInt64();
            }
            catch (Exception)
            {
                return method.GetHashCode();
            }
        }
    }
}
