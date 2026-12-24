using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SyncGuard.Core;

namespace SyncGuard.Compat
{
    /// <summary>What one Harmony owner (in practice: one code mod) has patched in this process.</summary>
    internal sealed class OwnerSummary
    {
        public OwnerSummary(string owner)
        {
            Owner = owner;
        }

        public string Owner { get; }

        /// <summary>Game methods this owner patched.</summary>
        public int Methods { get; set; }

        /// <summary>Of those, methods outside UI, rendering, sound and localisation code.</summary>
        public int Gameplay { get; set; }

        /// <summary>Methods whose body the owner rewrites.</summary>
        public int Transpilers { get; set; }
    }

    /// <summary>
    /// Read-only inventory of every Harmony patch in the process. It answers the question a
    /// desync report needs answered: which code mods change game logic on this machine.
    /// A mod that patches gameplay code on one player's machine only is a likely desync
    /// source; one that only touches UI or rendering is not.
    /// </summary>
    internal static class PatchAudit
    {
        private static readonly string[] PresentationNamespaces =
        {
            "Kingmaker.UI", "Kingmaker.Code.UI", "Kingmaker.Visual", "Kingmaker.View", "Kingmaker.Sound",
            "Kingmaker.Localization", "Kingmaker.Modding", "Owlcat.Runtime.Visual", "Owlcat.Runtime.UI",
            "UnityEngine", "TMPro", "UniRx", "Rewired",
        };

        private static readonly string[] NetCriticalNamespaces =
        {
            "Kingmaker.Networking", "Kingmaker.Controllers.Net", "Kingmaker.StateHasher", "StateHasher",
            "Kingmaker.Replay", "Kingmaker.Utility.Random", "Kingmaker.Utility.StatefulRandom",
        };

        private static readonly TimeSpan MaxAge = TimeSpan.FromMinutes(10);

        private static List<OwnerSummary>? _cached;
        private static List<string>? _cachedNetCritical;
        private static DateTime _cachedAt;

        /// <summary>
        /// Every owner except this mod, largest first.
        ///
        /// Walking every patched method costs about nine microseconds a method on this runtime:
        /// some twenty milliseconds with a mod the size of ToyBox installed. So the walk is done
        /// when something happens that makes the answer matter (entering a room, a load starting,
        /// a desync report) and its result is kept in between.
        /// </summary>
        public static List<OwnerSummary> Owners()
        {
            Ensure();
            return _cached!;
        }

        /// <summary>The next question is answered from a fresh walk.</summary>
        public static void Invalidate()
        {
            _cached = null;
            _cachedNetCritical = null;
        }

        private static void Ensure()
        {
            DateTime now = DateTime.UtcNow;
            if (_cached == null || _cachedNetCritical == null || now - _cachedAt > MaxAge)
            {
                _cached = Scan();
                _cachedNetCritical = ScanNetCritical();
                _cachedAt = now;
            }
        }

        private static List<OwnerSummary> Scan()
        {
            var owners = new Dictionary<string, OwnerSummary>(StringComparer.Ordinal);
            try
            {
                foreach (MethodBase method in Harmony.GetAllPatchedMethods())
                {
                    Patches? info = Harmony.GetPatchInfo(method);
                    if (info == null)
                    {
                        continue;
                    }

                    bool gameplay = !IsIn(method, PresentationNamespaces);
                    foreach (string owner in info.Owners)
                    {
                        if (owner == Main.HarmonyId)
                        {
                            continue;
                        }

                        if (!owners.TryGetValue(owner, out OwnerSummary? summary))
                        {
                            summary = new OwnerSummary(owner);
                            owners[owner] = summary;
                        }

                        summary.Methods++;
                        if (gameplay)
                        {
                            summary.Gameplay++;
                        }

                        foreach (Patch transpiler in info.Transpilers)
                        {
                            if (transpiler.owner == owner)
                            {
                                summary.Transpilers++;
                                break;
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Log.Debug("Patch inventory failed: " + e.Message);
            }

            var result = new List<OwnerSummary>(owners.Values);
            result.Sort((a, b) =>
            {
                int byGameplay = b.Gameplay.CompareTo(a.Gameplay);
                return byGameplay != 0 ? byGameplay : string.CompareOrdinal(a.Owner, b.Owner);
            });
            return result;
        }

        /// <summary>Networking and state-hash methods patched by other mods, as "Type.Method &lt;- owner, owner".</summary>
        public static List<string> NetCriticalPatchedByOthers()
        {
            Ensure();
            return _cachedNetCritical!;
        }

        private static List<string> ScanNetCritical()
        {
            var lines = new List<string>();
            try
            {
                foreach (MethodBase method in Harmony.GetAllPatchedMethods())
                {
                    if (!IsIn(method, NetCriticalNamespaces))
                    {
                        continue;
                    }

                    Patches? info = Harmony.GetPatchInfo(method);
                    if (info == null)
                    {
                        continue;
                    }

                    var others = new List<string>();
                    foreach (string owner in info.Owners)
                    {
                        if (owner != Main.HarmonyId)
                        {
                            others.Add(owner);
                        }
                    }

                    if (others.Count > 0)
                    {
                        others.Sort(StringComparer.Ordinal);
                        lines.Add(method.DeclaringType?.Name + "." + method.Name + " <- " + string.Join(", ", others));
                    }
                }
            }
            catch (Exception e)
            {
                Log.Debug("Patch inventory failed: " + e.Message);
            }

            lines.Sort(StringComparer.Ordinal);
            return lines;
        }

        /// <summary>
        /// Every method outside UI, rendering and sound code that another mod has patched, as
        /// "Namespace.Type.Method &lt;- owner, owner", sorted. A count says that a mod changes game
        /// logic; only the names say where. Seen live: one machine resolved the first shot of a
        /// burst differently, and what explained it was a line of this list that nothing in the
        /// event journal pointed at (another mod's patch on the property the rules ask for the hit
        /// policy). Not cached: a desync report asks once.
        /// </summary>
        public static List<string> GameplayPatchedByOthers()
        {
            var lines = new List<string>();
            try
            {
                foreach (MethodBase method in Harmony.GetAllPatchedMethods())
                {
                    if (IsIn(method, PresentationNamespaces))
                    {
                        continue;
                    }

                    string owners = OthersOn(method);
                    if (owners.Length > 0)
                    {
                        lines.Add((method.DeclaringType?.FullName ?? "?") + "." + method.Name + " <- " + owners);
                    }
                }
            }
            catch (Exception e)
            {
                Log.Debug("Patch inventory failed: " + e.Message);
            }

            lines.Sort(StringComparer.Ordinal);
            return lines;
        }

        /// <summary>The other mods that have patched this method, as "owner, owner"; empty when none has.</summary>
        public static string OthersOn(MethodBase? method)
        {
            if (method == null)
            {
                return string.Empty;
            }

            try
            {
                Patches? info = Harmony.GetPatchInfo(method);
                if (info == null)
                {
                    return string.Empty;
                }

                var others = new List<string>();
                foreach (string owner in info.Owners)
                {
                    if (owner != Main.HarmonyId)
                    {
                        others.Add(owner);
                    }
                }

                others.Sort(StringComparer.Ordinal);
                return string.Join(", ", others);
            }
            catch (Exception)
            {
                return string.Empty;
            }
        }

        private static bool IsIn(MethodBase method, string[] namespaces)
        {
            string? ns = method.DeclaringType?.Namespace;
            if (ns == null)
            {
                return false;
            }

            for (int i = 0; i < namespaces.Length; i++)
            {
                string prefix = namespaces[i];
                if (ns.Length == prefix.Length ? ns == prefix : ns.StartsWith(prefix + ".", StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }
    }
}
