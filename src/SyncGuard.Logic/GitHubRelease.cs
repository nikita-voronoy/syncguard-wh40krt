using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using SyncGuard.Setup;

namespace SyncGuard.Logic
{
    /// <summary>Only canonical stable tags and one of our own fixed asset paths can reach the downloader.</summary>
    public sealed class GitHubRelease
    {
        private const string Repository = "nikita-voronoy/syncguard-wh40krt";
        private const string Api = "https://api.github.com/repos/" + Repository + "/releases";
        private const string Web = "https://github.com/" + Repository + "/releases";
        public const string LatestUrl = Api + "/latest";
        public const int PageSize = 20;
        public const int MaxJsonBytes = 2 * 1024 * 1024;

        private GitHubRelease(string version, int size, bool legacy)
        {
            Version = version;
            Size = size;
            Legacy = legacy;
        }

        public string Version { get; }
        public int Size { get; }
        internal bool Legacy { get; }
        public bool CanInstall(string current) => Size > 0 && (!Legacy || UpdatePackage.IsNewer(current, Version));
        public string PageUrl => Web + "/tag/v" + Version;
        public string PackageUrl => Web + "/download/v" + Version + "/" + (Legacy ? LegacyRollback.Name : UpdatePackage.FileName);

        public static string HistoryUrl(int page)
        {
            if (page < 1)
            {
                throw new ArgumentOutOfRangeException(nameof(page));
            }

            return Api + "?per_page=" + PageSize + "&page=" + page;
        }

        public static GitHubRelease Latest(byte[] data)
        {
            return Parse(Read<Entry>(data)) ?? throw new InvalidDataException("No stable SyncGuard release.");
        }

        public static List<GitHubRelease> History(byte[] data, out bool more)
        {
            Entry[] entries = Read<Entry[]>(data);
            more = entries.Length == PageSize;
            var releases = new List<GitHubRelease>();
            foreach (Entry entry in entries)
            {
                GitHubRelease? release = Parse(entry);
                if (release != null)
                {
                    releases.Add(release);
                }
            }

            releases.Sort((a, b) => new Version(b.Version).CompareTo(new Version(a.Version)));
            return releases;
        }

        // No URLs, filenames, release notes or executable commands are taken from the feed.
        private static GitHubRelease? Parse(Entry? entry)
        {
            if (entry == null || entry.Draft || entry.Prerelease || entry.Tag == null
                || !entry.Tag.StartsWith("v", StringComparison.Ordinal)
                || !System.Version.TryParse(entry.Tag.Substring(1), out Version? version)
                || version == null || version.Build < 0 || version.Revision >= 0 || "v" + version != entry.Tag)
            {
                return null;
            }

            int size = 0;
            bool legacy = false;
            foreach (Asset? asset in entry.Assets ?? Array.Empty<Asset>())
            {
                if (asset?.State != "uploaded")
                {
                    continue;
                }
                if (asset.Name == LegacyRollback.Name && asset.Size == LegacyRollback.Size
                    && entry.Tag == "v" + LegacyRollback.Version)
                {
                    legacy = true;
                }
                if (asset.Name == UpdatePackage.FileName
                    && asset.Size > 0 && asset.Size <= UpdatePackage.MaxBytes)
                {
                    size = (int)asset.Size;
                }
            }

            return legacy && size == 0
                ? new GitHubRelease(version.ToString(), LegacyRollback.Size, true)
                : new GitHubRelease(version.ToString(), size, false);
        }

        public bool CanAutoInstall(string current, bool enabled, bool pinned)
        {
            return enabled && !pinned && !Legacy && CanInstall(current) && UpdatePackage.IsNewer(Version, current);
        }

        /// <summary>Bind the signature and the embedded manifest to the exact tag the player selected.</summary>
        public UpdatePackage Verify(byte[] data, RsaPublicKey key)
        {
            if (Legacy || Size == 0 || data.Length != Size)
            {
                throw new InvalidDataException("Incomplete update.");
            }

            UpdatePackage? package = UpdatePackage.Open(data, key, out string problem);
            if (package == null)
            {
                throw new InvalidDataException(problem);
            }

            if (package.Version != Version
                || InstallerCore.ReadVersion(Encoding.UTF8.GetString(package.Content[2].Value)) != Version)
            {
                throw new InvalidDataException("The GitHub tag, signed version and manifest must agree.");
            }

            return package;
        }

        private static T Read<T>(byte[] data) where T : class
        {
            if (data.Length == 0 || data.Length > MaxJsonBytes)
            {
                throw new InvalidDataException("Invalid release response size.");
            }

            using (var stream = new MemoryStream(data, false))
            {
                return new DataContractJsonSerializer(typeof(T)).ReadObject(stream) as T
                    ?? throw new InvalidDataException("Missing release data.");
            }
        }

        [DataContract]
        private sealed class Entry
        {
            [DataMember(Name = "tag_name")] public string? Tag { get; set; }
            [DataMember(Name = "draft", IsRequired = true)] public bool Draft { get; set; }
            [DataMember(Name = "prerelease", IsRequired = true)] public bool Prerelease { get; set; }
            [DataMember(Name = "assets")] public Asset[]? Assets { get; set; }
        }

        [DataContract]
        private sealed class Asset
        {
            [DataMember(Name = "name")] public string? Name { get; set; }
            [DataMember(Name = "state")] public string? State { get; set; }
            [DataMember(Name = "size")] public long Size { get; set; }
        }
    }
}
