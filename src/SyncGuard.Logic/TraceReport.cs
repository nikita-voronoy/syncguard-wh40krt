using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SyncGuard.Logic
{
    /// <summary>Turns a comparison of two journals into a text a person can act on.</summary>
    public static partial class TraceReport
    {
        private const double SecondsPerTick = 0.05;
        private const int MaxTickLines = 60;
        private const int MaxFrames = 12;

        // Namespaces of the game, its engine and the runtime. A frame from anywhere else is another mod's code.
        private static readonly string[] OwnPrefixes =
        {
            "Kingmaker.", "Owlcat.", "Code.", "Core.", "Warhammer.", "RogueTrader.", "Pathfinding.", "StateHasher.",
            "UnityEngine.", "Unity.", "System.", "Mono.", "UniRx.", "MemoryPack.", "Photon.", "ExitGames.", "TMPro.",
            "DG.", "Rewired.", "Newtonsoft.", "HarmonyLib.", "MonoMod.", "SyncGuard.", "(",

            // A patched game method runs as a generated copy with this name. It says that some mod
            // patched the method, not which one; the mod's own code shows up as a frame of its own.
            "DMD<",
        };

        /// <summary>The first frame of a call stack that belongs neither to the game nor to its runtime.</summary>
        public static string? ForeignFrame(string? stack)
        {
            if (string.IsNullOrEmpty(stack))
            {
                return null;
            }

            foreach (string frame in stack!.Split(new[] { " <- " }, StringSplitOptions.RemoveEmptyEntries))
            {
                bool own = false;
                for (int i = 0; i < OwnPrefixes.Length; i++)
                {
                    if (frame.StartsWith(OwnPrefixes[i], StringComparison.Ordinal))
                    {
                        own = true;
                        break;
                    }
                }

                if (!own)
                {
                    return frame;
                }
            }

            return null;
        }

        /// <summary>One or two lines for the game log.</summary>
        /// <param name="sessionEnd">The journals were kept because the session broke off, not because the game saw a desync.</param>
        public static string Headline(TraceVerdict verdict, string hostName, string clientName, int desyncTick, Translations strings, bool sessionEnd = false)
        {
            if (!verdict.Comparable)
            {
                return strings.Format(TraceText.HeadlineComparisonFailed, verdict.Problem);
            }

            if (verdict.FirstTick < 0)
            {
                return strings.Format(TraceText.HeadlineMatchingEvents,
                    verdict.ToTick, hostName, verdict.HostSuspects.Count, clientName, verdict.ClientSuspects.Count);
            }

            TickDifference first = verdict.Differences[0];
            string header = strings.Format(
                sessionEnd ? TraceText.HeadlineBeforeSessionEnd : TraceText.HeadlineBeforeDesync,
                first.Tick, Lead(desyncTick - first.Tick, strings));
            List<string> lines = Conclude(verdict, hostName, clientName, strings, evidenceLimit: 2);
            return header + string.Join(" | ", lines);
        }

        // Keep the display name paired with the journal used for stack lookups.
        private readonly struct NamedJournal
        {
            public NamedJournal(string name, TraceJournal journal)
            {
                Name = name;
                Journal = journal;
            }

            public string Name { get; }
            public TraceJournal Journal { get; }
        }

        public static string Render(
            TraceVerdict verdict, TraceJournal host, TraceJournal client, string hostName, string clientName,
            int desyncTick, Translations strings, bool sessionEnd = false)
        {
            var hostLog = new NamedJournal(hostName, host);
            var clientLog = new NamedJournal(clientName, client);
            var text = new StringBuilder();
            if (sessionEnd)
            {
                text.Append(strings.Get(TraceText.SessionEndTitle)).Append('\n');
                text.Append(strings.Format(TraceText.SessionEndTick, desyncTick));
            }
            else
            {
                text.Append(strings.Get(TraceText.DesyncTitle)).Append('\n');
                text.Append(strings.Format(TraceText.DesyncTick, desyncTick));
            }
            text.Append(strings.Format(TraceText.HostEvents, hostName, host.Events.Count, host.Note));
            text.Append(strings.Format(TraceText.ClientEvents, clientName, client.Events.Count, client.Note));
            AppendErrors(text, hostLog, strings);
            AppendErrors(text, clientLog, strings);
            if (host.Version != client.Version)
            {
                text.Append(strings.Format(TraceText.VersionMismatch, host.Version, client.Version));
            }

            if (!verdict.Comparable)
            {
                text.Append('\n').Append(strings.Format(TraceText.ComparisonFailed, verdict.Problem));
                return text.ToString();
            }

            text.Append(strings.Format(TraceText.ComparedRange, verdict.FromTick, verdict.ToTick));

            if (verdict.FirstTick < 0)
            {
                text.Append('\n').Append(strings.Get(TraceText.SimulationMatches));
            }
            else
            {
                AppendFirstDifference(text, verdict, hostLog, clientLog, desyncTick, strings, sessionEnd);
            }

            text.Append('\n').Append(strings.Get(TraceText.OutsideSimulation));
            AppendSuspects(text, verdict.HostSuspects, hostLog, strings);
            AppendSuspects(text, verdict.ClientSuspects, clientLog, strings);
            if (verdict.SuspectsOnBoth > 0)
            {
                text.Append('\n').Append(strings.Format(TraceText.MatchingChangesOmitted, verdict.SuspectsOnBoth));
            }

            if (verdict.Differences.Count > 1)
            {
                text.Append('\n').Append(strings.Format(TraceText.FollowingDifferences, verdict.DifferingTicks));
                for (int i = 1; i < verdict.Differences.Count; i++)
                {
                    TickDifference next = verdict.Differences[i];
                    text.Append(strings.Format(TraceText.SubsequentTick, next.Tick));
                    AppendOnly(text, next.OnlyHost, hostLog, strings);
                    AppendOnly(text, next.OnlyClient, clientLog, strings);
                }
            }

            return text.ToString();
        }

        private static void AppendFirstDifference(
            StringBuilder text, TraceVerdict verdict, NamedJournal host, NamedJournal client,
            int desyncTick, Translations strings, bool sessionEnd)
        {
            TickDifference first = verdict.Differences[0];
            text.Append('\n').Append(strings.Format(
                sessionEnd ? TraceText.FirstDifferenceBeforeSessionEnd : TraceText.FirstDifferenceBeforeDesync,
                first.Tick, Lead(desyncTick - first.Tick, strings)));
            if (first.Loading)
            {
                text.Append(strings.Get(TraceText.LoadingTick));
            }

            text.Append('\n');
            foreach (string line in Conclude(verdict, host.Name, client.Name, strings, host.Journal, client.Journal))
            {
                text.Append("   ").Append(line).Append('\n');
            }

            AppendOnly(text, first.OnlyHost, host, strings);
            AppendOnly(text, first.OnlyClient, client, strings);
            AppendTick(text, first.HostTick, first.OnlyHost, first.ClientTick, host.Name, first.Tick, strings);
            AppendTick(text, first.ClientTick, first.OnlyClient, first.HostTick, client.Name, first.Tick, strings);

            text.Append('\n').Append(strings.Get(TraceText.LastMatchingEvents));
            if (verdict.Before.Count == 0)
            {
                text.Append(strings.Get(TraceText.NoEarlierEvents));
            }

            foreach (TraceEvent item in verdict.Before)
            {
                text.Append("   ").Append(item.Tick).Append("  [").Append(TraceCodec.Code(item.Kind)).Append("] ").Append(item.Text).Append('\n');
            }
        }

        // A journal with holes in it must say so: what it could not record cannot be compared.
        private static void AppendErrors(StringBuilder text, NamedJournal source, Translations strings)
        {
            if (source.Journal.Errors.Count == 0)
            {
                return;
            }

            text.Append(strings.Format(TraceText.RecordingErrors, source.Name));
            foreach (string error in source.Journal.Errors)
            {
                text.Append("   ").Append(error).Append('\n');
            }
        }

        private static string Lead(int ticks, Translations strings)
        {
            ticks = Math.Max(0, ticks);
            string seconds = (ticks * SecondsPerTick).ToString("0.#", CultureInfo.InvariantCulture);
            return strings.Format(TraceText.LeadTime, ticks, seconds);
        }
    }
}
