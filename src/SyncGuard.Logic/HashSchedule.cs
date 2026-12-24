namespace SyncGuard.Logic
{
    /// <summary>
    /// The part of the game state that the vanilla per-tick hash covers on a given tick.
    /// Mirrors <c>Kingmaker.Networking.HashCalculator.SplitState</c> (tick % 5).
    /// </summary>
    public enum HashSlice
    {
        Player = 0,
        SceneEntities = 1,
        AreaPersistent = 2,
        RandomState = 3,
        SyncDataAndSignals = 4,
    }

    /// <summary>
    /// Facts about the vanilla hashing schedule, kept in one place so that nothing else
    /// hard-codes them. Source: HashCalculator.SplitState and SceneEntitiesState.EntityData
    /// (game 1.6.1.514).
    /// </summary>
    public static class HashSchedule
    {
        /// <summary>One of five state slices is hashed per tick.</summary>
        public const int SliceCount = 5;

        /// <summary>Entity lists are hashed one eighth at a time.</summary>
        public const int EntityChunkCount = 8;

        /// <summary>Ticks until every slice and every entity chunk has been hashed once.</summary>
        public const int FullCycleTicks = SliceCount * EntityChunkCount;

        public static HashSlice SliceOf(int tick)
        {
            int m = tick % SliceCount;
            return (HashSlice)(m < 0 ? m + SliceCount : m);
        }

        /// <summary>Which eighth of an entity list is hashed on this tick.</summary>
        public static int EntityChunkOf(int tick)
        {
            int m = tick / SliceCount % EntityChunkCount;
            return m < 0 ? m + EntityChunkCount : m;
        }
    }
}
