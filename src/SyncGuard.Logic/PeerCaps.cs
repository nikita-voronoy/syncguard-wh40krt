using System;
using System.Collections.Generic;

namespace SyncGuard.Logic
{
    /// <summary>
    /// What one player's copy of the mod can do. Published as a Photon player property,
    /// so it must stay a short, forward-compatible string:
    /// <c>protocol|modVersion|feature,feature,...</c>.
    /// Unknown trailing fields and unknown features are ignored, never rejected.
    /// </summary>
    public sealed class PeerCaps
    {
        public const int CurrentProtocol = 1;

        public PeerCaps(int protocol, string modVersion, IEnumerable<string> features)
        {
            Protocol = protocol;
            ModVersion = modVersion;
            var list = new List<string>();
            foreach (string feature in features)
            {
                string trimmed = feature.Trim();
                if (trimmed.Length > 0 && !list.Contains(trimmed))
                {
                    list.Add(trimmed);
                }
            }

            list.Sort(StringComparer.Ordinal);
            Features = list;
        }

        public int Protocol { get; }

        public string ModVersion { get; }

        /// <summary>Feature ids, sorted ordinally. An id carries its own revision, e.g. <c>diag.digest/1</c>.</summary>
        public IReadOnlyList<string> Features { get; }

        public bool Has(string feature)
        {
            for (int i = 0; i < Features.Count; i++)
            {
                if (string.Equals(Features[i], feature, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        public string Encode()
        {
            return Protocol.ToString(System.Globalization.CultureInfo.InvariantCulture)
                + "|" + ModVersion + "|" + string.Join(",", Features);
        }

        public static bool TryDecode(string? text, out PeerCaps? caps)
        {
            caps = null;
            if (string.IsNullOrEmpty(text))
            {
                return false;
            }

            string[] parts = text!.Split('|');
            if (parts.Length < 3)
            {
                return false;
            }

            if (!int.TryParse(parts[0], System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out int protocol) || protocol < 1)
            {
                return false;
            }

            caps = new PeerCaps(protocol, parts[1], parts[2].Split(','));
            return true;
        }
    }

    public static class Negotiation
    {
        /// <summary>
        /// Features that every player in the session has. A player without the mod
        /// (a null entry) makes the result empty: anything that changes the simulation
        /// may only run when all players run it identically.
        /// </summary>
        public static List<string> CommonFeatures(IReadOnlyList<PeerCaps?> players)
        {
            var common = new List<string>();
            if (players.Count == 0)
            {
                return common;
            }

            for (int i = 0; i < players.Count; i++)
            {
                if (players[i] == null)
                {
                    return common;
                }
            }

            PeerCaps first = players[0]!;
            for (int f = 0; f < first.Features.Count; f++)
            {
                string feature = first.Features[f];
                bool everyone = true;
                for (int i = 1; i < players.Count; i++)
                {
                    if (!players[i]!.Has(feature))
                    {
                        everyone = false;
                        break;
                    }
                }

                if (everyone)
                {
                    common.Add(feature);
                }
            }

            return common;
        }
    }
}
