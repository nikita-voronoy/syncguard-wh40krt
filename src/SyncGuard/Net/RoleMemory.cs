using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using HarmonyLib;
using Kingmaker;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.GameCommands;
using Kingmaker.Networking;
using Kingmaker.Networking.Settings;
using Kingmaker.Networking.Player;
using SyncGuard.Core;
using SyncGuard.Logic;
using UnityEngine;

namespace SyncGuard.Net
{
    /// <summary>
    /// Who plays which character, remembered per campaign and per player (Steam id), on the host.
    ///
    /// The game keeps the assignment in the save and maps it to the players of the next session
    /// by their ids. It is lost whenever the save loaded did not have it: a save made before the
    /// characters were handed out, one made while the other player was away (his characters then
    /// went to the host), or the other player's own saves.
    ///
    /// While a session runs, the host writes down for every character of the party and of the
    /// reserve which player has it. After each load, a character whose player is in the room
    /// but who is not that player's goes back to him, with the game's own command (the one the
    /// party screen sends), so every machine applies it on the same tick. A player who is not
    /// in the room keeps his characters in the memory until he comes back.
    ///
    /// Kept in SyncGuard/Roles/&lt;campaign id&gt;.txt next to the game's data. Needs nothing from
    /// the other players: the command is part of the unmodified game.
    /// </summary>
    internal static class RoleMemory
    {
        private const float SettleSeconds = 3f;

        private static readonly Dictionary<string, string> Remembered = new Dictionary<string, string>(StringComparer.Ordinal);
        private static AccessTools.FieldRef<PlayerRole, Dictionary<string, NetPlayerGroup>>? _roles;
        private static string? _campaign;
        private static float _restoreAt = -1f;
        private static int _recordAfterTick;
        private static bool _recording;
        private static bool _failed;

        private static bool _installed;

        /// <summary>
        /// The game shows the host its window for handing out characters when a loading screen closes after the
        /// host started a session or a load (NetGame.NetRolesShowed is false then). When this campaign's
        /// assignment is remembered, the characters go back to their players anyway, so the window is not
        /// opened. It is still there in the menu for a change.
        /// </summary>
        public static void Install()
        {
            if (_installed)
            {
                return;
            }

            // protected override void LoadingScreenBaseView.DestroyViewImplementation()
            _installed = SafePatcher.Prefix(
                "roles.remember",
                AccessTools.Method(typeof(Kingmaker.Code.UI.MVVM.View.LoadingScreen.LoadingScreenBaseView), "DestroyViewImplementation"),
                AccessTools.Method(typeof(RoleMemory), nameof(BeforeLoadingScreenCloses)));
        }

        public static void Uninstall()
        {
            _installed = false;
            Reset();
        }

        private static void BeforeLoadingScreenCloses()
        {
            try
            {
                if (!Main.Settings.RememberRoles || _failed || !GameApi.IsHost || PhotonManager.NetGame.NetRolesShowed)
                {
                    return;
                }

                if (Load() && Remembered.Count > 0 && EveryPresentPeerHasRememberedUnit())
                {
                    PhotonManager.NetGame.NetRolesShowed = true;
                    Log.Info("[Roles] the window for handing out characters is not shown: the remembered assignment is put back by itself (" + Remembered.Count + " characters).");
                }
            }
            catch (Exception)
            {
                // The window is shown as the game wants.
            }
        }

        private static bool EveryPresentPeerHasRememberedUnit()
        {
            Dictionary<string, PlayerInfo> present = PresentByUser();
            string? hostUser = LocalUserId(present);
            int peersChecked = 0;
            foreach (KeyValuePair<string, PlayerInfo> entry in present)
            {
                if (entry.Key == hostUser)
                {
                    continue;
                }

                peersChecked++;
                bool ownsAny = false;
                foreach (string owner in Remembered.Values)
                {
                    if (owner == entry.Key)
                    {
                        ownsAny = true;
                        break;
                    }
                }

                if (!ownsAny)
                {
                    return false;
                }
            }

            return peersChecked > 0;
        }

        /// <summary>A session began running on this machine (after any load).</summary>
        public static void OnPlaying()
        {
            _recording = false;
            _recordAfterTick = 0;
            _restoreAt = Time.realtimeSinceStartup + SettleSeconds;
        }

        public static void Reset()
        {
            _recording = false;
            _failed = false;
            _restoreAt = -1f;
            _recordAfterTick = 0;
            _campaign = null;
            Remembered.Clear();
        }

        /// <summary>Twice a second in a room.</summary>
        public static void Poll()
        {
            if (_failed || !Main.Settings.RememberRoles || !GameApi.IsHost || !GameApi.IsPlaying)
            {
                return;
            }

            try
            {
                if (!Load())
                {
                    return;
                }

                if (_restoreAt >= 0 && Time.realtimeSinceStartup >= _restoreAt)
                {
                    _restoreAt = -1f;
                    Restore();
                    return;
                }

                if (_recording && GameApi.CurrentTick >= _recordAfterTick)
                {
                    Record();
                }
            }
            catch (Exception e)
            {
                _failed = true;
                Log.Error("[Roles] who plays which character cannot be followed in this game version; the game's own handling stays", e);
            }
        }

        // Gives remembered characters back to their players. Recording starts on the next poll, after the
        // commands have gone out, so that a lost assignment is never written down as the new one.
        private static void Restore()
        {
            Dictionary<string, PlayerInfo> present = PresentByUser();
            Dictionary<string, NetPlayerGroup> roles = Roles();
            var given = new List<string>();
            foreach (BaseUnitEntity unit in Game.Instance.Player.AllCrossSceneUnits)
            {
                if (!Remembered.TryGetValue(unit.UniqueId, out string? user) || !present.TryGetValue(user, out PlayerInfo owner))
                {
                    continue;
                }

                NetPlayer player = owner.NetPlayer;
                if (roles.TryGetValue(unit.UniqueId, out NetPlayerGroup group) && OwnerOf(group, present) == user)
                {
                    continue;
                }

                Game.Instance.GameCommandQueue.ChangePlayerRole(unit.UniqueId, player, enable: true);
                given.Add(unit.CharacterName + " -> " + owner.NickName);
            }

            if (given.Count > 0)
            {
                Log.Info("[Roles] characters given back to the players who had them: " + string.Join(", ", given) + ".");
            }

            // Wait until every scheduled ChangePlayerRoleGameCommand (up to CommandQueue.MaxDelay = 8 ticks ahead)
            // has executed in the simulation before inspecting roles for Record().
            _recordAfterTick = given.Count > 0 ? GameApi.CurrentTick + 10 : GameApi.CurrentTick;
            _recording = true;
        }

        private static void Record()
        {
            Dictionary<string, PlayerInfo> present = PresentByUser();
            string? hostUser = LocalUserId(present);
            Dictionary<string, NetPlayerGroup> roles = Roles();
            bool changed = false;
            foreach (BaseUnitEntity unit in Game.Instance.Player.AllCrossSceneUnits)
            {
                if (!roles.TryGetValue(unit.UniqueId, out NetPlayerGroup group))
                {
                    continue;
                }

                string? owner = OwnerOf(group, present);
                if (owner == null)
                {
                    continue;
                }

                // A character whose player is away falls back to the host only for now: keep that player's claim
                // unless the host explicitly reassigned the character to another present player.
                if (Remembered.TryGetValue(unit.UniqueId, out string? before) && !present.ContainsKey(before) && owner == hostUser)
                {
                    continue;
                }

                if (before != owner)
                {
                    Remembered[unit.UniqueId] = owner;
                    changed = true;
                }
            }

            if (changed)
            {
                Save();
            }
        }

        private static string? LocalUserId(Dictionary<string, PlayerInfo> present)
        {
            int localActor = PhotonManager.Instance.LocalClientId;
            foreach (KeyValuePair<string, PlayerInfo> entry in present)
            {
                if (entry.Value.Player.ActorNumber == localActor)
                {
                    return entry.Key;
                }
            }

            return null;
        }

        private static string? OwnerOf(NetPlayerGroup group, Dictionary<string, PlayerInfo> present)
        {
            foreach (KeyValuePair<string, PlayerInfo> player in present)
            {
                if (group.Contains(player.Value.NetPlayer))
                {
                    return player.Key;
                }
            }

            return null;
        }

        private static Dictionary<string, PlayerInfo> PresentByUser()
        {
            var present = new Dictionary<string, PlayerInfo>(StringComparer.Ordinal);
            foreach (PlayerInfo player in PhotonManager.Instance.ActivePlayers)
            {
                if (!string.IsNullOrEmpty(player.UserId) && !player.NetPlayer.IsEmpty)
                {
                    present[player.UserId] = player;
                }
            }

            return present;
        }

        private static Dictionary<string, NetPlayerGroup> Roles()
        {
            _roles ??= AccessTools.FieldRefAccess<PlayerRole, Dictionary<string, NetPlayerGroup>>("m_EntityRoles");
            return _roles(Game.Instance.CoopData.PlayerRole);
        }

        // ---- the file

        private static string Folder => Path.Combine(Application.persistentDataPath, "SyncGuard", "Roles");

        private static bool Load()
        {
            string? campaign = Game.Instance.Player.GameId;
            if (string.IsNullOrEmpty(campaign))
            {
                return false;
            }

            if (campaign == _campaign)
            {
                return true;
            }

            _campaign = campaign;
            Remembered.Clear();
            string file = FileOf(campaign!);
            if (!File.Exists(file))
            {
                string legacy = LegacyFileOf(campaign!);
                if (File.Exists(legacy))
                {
                    file = legacy;
                }
            }

            if (File.Exists(file))
            {
                foreach (string line in File.ReadAllLines(file, Encoding.UTF8))
                {
                    string[] parts = line.Split('\t');
                    if (parts.Length >= 2 && parts[0].Length > 0 && parts[1].Length > 0)
                    {
                        Remembered[parts[0]] = parts[1];
                    }
                }
            }

            return true;
        }

        private static void Save()
        {
            if (_campaign == null)
            {
                return;
            }

            var names = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (BaseUnitEntity unit in Game.Instance.Player.AllCrossSceneUnits)
            {
                names[unit.UniqueId] = unit.CharacterName;
            }

            var text = new StringBuilder();
            foreach (KeyValuePair<string, string> entry in Remembered)
            {
                text.Append(entry.Key).Append('\t').Append(entry.Value).Append('\t')
                    .Append(names.TryGetValue(entry.Key, out string? name) ? name.Replace('\t', ' ') : string.Empty).Append('\n');
            }

            Directory.CreateDirectory(Folder);
            string target = FileOf(_campaign);
            string temp = target + ".tmp";
            File.WriteAllText(temp, text.ToString(), new UTF8Encoding(false));
            if (File.Exists(target))
            {
                File.Delete(target);
            }

            File.Move(temp, target);
        }

        private static string FileOf(string campaign)
        {
            var safe = new StringBuilder();
            foreach (char c in campaign)
            {
                safe.Append(char.IsLetterOrDigit(c) ? c : '_');
            }

            return Path.Combine(Folder, safe + "_" + ((uint)Fnv.Hash64(campaign)).ToString("x8", System.Globalization.CultureInfo.InvariantCulture) + ".txt");
        }

        private static string LegacyFileOf(string campaign)
        {
            var safe = new StringBuilder();
            foreach (char c in campaign)
            {
                safe.Append(char.IsLetterOrDigit(c) ? c : '_');
            }

            return Path.Combine(Folder, safe + ".txt");
        }
    }
}
