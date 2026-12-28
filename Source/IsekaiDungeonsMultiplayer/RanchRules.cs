namespace IsekaiDungeonsMultiplayer;

/// <summary>
/// ColonyTogether stores one ranch-settings partition per map and colony group
/// and refuses a new partition once the list holds 1024 entries. Closed dungeon
/// and tower floors leave their partitions behind, so a later floor fills the list.
/// </summary>
internal static class RanchRules
{
    internal const int PartitionCapacity = 1024;

    internal static bool Keep(int mapId, ISet<int> liveMaps) => liveMaps.Contains(mapId);
}
