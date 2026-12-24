using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace SyncGuard.Logic
{
    /// <summary>What kind of thing a recorded event is.</summary>
    public enum TraceKind : byte
    {
        /// <summary>A value drawn from a synchronized random stream.</summary>
        Rng = 1,

        /// <summary>An id drawn from the synchronized id generator.</summary>
        Uuid = 2,

        /// <summary>A buff, talent or other fact attached to an entity.</summary>
        FactAdd = 3,

        FactRemove = 4,

        /// <summary>A modifier put on a stat. Modifiers are neither saved nor hashed by the game.</summary>
        ModAdd = 5,

        ModRemove = 6,

        /// <summary>An entity entering the game state.</summary>
        EntityAdd = 7,

        EntityRemove = 8,

        /// <summary>A player command executed by the simulation.</summary>
        Command = 9,

        /// <summary>A rule that rolls dice or performs something: an attack, damage, a check.</summary>
        Roll = 10,

        /// <summary>A rule that only calculates, recorded when it feeds a roll. Shown, never compared.</summary>
        Calc = 11,

        Note = 12,
    }

    [Flags]
    public enum TraceFlags : byte
    {
        None = 0,

        /// <summary>Happened inside the game's own update, where all machines are meant to do the same.</summary>
        InTick = 1,

        /// <summary>Happened while the game's random-number isolation was on (interface code, previews).</summary>
        Isolated = 2,

        /// <summary>Happened while a save or an area was loading.</summary>
        Loading = 4,

        /// <summary>
        /// Happened inside the game's update, but in a frame step rather than a simulation step.
        /// Frame steps run a different number of times on every machine.
        /// </summary>
        Frame = 8,

        /// <summary>
        /// Happened to a copy of a character that the interface keeps for itself. Copies differ from
        /// machine to machine, so such an event has no counterpart, and inside the simulation it has
        /// no business happening at all.
        /// </summary>
        Copy = 16,
    }

    /// <summary>One line of the flight recorder.</summary>
    public struct TraceEvent
    {
        public int Tick;
        public TraceKind Kind;
        public TraceFlags Flags;

        /// <summary>Id of the call stack in the journal's site table; 0 when none was taken.</summary>
        public int Site;

        public string Text;

        public bool InTick => (Flags & TraceFlags.InTick) != 0;

        public bool Isolated => (Flags & TraceFlags.Isolated) != 0;

        public bool Loading => (Flags & TraceFlags.Loading) != 0;

        public bool Frame => (Flags & TraceFlags.Frame) != 0;

        public bool Copy => (Flags & TraceFlags.Copy) != 0;

        /// <summary>The event changed something the players share.</summary>
        public bool ChangesState => Kind >= TraceKind.Rng && Kind <= TraceKind.EntityRemove;

        /// <summary>
        /// The event belongs to the run that every machine must repeat exactly: the simulation
        /// steps and the loading of a save or an area.
        /// </summary>
        public bool Compared => InTick && !Isolated && !Frame && !Copy && Kind != TraceKind.Calc && Kind != TraceKind.Note;

        /// <summary>
        /// Shared state changed from outside the simulation: by interface code, by per-frame code
        /// or by a mod. The simulation never does that, so such an event is where a desync
        /// usually starts.
        /// </summary>
        public bool Suspect => ChangesState && !Loading && (!InTick || Isolated || Frame || Copy);

        /// <summary>What two machines must agree on for the event to count as the same.</summary>
        public string Key => TraceCodec.Code(Kind) + " " + Text;
    }

    /// <summary>Keeps the most recent events; the oldest fall out.</summary>
    public sealed class TraceRing
    {
        private readonly TraceEvent[] _items;
        private int _start;
        private int _count;

        public TraceRing(int capacity)
        {
            if (capacity < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(capacity));
            }

            _items = new TraceEvent[capacity];
        }

        public int Count => _count;

        public int Capacity => _items.Length;

        public void Add(in TraceEvent item)
        {
            if (_count < _items.Length)
            {
                _items[(_start + _count) % _items.Length] = item;
                _count++;
                return;
            }

            _items[_start] = item;
            _start = (_start + 1) % _items.Length;
        }

        public void Clear()
        {
            Array.Clear(_items, 0, _items.Length);
            _start = 0;
            _count = 0;
        }

        /// <summary>Oldest first.</summary>
        public List<TraceEvent> ToList()
        {
            var list = new List<TraceEvent>(_count);
            for (int i = 0; i < _count; i++)
            {
                list.Add(_items[(_start + i) % _items.Length]);
            }

            return list;
        }
    }

    /// <summary>A copy of one machine's ring at the moment of a desync, with the call stacks it refers to.</summary>
    public sealed class TraceJournal
    {
        public string Machine = string.Empty;

        public string Version = string.Empty;

        /// <summary>Free text about the recording itself, such as what it cost.</summary>
        public string Note = string.Empty;

        /// <summary>
        /// The first tick the journal holds completely, or -1 when the recorder did not say: then
        /// the tick of the first event is taken to be cut.
        /// </summary>
        public int From = -1;

        /// <summary>
        /// The tick during which the copy was taken; it is incomplete. -1 when the recorder did not
        /// say: then the tick of the last event is taken to be cut.
        /// </summary>
        public int Until = -1;

        public List<TraceEvent> Events = new List<TraceEvent>();

        public Dictionary<int, string> Sites = new Dictionary<int, string>();

        /// <summary>What went wrong inside the recorder itself: each line is an event that could not be written down.</summary>
        public List<string> Errors = new List<string>();

        /// <summary>The first tick that can be compared with another machine.</summary>
        public int CoveredFrom => From >= 0 ? From : FirstTick + 1;

        /// <summary>The last tick that can be compared with another machine.</summary>
        public int CoveredTo => (Until >= 0 ? Until : LastTick) - 1;

        public int FirstTick
        {
            get
            {
                int tick = int.MaxValue;
                for (int i = 0; i < Events.Count; i++)
                {
                    tick = Math.Min(tick, Events[i].Tick);
                }

                return Events.Count == 0 ? 0 : tick;
            }
        }

        public int LastTick
        {
            get
            {
                int tick = int.MinValue;
                for (int i = 0; i < Events.Count; i++)
                {
                    tick = Math.Max(tick, Events[i].Tick);
                }

                return Events.Count == 0 ? 0 : tick;
            }
        }

        public string? Stack(int site)
        {
            return site != 0 && Sites.TryGetValue(site, out string? text) ? text : null;
        }
    }

    /// <summary>
    /// The journal as text: readable in an editor and exact enough to be read back. One event per
    /// line, tab separated: tick, flags, kind, text, stack id. Header lines start with '#'.
    /// </summary>
    public static class TraceCodec
    {
        public const int FormatVersion = 1;

        private const string Magic = "#SyncGuardTrace ";

        private static readonly string[] Codes =
        {
            "?", "rng", "uid", "f+", "f-", "m+", "m-", "e+", "e-", "cmd", "roll", "calc", "note",
        };

        public static string Code(TraceKind kind)
        {
            int index = (int)kind;
            return index > 0 && index < Codes.Length ? Codes[index] : Codes[0];
        }

        public static string FlagText(TraceFlags flags)
        {
            return ((flags & TraceFlags.InTick) != 0 ? "T" : "O")
                + ((flags & TraceFlags.Isolated) != 0 ? "I" : string.Empty)
                + ((flags & TraceFlags.Loading) != 0 ? "L" : string.Empty)
                + ((flags & TraceFlags.Frame) != 0 ? "F" : string.Empty)
                + ((flags & TraceFlags.Copy) != 0 ? "C" : string.Empty);
        }

        public static string ToText(TraceJournal journal)
        {
            var text = new StringBuilder(journal.Events.Count * 96 + 1024);
            text.Append(Magic).Append(FormatVersion.ToString(CultureInfo.InvariantCulture)).Append('\n');
            text.Append("#machine ").Append(Clean(journal.Machine)).Append('\n');
            text.Append("#version ").Append(Clean(journal.Version)).Append('\n');
            text.Append("#note ").Append(Clean(journal.Note)).Append('\n');
            if (journal.From >= 0)
            {
                text.Append("#from ").Append(journal.From.ToString(CultureInfo.InvariantCulture)).Append('\n');
            }

            if (journal.Until >= 0)
            {
                text.Append("#until ").Append(journal.Until.ToString(CultureInfo.InvariantCulture)).Append('\n');
            }

            foreach (string error in journal.Errors)
            {
                text.Append("#error ").Append(Clean(error)).Append('\n');
            }

            text.Append("#columns tick, flags (T in the game's update, O outside it, I random numbers isolated, L loading, F frame step, C interface copy), kind, text, stack id\n");

            var used = new HashSet<int>();
            for (int i = 0; i < journal.Events.Count; i++)
            {
                used.Add(journal.Events[i].Site);
            }

            var sites = new List<int>(journal.Sites.Keys);
            sites.Sort();
            foreach (int id in sites)
            {
                if (used.Contains(id))
                {
                    text.Append("#site ").Append(id.ToString(CultureInfo.InvariantCulture)).Append('\t').Append(Clean(journal.Sites[id])).Append('\n');
                }
            }

            for (int i = 0; i < journal.Events.Count; i++)
            {
                TraceEvent item = journal.Events[i];
                text.Append(item.Tick.ToString(CultureInfo.InvariantCulture)).Append('\t')
                    .Append(FlagText(item.Flags)).Append('\t')
                    .Append(Code(item.Kind)).Append('\t')
                    .Append(Clean(item.Text)).Append('\t')
                    .Append(item.Site.ToString(CultureInfo.InvariantCulture)).Append('\n');
            }

            return text.ToString();
        }

        /// <summary>Reads a journal back; null if the text is not one, or is in a newer format.</summary>
        public static TraceJournal? Parse(string? text)
        {
            if (text == null || !text.StartsWith(Magic, StringComparison.Ordinal))
            {
                return null;
            }

            var journal = new TraceJournal();
            int position = 0;
            bool first = true;
            while (position < text.Length)
            {
                int end = text.IndexOf('\n', position);
                if (end < 0)
                {
                    end = text.Length;
                }

                string line = text.Substring(position, end - position).TrimEnd('\r');
                position = end + 1;
                if (first)
                {
                    first = false;
                    if (!int.TryParse(line.Substring(Magic.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out int version)
                        || version != FormatVersion)
                    {
                        return null;
                    }

                    continue;
                }

                if (line.Length == 0)
                {
                    continue;
                }

                if (line[0] == '#')
                {
                    ReadHeader(journal, line);
                    continue;
                }

                string[] fields = line.Split('\t');
                if (fields.Length < 5 || !int.TryParse(fields[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int tick))
                {
                    continue;
                }

                int.TryParse(fields[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out int site);
                journal.Events.Add(new TraceEvent
                {
                    Tick = tick,
                    Flags = ReadFlags(fields[1]),
                    Kind = ReadKind(fields[2]),
                    Text = fields[3],
                    Site = site,
                });
            }

            return journal;
        }

        public static byte[] Compress(string text)
        {
            byte[] raw = Encoding.UTF8.GetBytes(text);
            using (var output = new MemoryStream())
            {
                using (var gzip = new GZipStream(output, CompressionMode.Compress, leaveOpen: true))
                {
                    gzip.Write(raw, 0, raw.Length);
                }

                return output.ToArray();
            }
        }

        /// <summary>Unpacks a compressed journal; null if it is damaged or would exceed <paramref name="maxBytes"/>.</summary>
        public static string? Decompress(byte[] data, int maxBytes)
        {
            try
            {
                using (var input = new MemoryStream(data))
                using (var gzip = new GZipStream(input, CompressionMode.Decompress))
                using (var output = new MemoryStream())
                {
                    var buffer = new byte[64 * 1024];
                    while (true)
                    {
                        int read = gzip.Read(buffer, 0, buffer.Length);
                        if (read <= 0)
                        {
                            break;
                        }

                        if (output.Length + read > maxBytes)
                        {
                            return null;
                        }

                        output.Write(buffer, 0, read);
                    }

                    return Encoding.UTF8.GetString(output.ToArray());
                }
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static void ReadHeader(TraceJournal journal, string line)
        {
            if (line.StartsWith("#machine ", StringComparison.Ordinal))
            {
                journal.Machine = line.Substring(9);
            }
            else if (line.StartsWith("#version ", StringComparison.Ordinal))
            {
                journal.Version = line.Substring(9);
            }
            else if (line.StartsWith("#note ", StringComparison.Ordinal))
            {
                journal.Note = line.Substring(6);
            }
            else if (line.StartsWith("#error ", StringComparison.Ordinal))
            {
                journal.Errors.Add(line.Substring(7));
            }
            else if (line.StartsWith("#from ", StringComparison.Ordinal))
            {
                journal.From = int.TryParse(line.Substring(6), NumberStyles.Integer, CultureInfo.InvariantCulture, out int from) ? from : -1;
            }
            else if (line.StartsWith("#until ", StringComparison.Ordinal))
            {
                journal.Until = int.TryParse(line.Substring(7), NumberStyles.Integer, CultureInfo.InvariantCulture, out int until) ? until : -1;
            }
            else if (line.StartsWith("#site ", StringComparison.Ordinal))
            {
                int tab = line.IndexOf('\t');
                if (tab > 6 && int.TryParse(line.Substring(6, tab - 6), NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
                {
                    journal.Sites[id] = line.Substring(tab + 1);
                }
            }
        }

        private static TraceFlags ReadFlags(string text)
        {
            TraceFlags flags = TraceFlags.None;
            for (int i = 0; i < text.Length; i++)
            {
                switch (text[i])
                {
                    case 'T':
                        flags |= TraceFlags.InTick;
                        break;
                    case 'I':
                        flags |= TraceFlags.Isolated;
                        break;
                    case 'L':
                        flags |= TraceFlags.Loading;
                        break;
                    case 'F':
                        flags |= TraceFlags.Frame;
                        break;
                    case 'C':
                        flags |= TraceFlags.Copy;
                        break;
                }
            }

            return flags;
        }

        private static TraceKind ReadKind(string code)
        {
            for (int i = 1; i < Codes.Length; i++)
            {
                if (Codes[i] == code)
                {
                    return (TraceKind)i;
                }
            }

            return TraceKind.Note;
        }

        // Tabs and line ends are the format's separators.
        private static string Clean(string? text)
        {
            if (string.IsNullOrEmpty(text))
            {
                return string.Empty;
            }

            if (text!.IndexOf('\t') < 0 && text.IndexOf('\n') < 0 && text.IndexOf('\r') < 0)
            {
                return text;
            }

            return text.Replace('\t', ' ').Replace('\n', ' ').Replace('\r', ' ');
        }
    }
}
