namespace MapSimLod;

/// <summary>
/// Pure unload rules. A colony stays while it still has a living player
/// colonist anywhere. The Settlement label alone does not keep a map.
/// </summary>
internal static class UnloadRules
{
    internal static bool HostKeepsColony(
        bool livingColonistOfOwner,
        bool foreignPlayerPawnOnMap,
        bool viewed)
    {
        if (livingColonistOfOwner) return true;
        if (foreignPlayerPawnOnMap) return true;
        if (viewed) return true;
        return false;
    }

    internal static bool HostKeepsDungeon(bool playerPawnOnMap, bool viewed) =>
        playerPawnOnMap || viewed;

    internal static bool GuestKeepsMap(bool viewing, bool ownColonistOnMap) =>
        viewing || ownColonistOnMap;

    internal static bool SameSnapshot(int savedUniqueId, int restoredUniqueId) =>
        savedUniqueId >= 0 && savedUniqueId == restoredUniqueId;
}
