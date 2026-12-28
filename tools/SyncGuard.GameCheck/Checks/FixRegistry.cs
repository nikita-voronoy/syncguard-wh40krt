using System;
using System.Collections.Generic;
using System.Reflection;

internal static partial class Program
{
    private static void FixRegistry(Assembly mod)
    {
        Console.WriteLine("fix registration and agreement");
        const BindingFlags allStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
        Type registry = mod.GetType("SyncGuard.Fixes.FixRegistry", true);
        Type fix = mod.GetType("SyncGuard.Fixes.Fix", true);
        var entries = (object[])registry.GetField("All", allStatic).GetValue(null);
        PropertyInfo installed = fix.GetProperty("Installed");
        PropertyInfo settings = mod.GetType("SyncGuard.Main", true).GetProperty("Settings", allStatic);
        object original = settings.GetValue(null);
        Type options = settings.PropertyType;

        List<string> Available(string method) => (List<string>)registry.GetMethod(method).Invoke(null, null);
        string IdOf(string name) => (string)mod.GetType("SyncGuard.Fixes." + name, true).GetField("Id").GetRawConstantValue();

        // Model successful installation without touching Harmony. Restore the original
        // settings object so the rest of the checks exercise the mod's real defaults.
        var ids = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (object entry in entries)
            {
                string id = (string)fix.GetProperty("Id").GetValue(entry);
                var install = (Delegate)fix.GetProperty("Install").GetValue(entry);
                var activate = (Delegate)fix.GetProperty("SetActive").GetValue(entry);
                Type owner = install.Method.DeclaringType;
                Expect(ids.Add(id) && owner == activate.Method.DeclaringType
                    && (string)owner.GetField("Id").GetRawConstantValue() == id, "consistent binding for " + id);
                installed.SetValue(entry, true);
            }

            object custom = Activator.CreateInstance(options);
            settings.SetValue(null, custom);
            List<string> shared = Available("Offered");
            List<string> local = Available("LocalRepairs");
            string frame = IdOf("FrameIsolationFix");
            string bundle = IdOf("BundleRaceFix");
            string combat = IdOf("SpaceCombatSkipFix");
            Expect(shared.Contains(frame) && !local.Contains(frame) && local.Contains(bundle) && !shared.Contains(bundle),
                "shared and local switches use separate lists");
            Expect(!shared.Contains(combat), "space combat requires an opt-in");
            options.GetField("AskSkipSpaceCombat").SetValue(custom, true);
            Expect(Available("Offered").Contains(combat), "delegates read the current settings");
            options.GetField("Fixes").SetValue(custom, false);
            Expect(Available("Offered").Count == 0 && Available("LocalRepairs").Count == 0,
                "the master switch disables both kinds of fix");
        }
        finally
        {
            settings.SetValue(null, original);
            foreach (object entry in entries)
            {
                installed.SetValue(entry, false);
            }
        }

        Func<bool> enabled = () => true;
        Action<bool> fail = _ => throw new InvalidOperationException("simulated failure");
        object broken = Activator.CreateInstance(fix, "test/1", "test", enabled, enabled, fail, false);
        installed.SetValue(broken, true);
        registry.GetMethod("Apply", allStatic).Invoke(null, new object[] { broken, true });
        object reason = registry.GetMethod("ExplainStatus", allStatic).Invoke(null, new object[] { broken, true, true });
        Expect(!(bool)fix.GetProperty("Active").GetValue(broken) && (string)reason == " (activation failed)",
            "a failed activation is distinct from missing peer agreement");
    }
}
