using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SyncGuard.Logic
{
    /// <summary>
    /// How deep one talent reset is to go: "the reset that player <see cref="Issuer"/> is about to
    /// order for <see cref="Unit"/> ends at character level <see cref="Level"/>".
    ///
    /// The game's reset command names the character and nothing else; how far down it goes is
    /// worked out on each machine. Another mod can change that on its own machine (ToyBox:
    /// "Respec from Level 0"), and then the same command leaves two different characters behind.
    /// So the machine that asks for a reset says how deep it will be, every machine confirms
    /// that it knows, and only then is the game's command sent.
    /// </summary>
    public sealed class RespecPlan
    {
        public RespecPlan(int id, int issuer, string unit, int level)
        {
            Id = id;
            Issuer = issuer;
            Unit = unit;
            Level = level;
        }

        /// <summary>Unique among the plans of one machine in one run of the game.</summary>
        public int Id { get; }

        /// <summary>The game's index of the player whose command it is (1 to 6), the same on every machine.</summary>
        public int Issuer { get; }

        /// <summary>The character's id.</summary>
        public string Unit { get; }

        /// <summary>The character level the reset ends at.</summary>
        public int Level { get; }

        /// <summary>Payload after the <see cref="Wire"/> header: UTF-8 "id|issuer|level|unit".</summary>
        public byte[] Encode()
        {
            string text = Id.ToString(CultureInfo.InvariantCulture) + "|" + Issuer.ToString(CultureInfo.InvariantCulture) + "|"
                + Level.ToString(CultureInfo.InvariantCulture) + "|" + Unit;
            return Wire.Frame(WireMessage.RespecPlan, Encoding.UTF8.GetBytes(text));
        }

        public static bool TryDecode(byte[] framed, int length, out RespecPlan? plan)
        {
            plan = null;
            if (!Wire.TryReadHeader(framed, length, out WireMessage type) || type != WireMessage.RespecPlan)
            {
                return false;
            }

            string text;
            try
            {
                text = Encoding.UTF8.GetString(framed, Wire.HeaderSize, length - Wire.HeaderSize);
            }
            catch (ArgumentException)
            {
                return false;
            }

            // The unit's id comes last and is taken whole, whatever it contains.
            string[] parts = text.Split(new[] { '|' }, 4);
            if (parts.Length != 4 || parts[3].Length == 0 || parts[3].Length > MaxUnitIdLength
                || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int id)
                || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int issuer)
                || !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int level)
                || issuer < 1 || issuer > MaxPlayers || level < 0 || level > MaxLevel)
            {
                return false;
            }

            plan = new RespecPlan(id, issuer, parts[3], level);
            return true;
        }

        public const int MaxPlayers = 6;
        public const int MaxLevel = 1000;
        public const int MaxUnitIdLength = 128;
    }

    /// <summary>"I know plan N" and "forget plan N": the id alone, as UTF-8 digits.</summary>
    public static class RespecPlanNote
    {
        public static byte[] Encode(WireMessage type, int planId)
        {
            return Wire.Frame(type, Encoding.UTF8.GetBytes(planId.ToString(CultureInfo.InvariantCulture)));
        }

        public static bool TryDecode(byte[] framed, int length, WireMessage expected, out int planId)
        {
            planId = 0;
            if (!Wire.TryReadHeader(framed, length, out WireMessage type) || type != expected || length - Wire.HeaderSize > 11)
            {
                return false;
            }

            try
            {
                return int.TryParse(
                    Encoding.UTF8.GetString(framed, Wire.HeaderSize, length - Wire.HeaderSize), NumberStyles.Integer, CultureInfo.InvariantCulture, out planId);
            }
            catch (ArgumentException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// On the machine that asks for a reset: the plans it has told the others about and is
    /// waiting to hear back on. One per character at a time. A plan that everyone has
    /// confirmed is ready, and the game's command may go out. One that is not confirmed in time
    /// is given up: the reset does not happen and can be asked for again. Sending the command
    /// anyway would reset the character to a depth the silent machine may not know.
    /// </summary>
    public sealed class RespecOutbox
    {
        public const double TimeoutSeconds = 5;

        private readonly List<Waiting> _waiting = new List<Waiting>();
        private int _nextId = 1;

        private sealed class Waiting
        {
            public RespecPlan Plan = null!;
            public HashSet<int> Missing = null!;
            public double Deadline;
        }

        /// <summary>True while a plan for this character is waiting for confirmations.</summary>
        public bool IsWaiting(string unit)
        {
            for (int i = 0; i < _waiting.Count; i++)
            {
                if (_waiting[i].Plan.Unit == unit)
                {
                    return true;
                }
            }

            return false;
        }

        public int Count => _waiting.Count;

        /// <summary>A new plan, to be sent to <paramref name="others"/> (their addresses for direct messages).</summary>
        public RespecPlan Begin(int issuer, string unit, int level, IEnumerable<int> others, double now)
        {
            var plan = new RespecPlan(_nextId++, issuer, unit, level);
            _waiting.Add(new Waiting { Plan = plan, Missing = new HashSet<int>(others), Deadline = now + TimeoutSeconds });
            return plan;
        }

        /// <summary>One machine says it knows the plan. A confirmation of a plan that was given up changes nothing.</summary>
        public void Confirm(int planId, int from)
        {
            for (int i = 0; i < _waiting.Count; i++)
            {
                if (_waiting[i].Plan.Id == planId)
                {
                    _waiting[i].Missing.Remove(from);
                    return;
                }
            }
        }

        /// <summary>The plans every other machine has confirmed, oldest first; they leave the outbox.</summary>
        public List<RespecPlan> TakeReady()
        {
            return Take(waiting => waiting.Missing.Count == 0);
        }

        /// <summary>The plans whose time is up; they leave the outbox.</summary>
        public List<RespecPlan> TakeExpired(double now)
        {
            return Take(waiting => waiting.Missing.Count > 0 && now >= waiting.Deadline);
        }

        public void Reset()
        {
            _waiting.Clear();
        }

        private List<RespecPlan> Take(Predicate<Waiting> which)
        {
            var taken = new List<RespecPlan>();
            for (int i = 0; i < _waiting.Count;)
            {
                if (which(_waiting[i]))
                {
                    taken.Add(_waiting[i].Plan);
                    _waiting.RemoveAt(i);
                }
                else
                {
                    i++;
                }
            }

            return taken;
        }
    }

    /// <summary>
    /// On every machine: the plans it knows, one per player and character (a newer plan of the
    /// same player for the same character replaces the older one). When a reset command of
    /// that player for that character is carried out, its plan is taken out and says how deep
    /// to go. Whether a command has a plan must come out the same on every machine, so nothing
    /// here depends on a clock: a plan stays until it is used, replaced, called off, or the
    /// session is loaded anew.
    /// </summary>
    public sealed class RespecInbox
    {
        private readonly Dictionary<string, RespecPlan> _plans = new Dictionary<string, RespecPlan>(StringComparer.Ordinal);

        public int Count => _plans.Count;

        public void Add(RespecPlan plan)
        {
            _plans[Key(plan.Issuer, plan.Unit)] = plan;
        }

        /// <summary>The plan for a command of this player for this character, if there is one; it is used up.</summary>
        public bool TryTake(int issuer, string unit, out RespecPlan? plan)
        {
            string key = Key(issuer, unit);
            if (_plans.TryGetValue(key, out plan))
            {
                _plans.Remove(key);
                return true;
            }

            plan = null;
            return false;
        }

        /// <summary>The player who made the plan calls it off. Only he can: the id alone names nothing.</summary>
        public void Cancel(int issuer, int planId)
        {
            string? found = null;
            foreach (KeyValuePair<string, RespecPlan> entry in _plans)
            {
                if (entry.Value.Issuer == issuer && entry.Value.Id == planId)
                {
                    found = entry.Key;
                    break;
                }
            }

            if (found != null)
            {
                _plans.Remove(found);
            }
        }

        public void Reset()
        {
            _plans.Clear();
        }

        private static string Key(int issuer, string unit)
        {
            return issuer.ToString(CultureInfo.InvariantCulture) + "|" + unit;
        }
    }
}
