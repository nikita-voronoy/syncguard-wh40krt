using System;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;

internal static partial class Program
{
    private static void SettingsMenu(Assembly mod, bool nexus)
    {
        Console.WriteLine("settings: UMM callbacks and Settings.xml");
        const BindingFlags allStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Type settings = mod.GetType("SyncGuard.Core.Settings", true);
        Type menu = mod.GetType("SyncGuard.Core.SettingsMenu", true);
        PropertyInfo current = mod.GetType("SyncGuard.Main", true).GetProperty("Settings", allStatic);
        FieldInfo skip = settings.GetField("AskSkipSpaceCombat");
        FieldInfo revision = settings.GetField("SettingsRevision");
        MethodInfo read = settings.GetMethod("Read", allStatic);
        MethodInfo saveChanges = menu.GetMethod("SaveChanges", allStatic);
        MethodInfo upgrade = settings.GetMethod("Upgrade", Type.EmptyTypes);
        Expect(!(bool)skip.GetValue(Activator.CreateInstance(settings)), "fresh settings leave the space battle prompt off");

        // Use the game's UMM types without running its manager or requiring a Unity GUI context.
        // Keep UMM's dnlib.dll beside UnityModManager.dll for the XML serializer's type inspection.
        Type modSettings = settings.BaseType;
        Type entryType = modSettings.DeclaringType.GetNestedType("ModEntry");
        MethodInfo load = modSettings.GetMethod("Load", new[] { entryType }).MakeGenericMethod(settings);
        object entry = FormatterServices.GetUninitializedObject(entryType);
        object original = current.GetValue(null);
        string folder = Path.Combine(Path.GetTempPath(), "SyncGuard.GameCheck-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            entryType.GetField("Path").SetValue(entry, folder);
            string file = Path.Combine(folder, "Settings.xml");
            object[] args = { entry };
            foreach (int old in new[] { 0, 1 })
            {
                // Early files had no revision field. Explicit opt-outs must survive both upgrade paths.
                File.WriteAllText(file, "<Settings>"
                    + (old == 0 ? "" : "<SettingsRevision>1</SettingsRevision>")
                    + "<AskSkipSpaceCombat>true</AskSkipSpaceCombat><AutoResync>false</AutoResync>"
                    + "<ShareSaves>false</ShareSaves><RejoinWaitSeconds>37</RejoinWaitSeconds></Settings>");
                object legacy = read.Invoke(null, args);
                Expect((int)revision.GetValue(legacy) == old && (bool)skip.GetValue(legacy),
                    "reads the legacy prompt flag from revision " + old);
                Expect((bool)upgrade.Invoke(legacy, null) && (int)revision.GetValue(legacy) == 2 && !(bool)skip.GetValue(legacy),
                    "revision " + old + " switches off the legacy prompt and requests a save");
                Expect(!(bool)settings.GetField("AutoResync").GetValue(legacy)
                    && !(bool)settings.GetField("ShareSaves").GetValue(legacy)
                    && (int)settings.GetField("RejoinWaitSeconds").GetValue(legacy) == 37,
                    "revision " + old + " preserves recovery, sharing and reconnect preferences");
                current.SetValue(null, legacy);
            }

            menu.GetMethod("Bind", allStatic).Invoke(null, args);
            var draw = (Delegate)entryType.GetField("OnGUI").GetValue(entry);
            var save = (Delegate)entryType.GetField("OnSaveGUI").GetValue(entry);
            Expect(draw != null && save != null, "UMM gets both a settings panel and a save callback");
            if (save == null)
            {
                return;
            }

            File.Delete(file);
            saveChanges.Invoke(null, args);
            Expect(File.Exists(file), "the UMM save callback creates Settings.xml in the mod directory");
            object migrated = load.Invoke(null, args);
            Expect((int)revision.GetValue(migrated) == 2 && !(bool)skip.GetValue(migrated),
                "UMM reads the migrated file with the battle prompt disabled");

            FieldInfo checkReleases = settings.GetField("CheckGitHub");
            FieldInfo install = settings.GetField("InstallGitHub");
            FieldInfo pin = settings.GetField("LockVersion");
            FieldInfo send = settings.GetField("SendToHost");
            Expect((bool)send.GetValue(migrated) == !nexus, "missing settings inherit the edition's sharing defaults");
            send.SetValue(current.GetValue(null), nexus);
            if (!nexus)
            {
                Expect((bool)checkReleases.GetValue(migrated) && !(bool)install.GetValue(migrated)
                    && !(bool)pin.GetValue(migrated), "legacy settings enable checks but never grant installation consent");
                install.SetValue(current.GetValue(null), true);
                pin.SetValue(current.GetValue(null), true);
                Type updates = mod.GetType("SyncGuard.Net.GitHubUpdates", true);
                Expect(!(bool)updates.GetProperty("AllowPeers").GetValue(null), "the version lock blocks lobby packages");
            }

            // Exercise replacing the file after an explicit opt-in, then simulate another launch.
            skip.SetValue(current.GetValue(null), true);
            saveChanges.Invoke(null, args);
            object saved = load.Invoke(null, args);
            Expect((int)revision.GetValue(saved) == 2 && !(bool)upgrade.Invoke(saved, null) && (bool)skip.GetValue(saved)
                && !(bool)settings.GetField("AutoResync").GetValue(saved)
                && !(bool)settings.GetField("ShareSaves").GetValue(saved)
                && (int)settings.GetField("RejoinWaitSeconds").GetValue(saved) == 37,
                "UMM round-trip preserves an explicit opt-in and leaves other preferences intact");
            Expect((bool)send.GetValue(saved) == nexus, "UMM preserves explicit report sharing preferences");
            if (!nexus)
            {
                Expect((bool)install.GetValue(saved) && (bool)pin.GetValue(saved), "UMM saves GitHub opt-in and lock independently");
                Type release = mod.GetType("SyncGuard.Logic.GitHubRelease", true);
                byte[] json = System.Text.Encoding.UTF8.GetBytes("{\"tag_name\":\"v1.2.3\",\"draft\":false,\"prerelease\":false,"
                    + "\"assets\":[{\"name\":\"SyncGuard.update\",\"state\":\"uploaded\",\"size\":512}]}");
                object latest = release.GetMethod("Latest").Invoke(null, new object[] { json });
                Expect((string)release.GetProperty("Version").GetValue(latest) == "1.2.3"
                    && (bool)release.GetMethod("CanAutoInstall").Invoke(latest, new object[] { "1.2.2", true, false }),
                    "the game runtime can read a stable GitHub release and its signed asset metadata");
            }
            Expect(Directory.GetFiles(folder).Length == 1, "replacing Settings.xml leaves no temporary files");
            string external = "<Settings><AcceptUpdates>false</AcceptUpdates></Settings>";
            File.WriteAllText(file, external);
            save.DynamicInvoke(args);
            Expect(File.ReadAllText(file) == external, "UMM closing or reloading a clean panel preserves installer changes");
            foreach (string invalid in new[] { "<Settings>", "<Settings xmlns:xsi='http://www.w3.org/2001/XMLSchema-instance' xsi:nil='true'/>" })
            {
                File.WriteAllText(file, invalid);
                bool rejected = false;
                try
                {
                    read.Invoke(null, args);
                }
                catch (TargetInvocationException ex)
                {
                    rejected = ex.InnerException is InvalidOperationException || ex.InnerException is InvalidDataException;
                }
                Expect(rejected && File.ReadAllText(file) == invalid, "invalid or nil XML is detected and remains untouched");
            }

            menu.GetMethod("ReadOnly", allStatic).Invoke(null, args);
            Expect(entryType.GetField("OnGUI").GetValue(entry) != null && entryType.GetField("OnSaveGUI").GetValue(entry) == null,
                "a read failure keeps the menu notice but disables automatic writes");
        }
        finally
        {
            current.SetValue(null, original);
            Directory.Delete(folder, recursive: true);
        }
    }
}
