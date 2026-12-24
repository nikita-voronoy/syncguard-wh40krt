using System;
using System.Collections.Generic;
using System.Text;

namespace SyncGuard.Logic
{
    /// <summary>
    /// The save sender's decision about which fixes are active for the session that is about to load.
    /// Clients do not decide for themselves: two machines that each work out "what everyone
    /// has" from their own view of the room can disagree for a moment, and a fix that is
    /// active on one machine only is itself a desync. One machine decides, the others follow.
    /// Payload (after the <see cref="Wire"/> header): UTF-8 "epoch|id,id,...".
    /// </summary>
    public sealed class FixSetMessage
    {
        public FixSetMessage(int epoch, IEnumerable<string> ids)
        {
            Epoch = epoch;
            var list = new List<string>();
            foreach (string id in ids)
            {
                string trimmed = id.Trim();
                if (trimmed.Length > 0 && !list.Contains(trimmed))
                {
                    list.Add(trimmed);
                }
            }

            list.Sort(StringComparer.Ordinal);
            Ids = list;
        }

        /// <summary>Counts the sender's loads, so a receiver can tell a newer decision from an older one.</summary>
        public int Epoch { get; }

        public IReadOnlyList<string> Ids { get; }

        public byte[] Encode()
        {
            string text = Epoch.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + string.Join(",", Ids);
            return Wire.Frame(WireMessage.FixSet, Encoding.UTF8.GetBytes(text));
        }

        public static bool TryDecode(byte[] framed, int length, out FixSetMessage? message)
        {
            message = null;
            if (!Wire.TryReadHeader(framed, length, out WireMessage type) || type != WireMessage.FixSet)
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

            int separator = text.IndexOf('|');
            if (separator < 1)
            {
                return false;
            }

            if (!int.TryParse(text.Substring(0, separator), System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out int epoch))
            {
                return false;
            }

            message = new FixSetMessage(epoch, text.Substring(separator + 1).Split(','));
            return true;
        }

        /// <summary>The ids of <paramref name="wanted"/> that are also in <paramref name="available"/>, sorted.</summary>
        public static List<string> Intersect(IEnumerable<string> wanted, ICollection<string> available)
        {
            var result = new List<string>();
            foreach (string id in wanted)
            {
                if (available.Contains(id) && !result.Contains(id))
                {
                    result.Add(id);
                }
            }

            result.Sort(StringComparer.Ordinal);
            return result;
        }
    }
}
