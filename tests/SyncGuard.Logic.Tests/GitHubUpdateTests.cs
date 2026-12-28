using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;
using SyncGuard.Setup;

namespace SyncGuard.Logic.Tests
{
    public static class GitHubUpdateTests
    {
        private static readonly RSA Signer = RSA.Create(2048);
        private static readonly RsaPublicKey Key = new RsaPublicKey(
            Signer.ExportParameters(false).Modulus!, Signer.ExportParameters(false).Exponent!);

        private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

        private static string Entry(string tag, int size = 256)
        {
            return $$"""
                {"tag_name":"{{tag}}","draft":false,"prerelease":false,
                 "assets":[{"name":"SyncGuard.update","size":{{size}},"state":"uploaded","browser_download_url":"https://example.invalid"}]}
                """;
        }

        private static GitHubRelease Release(string version, byte[] bytes) =>
            GitHubRelease.Latest(Utf8(Entry("v" + version, bytes.Length)));

        private static List<KeyValuePair<string, byte[]>> Files(string version) => new()
        {
            new("SyncGuard.dll", Utf8("assembly " + version)),
            new("SyncGuard.pdb", Utf8("symbols " + version)),
            new("Info.json", Utf8("{\"Id\":\"SyncGuard\",\"Version\":\"" + version + "\"}"))
        };

        private static byte[] Signed(string version, string? manifest = null)
        {
            byte[] body = UpdatePackage.Body(version, Files(manifest ?? version));
            return UpdatePackage.Assemble(body, Signer.SignData(body, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));
        }

        private static void Reject<T>(Action action) where T : Exception
        {
            try
            {
                action();
            }
            catch (T)
            {
                return;
            }
            throw new Exception("Expected " + typeof(T).Name);
        }

        private static void WithInstallation(Action<string> test)
        {
            var tmp = Directory.CreateTempSubdirectory("sg-releases-");
            try
            {
                InstallerCore.Install(tmp.FullName, Files("0.8.0"));
                File.WriteAllText(Path.Combine(tmp.FullName, "Settings.xml"),
                    "<Settings><AcceptUpdates>true</AcceptUpdates><Language>test</Language><LockVersion>false</LockVersion></Settings>");
                test(tmp.FullName);
            }
            finally { tmp.Delete(true); }
        }

        public static void TestCanonicalTagsAndReleasePagination()
        {
            string[] rows = { Entry("v0.9.9"), Entry("v0.10.0"), Entry("v1.0.0-rc.1"), Entry("wrong"),
                Entry("v0.9.0/asset"), Entry("v01.0.0"), Entry("v1.0.0.2"), Entry("v1.0"),
                Entry("v1.0.1").Replace("\"draft\":false", "\"draft\":true"),
                Entry("v1.0.2").Replace("\"prerelease\":false", "\"prerelease\":true") };
            var history = GitHubRelease.History(Utf8("[" + string.Join(",", rows) + "]"), out bool more);
            Check.True(!more && history.Count == 2, "hide drafts, previews and malformed tags");
            Check.Equal("0.10.0", history[0].Version, "sort numerically");
            Check.Equal("https://github.com/nikita-voronoy/syncguard-wh40krt/releases/download/v0.10.0/SyncGuard.update",
                history[0].PackageUrl, "ignore asset URLs in GitHub JSON");
            Check.True(GitHubRelease.HistoryUrl(2).EndsWith("&page=2"), "request another page");
            string full = "[" + string.Join(",", Enumerable.Repeat(rows[8], GitHubRelease.PageSize)) + "]";
            Check.True(GitHubRelease.History(Utf8(full), out more).Count == 0 && more, "paginate even if all entries are hidden");
            Reject<InvalidDataException>(() => GitHubRelease.Latest(Utf8(rows[9])));
            Reject<InvalidDataException>(() => GitHubRelease.Latest(new byte[GitHubRelease.MaxJsonBytes + 1]));
        }

        public static void TestAutomaticUpdatesRequireNewerStableSignedAssetAndExplicitOptIn()
        {
            var valid = GitHubRelease.Latest(Utf8(Entry("v0.9.0")));
            Check.True(valid.CanAutoInstall("0.8.0", true, false), "eligible");
            Check.True(!valid.CanAutoInstall("0.9.0", true, false), "same release");
            Check.True(!valid.CanAutoInstall("1.0.0", true, false), "never auto-downgrade");
            Check.True(!valid.CanAutoInstall("0.8.0", true, true), "pinned");
            Check.True(!valid.CanAutoInstall("0.8.0", false, false), "not enabled");
            foreach (string row in new[] { Entry("v0.9.0").Replace("SyncGuard.update", "SyncGuard.zip"),
                Entry("v0.9.0", UpdatePackage.MaxBytes + 1), Entry("v0.9.0", 0), Entry("v0.9.0").Replace("uploaded", "open") })
            {
                Check.True(!GitHubRelease.Latest(Utf8(row)).CanInstall("0.8.0"), "manual install only");
            }
        }

        public static void TestTagManifestLengthAndSignatureAreBoundTogether()
        {
            byte[] bytes = Signed("0.9.0");
            var release = Release("0.9.0", bytes);
            Reject<InvalidDataException>(() => Release("0.9.1", bytes).Verify(bytes, Key));
            byte[] wrong = Signed("0.9.0", "0.9.1");
            Reject<InvalidDataException>(() => Release("0.9.0", wrong).Verify(wrong, Key));
            Reject<InvalidDataException>(() => release.Verify(bytes[..^1], Key));
            bytes[^1] ^= 1;
            Reject<InvalidDataException>(() => release.Verify(bytes, Key));
        }

        public static void TestLegacyZipNeverAutoInstallsOrAcceptsAnotherArchive()
        {
            var release = GitHubRelease.Latest(Utf8(Entry("v0.7.0", LegacyRollback.Size)
                .Replace("SyncGuard.update", LegacyRollback.Name)));
            Check.True(release.CanInstall("0.8.0") && !release.CanInstall("0.6.28"), "only for rollback");
            Check.True(!release.CanAutoInstall("0.6.28", true, false), "never automatic");
            byte[] wrong = new byte[LegacyRollback.Size];
            Reject<InvalidOperationException>(() => UpdatePlan.Download("0.6.28", release, wrong, Key, true));
            Reject<InvalidOperationException>(() => UpdatePlan.Download("0.8.0", release, wrong, Key, true));
            Reject<InvalidDataException>(() => UpdatePlan.Download("0.8.0", release, wrong, Key, false));
        }

        public static void TestManualUpgradeAppliesOnceWithAutomaticUpdatesOff()
        {
            WithInstallation(dir =>
            {
                byte[] bytes = Signed("0.8.2");
                var plan = UpdatePlan.Download("0.8.0", Release("0.8.2", bytes), bytes, Key, automatic: false);
                Check.True(!plan.Pin && plan.Apply(dir, false, false), "manual upgrade can reload without auto-install");
                Check.True(!plan.Apply(dir, false, false), "a second apply cannot replace the backup");
                Check.Equal("0.8.2", InstallerCore.InstalledVersion(dir), "upgraded manifest");
                Check.Equal("0.8.0", UpdateBackup.VersionAt(dir), "original backup retained");
            });
        }

        public static void TestApplyRechecksOptInPinAndExternalInstall()
        {
            WithInstallation(dir =>
            {
                byte[] bytes = Signed("0.9.0");
                var plan = UpdatePlan.Download("0.8.0", Release("0.9.0", bytes), bytes, Key, true);
                Check.True(!plan.Apply(dir, false, false) && !plan.Apply(dir, true, true), "cancelled before installation");
                Check.Equal("0.8.0", InstallerCore.InstalledVersion(dir), "no early changes");
                Check.True(UpdateBackup.VersionAt(dir) == null, "no backup before applying");
                InstallerCore.Install(dir, Files("1.0.0"));
                Check.True(!plan.Apply(dir, true, false), "a newer external installation wins");
                Check.Equal("1.0.0", InstallerCore.InstalledVersion(dir), "not overwritten");
            });
        }

        public static void TestUpdateAndLocalRecoveryPreserveDataAndLockBothChannels()
        {
            WithInstallation(dir =>
            {
                string settings = Path.Combine(dir, "Settings.xml");
                string before = File.ReadAllText(settings);
                byte[] bytes = Signed("0.9.0");
                var release = Release("0.9.0", bytes);
                var plan = UpdatePlan.Download("0.8.0", release, bytes, Key, true);
                File.WriteAllText(Path.Combine(dir, "other.txt"), "kept");
                Check.True(plan.Apply(dir, true, false), "apply verified upgrade");
                Check.Equal(before, File.ReadAllText(settings), "upgrade preserves exact settings");
                Check.True(File.ReadAllBytes(Path.Combine(dir, UpdatePackage.FileName)).SequenceEqual(bytes), "keep peer package");
                Check.Equal("0.8.0", UpdateBackup.VersionAt(dir), "one backup");
                File.WriteAllText(settings, "<Settings/>");
                var restore = UpdatePlan.Previous(dir, "0.9.0");
                Check.True(restore.Pin && restore.Apply(dir, false, true), "local rollback works offline");
                Check.Equal("0.8.0", InstallerCore.InstalledVersion(dir), "old manifest");
                Check.Equal("assembly 0.8.0", File.ReadAllText(Path.Combine(dir, "SyncGuard.dll")), "old mod");
                var root = XElement.Load(settings);
                Check.Equal("test", root.Element("Language")?.Value, "restored setting");
                Check.Equal("true", root.Element("LockVersion")?.Value, "version pinned");
                Check.Equal(false, InstallerCore.AcceptsUpdates(dir), "old copies cannot take a peer update");
                Check.True(!File.Exists(Path.Combine(dir, UpdatePackage.FileName)), "no stale signed package");
                Check.Equal("kept", File.ReadAllText(Path.Combine(dir, "other.txt")), "unrelated file");
            });
        }

        public static void TestManualDowngradeRequiresConsentAndPreservesOriginalSignedCopy()
        {
            WithInstallation(dir =>
            {
                byte[] old = Signed("0.7.9");
                byte[] current = Signed("0.8.0");
                File.WriteAllBytes(Path.Combine(dir, UpdatePackage.FileName), current);
                var release = Release("0.7.9", old);
                Reject<InvalidOperationException>(() => UpdatePlan.Download("0.8.0", release, old, Key, true));
                var plan = UpdatePlan.Download("0.8.0", release, old, Key, false);
                Check.True(plan.Pin && plan.Apply(dir, false, false), "manual downgrade");
                Check.Equal(false, InstallerCore.AcceptsUpdates(dir), "legacy peer updates off");
                Check.True(UpdatePlan.Previous(dir, "0.7.9").Apply(dir, false, true), "back to the newer copy");
                Check.True(File.ReadAllBytes(Path.Combine(dir, UpdatePackage.FileName)).SequenceEqual(current), "restore original package");
            });
        }

        public static void TestMinimalManualInstallationCanUpgradeAndRestore()
        {
            WithInstallation(dir =>
            {
                File.Delete(Path.Combine(dir, "SyncGuard.pdb"));
                File.Delete(Path.Combine(dir, "Settings.xml"));
                UpdateBackup.Install(dir, "0.8.0", Files("0.9.0"), false);
                Check.True(UpdatePlan.Previous(dir, "0.9.0").Apply(dir, false, true), "minimal installation restored");
                Check.True(!File.Exists(Path.Combine(dir, "SyncGuard.pdb")), "no mismatched symbols");
                Check.Equal(false, InstallerCore.AcceptsUpdates(dir), "safe lobby default");
            });
        }

        public static void TestCorruptBackupAndFailedSwapNeverReplaceWorkingFiles()
        {
            WithInstallation(dir =>
            {
                UpdateBackup.Install(dir, "0.8.0", Files("0.9.0"), false);
                Directory.CreateDirectory(Path.Combine(dir, "SyncGuard.dll.old"));
                Reject<IOException>(() => UpdateBackup.Install(dir, "0.9.0", Files("1.0.0"), true));
                Check.Equal("0.9.0", InstallerCore.InstalledVersion(dir), "working files rolled back");
                Check.Equal(true, InstallerCore.AcceptsUpdates(dir), "settings rolled back");
                Check.Equal("0.8.0", UpdateBackup.VersionAt(dir), "earlier backup kept");
                File.WriteAllText(Path.Combine(dir, "PreviousVersion", "SyncGuard.dll"), "damaged");
                Reject<InvalidDataException>(() => UpdatePlan.Previous(dir, "0.9.0"));
                Check.Equal("0.9.0", InstallerCore.InstalledVersion(dir), "no change");
            });
        }
    }
}
