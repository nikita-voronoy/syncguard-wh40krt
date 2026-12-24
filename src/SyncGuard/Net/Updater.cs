using System;
using System.Collections.Generic;
using System.IO;
using Kingmaker.Networking.NetGameFsm;
using SyncGuard.Core;
using SyncGuard.Diagnostics;
using SyncGuard.Logic;
using SyncGuard.Setup;

namespace SyncGuard.Net
{
    /// <summary>
    /// Hands a newer version of the mod from one player to another, so that only one of them
    /// has to install it by hand.
    ///
    /// What travels is the signed package that the build puts next to the DLL
    /// (SyncGuard.update). In the lobby, a copy of the mod that has a package of its own
    /// running version sends it to every player whose copy is older and has said that it
    /// accepts updates. The receiving copy checks the signature against the key built into
    /// it, takes the package only if it is a higher version than what it has, replaces the
    /// mod's files the way the installer does, and the hot reload does the rest.
    ///
    /// Why this is not the hole it looks like: a package is useless without the private key
    /// it was signed with, and that key is with whoever builds the mod, not in the mod and not
    /// with the players. Whoever sends a package is only a courier. A player's machine still
    /// does not take anything unless its owner has switched this on (AcceptUpdates, off by
    /// default; the installer asks).
    /// </summary>
    internal static class Updater
    {
        private const float MinSecondsBetweenInstalls = 10f;

        private static readonly RsaPublicKey Key = RsaPublicKey.FromBase64(UpdateKey.Modulus, UpdateKey.Exponent);
        private static readonly FileAssembler Incoming = new FileAssembler(UpdatePackage.MaxBytes);
        private static readonly Dictionary<int, string> Sent = new Dictionary<int, string>();
        private static byte[]? _own;
        private static bool _ownLooked;
        private static float _lastInstall = -MinSecondsBetweenInstalls;

        /// <summary>Twice a second while in a room: offers this copy's version to players with an older one.</summary>
        public static void Poll(IReadOnlyList<PlayerRef> players)
        {
            try
            {
                if (Sent.Count > 0)
                {
                    Confirm(players);
                }

                // Only before a session starts: nothing is being simulated, and the other copy can reload at once.
                if (!Main.Settings.ShareUpdates || GameApi.NetState != NetGame.State.InLobby)
                {
                    return;
                }

                foreach (PlayerRef player in players)
                {
                    if (player.IsLocal || Sent.ContainsKey(player.Actor) || !PeerRegistry.Has(player.Actor, Features.UpdateAccept))
                    {
                        continue;
                    }

                    string? theirs = PeerRegistry.VersionOf(player.Actor);
                    if (!UpdatePackage.IsNewer(Main.Version, theirs))
                    {
                        continue;
                    }

                    byte[]? package = OwnPackage();
                    if (package == null)
                    {
                        return;
                    }

                    Sent[player.Actor] = theirs ?? "?";
                    Collector.Send(player.Actor, 0, FileKind.Update, package);
                    Log.Info("[Update] " + player.Display + " has SyncGuard " + theirs + " and accepts updates: sending " + Main.Version + ".");
                    HotReload.Notice(L10n.T(
                        "SyncGuard: sending version " + Main.Version + " to " + player.Display + ". Wait for it before starting.",
                        "SyncGuard: отправляю версию " + Main.Version + " игроку " + player.Display + ". Подождите с началом игры."));
                }
            }
            catch (Exception e)
            {
                Log.Error("[Update] offering the update failed", e);
            }
        }

        /// <summary>A part of a package has arrived from another player.</summary>
        public static void OnPart(int actor, FilePart part)
        {
            if (!Main.Settings.AcceptUpdates)
            {
                return;
            }

            ReceivedFile? file = Incoming.Add(actor, part);
            if (file == null)
            {
                return;
            }

            string sender = "actor " + actor;
            foreach (PlayerRef player in SessionWatcher.Snapshot)
            {
                if (player.Actor == actor)
                {
                    sender = player.Display;
                }
            }

            try
            {
                Install(file.Content, sender);
            }
            catch (Exception e)
            {
                Log.Error("[Update] the update from " + sender + " could not be installed; the mod's files are as they were", e);
            }
        }

        public static void Reset()
        {
            Sent.Clear();
            Incoming.Clear();
            _ownLooked = false;
            _own = null;
        }

        public static void OnPeerLeft(int actor)
        {
            Sent.Remove(actor);
            Incoming.RemoveSender(actor);
        }

        private static void Install(byte[] bytes, string sender)
        {
            UpdatePackage? package = UpdatePackage.Open(bytes, Key, out string problem);
            if (package == null)
            {
                Log.Warn("[Update] a package from " + sender + " was refused: " + problem + ".");
                return;
            }

            // Higher than what is running and than what is on disk: a genuine older build must not come back.
            string onDisk = Main.ReadInfoVersion(Main.ModPath) ?? Main.Version;
            if (!UpdatePackage.IsNewer(package.Version, Main.Version) || !UpdatePackage.IsNewer(package.Version, onDisk))
            {
                Log.Info("[Update] " + sender + " sent SyncGuard " + package.Version + ", which is not newer than this one (" + Main.Version + "); ignored.");
                return;
            }

            float now = UnityEngine.Time.realtimeSinceStartup;
            if (now - _lastInstall < MinSecondsBetweenInstalls)
            {
                return;
            }

            _lastInstall = now;

            // The package itself is kept too: this copy can then pass the version on.
            var files = new List<KeyValuePair<string, byte[]>>(package.Content)
            {
                new KeyValuePair<string, byte[]>(UpdatePackage.FileName, bytes),
            };
            InstallerCore.Install(Main.ModPath, files);
            Log.Info("[Update] SyncGuard " + package.Version + " received from " + sender + ", signature checked, files replaced (was " + Main.Version + ").");
            HotReload.Notice(L10n.T(
                "SyncGuard " + package.Version + " received from " + sender + ".",
                "SyncGuard " + package.Version + " получен от игрока " + sender + "."));
        }

        // Tells the sender when the other copy has come back with the new version.
        private static void Confirm(IReadOnlyList<PlayerRef> players)
        {
            foreach (PlayerRef player in players)
            {
                if (Sent.TryGetValue(player.Actor, out string? was) && was != Main.Version && PeerRegistry.VersionOf(player.Actor) == Main.Version)
                {
                    Sent[player.Actor] = Main.Version;
                    Log.Info("[Update] " + player.Display + " now runs SyncGuard " + Main.Version + ".");
                    HotReload.Notice(L10n.T(
                        "SyncGuard: " + player.Display + " now has version " + Main.Version + ".",
                        "SyncGuard: у игрока " + player.Display + " теперь версия " + Main.Version + "."));
                }
            }
        }

        // This copy's own package, if it has one, it is genuine and it is the version that is running.
        private static byte[]? OwnPackage()
        {
            if (_ownLooked)
            {
                return _own;
            }

            _ownLooked = true;
            try
            {
                string path = Path.Combine(Main.ModPath, UpdatePackage.FileName);
                if (!File.Exists(path))
                {
                    Log.Info("[Update] this copy has no update package next to it, so it cannot pass its version on.");
                    return null;
                }

                byte[] bytes = File.ReadAllBytes(path);
                UpdatePackage? package = UpdatePackage.Open(bytes, Key, out string problem);
                if (package == null)
                {
                    Log.Warn("[Update] this copy's own update package is not usable: " + problem + ".");
                    return null;
                }

                if (package.Version != Main.Version)
                {
                    Log.Info("[Update] the update package on disk is version " + package.Version + ", not the running " + Main.Version + "; nothing is offered until that one is loaded.");
                    return null;
                }

                _own = bytes;
            }
            catch (Exception e)
            {
                Log.Warn("[Update] this copy's update package could not be read: " + e.Message);
            }

            return _own;
        }
    }
}
