using System;
using System.Collections.Generic;
using System.Text;
using SyncGuard.Core;

namespace SyncGuard.Fixes
{
    /// <summary>One correction to the game's simulation or to its state hash.</summary>
    internal sealed class Fix
    {
        public Fix(string id, string summary, Func<bool> install, Func<bool> enabledInSettings, Action<bool> setActive, bool local)
        {
            Id = id;
            Summary = summary;
            Install = install;
            EnabledInSettings = enabledInSettings;
            SetActive = setActive;
            Local = local;
        }

        /// <summary>Stable id with a revision, e.g. <c>rng.frame-isolation/1</c>. Change the behaviour, bump the number.</summary>
        public string Id { get; }

        public string Summary { get; }

        public Func<bool> Install { get; }

        public Func<bool> EnabledInSettings { get; }

        public Action<bool> SetActive { get; }

        /// <summary>
        /// A repair of this machine only: it turns something that would fail here into what the
        /// unmodified game does when it works, or routes a local action through the game's own
        /// network command. Other players need not have it, so it is not negotiated.
        /// </summary>
        public bool Local { get; }

        public bool Installed { get; set; }

        public bool Active { get; set; }
    }

    /// <summary>
    /// Every fix changes what the simulation computes or what the state hash covers. A fix
    /// that runs on one machine only would itself be a desync, so:
    ///
    ///   - patches are installed once at start-up but do nothing until a fix is active;
    ///   - a fix becomes active only if every player in the session offers the same fix id;
    ///   - the set of active fixes changes only while a save is being loaded for everyone,
    ///     when no machine is simulating, so all machines switch at the same point.
    ///
    /// With a player who does not have the mod (or has a fix switched off) the fix stays
    /// inactive and the game behaves exactly as without the mod.
    ///
    /// Local repairs (Fix.Local) are the exception: they cannot make two machines disagree,
    /// so they are on for as long as this machine is in a co-op room.
    ///
    /// The compiler builds All in FixCatalog.xml order and binds the delegates by name.
    /// </summary>
    internal static partial class FixRegistry
    {
        private static bool _installed;

        /// <summary>Applies the patches. Call once, at start-up, before any game is loaded.</summary>
        public static void InstallAll()
        {
            if (_installed)
            {
                return;
            }

            _installed = true;
            foreach (Fix fix in All)
            {
                try
                {
                    fix.Installed = fix.Install();
                }
                catch (Exception e)
                {
                    fix.Installed = false;
                    Log.Error("[" + fix.Id + "] could not be installed", e);
                }
            }
        }

        /// <summary>Negotiated fix ids this machine can run: installed and not switched off in the settings.</summary>
        public static List<string> Offered()
        {
            return Available(local: false);
        }

        /// <summary>Local repairs this machine can run.</summary>
        public static List<string> LocalRepairs()
        {
            return Available(local: true);
        }

        private static List<string> Available(bool local)
        {
            var ids = new List<string>();
            if (!Main.Settings.Fixes)
            {
                return ids;
            }

            foreach (Fix fix in All)
            {
                if (fix.Local == local && fix.Installed && fix.EnabledInSettings())
                {
                    ids.Add(fix.Id);
                }
            }

            return ids;
        }

        /// <summary>Switches the local repairs on. Call when this machine enters a co-op room.</summary>
        public static void EnterRoom()
        {
            List<string> repairs = LocalRepairs();
            foreach (Fix fix in All)
            {
                if (fix.Local)
                {
                    Apply(fix, repairs.Contains(fix.Id));
                }
            }
        }

        /// <summary>Activates exactly the offered fixes that every player has. Call only while a save load is in progress.</summary>
        public static void Latch(ICollection<string> commonFeatures)
        {
            List<string> offered = Offered();
            var text = new StringBuilder();
            foreach (Fix fix in All)
            {
                if (fix.Local)
                {
                    text.Append("\n  ").Append(fix.Active ? "ON  " : "off ").Append(fix.Id).Append(": ").Append(fix.Summary)
                        .Append(fix.Active ? " (this machine only, needs no agreement)"
                            : !fix.Installed ? " (not available in this game version)" : " (switched off in the settings)");
                    continue;
                }

                bool active = offered.Contains(fix.Id) && commonFeatures.Contains(fix.Id);
                Apply(fix, active);
                text.Append("\n  ").Append(active ? "ON  " : "off ").Append(fix.Id).Append(": ").Append(fix.Summary);
                if (!active)
                {
                    text.Append(!fix.Installed ? " (not available in this game version)"
                        : !offered.Contains(fix.Id) ? " (switched off in the settings)"
                        : " (not every player has it)");
                }
            }

            Log.Info("[Fixes] set for this session:" + text);
        }

        /// <summary>Deactivates everything, local repairs included: outside a co-op room the game runs unmodified.</summary>
        public static void Unlatch()
        {
            foreach (Fix fix in All)
            {
                Apply(fix, false);
            }
        }

        public static void UninstallAll()
        {
            Unlatch();
            _installed = false;
            foreach (Fix fix in All)
            {
                fix.Installed = false;
            }

            BundleRaceFix.Reset();
            PreviewLeakFix.Reset();
            RespecSyncFix.Reset();
            VirtualPositionFix.Reset();
            SpaceCombatSkipFix.Reset();
            AreaEffectPatternFix.Reset();
            EntityRevealFix.Reset();
            TickScope.Reset();
        }

        public static string Describe()
        {
            var text = new StringBuilder();
            foreach (Fix fix in All)
            {
                text.Append("  ").Append(fix.Active ? "ON  " : "off ").Append(fix.Id).Append('\n');
            }

            return text.ToString();
        }

        private static void Apply(Fix fix, bool active)
        {
            if (fix.Active == active)
            {
                return;
            }

            try
            {
                fix.SetActive(active);
                fix.Active = active;
            }
            catch (Exception e)
            {
                fix.Active = false;
                Log.Error("[" + fix.Id + "] could not be switched " + (active ? "on" : "off"), e);
            }
        }
    }
}
