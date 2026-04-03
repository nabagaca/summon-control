namespace SummonControl
{
    internal sealed class ActiveSummonInfo
    {
        public int ProjectileIndex { get; set; }
        public int ProjectileType { get; set; }
        public int SourceItemType { get; set; }
        public float MinionSlots { get; set; }
        public long Order { get; set; }
    }

    internal sealed class SavedSummonInfo
    {
        public int ProjectileType { get; set; }
        public int SourceItemType { get; set; }
        public float MinionSlots { get; set; }
        public long Order { get; set; }
    }

    internal sealed class PendingSummonCast
    {
        public int ItemType { get; set; }
        public long ExpiresAtFrame { get; set; }
    }

    internal sealed class RestoreResult
    {
        public int Requested { get; set; }
        public int Restored { get; set; }
        public int MissingItems { get; set; }
        public int ManaFailures { get; set; }
        public int Failed { get; set; }
    }
}