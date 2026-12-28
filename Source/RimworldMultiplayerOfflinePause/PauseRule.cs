namespace RimworldMultiplayerOfflinePause;

internal readonly record struct MapPresence(int OwnerColony, IReadOnlyList<int> PresentColonies);

/// <summary>
/// Decides whether a colony clock should stop. The live patch feeds it map
/// owners, the colonies standing on those maps, and who is still connected.
/// </summary>
internal static class PauseRule
{
    internal static bool ShouldPause(
        bool playing,
        bool host,
        bool ownClocks,
        bool pauseOnDisconnect,
        IReadOnlyList<MapPresence> maps,
        Func<int, bool> online)
    {
        if (!playing || !host || !ownClocks || !pauseOnDisconnect || maps.Count == 0)
            return false;

        var offlineOwner = false;
        var offlinePawn = false;
        foreach (var map in maps)
        {
            if (map.OwnerColony > 0 && online(map.OwnerColony))
                return false;
            if (map.OwnerColony > 0)
                offlineOwner = true;

            foreach (var colony in map.PresentColonies)
            {
                if (colony <= 0)
                    continue;
                if (online(colony))
                    return false;
                offlinePawn = true;
            }
        }

        return offlineOwner || offlinePawn;
    }

    internal static int ResolveOwner(IReadOnlyList<int> ownersFromMapThenParents)
    {
        foreach (var owner in ownersFromMapThenParents)
        {
            if (owner > 0)
                return owner;
        }
        return 0;
    }

    internal static int Apply(int speed, bool pause) => pause && speed != 0 ? 0 : speed;
}
