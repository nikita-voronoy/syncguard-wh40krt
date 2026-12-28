using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

internal static partial class Program
{
    private static void RecorderHooks(Assembly mod)
    {
        Console.WriteLine("diagnostics: recorder hooks");
        Type hooks = mod.GetType("SyncGuard.Diagnostics.RecorderHooks", true);
        MethodInfo install = hooks.GetMethod("Install");
        PropertyInfo installed = hooks.GetProperty("Installed");
        int wanted = (int)hooks.GetField("Wanted").GetRawConstantValue();
        install.Invoke(null, null);
        int count = (int)installed.GetValue(null);
        Expect(count == wanted, "recorder listening points " + count + "/" + wanted);

        // Look at the actual patches as well as the counter. A failure in a later
        // patch can cause SafePatcher to roll earlier ones back.
        var callbacks = new List<string>();
        foreach (MethodBase method in Harmony.GetAllPatchedMethods())
        {
            Patches info = Harmony.GetPatchInfo(method);
            foreach (Patch patch in info.Prefixes.Concat(info.Postfixes).Concat(info.Finalizers))
            {
                if (patch.PatchMethod.DeclaringType == hooks)
                {
                    callbacks.Add(patch.PatchMethod.Name);
                }
            }
        }
        string[] expected =
        {
            "AfterDraw", "BeforeGuid", "FinallyGuid", "AfterGuid", "BeforeAttach", "AfterAttach",
            "BeforeDetach", "AfterAddModifier", "BeforeRemoveModifier", "AfterAddEntity", "AfterRemoveEntity", "BeforeCommand",
        };
        Expect(callbacks.Count == expected.Length && new HashSet<string>(callbacks).SetEquals(expected),
            "installed callbacks: " + string.Join(", ", callbacks));
        hooks.GetMethod("Uninstall").Invoke(null, null);
        Expect((int)installed.GetValue(null) == 0, "recorder resets its installation count");
    }
}
