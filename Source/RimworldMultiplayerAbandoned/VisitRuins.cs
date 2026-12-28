using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RimworldMultiplayer.Api;
using Verse;

namespace RimworldMultiplayerAbandoned;

[HarmonyPatch(typeof(WorldObject), nameof(WorldObject.GetFloatMenuOptions), typeof(Caravan))]
static class RuinMenu
{
    static void Postfix(WorldObject __instance, Caravan caravan, ref IEnumerable<FloatMenuOption> __result)
    {
        if (__instance is not AbandonedSettlement old || !VisitRuins.Allowed(old, caravan)) return;
        __result = __result.Concat(CaravanArrivalActionUtility.GetFloatMenuOptions(
            () => VisitRuins.Allowed(old, caravan),
            () => new VisitRuins { target = old }, "RMA_Visit".Translate(), caravan, old.Tile, old));
    }
}

public sealed class VisitRuins : CaravanArrivalAction
{
    internal AbandonedSettlement? target;
    public override string Label => "RMA_Visit".Translate();
    public override string ReportString => Label;

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_References.Look(ref target, "oldSettlement");
    }

    // Only a preserved ruin is a valid substitute for a marker consumed by
    // another caravan. Never enter an unrelated settlement on the same tile.
    internal static bool CanVisit(bool markerLive, MapParent? parent) =>
        parent is AbandonedColony || (markerLive && parent == null);

    internal static bool Allowed(AbandonedSettlement? old, Caravan caravan) =>
        KeepMap.Active && old != null && old.Tile.Valid && old.Tile.LayerDef == PlanetLayerDefOf.Surface
        && caravan.Faction?.def.isPlayer == true
        && CanVisit(old.Spawned, Find.WorldObjects.MapParentAt(old.Tile));

    public override FloatMenuAcceptanceReport StillValid(Caravan caravan, PlanetTile destinationTile)
    {
        if (target == null || target.Tile != destinationTile || !Allowed(target, caravan)) return false;
        return base.StillValid(caravan, destinationTile);
    }

    public override void Arrived(Caravan caravan)
    {
        var old = target;
        if (!Multiplayer.IsHost || old == null || caravan.Tile != old.Tile || !Allowed(old, caravan)) return;
        var existing = Find.WorldObjects.MapParentAt(old.Tile);
        if (existing != null)
        {
            if (existing is not AbandonedColony) return;
            KeepMap.RestoreIfStored(existing);
            if (!existing.HasMap || existing.Map.Disposed || existing.Map.Parent != existing)
            {
                Log.Warning(Startup.Log + $"Ruins unavailable parent={existing.ID}, caravan={caravan.ID}. Keeping the existing site.");
                Messages.Message("RMA_RestoreFailed".Translate(), MessageTypeDefOf.RejectInput, false);
                return;
            }
            using (Multiplayer.ColonyScope(caravan.Faction))
                CaravanEnterMapUtility.Enter(caravan, existing.Map, CaravanEnterMode.Edge, CaravanDropInventoryMode.DoNotDrop, false);
            return;
        }
        var site = (AbandonedColony)WorldObjectMaker.MakeWorldObject(KeepMap.AbandonedColonyDef);
        site.Tile = old.Tile;
        Find.WorldObjects.Add(site);
        try
        {
            var ruins = DefDatabase<GenStepDef>.GetNamed("RMA_Ruins");
            var map = site.HasMap
                ? site.Map
                : GetOrGenerateMapUtility.GetOrGenerateMap(site.Tile, site.def,
                    new[] { new GenStepWithParams(ruins, default) });
            if (map == null || map.Parent != site) return;
            old.Destroy();
            Log.Message(Startup.Log + $"Generated ruins map={map.uniqueID} tile={site.Tile}");
            using (Multiplayer.ColonyScope(caravan.Faction))
                CaravanEnterMapUtility.Enter(caravan, map, CaravanEnterMode.Edge, CaravanDropInventoryMode.DoNotDrop, false);
        }
        finally
        {
            if (!site.HasMap && site.Spawned) site.Destroy();
        }
    }
}
