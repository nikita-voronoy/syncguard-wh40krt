using System;
using System.Collections.Generic;
using System.IO;
using SyncGuard.Setup;

namespace SyncGuard.Logic
{
    /// <summary>Nothing on disk changes until a verified, still authorized plan is applied at normal exit.</summary>
    public sealed class UpdatePlan
    {
        private readonly string _from;
        private readonly List<KeyValuePair<string, byte[]>> _files;

        private UpdatePlan(string from, string to, List<KeyValuePair<string, byte[]>> files)
        {
            _from = from;
            Version = to;
            _files = files;
        }

        public string Version { get; }
        public bool Automatic { get; private set; }
        public bool Restore { get; private set; }
        public bool Pin => Restore || UpdatePackage.IsNewer(_from, Version);

        public static UpdatePlan Download(string current, GitHubRelease release, byte[] data, RsaPublicKey key, bool automatic)
        {
            if (!UpdatePackage.IsNewer(release.Version, current)
                && (automatic || !UpdatePackage.IsNewer(current, release.Version)))
            {
                throw new InvalidOperationException("Only a manual rollback may select an older release.");
            }

            if (release.Legacy)
            {
                if (automatic || !release.CanInstall(current))
                {
                    throw new InvalidOperationException("The legacy archive is for explicit rollback only.");
                }
                return new UpdatePlan(current, release.Version, LegacyRollback.Read(data));
            }

            UpdatePackage package = release.Verify(data, key);
            package.Content.Add(new KeyValuePair<string, byte[]>(UpdatePackage.FileName, data));
            return new UpdatePlan(current, release.Version, package.Content) { Automatic = automatic };
        }

        public static UpdatePlan Previous(string dir, string current)
        {
            string? version = UpdateBackup.VersionAt(dir);
            if (version == current || !System.Version.TryParse(version, out _))
            {
                throw new InvalidDataException("No previous installation.");
            }

            return new UpdatePlan(current, version!, UpdateBackup.Read(dir)) { Restore = true };
        }

        public bool Apply(string dir, bool allowAutomatic, bool locked)
        {
            if ((Automatic && (!allowAutomatic || locked)) || InstallerCore.InstalledVersion(dir) != _from)
            {
                return false;
            }

            if (Restore)
            {
                InstallerCore.Install(dir, _files);
            }
            else
            {
                UpdateBackup.Install(dir, _from, _files, Pin);
            }

            return true;
        }
    }
}
