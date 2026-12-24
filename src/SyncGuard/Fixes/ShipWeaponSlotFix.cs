using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using HarmonyLib;
using Kingmaker;
using Kingmaker.ElementsSystem.ContextData;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.GameCommands;
using Kingmaker.UI.Models.UnitSettings;
using Kingmaker.UnitLogic;
using SyncGuard.Core;
using Warhammer.SpaceCombat.StarshipLogic.Weapon;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// In space combat the weapons panel builds a button per weapon slot
    /// (MechanicActionBarShipWeaponSlot). Its constructor checks whether the slot's active
    /// ability is attached, and if it is not, sets the slot's active weapon index to 0 right
    /// there. The setter is game state: it rebuilds the weapon's abilities and its ammunition,
    /// which takes new ids from the synchronized id stream.
    ///
    /// Which panels a machine builds, and when, depends on what its player selects. Seen live
    /// on 2026-11-18 in OptionalSpaceCombat_13: the host's panel was rebuilt for a change of the
    /// selected unit, reset a slot, and took ids the client did not; every id after it differed
    /// and the game reported a desync two seconds later.
    ///
    /// The game has a synchronized command for exactly this change (SetActiveWeaponIndexGameCommand,
    /// what the weapon switch button sends). While this machine is in a co-op session, the
    /// panel's own change is not made here; the same change is sent as that command, so it
    /// happens on every machine on the same tick. The button shows the slot as it is until
    /// then. Only the panel's call is touched: the command, the game's own code and other mods
    /// set the index as before. Uses only the unmodified game's command, so it needs no
    /// agreement between players.
    /// </summary>
    internal static class ShipWeaponSlotFix
    {
        public const string Id = "sync.ship-weapon/1";

        private static bool _active;
        private static int _insidePanel;
        private static int _logged;
        private static int _lastSentTick = -1;
        private static readonly HashSet<int> SentThisTick = new HashSet<int>();

        public static bool Install()
        {
            // public MechanicActionBarShipWeaponSlot(WeaponSlot weaponSlot, BaseUnitEntity owner)
            bool panel = SafePatcher.PrefixAndFinalizer(
                Id,
                AccessTools.Constructor(typeof(MechanicActionBarShipWeaponSlot), new[] { typeof(WeaponSlot), typeof(BaseUnitEntity) }),
                AccessTools.Method(typeof(ShipWeaponSlotFix), nameof(EnterPanel)),
                AccessTools.Method(typeof(ShipWeaponSlotFix), nameof(LeavePanel)));

            // public int WeaponSlot.ActiveWeaponIndex { set; }
            return panel && SafePatcher.Prefix(
                Id,
                AccessTools.PropertySetter(typeof(WeaponSlot), nameof(WeaponSlot.ActiveWeaponIndex)),
                AccessTools.Method(typeof(ShipWeaponSlotFix), nameof(BeforeSetIndex)));
        }

        public static void SetActive(bool active)
        {
            _active = active;
            _lastSentTick = -1;
            SentThisTick.Clear();
            if (active)
            {
                _logged = 0;
            }
        }

        private static void EnterPanel()
        {
            _insidePanel++;
        }

        private static Exception? LeavePanel(Exception? __exception)
        {
            if (_insidePanel > 0)
            {
                _insidePanel--;
            }

            return __exception;
        }

        // Returns false when the change goes out as the game's command instead of being made here.
        private static bool BeforeSetIndex(WeaponSlot __instance, int value)
        {
            if (!_active || _insidePanel == 0 || value == __instance.ActiveWeaponIndex)
            {
                return true;
            }

            try
            {
                MechanicEntity? owner = __instance.Owner;
                if (!GameApi.IsPlaying || owner == null || owner.IsPreview || !owner.IsInState
                    || ContextData<UnitHelper.PreviewUnit>.Current != null)
                {
                    return true;
                }

                int tick = GameApi.CurrentTick;
                if (tick != _lastSentTick)
                {
                    _lastSentTick = tick;
                    SentThisTick.Clear();
                }

                int slotKey = RuntimeHelpers.GetHashCode(__instance);
                if (!SentThisTick.Add(slotKey))
                {
                    return false;
                }

                string how;
                try
                {
                    Game.Instance.GameCommandQueue.AddCommand(new SetActiveWeaponIndexGameCommand(__instance, value));
                    how = "sent to all players as the game's command";
                }
                catch (Exception e)
                {
                    // Inside the effect of another command the game takes no new shared commands. Then the
                    // slot stays as it is everywhere, which is still the same everywhere.
                    how = "left as it is (" + e.GetType().Name + ")";
                }

                if (_logged < 5)
                {
                    _logged++;
                    Log.Info("[" + Id + "] the weapons panel wanted to switch a weapon slot of " + owner + " to " + value
                        + " on this machine only; the switch was " + how + ".");
                }

                return false;
            }
            catch (Exception e)
            {
                Log.Error("[" + Id + "] could not redirect the weapon switch; it is made as the panel asked", e);
                return true;
            }
        }
    }
}
