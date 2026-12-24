using Kingmaker;
using Kingmaker.EntitySystem.Entities;
using Kingmaker.EntitySystem.Entities.Base;
using UnityEngine;

namespace SyncGuard.Fixes
{
    /// <summary>
    /// A machine-independent replacement for the local GPU fog-of-war answer.
    /// Visibility of an entity is derived only from synchronized state: the deterministic
    /// camera frustum calculated from all players' synchronized cameras, whether the entity
    /// is always revealed, and Owlcat's 24.2 m party/ship sight range.
    /// </summary>
    internal static class DeterministicFog
    {
        internal const float SightRangeSqr = 585.64f; // 24.2m * 24.2m, matching CutscenePlayerData.CheckIsAnyAnchorActive

        internal static bool IsInFog(Entity entity)
        {
            return entity.IsAffectedByFogOfWar
                && !entity.IsInCameraFrustumDeterministic
                && !entity.AlwaysRevealedInFogOfWar
                && !IsWithinPartyOrShipRange(entity.Position);
        }

        internal static bool IsWithinPartyOrShipRange(Vector3 position)
        {
            if (!Game.HasInstance)
            {
                return false;
            }

            Player? player = Game.Instance?.Player;
            if (player == null)
            {
                return false;
            }

            StarshipEntity? ship = player.PlayerShip;
            if (ship != null && ship.IsInGame && (ship.Position - position).sqrMagnitude <= SightRangeSqr)
            {
                return true;
            }

            if (player.PartyAndPets != null)
            {
                foreach (BaseUnitEntity? unit in player.PartyAndPets)
                {
                    if (unit != null && unit.IsInGame && (unit.Position - position).sqrMagnitude <= SightRangeSqr)
                    {
                        return true;
                    }
                }
            }

            return false;
        }
    }
}
