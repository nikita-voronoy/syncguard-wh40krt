using System;
using System.IO;
using System.Xml.Serialization;
using UnityModManagerNet;

namespace SyncGuard.Core
{
    /// <summary>Unity Mod Manager settings, stored in Settings.xml next to the mod.</summary>
    public sealed class Settings : UnityModManager.ModSettings
    {
        // XML fields already present in Settings.xml take precedence over these defaults.
#if NEXUS
        private const bool ShareByDefault = false;
#else
        private const bool ShareByDefault = true;
#endif

        // The regular edition has always exchanged code mod lists independently of logging.
        internal bool ExchangeModLists => ShareByDefault || Preflight;

        /// <summary>Master switch for all fixes. A fix also needs every player in the session to have it.</summary>
        public bool Fixes = true;

        public bool FixFrameIsolation = true;

        public bool FixLoadingScreen = true;

        public bool FixVisualStreams = true;

        public bool FixMapHighlightHash = true;

        public bool FixProjectiles = true;

        public bool FixFrustumBounds = true;

        public bool FixDeathVisuals = true;

        public bool FixAnimationStart = true;

        public bool FixPauseScreen = true;

        public bool FixIdleVariants = true;

        public bool FixWeatherFade = true;

        public bool FixErrorPath = true;

        public bool FixVirtualPosition = true;

        public bool FixAreaTransition = true;

        /// <summary>
        /// Reveal map objects and units from deterministic synchronized visibility instead of each machine's local
        /// GPU fog of war, so IsRevealed (part of the shared state hash) cannot diverge when cameras or fog differ.
        /// </summary>
        public bool FixEntityReveal = true;

        /// <summary>
        /// Ensure navmesh graph updates from destructible covers flush deterministically and area-effect patterns
        /// invalidate and recompute whenever the grid graph changes.
        /// </summary>
        public bool FixAreaEffectPattern = true;

        /// <summary>
        /// Upon entering a space battle, ask whether to fight manually or take a synchronized automatic victory
        /// (preserving ship XP, Scrap, trophy items, cargo rewards and story triggers).
        /// </summary>
        public bool AskSkipSpaceCombat;

        /// <summary>Repair of this machine only: a unit's model that is still loading in the background no longer makes its spawn fail.</summary>
        public bool FixBundleRace = true;

        /// <summary>Repair of this machine only: a talent reset started from another mod's window is sent to all players.</summary>
        public bool FixRespec = true;

        /// <summary>Send direct area loads from the host's mod window through the game's synchronized command.</summary>
        public bool FixHostAreaLoad = true;

        /// <summary>Repair of this machine only: copies of characters made by the interface cannot act on the real game.</summary>
        public bool FixPreviewLeak = true;

        /// <summary>
        /// Repair of this machine only: in a co-op room the rules get the game's own answer to how an attack is
        /// resolved (roll, hit without rolling, miss without rolling), even if another mod changes it here.
        /// </summary>
        public bool FixHitPolicy = true;

        /// <summary>
        /// Repair of this machine only: in a co-op room ModifiableValue (ModifiedValue and PermanentValue) and
        /// Modifier.Stacks return the game's own computed stat and stacking answers even if another mod (e.g. ToyBox
        /// stat multipliers) overrides them here.
        /// </summary>
        public bool FixStatOverride = true;

        /// <summary>Repair of this machine only: the space-combat weapons panel sends its weapon switch as the game's command.</summary>
        public bool FixShipWeaponSlot = true;

        /// <summary>
        /// Repair of this machine only: turning a visible unit without grounder IK while paused no longer throws
        /// NullReferenceException on that camera's machine and aborts the rest of the tick's unit commands.
        /// </summary>
        public bool FixPauseRotate = true;

        /// <summary>
        /// Repair of this machine only: in a co-op room Element.AssetGuid returns empty on unnamed blueprint elements
        /// instead of crashing foreign condition hooks, and Condition.Check / romance CheckCondition overrides return
        /// the game's own answer.
        /// </summary>
        public bool FixConditionOverride = true;

        /// <summary>
        /// Repair of this machine only: in a co-op room PartMovable.ModifiedSpeedMps and UnitHelper move-command
        /// builders return the game's own speed and OverrideSpeed despite foreign movement multipliers.
        /// </summary>
        public bool FixMovementOverride = true;

        /// <summary>
        /// Repair of this machine only: ending an interrupted buff-loop or stun animation whose clip never became
        /// active releases the handle cleanly instead of throwing NullReferenceException into ability execution.
        /// </summary>
        public bool FixAnimationExit = true;

        /// <summary>
        /// Repair of this machine only: starting trade with a faction vendor sends a synchronized command to
        /// all players instead of starting trade locally when CapitalPartyMode is false.
        /// </summary>
        public bool FixVendorStart = true;

        /// <summary>Compare every player's mods and DLCs in the lobby and log what differs.</summary>
        public bool Preflight = ShareByDefault;

        /// <summary>Write a report folder when the game detects a desync.</summary>
        public bool DesyncReports = true;

        /// <summary>Also save the full game state as JSON on a serious desync (tens of MB, takes a moment).</summary>
        public bool StateDump = true;

        /// <summary>Exchange state digests with other players who run the mod to name the diverged objects.</summary>
        public bool ShareDigests = ShareByDefault;

        /// <summary>As a client: send this machine's desync report and log tail to the host.</summary>
        public bool SendToHost = ShareByDefault;

        /// <summary>As the host: accept and store the reports and logs that clients send.</summary>
        public bool CollectOnHost = ShareByDefault;

        /// <summary>
        /// When a co-op session ends, keep the tail of the game log and the event journal. A client sends them to the
        /// same host the next time it joins (needs SendToHost); the host puts both sides into one folder with a
        /// summary of which side dropped and why (needs CollectOnHost).
        /// </summary>
        public bool SessionEndReports = true;

        /// <summary>
        /// Keep a journal of what changes the shared game (random draws, buffs, stat modifiers, spawns, rules)
        /// while in a co-op session. At a desync the host compares its journal with the client's and writes
        /// cause.txt: the first event the two machines did not have in common.
        /// </summary>
        public bool Trace = true;

        /// <summary>Record which code caused each journal event. Costs a little time; without it cause.txt names the event but not its origin.</summary>
        public bool TraceStacks = true;

        /// <summary>
        /// As the host: after a serious desync, save the host's state and make everyone load it, without asking and
        /// without the game's "desync detected" dialog. Nothing that happened before the desync is lost: what loads
        /// is the host's state of that moment. On since 0.6.13; stops by itself after three desyncs in ten minutes.
        /// </summary>
        public bool AutoResync = true;

        /// <summary>
        /// Send every manual and quick save made in a co-op session to the other players who run the mod, to keep as
        /// "Player: save name". It travels as a difference in the background.
        /// </summary>
        public bool ShareSaves = ShareByDefault;

        /// <summary>
        /// When a client's connection breaks during a session, keep the session on both machines and reconnect, for up
        /// to three minutes, instead of going to the main menu. Needs the mod on both machines; the host must have it
        /// when it creates the room.
        /// </summary>
        public bool Rejoin = true;

        /// <summary>
        /// As the host of a session of two: how many seconds the game stands still waiting for a player whose
        /// connection broke, before it goes on without them (0 to 60; 0 goes on at once). A player who gets
        /// back later, while the relay still keeps the place, is brought in again with the host's state.
        /// </summary>
        public int RejoinWaitSeconds = 15;

        /// <summary>As the host: remember who plays which character, per campaign and player, and give characters back after a load that lost it.</summary>
        public bool RememberRoles = true;

        /// <summary>Which defaults of earlier versions this file has been brought up to date with.</summary>
        public int SettingsRevision;

#if !NEXUS
        /// <summary>
        /// Take a newer version of the mod from another player in the lobby. A package is taken only if it is
        /// signed with the mod author's key and is a higher version than this one. Off unless the owner of this
        /// machine switches it on; the installer asks.
        /// </summary>
        public bool AcceptUpdates;

        /// <summary>One public GitHub release check after start-up. Installation is a separate opt-in.</summary>
        public bool CheckGitHub = true;

        public bool InstallGitHub;

        /// <summary>Pause both GitHub auto-install and accepting packages in the lobby.</summary>
        public bool LockVersion;
#endif

        /// <summary>
        /// Send and take the save between players as a difference against the one that travelled last,
        /// packed with Brotli, when every player in the room has this. Each machine keeps the last few
        /// saves that travelled in SyncGuard/SaveCache (five to nine megabytes each).
        /// </summary>
        public bool FastSaveTransfer = true;

#if !NEXUS
        /// <summary>Send this copy's version, in the lobby, to players whose copy is older and accepts updates.</summary>
        public bool ShareUpdates = true;
#endif

        /// <summary>
        /// Load a new version of the mod as soon as its DLL in this folder changes, without restarting the
        /// game. A lobby can reload immediately. During play, wait for the session to end.
        /// </summary>
        public bool HotReload = true;

        /// <summary>Show one line on the screen when a new version is waiting or has been loaded.</summary>
        public bool HotReloadNotice = true;

        /// <summary>How many desync incident folders to keep on disk.</summary>
        public int KeepReports = 10;

        public bool Verbose;

        internal static Settings Read(UnityModManager.ModEntry entry)
        {
            var defaults = new Settings();
            string path = defaults.GetPath(entry);
            if (!File.Exists(path))
            {
                return defaults;
            }

            // ModSettings.Load also returns defaults on a parse error. Distinguish that
            // case so neither a migration nor closing UMM can overwrite a damaged file.
            using (var stream = File.OpenRead(path))
            {
                return (Settings?)new XmlSerializer(typeof(Settings)).Deserialize(stream)
                    ?? throw new InvalidDataException("Settings.xml contains no settings.");
            }
        }

        public bool Upgrade()
        {
            if (SettingsRevision >= 2)
            {
                return false;
            }

            // Old builds wrote true even when nobody had chosen to enable this feature.
            AskSkipSpaceCombat = false;
            SettingsRevision = 2;
            return true;
        }

        // Keep the UMM XML format. Write beside the destination so a failed save cannot
        // truncate an existing settings file. The menu can report a failed write.
        public override void Save(UnityModManager.ModEntry modEntry)
        {
            string path = GetPath(modEntry);
            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = File.Create(temp))
                {
                    new XmlSerializer(typeof(Settings)).Serialize(stream, this);
                }
                if (File.Exists(path))
                {
                    File.Replace(temp, path, null);
                }
                else
                {
                    File.Move(temp, path);
                }
            }
            finally
            {
                if (File.Exists(temp))
                {
                    File.Delete(temp);
                }
            }
        }
    }
}
