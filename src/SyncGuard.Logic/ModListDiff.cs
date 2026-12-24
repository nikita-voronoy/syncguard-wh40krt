using System;
using System.Collections.Generic;

namespace SyncGuard.Logic
{
    /// <summary>One player's list of named, versioned things (mods or DLCs).</summary>
    public sealed class PlayerItems
    {
        public PlayerItems(string player, IEnumerable<KeyValuePair<string, string>> items)
        {
            Player = player;
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> item in items)
            {
                map[item.Key] = item.Value;
            }

            Items = map;
        }

        public string Player { get; }

        /// <summary>Item id to version. Use an empty version for things that have none (DLCs).</summary>
        public IReadOnlyDictionary<string, string> Items { get; }
    }

    /// <summary>An item that not every player has in the same version.</summary>
    public sealed class ItemDifference
    {
        public ItemDifference(string id, IReadOnlyList<string?> versionPerPlayer)
        {
            Id = id;
            VersionPerPlayer = versionPerPlayer;
        }

        public string Id { get; }

        /// <summary>Same order as the players passed in; null means the player does not have the item.</summary>
        public IReadOnlyList<string?> VersionPerPlayer { get; }

        /// <summary>True when at least one player lacks the item, false when only versions differ.</summary>
        public bool SomeoneLacksIt
        {
            get
            {
                for (int i = 0; i < VersionPerPlayer.Count; i++)
                {
                    if (VersionPerPlayer[i] == null)
                    {
                        return true;
                    }
                }

                return false;
            }
        }
    }

    public static class ItemListDiff
    {
        /// <summary>Items that differ between players, sorted by id. Empty when everyone matches.</summary>
        public static List<ItemDifference> Compare(IReadOnlyList<PlayerItems> players)
        {
            var ids = new SortedSet<string>(StringComparer.Ordinal);
            for (int p = 0; p < players.Count; p++)
            {
                foreach (KeyValuePair<string, string> item in players[p].Items)
                {
                    ids.Add(item.Key);
                }
            }

            var result = new List<ItemDifference>();
            foreach (string id in ids)
            {
                var versions = new string?[players.Count];
                bool differs = false;
                for (int p = 0; p < players.Count; p++)
                {
                    versions[p] = players[p].Items.TryGetValue(id, out string? version) ? version : null;
                    if (p > 0 && !string.Equals(versions[p], versions[0], StringComparison.Ordinal))
                    {
                        differs = true;
                    }
                }

                if (differs)
                {
                    result.Add(new ItemDifference(id, versions));
                }
            }

            return result;
        }
    }
}
