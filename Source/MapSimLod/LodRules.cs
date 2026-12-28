namespace MapSimLod;

internal enum MapLod
{
    Full,
    Paused,
}

/// <summary>
/// Pure settlement rules. A running colony always simulates in full so async
/// clocks keep the settlement alive. Only a paused player settlement is cheap.
/// </summary>
internal static class LodRules
{
    internal const int PausedSpeed = 0;

    internal static bool IsPlayerSettlement(bool playerHome, bool abandonedColony, bool playerSettlementParent) =>
        playerHome || abandonedColony || playerSettlementParent;

    internal static bool ColonyPaused(bool clockOn, int clockSpeed, bool vanillaPaused) =>
        clockOn ? clockSpeed == PausedSpeed : vanillaPaused;

    internal static MapLod Decide(bool playerSettlement, bool paused)
    {
        if (!playerSettlement) return MapLod.Full;
        if (paused) return MapLod.Paused;
        return MapLod.Full;
    }

    internal static bool HostSimulates(MapLod lod) => lod != MapLod.Paused;

    internal static bool ClientKeepsLive(bool playerSettlement, bool paused, bool currentMap, bool worldSelected)
    {
        if (!playerSettlement) return true;
        if (!worldSelected && currentMap) return true;
        return !paused;
    }
}
