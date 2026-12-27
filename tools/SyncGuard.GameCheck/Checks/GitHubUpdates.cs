using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using HarmonyLib;

internal static partial class Program
{
    private static bool _reloadReady;
    private static Action<string> _reloadAttempt;

    private static bool SimulateReloadReady(ref bool __result)
    {
        __result = _reloadReady;
        return false;
    }

    private static bool CaptureReload(string __0, ref bool __result)
    {
        _reloadAttempt(__0);
        __result = true;
        return false;
    }

    private static void GitHubUpdates(Assembly mod)
    {
        Console.WriteLine("updates: applying a verified plan on the game thread");
        Type main = mod.GetType("SyncGuard.Main", true);
        Type updates = mod.GetType("SyncGuard.Net.GitHubUpdates", true);
        Type hot = mod.GetType("SyncGuard.Core.HotReload", true);
        Type plan = mod.GetType("SyncGuard.Logic.UpdatePlan", true);
        FieldInfo saveFailed = AccessTools.Field(mod.GetType("SyncGuard.Core.SettingsMenu", true), "_saveFailed");
        FieldInfo failed = AccessTools.Field(hot, "_failed");
        PropertyInfo available = hot.GetProperty("Available");
        PropertyInfo settings = AccessTools.Property(main, "Settings");
        PropertyInfo path = AccessTools.Property(main, "ModPath");
        PropertyInfo version = AccessTools.Property(main, "Version");
        PropertyInfo pending = updates.GetProperty("Pending");
        object original = settings.GetValue(null);
        object originalPath = path.GetValue(null);
        object originalVersion = version.GetValue(null);
        object options = Activator.CreateInstance(settings.PropertyType);
        void Set(string name, bool value) => settings.PropertyType.GetField(name).SetValue(options, value);
        bool Poll() => (bool)updates.GetMethod("Poll").Invoke(null, null);
        bool TryReload() => (bool)AccessTools.Method(updates, "TryHotReload").Invoke(null, null);
        void Cancel() => updates.GetMethod("Cancel").Invoke(null, null);

        const string current = "1.2.3", next = "1.2.4";
        string folder = Path.Combine(Path.GetTempPath(), "SyncGuard.GameCheck-" + Guid.NewGuid().ToString("N"));
        string backup = Path.Combine(folder, "PreviousVersion");
        string info = Path.Combine(folder, "Info.json");
        string dll = Path.Combine(folder, "SyncGuard.dll");
        string Manifest(string v) => "{\"Version\":\"" + v + "\"}";
        int attempts = 0;
        bool Untouched() => attempts == 0 && File.ReadAllText(dll) == current && !Directory.Exists(backup);

        // Start at the verification boundary. These bytes are markers, never loaded as code.
        object Queue(string target, bool automatic)
        {
            var files = new List<KeyValuePair<string, byte[]>>
            {
                new("Info.json", Encoding.UTF8.GetBytes(Manifest(target))),
                new("SyncGuard.dll", Encoding.UTF8.GetBytes(target))
            };
            var ctor = AccessTools.Constructor(plan, new[] { typeof(string), typeof(string), files.GetType() });
            object item = ctor.Invoke(new object[] { current, target, files });
            plan.GetProperty("Automatic").SetValue(item, automatic);
            AccessTools.Field(updates, "_automatic").SetValue(null, automatic);
            pending.SetValue(null, item);
            return item;
        }

        var harmony = new Harmony("SyncGuard.GameCheck.GitHubUpdates");
        Directory.CreateDirectory(folder);
        try
        {
            // No Unity clock, network or UMM reload. Apply and the backup run against real files.
            harmony.Patch(AccessTools.PropertyGetter(hot, "Ready"),
                prefix: new HarmonyMethod(typeof(Program), nameof(SimulateReloadReady)));
            harmony.Patch(AccessTools.Method(hot, "ReloadInstalled"),
                prefix: new HarmonyMethod(typeof(Program), nameof(CaptureReload)));
            path.SetValue(null, folder);
            version.SetValue(null, current);
            settings.SetValue(null, options);
            AccessTools.Field(updates, "_started").SetValue(null, true);
            AccessTools.Field(updates, "_checked").SetValue(null, true);
            available.SetValue(null, true);
            Set("InstallGitHub", true);
            Set("CheckGitHub", true);
            File.WriteAllText(info, Manifest(current));
            File.WriteAllText(dll, current);
            _reloadAttempt = target =>
            {
                attempts++;
                Expect(target == next && pending.GetValue(null) == null && File.ReadAllText(dll) == next
                    && File.ReadAllText(info) == Manifest(next) && File.ReadAllText(Path.Combine(backup, "SyncGuard.dll")) == current,
                    "the file swap, backup and clearing the plan precede the call to UMM");
            };

            object waiting = Queue(next, true);
            Expect(!Poll() && pending.GetValue(null) == waiting && Untouched(), "busy sessions defer even the disk swap");
            _reloadReady = true;
            Set("HotReload", false);
            Expect(!Poll() && pending.GetValue(null) == waiting && Untouched(), "disabling hot reload keeps the plan for exit");
            Set("HotReload", true);
            available.SetValue(null, false);
            Expect(!Poll() && pending.GetValue(null) == waiting && Untouched(), "an unavailable UMM reload defers installation");
            available.SetValue(null, true);
            failed.SetValue(null, true);
            Expect(!Poll() && pending.GetValue(null) == waiting && Untouched(), "a failed reload cannot trigger another swap");
            failed.SetValue(null, false);
            saveFailed.SetValue(null, true);
            Expect(!Poll() && Untouched(), "unsaved preferences block installation");
            saveFailed.SetValue(null, false);
            Cancel();
            Expect(!Poll() && pending.GetValue(null) == null && Untouched(), "a cancelled plan stays cancelled");

            foreach (string option in new[] { "CheckGitHub", "InstallGitHub", "LockVersion" })
            {
                bool locked = option == "LockVersion";
                Set(option, locked);
                Queue(next, true);
                Expect(!TryReload() && Untouched(), option + " prevents applying an unauthorized automatic plan");
                Queue(next, true);
                Expect(!Poll() && pending.GetValue(null) == null && Untouched(), option + " cancels a pending automatic upgrade");
                Set(option, !locked);
            }

            object rollback = Queue("1.2.2", false);
            Expect(!Poll() && pending.GetValue(null) == rollback && Untouched(), "manual rollback waits for exit");
            Cancel();
            File.WriteAllText(info, Manifest("1.2.5"));
            Queue(next, false);
            Expect(!Poll() && pending.GetValue(null) == null && Untouched() && File.ReadAllText(info) == Manifest("1.2.5"),
                "an external upgrade invalidates the stale plan without replacing its files");
            File.WriteAllText(info, Manifest(current));

            _reloadReady = false;
            waiting = Queue(next, true);
            Expect(!Poll() && pending.GetValue(null) == waiting && Untouched(), "the verified plan survives until the session ends");
            _reloadReady = true;
            Expect(Poll() && attempts == 1, "the first safe poll hands control to the newly installed version");
            Expect(!Poll() && attempts == 1 && pending.GetValue(null) == null, "later polls cannot repeat the installation");
            version.SetValue(null, next);
            updates.GetMethod("Restore").Invoke(null, null);
            object restore = pending.GetValue(null);
            Expect(restore != null && !Poll() && pending.GetValue(null) == restore && attempts == 1 && File.ReadAllText(dll) == next,
                "a verified backup restore waits for exit without touching the running version");
        }
        finally
        {
            harmony.UnpatchAll(harmony.Id);
            Cancel();
            AccessTools.Field(updates, "_started").SetValue(null, false);
            AccessTools.Field(updates, "_checked").SetValue(null, false);
            saveFailed.SetValue(null, false);
            failed.SetValue(null, false);
            available.SetValue(null, false);
            path.SetValue(null, originalPath);
            version.SetValue(null, originalVersion);
            settings.SetValue(null, original);
            _reloadReady = false;
            _reloadAttempt = null;
            Directory.Delete(folder, recursive: true);
        }
    }
}
