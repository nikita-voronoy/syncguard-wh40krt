using System;
using System.Collections.Generic;
using System.Text;
using SyncGuard.Core;

namespace SyncGuard.Fixes
{
    /// <summary>One correction to the game's simulation or to its state hash.</summary>
    internal sealed class Fix
    {
        public Fix(string id, string summary, Func<bool> install, Func<bool> enabledInSettings, Action<bool> setActive, bool local = false)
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
    /// </summary>
    internal static class FixRegistry
    {
        private static readonly List<Fix> All = new List<Fix>
        {
            new Fix(FrameIsolationFix.Id, "random draws by frame-driven code no longer touch synchronized streams",
                FrameIsolationFix.Install, () => Main.Settings.FixFrameIsolation, FrameIsolationFix.SetActive),
            new Fix(LoadingScreenRngFix.Id, "the loading screen no longer draws from a synchronized stream",
                LoadingScreenRngFix.Install, () => Main.Settings.FixLoadingScreen, LoadingScreenRngFix.SetActive),
            new Fix(VisualStreamsMaskFix.Id, "purely visual random streams are left out of the state hash",
                VisualStreamsMaskFix.Install, () => Main.Settings.FixVisualStreams, VisualStreamsMaskFix.SetActive),
            new Fix(MapHighlightHashFix.Id, "whether a map object already flashed its reveal highlight outline is left out of the state hash",
                MapHighlightHashFix.Install, () => Main.Settings.FixMapHighlightHash, MapHighlightHashFix.SetActive),
            new Fix(ProjectileLocatorFix.Id, "starship hull visuals cannot shift the shared projectile stream, unit and point launches stay native",
                ProjectileLocatorFix.Install, () => Main.Settings.FixProjectiles, ProjectileLocatorFix.SetActive),
            new Fix(FrustumBoundsFix.Id, "whether a unit is on screen no longer depends on its loaded model",
                FrustumBoundsFix.Install, () => Main.Settings.FixFrustumBounds, FrustumBoundsFix.SetActive),
            new Fix(DeathVisualsFix.Id, "showing a unit's death no longer changes its synchronized state or random streams",
                DeathVisualsFix.Install, () => Main.Settings.FixDeathVisuals, DeathVisualsFix.SetActive),
            new Fix(AnimationStartFix.Id, "starting unit animations no longer moves the units' own random streams",
                AnimationStartFix.Install, () => Main.Settings.FixAnimationStart, AnimationStartFix.SetActive),
            new Fix(IdleVariantsFix.Id, "idle animations that a unit plays when it stands about no longer draw from a synchronized stream",
                IdleVariantsFix.Install, () => Main.Settings.FixIdleVariants, IdleVariantsFix.SetActive),
            new Fix(PauseScreenFix.Id, "a pause no longer waits for a loading screen that only one machine shows",
                PauseScreenFix.Install, () => Main.Settings.FixPauseScreen, PauseScreenFix.SetActive),
            new Fix(WeatherFadeFix.Id, "an effect that changes the weather waits the same time on every machine, not as long as the picture's own intensity says",
                WeatherFadeFix.Install, () => Main.Settings.FixWeatherFade, WeatherFadeFix.SetActive),
            new Fix(ErrorPathFix.Id, "an unreachable move path cleanly reports no path instead of throwing NullReferenceException every tick",
                ErrorPathFix.Install, () => Main.Settings.FixErrorPath, ErrorPathFix.SetActive),
            new Fix(VirtualPositionFix.Id, "combat rules, charge paths and grid blockers ignore local mouse-hover holograms, cross-target path slices and decorative crowd actors",
                VirtualPositionFix.Install, () => Main.Settings.FixVirtualPosition, VirtualPositionFix.SetActive),
            new Fix(AreaTransitionFix.Id, "area transitions and intra-area elevators dispatch one synchronized command, and cutscene anchors / sleeping units ignore local GPU fog of war",
                AreaTransitionFix.Install, () => Main.Settings.FixAreaTransition, AreaTransitionFix.SetActive),
            new Fix(EntityRevealFix.Id, "map objects and units are revealed by deterministic synchronized visibility instead of each machine's local GPU fog of war",
                EntityRevealFix.Install, () => Main.Settings.FixEntityReveal, EntityRevealFix.SetActive),
            new Fix(SpaceCombatSkipFix.Id, "entering a space battle offers the host a synchronized choice between fighting manually and automatic victory with full rewards",
                SpaceCombatSkipFix.Install, () => Main.Settings.AskSkipSpaceCombat, SpaceCombatSkipFix.SetActive),
            new Fix(AreaEffectPatternFix.Id, "area-effect patterns flush pending cover navmesh updates deterministically and recompute whenever the grid graph changes",
                AreaEffectPatternFix.Install, () => Main.Settings.FixAreaEffectPattern, AreaEffectPatternFix.SetActive),
            new Fix(BundleRaceFix.Id, "a model that is loading in the background when a unit spawns no longer makes the spawn fail",
                BundleRaceFix.Install, () => Main.Settings.FixBundleRace, BundleRaceFix.SetActive, local: true),
            new Fix(RespecSyncFix.Id, "a talent reset started by another mod's window goes to all players as the game's respec command",
                RespecSyncFix.Install, () => Main.Settings.FixRespec, RespecSyncFix.SetActive, local: true),
            new Fix(HostAreaLoadFix.Id, "direct area loads from the host's mod window use the game's synchronized travel command",
                HostAreaLoadFix.Install, () => Main.Settings.FixHostAreaLoad, HostAreaLoadFix.SetActive, local: true),
            new Fix(PreviewLeakFix.Id, "copies of characters that the interface makes for itself neither hear the game's global events nor act on the real game",
                PreviewLeakFix.Install, () => Main.Settings.FixPreviewLeak, PreviewLeakFix.SetActive, local: true),
            new Fix(ShipWeaponSlotFix.Id, "the space-combat weapons panel no longer switches a weapon slot on one machine only",
                ShipWeaponSlotFix.Install, () => Main.Settings.FixShipWeaponSlot, ShipWeaponSlotFix.SetActive, local: true),
            new Fix(HitPolicyFix.Id, "the rules get the game's own answer to how an attack is resolved, whatever another mod made of it",
                HitPolicyFix.Install, () => Main.Settings.FixHitPolicy, HitPolicyFix.SetActive, local: true),
            new Fix(StatOverrideFix.Id, "units' stats and modifier stacking use the game's own values, whatever another mod's multiplier made of them",
                StatOverrideFix.Install, () => Main.Settings.FixStatOverride, StatOverrideFix.SetActive, local: true),
            new Fix(ConditionOverrideFix.Id, "unnamed blueprint conditions no longer crash another mod's condition hook, and conditions return the game's own answer",
                ConditionOverrideFix.Install, () => Main.Settings.FixConditionOverride, ConditionOverrideFix.SetActive, local: true),
            new Fix(MovementOverrideFix.Id, "unit and ship movement speeds use the game's own values, whatever another mod's movement multiplier made of them",
                MovementOverrideFix.Install, () => Main.Settings.FixMovementOverride, MovementOverrideFix.SetActive, local: true),
            new Fix(PauseRotateFix.Id, "rotating an on-screen unit without grounder IK while paused no longer aborts the tick's unit commands on that machine",
                PauseRotateFix.Install, () => Main.Settings.FixPauseRotate, PauseRotateFix.SetActive, local: true),
            new Fix(AnimationExitFix.Id, "ending an interrupted buff-loop or stun animation whose clip never started no longer throws NullReferenceException into ability execution",
                AnimationExitFix.Install, () => Main.Settings.FixAnimationExit, AnimationExitFix.SetActive, local: true),
            new Fix(VendorStartSyncFix.Id, "starting trade with a faction vendor sends a synchronized command to every player instead of opening trade on one machine only",
                VendorStartSyncFix.Install, () => Main.Settings.FixVendorStart, VendorStartSyncFix.SetActive, local: true),
        };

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
