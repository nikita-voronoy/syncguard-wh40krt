using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using SyncGuard.Setup;

namespace SyncGuard.Logic.Tests
{
    /// <summary>The installer's file operations, run against throw-away folders.</summary>
    public static class InstallerTests
    {
        public static void TestPathsFollowTheGameLayout()
        {
            string localLow = Path.Combine("C:", "Users", "u", "AppData", "LocalLow");
            string data = InstallerCore.GameDataDir(localLow);
            Check.Equal(Path.Combine(localLow, "Owlcat Games", "Warhammer 40000 Rogue Trader"), data, "game data folder");
            Check.Equal(Path.Combine(data, "UnityModManager", "SyncGuard"), InstallerCore.TargetDir(data), "mod folder");
        }

        public static void TestReadsVersionFromInfoJson()
        {
            Check.Equal<string?>("0.2.0", InstallerCore.ReadVersion("{\n  \"Id\": \"SyncGuard\",\n  \"Version\": \"0.2.0\",\n  \"ManagerVersion\": \"0.25.0\"\n}"), "indented");
            Check.Equal<string?>("1.10.3", InstallerCore.ReadVersion("{\"ManagerVersion\":\"0.25.0\",\"Version\":\"1.10.3\"}"), "manager version first");
            Check.Equal<string?>(null, InstallerCore.ReadVersion("{\"Id\":\"SyncGuard\"}"), "no version");
            Check.Equal<string?>(null, InstallerCore.ReadVersion(null), "no text");
        }

        public static void TestFreshInstallWritesExactlyThePayload()
        {
            using (var temp = new TempDir())
            {
                string target = Path.Combine(temp.Path, "UnityModManager", "SyncGuard");
                Check.Equal<string?>(null, InstallerCore.InstalledVersion(target), "version before");

                InstallerCore.Install(target, Payload("1.0.0"));

                Check.Equal<string?>("1.0.0", InstallerCore.InstalledVersion(target), "version after");
                Check.Equal("Info.json,SyncGuard.dll,SyncGuard.pdb", Names(target), "files");
                Check.Equal("dll 1.0.0", File.ReadAllText(Path.Combine(target, "SyncGuard.dll")), "dll content");
            }
        }

        public static void TestUpdateReplacesThePayloadAndKeepsEverythingElse()
        {
            using (var temp = new TempDir())
            {
                string target = Path.Combine(temp.Path, "SyncGuard");
                InstallerCore.Install(target, Payload("1.0.0"));
                File.WriteAllText(Path.Combine(target, "Settings.xml"), "the player's settings");
                File.WriteAllText(Path.Combine(target, "notes.txt"), "not ours");
                File.WriteAllText(Path.Combine(target, "SyncGuard.dll.4711.cache"), "copy of the old dll");
                File.WriteAllText(Path.Combine(target, "SyncGuard.dll.4711.cache.pdb"), "copy of the old pdb");

                InstallerCore.Install(target, Payload("1.1.0"));

                Check.Equal<string?>("1.1.0", InstallerCore.InstalledVersion(target), "version");
                Check.Equal("dll 1.1.0", File.ReadAllText(Path.Combine(target, "SyncGuard.dll")), "dll content");
                Check.Equal("pdb 1.1.0", File.ReadAllText(Path.Combine(target, "SyncGuard.pdb")), "pdb content");
                Check.Equal("the player's settings", File.ReadAllText(Path.Combine(target, "Settings.xml")), "settings");
                // No temporary files, and no stale copy the mod manager could load instead of the new dll.
                Check.Equal("Info.json,Settings.xml,SyncGuard.dll,SyncGuard.pdb,notes.txt", Names(target), "files");
            }
        }

        public static void TestFailureWhileWritingLeavesThePreviousVersion()
        {
            using (var temp = new TempDir())
            {
                string target = Path.Combine(temp.Path, "SyncGuard");
                InstallerCore.Install(target, Payload("1.0.0"));
                // The second file of the payload cannot be written: its temporary name is taken by a folder.
                Directory.CreateDirectory(Path.Combine(target, "Info.json.new"));

                Check.True(Throws(() => InstallerCore.Install(target, Payload("1.1.0"))), "the failure must be reported");

                Check.Equal<string?>("1.0.0", InstallerCore.InstalledVersion(target), "version");
                Check.Equal("dll 1.0.0", File.ReadAllText(Path.Combine(target, "SyncGuard.dll")), "dll content");
                Check.Equal("Info.json,Info.json.new,SyncGuard.dll,SyncGuard.pdb", Names(target), "files");
            }
        }

        public static void TestFailureWhileSwappingRestoresThePreviousVersion()
        {
            using (var temp = new TempDir())
            {
                string target = Path.Combine(temp.Path, "SyncGuard");
                InstallerCore.Install(target, Payload("1.0.0"));
                // The first file is swapped, then the second cannot be moved aside: a folder is in the way.
                Directory.CreateDirectory(Path.Combine(target, "Info.json.old"));

                Check.True(Throws(() => InstallerCore.Install(target, Payload("1.1.0"))), "the failure must be reported");

                Check.Equal<string?>("1.0.0", InstallerCore.InstalledVersion(target), "version");
                Check.Equal("dll 1.0.0", File.ReadAllText(Path.Combine(target, "SyncGuard.dll")), "dll content");
                Check.Equal("pdb 1.0.0", File.ReadAllText(Path.Combine(target, "SyncGuard.pdb")), "pdb content");
                Check.Equal("Info.json,Info.json.old,SyncGuard.dll,SyncGuard.pdb", Names(target), "files");
            }
        }

        public static void TestFailedFirstInstallLeavesNoHalfInstalledMod()
        {
            using (var temp = new TempDir())
            {
                string target = Path.Combine(temp.Path, "SyncGuard");
                // The dll gets into place, then Info.json cannot: a folder has its name.
                Directory.CreateDirectory(Path.Combine(target, "Info.json"));

                Check.True(Throws(() => InstallerCore.Install(target, Payload("1.0.0"))), "the failure must be reported");

                Check.Equal("Info.json", Names(target), "files");
            }
        }

        public static void TestUninstallRemovesTheModAndItsFolder()
        {
            using (var temp = new TempDir())
            {
                string mods = Path.Combine(temp.Path, "UnityModManager");
                string target = Path.Combine(mods, "SyncGuard");
                InstallerCore.Install(target, Payload("1.0.0"));
                File.WriteAllText(Path.Combine(target, "Settings.xml"), "settings");
                File.WriteAllText(Path.Combine(target, "SyncGuard.dll.4711.cache"), "copy");
                File.WriteAllText(Path.Combine(target, "SyncGuard.dll.4711.cache.pdb"), "copy");
                File.WriteAllText(Path.Combine(target, "SyncGuard.dll.old"), "left by an interrupted update");

                List<string> left = InstallerCore.Uninstall(target);

                Check.Equal(0, left.Count, "nothing may be left");
                Check.True(!Directory.Exists(target), "the mod folder must be gone");
                Check.True(Directory.Exists(mods), "the folder of all mods must stay");
            }
        }

        public static void TestUninstallKeepsWhatIsNotItsOwn()
        {
            using (var temp = new TempDir())
            {
                string target = Path.Combine(temp.Path, "SyncGuard");
                InstallerCore.Install(target, Payload("1.0.0"));
                File.WriteAllText(Path.Combine(target, "notes.txt"), "not ours");
                Directory.CreateDirectory(Path.Combine(target, "Stuff"));

                List<string> left = InstallerCore.Uninstall(target);
                left.Sort(StringComparer.Ordinal);

                Check.Equal("Stuff,notes.txt", string.Join(",", left), "reported leftovers");
                Check.Equal("Stuff,notes.txt", Names(target), "files");
                Check.Equal<string?>(null, InstallerCore.InstalledVersion(target), "the mod itself must be gone");
            }
        }

        public static void TestUninstallWhenNothingIsInstalled()
        {
            using (var temp = new TempDir())
            {
                Check.Equal(0, InstallerCore.Uninstall(Path.Combine(temp.Path, "SyncGuard")).Count, "nothing to report");
            }
        }

        private static List<KeyValuePair<string, byte[]>> Payload(string version)
        {
            var files = new List<KeyValuePair<string, byte[]>>();
            foreach (string name in InstallerCore.PayloadFiles)
            {
                string text = name == "Info.json"
                    ? "{\"Id\":\"SyncGuard\",\"Version\":\"" + version + "\"}"
                    : name.Substring(name.Length - 3) + " " + version;
                files.Add(new KeyValuePair<string, byte[]>(name, Encoding.UTF8.GetBytes(text)));
            }

            return files;
        }

        private static string Names(string directory)
        {
            var names = new List<string>();
            foreach (string entry in Directory.GetFileSystemEntries(directory))
            {
                names.Add(Path.GetFileName(entry));
            }

            names.Sort(StringComparer.Ordinal);
            return string.Join(",", names);
        }

        private static bool Throws(Action action)
        {
            try
            {
                action();
                return false;
            }
            catch (Exception)
            {
                return true;
            }
        }

        private sealed class TempDir : IDisposable
        {
            public TempDir()
            {
                Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "syncguard-tests-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(Path);
            }

            public string Path { get; }

            public void Dispose()
            {
                try
                {
                    Directory.Delete(Path, recursive: true);
                }
                catch (IOException)
                {
                    // A leftover in the temporary folder is not worth failing a test for.
                }
            }
        }

        public static void TestOnlyAModThatReloadsItselfIsUpdatedWhileTheGameRuns()
        {
            Check.True(InstallerCore.ReloadsItself("0.6.3"), "the first version that reloads itself");
            Check.True(InstallerCore.ReloadsItself("0.7.0"), "a later one");
            Check.True(InstallerCore.ReloadsItself("1.0"), "two-part versions");
            Check.True(!InstallerCore.ReloadsItself("0.6.2"), "the one before needs the game closed");
            Check.True(!InstallerCore.ReloadsItself("0.5.1"), "older ones too");
            Check.True(!InstallerCore.ReloadsItself(null), "nothing installed");
            Check.True(!InstallerCore.ReloadsItself("?"), "an unreadable version is not trusted");
        }

        public static void TestTheChoiceAboutUpdatesIsWrittenIntoTheSettingsAndNothingElseIsTouched()
        {
            string dir = Path.Combine(Path.GetTempPath(), "syncguard-settings-" + Guid.NewGuid().ToString("N"));
            try
            {
                Check.Equal<bool?>(null, InstallerCore.AcceptsUpdates(dir), "no folder, no choice");

                InstallerCore.SetAcceptUpdates(dir, true);
                Check.Equal<bool?>(true, InstallerCore.AcceptsUpdates(dir), "a settings file is made if there is none");
                Check.True(File.ReadAllText(Path.Combine(dir, "Settings.xml")).StartsWith("<?xml", StringComparison.Ordinal), "and it is the mod manager's XML");

                const string written =
                    "<?xml version=\"1.0\" encoding=\"utf-8\"?>\r\n<Settings xmlns:xsd=\"http://www.w3.org/2001/XMLSchema\">\r\n"
                    + "  <Fixes>true</Fixes>\r\n  <KeepReports>10</KeepReports>\r\n</Settings>";
                File.WriteAllText(Path.Combine(dir, "Settings.xml"), written);
                Check.Equal<bool?>(null, InstallerCore.AcceptsUpdates(dir), "a file from an older version says nothing");

                InstallerCore.SetAcceptUpdates(dir, true);
                string text = File.ReadAllText(Path.Combine(dir, "Settings.xml"));
                Check.Equal<bool?>(true, InstallerCore.AcceptsUpdates(dir), "added");
                Check.True(text.Contains("<KeepReports>10</KeepReports>") && text.Contains("<Fixes>true</Fixes>"), "the other settings are as they were");
                Check.True(text.TrimEnd().EndsWith("</Settings>", StringComparison.Ordinal), "still one document");

                InstallerCore.SetAcceptUpdates(dir, false);
                text = File.ReadAllText(Path.Combine(dir, "Settings.xml"));
                Check.Equal<bool?>(false, InstallerCore.AcceptsUpdates(dir), "changed in place");
                Check.Equal(1, System.Text.RegularExpressions.Regex.Matches(text, "<AcceptUpdates>").Count, "not written twice");
            }
            finally
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, true);
                }
            }
        }

        public static void TestAnUpdatePackageOfAnotherBuildDoesNotStay()
        {
            string dir = Path.Combine(Path.GetTempPath(), "syncguard-package-" + Guid.NewGuid().ToString("N"));
            try
            {
                var withPackage = new List<KeyValuePair<string, byte[]>>
                {
                    new KeyValuePair<string, byte[]>("SyncGuard.dll", new byte[] { 1 }),
                    new KeyValuePair<string, byte[]>("Info.json", new byte[] { 2 }),
                    new KeyValuePair<string, byte[]>("SyncGuard.pdb", new byte[] { 3 }),
                    new KeyValuePair<string, byte[]>("SyncGuard.update", new byte[] { 4 }),
                };
                InstallerCore.Install(dir, withPackage);
                Check.True(File.Exists(Path.Combine(dir, "SyncGuard.update")), "a build with a package brings it");

                withPackage.RemoveAt(3);
                InstallerCore.Install(dir, withPackage);
                Check.True(!File.Exists(Path.Combine(dir, "SyncGuard.update")), "a build without one removes the old one: it belongs to another DLL");

                withPackage.Add(new KeyValuePair<string, byte[]>("SyncGuard.update", new byte[] { 5 }));
                InstallerCore.Install(dir, withPackage);
                InstallerCore.Uninstall(dir);
                Check.True(!Directory.Exists(dir), "uninstalling takes the package along");
            }
            finally
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, true);
                }
            }
        }
    }
}
