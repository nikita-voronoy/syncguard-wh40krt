using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Kingmaker.Networking;
using Kingmaker.Stores.DlcInterfaces;
using SyncGuard.Core;
using SyncGuard.Logic;
using SyncGuard.Net;

namespace SyncGuard.Compat
{
    /// <summary>
    /// Says, before and during a session, what differs between the players' setups:
    /// mods, DLCs, and code mods that patch gameplay logic. It only reports. It never blocks
    /// a session and never changes what any mod does: whether to play with a difference is
    /// the players' call, and many differences (UI, graphics, sound mods) are harmless.
    /// </summary>
    internal static class Preflight
    {
        private static readonly Dictionary<int, List<OwnerSummary>> RemoteOwners = new Dictionary<int, List<OwnerSummary>>();
        private static readonly HashSet<int> Greeted = new HashSet<int>();
        private static string _candidate = string.Empty;
        private static string _logged = string.Empty;
        private static int _stablePolls;
        private static Translations? _candidateLanguage;

        // A report can be requested after the language changes but before the next room poll.
        public static string LastText
        {
            get
            {
                var strings = L10n.Current;
                return _candidateLanguage == null || _candidateLanguage == strings
                    ? _candidate
                    : BuildText(SessionWatcher.Snapshot, strings);
            }
        }

        public static void Reset()
        {
            RemoteOwners.Clear();
            Greeted.Clear();
            _candidate = string.Empty;
            _logged = string.Empty;
            _stablePolls = 0;
            _candidateLanguage = null;
        }

        /// <summary>Called on every poll while in a room. Logs the comparison once it has settled and changed.</summary>
        public static void Poll(List<PlayerRef> players)
        {
            if (!Main.Settings.ExchangeModLists)
            {
                return;
            }
            GreetNewPeers(players);

            var strings = L10n.Current;
            string text = BuildText(players, strings);
            _candidateLanguage = strings;
            if (text != _candidate)
            {
                // Mod and DLC lists arrive one player property at a time; wait until they stop changing.
                _candidate = text;
                _stablePolls = 0;
                return;
            }

            _stablePolls++;
            if (_stablePolls == 2 && text != _logged && Main.Settings.Preflight)
            {
                _logged = text;
                Log.Info("[Preflight]\n" + text);
            }
        }

        public static void OnHello(int actor, byte[] framed)
        {
            if (!Main.Settings.ExchangeModLists)
            {
                return;
            }

            try
            {
                string text = Encoding.UTF8.GetString(framed, Wire.HeaderSize, framed.Length - Wire.HeaderSize);
                var owners = new List<OwnerSummary>();
                foreach (string line in text.Split('\n'))
                {
                    if (!line.StartsWith("h=", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string[] fields = line.Substring(2).Split('\t');
                    if (fields.Length < 3)
                    {
                        continue;
                    }

                    var summary = new OwnerSummary(fields[0]);
                    if (int.TryParse(fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int methods))
                    {
                        summary.Methods = methods;
                    }

                    if (int.TryParse(fields[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int gameplay))
                    {
                        summary.Gameplay = gameplay;
                    }

                    owners.Add(summary);
                }

                RemoteOwners[actor] = owners;
                Log.Debug("Hello from actor " + actor + ": " + owners.Count + " code mods");
            }
            catch (Exception e)
            {
                Log.Debug("Bad hello from actor " + actor + ": " + e.Message);
            }
        }

        private static void GreetNewPeers(List<PlayerRef> players)
        {
            for (int i = 0; i < players.Count; i++)
            {
                PlayerRef player = players[i];
                if (player.IsLocal || Greeted.Contains(player.Actor) || !PeerRegistry.Has(player.Actor, Features.Hello))
                {
                    continue;
                }

                var text = new StringBuilder();
                text.Append("mod=").Append(Main.Version).Append('\n');
                text.Append("game=").Append(GameApi.GameVersionText).Append('\n');
                foreach (OwnerSummary owner in PatchAudit.Owners())
                {
                    text.Append("h=").Append(owner.Owner).Append('\t')
                        .Append(owner.Methods.ToString(CultureInfo.InvariantCulture)).Append('\t')
                        .Append(owner.Gameplay.ToString(CultureInfo.InvariantCulture)).Append('\n');
                }

                if (ModChannel.Send(player.Actor, Wire.Frame(WireMessage.Hello, Encoding.UTF8.GetBytes(text.ToString()))))
                {
                    Greeted.Add(player.Actor);
                }
            }
        }

        private static string BuildText(IReadOnlyList<PlayerRef> players, Translations strings)
        {
            var text = new StringBuilder();
            text.Append(strings.Format(PreflightText.Room, GameApi.RoomText, players.Count, GameApi.GameVersionText)).Append('\n');

            for (int i = 0; i < players.Count; i++)
            {
                PlayerRef player = players[i];
                string? version = player.IsLocal ? Main.Version
                    : PeerRegistry.TryGet(player.Actor, out PeerCaps? caps) ? caps!.ModVersion : null;
                text.Append("  ").Append(version == null
                    ? strings.Format(PreflightText.NoMod, Name(player, strings))
                    : strings.Format(PreflightText.Version, Name(player, strings), version)).Append('\n');
            }

            if (players.Count < 2)
            {
                return text.ToString();
            }

            AppendDifferences(text, players, strings, strings.Get(PreflightText.Mods), ModsOf);
            AppendDifferences(text, players, strings, strings.Get(PreflightText.Dlc), DlcsOf);
            AppendCodeMods(text, players, strings);
            return text.ToString();
        }

        private static void AppendDifferences(
            StringBuilder text,
            IReadOnlyList<PlayerRef> players,
            Translations strings,
            string title,
            Func<PlayerRef, List<KeyValuePair<string, string>>?> itemsOf)
        {
            var lists = new List<PlayerItems>();
            for (int i = 0; i < players.Count; i++)
            {
                List<KeyValuePair<string, string>>? items = itemsOf(players[i]);
                if (items == null)
                {
                    text.Append(strings.Format(PreflightText.ListPending, title, Name(players[i], strings))).Append('\n');
                    return;
                }

                lists.Add(new PlayerItems(Name(players[i], strings), items));
            }

            List<ItemDifference> differences = ItemListDiff.Compare(lists);
            if (differences.Count == 0)
            {
                text.Append(strings.Format(PreflightText.Identical, title)).Append('\n');
                return;
            }

            text.Append(strings.Format(PreflightText.Differences, title, differences.Count)).Append('\n');
            foreach (ItemDifference difference in differences)
            {
                text.Append("  ").Append(difference.Id).Append(": ");
                for (int p = 0; p < players.Count; p++)
                {
                    if (p > 0)
                    {
                        text.Append("; ");
                    }

                    string? version = difference.VersionPerPlayer[p];
                    text.Append(version == null
                        ? strings.Format(PreflightText.Missing, Name(players[p], strings))
                        : version.Length == 0
                            ? strings.Format(PreflightText.Installed, Name(players[p], strings))
                            : strings.Format(PreflightText.ItemVersion, Name(players[p], strings), version));
                }

                text.Append('\n');
            }
        }

        // Code mods (Harmony owners) that patch gameplay logic and are not on every machine.
        private static void AppendCodeMods(StringBuilder text, IReadOnlyList<PlayerRef> players, Translations strings)
        {
            var lists = new List<PlayerItems>();
            var known = new List<PlayerRef>();
            for (int i = 0; i < players.Count; i++)
            {
                PlayerRef player = players[i];
                List<OwnerSummary>? owners = null;
                if (player.IsLocal)
                {
                    owners = PatchAudit.Owners();
                }
                else if (!RemoteOwners.TryGetValue(player.Actor, out owners))
                {
                    continue; // a player without the mod, or the hello has not arrived yet
                }

                var items = new List<KeyValuePair<string, string>>();
                foreach (OwnerSummary owner in owners)
                {
                    if (owner.Gameplay > 0)
                    {
                        items.Add(new KeyValuePair<string, string>(
                            owner.Owner,
                            owner.Gameplay.ToString(CultureInfo.InvariantCulture)));
                    }
                }

                lists.Add(new PlayerItems(Name(player, strings), items));
                known.Add(player);
            }

            if (known.Count < 2)
            {
                return;
            }

            var onlySome = new List<ItemDifference>();
            foreach (ItemDifference difference in ItemListDiff.Compare(lists))
            {
                if (difference.SomeoneLacksIt)
                {
                    onlySome.Add(difference);
                }
            }

            if (onlySome.Count == 0)
            {
                return;
            }

            text.Append(strings.Get(PreflightText.PartialPatches)).Append('\n');
            foreach (ItemDifference difference in onlySome)
            {
                text.Append("  ").Append(difference.Id).Append(": ");
                bool first = true;
                for (int p = 0; p < known.Count; p++)
                {
                    string? value = difference.VersionPerPlayer[p];
                    if (value == null)
                    {
                        continue;
                    }

                    text.Append(first ? string.Empty : "; ").Append(
                        strings.Format(PreflightText.GameplayMethods, Name(known[p], strings), value));
                    first = false;
                }

                text.Append('\n');
            }
        }

        private static List<KeyValuePair<string, string>>? ModsOf(PlayerRef player)
        {
            try
            {
                if (!PhotonManager.Mods.TryGetModsData(player.UserId, out ModData[] mods) || mods == null)
                {
                    return null;
                }

                var items = new List<KeyValuePair<string, string>>(mods.Length);
                foreach (ModData mod in mods)
                {
                    items.Add(new KeyValuePair<string, string>(mod.Id ?? "?", mod.Version ?? string.Empty));
                }

                return items;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static List<KeyValuePair<string, string>>? DlcsOf(PlayerRef player)
        {
            try
            {
                if (!PhotonManager.DLC.TryGetPlayerDLC(player.UserId, out List<IBlueprintDlc> dlcs) || dlcs == null)
                {
                    return null;
                }

                var items = new List<KeyValuePair<string, string>>(dlcs.Count);
                foreach (IBlueprintDlc dlc in dlcs)
                {
                    string name = dlc.ToString() ?? string.Empty;
                    items.Add(new KeyValuePair<string, string>(name.Length > 0 ? name : dlc.Id, string.Empty));
                }

                return items;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static string Name(PlayerRef player, Translations strings)
        {
            return player.IsLocal ? strings.Format(PreflightText.LocalPlayer, player.Display) : player.Display;
        }
    }
}
