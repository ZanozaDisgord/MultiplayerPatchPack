using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace IsekaiDungeonsMultiplayer;

/// <summary>
/// Isekai pocket maps are saved with mapInfo.parent = null even though the
/// pocket parent itself is still in the world. After a load the floor has no
/// parent, so the tower walk orders ignore it and ColonyTogether never gives
/// the map a clock. Reattach the parent before the next save, and again after
/// load once things have spawned, then wake the floor clock.
///
/// Mid-session delivery never calls Game.FinalizeInit. A surface floor then
/// reaches MapPlantGrowthRateCalculator.BuildFor with an invalid tile and
/// the guest drops out of the session. Repair the parent and a real tile
/// before that cache is built, including when the parent is not in the
/// guest world yet.
/// </summary>
internal static class PocketRepair
{
    static readonly Type? ClockType = Bind.Type("ColonyTogether.MapClock");
    static readonly MethodInfo? MapReady = Bind.Type("ColonyTogether.ColonyClocks") == null || ClockType == null
        ? null
        : AccessTools.Method(Bind.Type("ColonyTogether.ColonyClocks"), "MapReady", new[] { typeof(Map), ClockType });

    static readonly HashSet<MapParent> standIns = new();
    static readonly HashSet<int> warnedMaps = new();

    internal static void Install(Harmony harmony)
    {
        var expose = AccessTools.Method(typeof(Map), nameof(Map.ExposeData));
        if (expose == null)
        {
            Bind.WarnMissing("Map.ExposeData");
            return;
        }
        harmony.Patch(expose,
            prefix: new HarmonyMethod(typeof(PocketRepair), nameof(BeforeSave)),
            postfix: new HarmonyMethod(typeof(PocketRepair), nameof(AfterSave)));

        var buildFor = AccessTools.Method(typeof(MapPlantGrowthRateCalculator), nameof(MapPlantGrowthRateCalculator.BuildFor), new[] { typeof(Map) });
        if (buildFor == null)
        {
            Bind.WarnMissing("MapPlantGrowthRateCalculator.BuildFor(Map)");
            return;
        }
        harmony.Patch(buildFor, prefix: new HarmonyMethod(typeof(PocketRepair), nameof(BeforePlantGrowth)));
    }

    // Map.ExposeData writes mapInfo before anything else. Put the parent back
    // first so the save keeps the reference vanilla pocket maps already keep.
    static void BeforeSave()
    {
        if (Scribe.mode != LoadSaveMode.Saving) return;
        Restore(rearm: false);
        if (Find.Maps == null) return;
        foreach (var map in Find.Maps)
        {
            if (map != null && IsStandIn(map, map.Parent))
                map.info.parent = null;
        }
    }

    static void AfterSave()
    {
        if (Scribe.mode == LoadSaveMode.Saving)
            Restore(rearm: false);
    }

    static void BeforePlantGrowth(Map map)
    {
        if (map == null) return;
        try
        {
            PrepareForGrowth(map);
        }
        catch (Exception exception)
        {
            Log.Warning(Bind.Log + $"Pocket map {map.uniqueID} growth repair: " + exception.Message);
        }
    }

    internal static void AfterLoad()
    {
        Restore(rearm: true);
    }

    internal static void RepairLive()
    {
        Restore(rearm: true);
    }

    static void Restore(bool rearm)
    {
        if (Find.World == null || Current.Game?.Maps == null) return;

        List<PocketMapParent>? looseParents = null;
        foreach (var map in Find.Maps)
        {
            if (map == null || map.Disposed || !NeedsRepair(map, ref looseParents)) continue;
            RepairOne(map, looseParents ??= LooseParents(), rearm);
        }
    }

    internal static void PrepareForGrowth(Map map)
    {
        if (map == null || !map.IsPocketMap) return;
        if (!IsIsekaiMap(map) && map.Parent != null && map.Tile.Valid) return;

        RepairOne(map, LooseParents(), rearm: false);
        ApplyFallbackTile(map);
    }

    static void RepairOne(Map map, List<PocketMapParent> looseParents, bool rearm)
    {
        bool attached = false;
        if (map.Parent == null || IsStandIn(map, map.Parent))
        {
            var parent = Match(map, looseParents);
            if (parent == null)
            {
                if (map.Parent == null && warnedMaps.Add(map.uniqueID))
                    Log.Warning(Bind.Log + $"Pocket map {map.uniqueID} loaded without a parent and none matched.");
            }
            else
            {
                looseParents.Remove(parent);
                if (map.Parent != null) standIns.Remove(map.Parent);
                map.info.parent = parent;
                try { parent.FinalizeLoading(); }
                catch (Exception exception)
                {
                    Log.Warning(Bind.Log + $"Pocket parent {parent.ID} finalize: " + exception.Message);
                }
                Log.Message(Bind.Log + $"Restored pocket parent {parent.ID} for map={map.uniqueID}.");
                attached = true;
            }
        }

        EnsureTile(map);
        if (!map.Tile.Valid)
            ApplyFallbackTile(map);

        if (!attached || !rearm) return;
        TowerMove.PrepareFloor(map);
        Rearm(map);
    }

    static void ApplyFallbackTile(Map map)
    {
        if (map.Tile.Valid) return;

        var tile = FallbackTile(map, map.Parent as PocketMapParent);
        if (!tile.Valid)
        {
            if (warnedMaps.Add(-map.uniqueID - 1))
                Log.Warning(Bind.Log + $"Pocket map {map.uniqueID} has no valid tile before plant growth.");
            return;
        }

        if (map.Parent != null)
        {
            SetTile(map.Parent, tile);
            return;
        }

        var standIn = MakeStandIn(tile);
        if (standIn == null)
        {
            if (warnedMaps.Add(-map.uniqueID - 1))
                Log.Warning(Bind.Log + $"Pocket map {map.uniqueID} has no parent in the guest world and no stand-in tile.");
            return;
        }

        map.info.parent = standIn;
        standIns.Add(standIn);
        if (warnedMaps.Add(map.uniqueID + 1000000))
            Log.Warning(Bind.Log + $"Pocket map {map.uniqueID} has no parent in the guest world yet; using fallback tile {tile.tileId}.");
    }

    static void EnsureTile(Map map)
    {
        if (map.Parent == null) return;
        if (map.Parent.Tile.Valid) return;

        var tile = FallbackTile(map, map.Parent as PocketMapParent);
        if (!tile.Valid)
        {
            if (warnedMaps.Add(map.uniqueID))
                Log.Warning(Bind.Log + $"Pocket map {map.uniqueID} parent {map.Parent.ID} has no valid tile.");
            return;
        }

        SetTile(map.Parent, tile);
        Log.Message(Bind.Log + $"Restored tile {tile.tileId} for pocket map={map.uniqueID}.");
    }

    static bool NeedsRepair(Map map, ref List<PocketMapParent>? looseParents)
    {
        if (!map.IsPocketMap) return false;
        if (!IsIsekaiMap(map) && map.Parent != null && !IsStandIn(map, map.Parent)) return false;
        if (map.Parent == null || IsStandIn(map, map.Parent))
            return IsIsekaiMap(map) || (looseParents ??= LooseParents()).Count > 0;
        return !map.Tile.Valid && IsIsekaiMap(map);
    }

    static bool IsIsekaiMap(Map map)
    {
        if (IsIsekaiParent(map.Parent)) return true;
        return HasDungeonComponent(map);
    }

    static bool IsIsekaiParent(MapParent? parent) =>
        parent != null && parent.GetType().FullName is "IsekaiDungeons.DungeonMapParent"
            or "IsekaiDungeons.TowerFloorMapParent" or "IsekaiDungeons.MultiFloorMapParent";

    static bool IsStandIn(Map? map, MapParent? parent)
    {
        if (parent == null) return false;
        if (standIns.Contains(parent)) return true;
        return map != null && parent.GetType() == typeof(PocketMapParent) && HasDungeonComponent(map);
    }

    internal static bool HasDungeonComponent(Map map) =>
        map.components != null &&
        map.components.Any(c => c?.GetType().FullName == "IsekaiDungeons.DungeonMapComponent");

    static List<PocketMapParent> LooseParents()
    {
        var claimed = new HashSet<MapParent>();
        if (Find.Maps != null)
        {
            foreach (var map in Find.Maps)
            {
                if (map?.Parent != null && !IsStandIn(map, map.Parent))
                    claimed.Add(map.Parent);
            }
        }

        var loose = new List<PocketMapParent>();
        var seen = new HashSet<PocketMapParent>();
        void Consider(PocketMapParent? parent)
        {
            if (parent == null || parent.Destroyed || claimed.Contains(parent) || !seen.Add(parent)) return;
            if (IsIsekaiParent(parent) && !DungeonUnload.Stored(parent.ID)) loose.Add(parent);
        }

        var world = Find.World;
        if (world?.pocketMaps != null)
        {
            foreach (var parent in world.pocketMaps)
                Consider(parent);
        }
        if (world?.worldObjects is { } worldObjects)
        {
            foreach (var obj in worldObjects.AllWorldObjects)
                Consider(obj as PocketMapParent);
        }
        return loose;
    }

    static PocketMapParent? Match(Map map, List<PocketMapParent> parents)
    {
        var byPortal = ByPortal(map, parents);
        if (byPortal != null) return byPortal;

        PocketMapParent? byTick = null;
        int tickMatches = 0;
        foreach (var parent in parents)
        {
            if (parent.creationGameTicks != map.generationTick) continue;
            tickMatches++;
            byTick = parent;
        }
        if (tickMatches == 1) return byTick;

        if (map.generatorDef != null)
        {
            PocketMapParent? byGenerator = null;
            int generatorMatches = 0;
            foreach (var parent in parents)
            {
                if (parent.mapGenerator != map.generatorDef) continue;
                generatorMatches++;
                byGenerator = parent;
            }
            if (generatorMatches == 1) return byGenerator;
        }

        return null;
    }

    static PocketMapParent? ByPortal(Map map, List<PocketMapParent> parents)
    {
        if (map.listerThings == null) return null;
        foreach (var thing in map.listerThings.AllThings)
        {
            if (thing is not PocketMapExit exit || exit.entrance?.Map == null) continue;
            if (exit.entrance.PocketMap != null && exit.entrance.PocketMap != map) continue;

            PocketMapParent? found = null;
            int matches = 0;
            foreach (var parent in parents)
            {
                if (parent.GetType().FullName != "IsekaiDungeons.DungeonMapParent" ||
                    parent.sourceMap != exit.entrance.Map) continue;
                matches++;
                found = parent;
            }
            if (matches == 1) return found;
        }
        return null;
    }

    static PlanetTile FallbackTile(Map map, PocketMapParent? parent)
    {
        if (parent != null && parent.Tile.Valid) return parent.Tile;

        var tower = TowerTile();
        if (tower.Valid && IsTowerFloor(map, parent)) return tower;

        if (parent?.sourceMap != null && parent.sourceMap.Tile.Valid)
            return parent.sourceMap.Tile;

        var source = SourceFromExit(map);
        if (source.Valid) return source;

        var deep = MultiFloorTile(parent);
        if (deep.Valid) return deep;

        var home = Find.AnyPlayerHomeMap;
        if (home != null && home.Tile.Valid) return home.Tile;

        if (tower.Valid) return tower;

        if (Find.Maps != null)
        {
            foreach (var other in Find.Maps)
            {
                if (other == null || other == map || other.IsPocketMap) continue;
                if (other.Tile.Valid) return other.Tile;
            }
        }

        return PlanetTile.Invalid;
    }

    static bool IsTowerFloor(Map map, PocketMapParent? parent)
    {
        if (parent?.GetType().FullName == "IsekaiDungeons.TowerFloorMapParent") return true;
        return map.generatorDef?.defName?.StartsWith("IsekaiDungeons_Tower", StringComparison.Ordinal) == true;
    }

    static PlanetTile TowerTile()
    {
        if (Find.World?.worldObjects is not { } worldObjects) return PlanetTile.Invalid;
        foreach (var obj in worldObjects.AllWorldObjects)
        {
            if (obj?.GetType().FullName != "IsekaiDungeons.WorldObject_Tower") continue;
            if (obj.Tile.Valid) return obj.Tile;
        }
        return PlanetTile.Invalid;
    }

    static PlanetTile MultiFloorTile(PocketMapParent? parent)
    {
        if (parent?.GetType().FullName != "IsekaiDungeons.MultiFloorMapParent") return PlanetTile.Invalid;
        if (Bind.Get(parent, "ownerId") is not int ownerId || ownerId < 0) return PlanetTile.Invalid;
        if (Find.World?.worldObjects is not { } worldObjects) return PlanetTile.Invalid;
        foreach (var obj in worldObjects.AllWorldObjects)
        {
            if (obj == null || obj.ID != ownerId) continue;
            if (obj.Tile.Valid) return obj.Tile;
        }
        return PlanetTile.Invalid;
    }

    static PlanetTile SourceFromExit(Map map)
    {
        if (map.listerThings == null) return PlanetTile.Invalid;
        foreach (var thing in map.listerThings.AllThings)
        {
            if (thing is not PocketMapExit exit || exit.entrance?.Map == null) continue;
            if (exit.entrance.Map.Tile.Valid) return exit.entrance.Map.Tile;
        }
        return PlanetTile.Invalid;
    }

    static PocketMapParent? MakeStandIn(PlanetTile tile)
    {
        var def = DefDatabase<WorldObjectDef>.GetNamedSilentFail("PocketMap")
            ?? DefDatabase<WorldObjectDef>.GetNamedSilentFail("IsekaiDungeons_DungeonMapParent");
        if (def == null) return null;
        try
        {
            if (WorldObjectMaker.MakeWorldObject(def) is not PocketMapParent parent) return null;
            SetTile(parent, tile);
            return parent.Tile.Valid ? parent : null;
        }
        catch (Exception exception)
        {
            Log.Warning(Bind.Log + "Pocket stand-in: " + exception.Message);
            return null;
        }
    }

    static void SetTile(MapParent parent, PlanetTile tile)
    {
        if (parent == null || !tile.Valid || parent.Tile == tile) return;
        try { parent.Tile = tile; }
        catch (Exception exception)
        {
            Log.Warning(Bind.Log + $"Pocket parent {parent.ID} tile: " + exception.Message);
        }
    }

    static void Rearm(Map map)
    {
        if (MapReady == null || ClockType == null) return;
        MapComponent? clock = null;
        foreach (var component in map.components)
        {
            if (component != null && ClockType.IsInstanceOfType(component))
            {
                clock = component;
                break;
            }
        }
        if (clock == null) return;
        try
        {
            MapReady.Invoke(null, new object[] { map, clock });
        }
        catch (Exception exception)
        {
            Log.Warning(Bind.Log + $"Pocket map {map.uniqueID} clock: " + exception.Message);
        }
    }
}
