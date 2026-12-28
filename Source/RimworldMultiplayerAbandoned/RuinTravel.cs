using HarmonyLib;
using RimWorld.Planet;
using RimworldMultiplayer.Api;
using Verse;

namespace RimworldMultiplayerAbandoned;

// Runs on the host's main thread, including when the world clock is stationary.
internal sealed class RuinTravel
{
    readonly Dictionary<int, (PlanetTile Tile, PlanetTile Dest, float Cost, int Since)> stalled = new();
    readonly HashSet<int> online = new();
    // A caravan can stall again after any tile, including after a save/load.
    List<int> routes = new();
    public void ExposeData()
    {
        Scribe_Collections.Look(ref routes, "rmaRuinCaravans", LookMode.Value);
        routes ??= new List<int>();
    }

    internal static bool Track(bool moving, bool tracked, bool atRuins, bool toRuins) =>
        moving && (tracked || atRuins || toRuins);

    int frames, retryClock;
    int ticks;
    bool initialized;

    readonly Dictionary<int,int> retryAt = new();
    internal void Invalidate()
    {
        initialized = false;
        online.Clear();
        stalled.Clear();
        retryAt.Clear();
    }

    internal void Update()
    {
        if (++frames < 30) return;
        frames = 0;
        if (!Multiplayer.InSession || !Multiplayer.IsHost)
        {
            Invalidate();
            return;
        }
        var active = Multiplayer.Players.Where(p => p.Connected && !p.IsSpectator && p.Colony > 0)
            .Select(p => p.Colony).ToHashSet();
        if (initialized && online.SetEquals(active))
        {
            if(retryClock<=0 || (retryClock-=30)>0)return;
        }
        else stalled.Clear();
        retryClock=0;
        online.Clear();
        online.UnionWith(active);
        initialized = true;
        // OfflineSleep normally expires on game ticks, which may be paused at reconnect.
        try
        {
            var sleep = AccessTools.TypeByName("ColonyTogether.OfflineSleep");
            var clocks = AccessTools.TypeByName("ColonyTogether.ColonyClocks");
            if (sleep != null)
            {
                AccessTools.Field(sleep, "checkedAt")?.SetValue(null, int.MinValue);
                AccessTools.Method(sleep, "BeforeColonies", Type.EmptyTypes)?.Invoke(null, null);
            }
            if (clocks != null) AccessTools.Method(clocks, "Repace", Type.EmptyTypes)?.Invoke(null, null);
        }
        catch(Exception e)
        {
            // Clock refresh is optional. Keep the roster usable and retry independently.
            retryClock=120;
            Log.Warning(Startup.Log+"Clock refresh retry: "+e);
        }
    }

    internal static bool Stuck(int elapsed, float oldCost, float cost, bool movingNow, bool connected) =>
        connected && movingNow && elapsed >= 120 && float.IsFinite(cost) && cost == oldCost;

    internal static bool FinishHere(bool atDestination, bool ruinsAction, bool preservedSite) =>
        atDestination && (ruinsAction || preservedSite);

    internal void Tick()
    {
        ++ticks;
        if (!initialized || online.Count == 0 || !Multiplayer.InSession || !Multiplayer.IsHost) return;
        if (ticks % 30 != 0) return;
        var caravans = Find.WorldObjects.Caravans.ToArray();
        foreach (var id in retryAt.Keys.ToArray())
            if (!caravans.Any(c => c.ID == id)) retryAt.Remove(id);
        routes.RemoveAll(id => !caravans.Any(c => c.ID == id));
        foreach (var id in stalled.Keys.ToArray())
            if (!caravans.Any(c => c.ID == id)) stalled.Remove(id);
        Process(caravans, Advance, (id,e) => Log.Warning(Startup.Log + $"Caravan {id} will retry in 300 ticks: {e}"));
    }

    internal void Process(IEnumerable<Caravan> caravans, Action<Caravan> advance, Action<int, Exception> report)
    {
        foreach (var c in caravans)
        {
            if (c == null) continue;
            int id = c.ID;
            if (retryAt.TryGetValue(id, out int due) && unchecked(ticks - due) < 0) continue;
            retryAt.Remove(id);
            try { advance(c); }
            catch (Exception e)
            {
                stalled.Remove(id);
                retryAt[id] = unchecked(ticks + 300);
                report(id,e);
            }
        }
    }

    void Advance(Caravan c)
    {
        var path = c.pather;
        if (path == null || !c.Spawned || !path.Moving)
        {
            routes.Remove(c.ID);
            stalled.Remove(c.ID);
            return;
        }
        bool tracked = routes.Contains(c.ID);
        if (!Track(path.Moving, tracked,
            !tracked && Find.WorldObjects.MapParentAt(c.Tile) is AbandonedColony,
            !tracked && (path.ArrivalAction is VisitRuins or CaravanArrivalAction_SettleAbandoned ||
                (path.Destination.Valid && Find.WorldObjects.MapParentAt(path.Destination) is AbandonedColony)))) return;
        if (!tracked) routes.Add(c.ID);
        // Keep the route through rest and pauses, but never bank paused time.
        if (!path.MovingNow)
        {
            stalled.Remove(c.ID);
            return;
        }
        if (!stalled.TryGetValue(c.ID, out var prev) || prev.Tile != c.Tile ||
            prev.Dest != path.Destination || prev.Cost != path.nextTileCostLeft)
        {
            stalled[c.ID] = (c.Tile, path.Destination, path.nextTileCostLeft, ticks);
            return;
        }
        if (ticks - prev.Since < 120) return;
        stalled.Remove(c.ID);
        bool connected = c.PawnsListForReading.Any(p => p != null && !p.Dead && p.Faction != null &&
            p.Faction == c.Faction && p.RaceProps.Humanlike && !p.IsPrisoner &&
            online.Contains(MpOwnership.ColonyOf(p)));
        if (!Stuck(ticks - prev.Since, prev.Cost, path.nextTileCostLeft,
            path.MovingNow, connected)) return;
        // No progress for eight vanilla update intervals. Let vanilla revalidate
        // the destination and pay only the missed interval, never teleport.
        using (Multiplayer.ColonyScope(c.Faction))
            RecoverPath(c);
        if (!c.Spawned) return;
        if (c.Tile != prev.Tile || !path.Moving)
            Log.Message(Startup.Log + $"Ruin travel caravan={c.ID} tile={prev.Tile}->{c.Tile} destination={prev.Dest} moving={path.Moving}");
        else
            stalled[c.ID] = (c.Tile, path.Destination, path.nextTileCostLeft, ticks);
    }

    internal static void RecoverPath(Caravan caravan)
    {
        var path = caravan.pather;
        if (!caravan.Spawned || path == null || !path.MovingNow) return;
        var action = path.ArrivalAction;
        if (action != null && caravan.Tile == path.Destination)
        {
            if (FinishHere(true, action is VisitRuins or CaravanArrivalAction_SettleAbandoned,
                Find.WorldObjects.MapParentAt(caravan.Tile) is AbandonedColony))
            {
                // Use the game's own stop, revalidation and arrival dispatch in that order.
                var arrive = AccessTools.Method(typeof(Caravan_PathFollower), "PatherArrived", Type.EmptyTypes)
                    ?? throw new MissingMethodException("Caravan_PathFollower.PatherArrived");
                arrive.Invoke(path, null);
                return;
            }
        }
        path.PatherTickInterval(path.nextTileCostLeft <= 0 ? 1 : 120);
    }
}
