using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace SyncGuard.Core
{
    /// <summary>
    /// Applies this mod's few Harmony patches one at a time. A patch that cannot be applied
    /// (the game changed, or another mod made the target unpatchable) disables only the
    /// feature that needed it. Rules this mod holds itself to, so that it coexists with
    /// any other mod:
    ///   - no transpilers: nothing here depends on the exact IL of a game method;
    ///   - prefixes skip the original only for input that is unmistakably ours;
    ///   - one Harmony id, and only that id is ever unpatched.
    /// </summary>
    internal static class SafePatcher
    {
        private sealed class AppliedPatch
        {
            public AppliedPatch(string feature, MethodBase original, MethodInfo patch)
            {
                Feature = feature;
                Original = original;
                Patch = patch;
            }

            public string Feature { get; }

            public MethodBase Original { get; }

            public MethodInfo Patch { get; }
        }

        private static Harmony? _harmony;
        private static readonly List<MethodBase> Patched = new List<MethodBase>();
        private static readonly List<AppliedPatch> Applied = new List<AppliedPatch>();

        public static IReadOnlyList<MethodBase> PatchedMethods => Patched;

        private static void Track(string feature, MethodBase original, MethodInfo patch)
        {
            Applied.Add(new AppliedPatch(feature, original, patch));
            if (!Patched.Contains(original))
            {
                Patched.Add(original);
            }
        }

        /// <summary>
        /// Removes every patch this feature applied so far. If the second or third target of a fix
        /// fails after the first one was already patched, that first patch must not stay behind.
        /// </summary>
        private static void Rollback(string feature)
        {
            for (int i = Applied.Count - 1; i >= 0; i--)
            {
                AppliedPatch entry = Applied[i];
                if (!string.Equals(entry.Feature, feature, StringComparison.Ordinal))
                {
                    continue;
                }

                Applied.RemoveAt(i);
                try
                {
                    _harmony?.Unpatch(entry.Original, entry.Patch);
                }
                catch (Exception e)
                {
                    Log.Debug("Rollback of " + entry.Original.DeclaringType?.Name + "." + entry.Original.Name + " failed: " + e.Message);
                }

                bool stillPatched = false;
                for (int j = 0; j < Applied.Count; j++)
                {
                    if (Applied[j].Original == entry.Original)
                    {
                        stillPatched = true;
                        break;
                    }
                }

                if (!stillPatched)
                {
                    Patched.Remove(entry.Original);
                }
            }
        }

        public static bool Prefix(string feature, MethodBase? original, MethodInfo? prefix)
        {
            return Apply(feature, original, prefix, null);
        }

        public static bool Postfix(string feature, MethodBase? original, MethodInfo? postfix)
        {
            return Apply(feature, original, null, postfix);
        }

        /// <summary>
        /// A postfix that runs after every other mod's postfix on the same method, so that it sees
        /// what they made of the result and has the last word on it.
        /// </summary>
        public static bool PostfixAfterOthers(string feature, MethodBase? original, MethodInfo? postfix)
        {
            return Apply(feature, original, null, postfix, Priority.Last);
        }

        /// <summary>
        /// Fills a method of this mod with a copy of a game method as the game shipped it: without
        /// what other mods have rewritten in it. Calling the stand-in then runs the game's own code.
        /// Nothing is changed in the game method, and the copy is taken whole, so this depends on
        /// the method's code no more than calling it does.
        /// </summary>
        public static bool OriginalCopy(string feature, MethodBase? original, MethodInfo? standIn)
        {
            if (original == null || standIn == null)
            {
                Rollback(feature);
                Log.Warn("[" + feature + "] patch target not found in this game version; the feature stays off.");
                return false;
            }

            try
            {
                _harmony ??= new Harmony(Main.HarmonyId);
                _harmony.CreateReversePatcher(original, new HarmonyMethod(standIn)).Patch(HarmonyReversePatchType.Original);
                if (!Patched.Contains(original))
                {
                    Patched.Add(original);
                }

                return true;
            }
            catch (Exception e)
            {
                Rollback(feature);
                Log.Error("[" + feature + "] could not take a copy of " + original.DeclaringType?.Name + "." + original.Name, e);
                return false;
            }
        }

        /// <summary>A prefix and a finalizer: the finalizer runs when the method ends, whether it returns or throws.</summary>
        public static bool PrefixAndFinalizer(string feature, MethodBase? original, MethodInfo? prefix, MethodInfo? finalizer)
        {
            if (original == null || prefix == null || finalizer == null)
            {
                Rollback(feature);
                Log.Warn("[" + feature + "] patch target not found in this game version; the feature stays off.");
                return false;
            }

            try
            {
                _harmony ??= new Harmony(Main.HarmonyId);
                _harmony.Patch(original, prefix: new HarmonyMethod(prefix), finalizer: new HarmonyMethod(finalizer));
                Track(feature, original, prefix);
                Track(feature, original, finalizer);
                return true;
            }
            catch (Exception e)
            {
                Rollback(feature);
                Log.Error("[" + feature + "] could not patch " + original.DeclaringType?.Name + "." + original.Name, e);
                return false;
            }
        }

        /// <summary>
        /// Brackets every other mod's postfixes on <paramref name="original"/>: <paramref name="firstPostfix"/>
        /// runs immediately after the game's own method body (<see cref="Priority.First"/>) to note what the game
        /// itself produced, <paramref name="lastPostfix"/> runs after every other mod's postfix
        /// (<see cref="Priority.Last"/>) to put it back if another mod changed it, and <paramref name="finalizer"/>
        /// cleans up thread-local depth even if a foreign postfix threw.
        /// </summary>
        public static bool PostfixWrap(
            string feature,
            MethodBase? original,
            MethodInfo? prefix,
            MethodInfo? firstPostfix,
            MethodInfo? lastPostfix,
            MethodInfo? finalizer)
        {
            if (original == null || prefix == null || firstPostfix == null || lastPostfix == null || finalizer == null)
            {
                Rollback(feature);
                Log.Warn("[" + feature + "] patch target not found in this game version; the feature stays off.");
                return false;
            }

            try
            {
                _harmony ??= new Harmony(Main.HarmonyId);
                _harmony.Patch(
                    original,
                    prefix: new HarmonyMethod(prefix),
                    postfix: new HarmonyMethod(firstPostfix) { priority = Priority.First },
                    finalizer: new HarmonyMethod(finalizer));
                Track(feature, original, prefix);
                Track(feature, original, firstPostfix);
                Track(feature, original, finalizer);
                _harmony.Patch(
                    original,
                    postfix: new HarmonyMethod(lastPostfix) { priority = Priority.Last });
                Track(feature, original, lastPostfix);
                return true;
            }
            catch (Exception e)
            {
                Rollback(feature);
                Log.Error("[" + feature + "] could not wrap postfixes on " + original.DeclaringType?.Name + "." + original.Name, e);
                return false;
            }
        }

        public static bool PrefixAndPostfix(string feature, MethodBase? original, MethodInfo? prefix, MethodInfo? postfix)
        {
            if (prefix == null || postfix == null)
            {
                return Apply(feature, original, null, null);
            }

            return Apply(feature, original, prefix, postfix);
        }

        private static bool Apply(string feature, MethodBase? original, MethodInfo? prefix, MethodInfo? postfix, int postfixPriority = Priority.Normal)
        {
            if (original == null || (prefix == null && postfix == null))
            {
                Rollback(feature);
                Log.Warn("[" + feature + "] patch target not found in this game version; the feature stays off.");
                return false;
            }

            try
            {
                _harmony ??= new Harmony(Main.HarmonyId);
                _harmony.Patch(
                    original,
                    prefix: prefix != null ? new HarmonyMethod(prefix) : null,
                    postfix: postfix != null ? new HarmonyMethod(postfix) { priority = postfixPriority } : null);
                if (prefix != null)
                {
                    Track(feature, original, prefix);
                }

                if (postfix != null)
                {
                    Track(feature, original, postfix);
                }

                return true;
            }
            catch (Exception e)
            {
                Rollback(feature);
                Log.Error("[" + feature + "] could not patch " + original.DeclaringType?.Name + "." + original.Name, e);
                return false;
            }
        }

        /// <summary>Removes every patch this mod applied and nothing else.</summary>
        public static void UnpatchAll()
        {
            try
            {
                _harmony?.UnpatchAll(Main.HarmonyId);
            }
            catch (Exception e)
            {
                Log.Error("Unpatch failed", e);
            }

            Patched.Clear();
            Applied.Clear();
        }
    }
}
