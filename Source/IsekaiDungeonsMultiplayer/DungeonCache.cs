using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RimworldMultiplayer.Api;
using Verse;

namespace IsekaiDungeonsMultiplayer;

/// <summary>
/// Empty dungeon floors stay in the world. The host stops their simulation,
/// leaves loot, fog, corpses and the floor record in place, and wakes the same
/// map when a party returns. Pocket maps are not regenerated on re-entry.
/// </summary>
internal static class DungeonCache
{
    const int EmptyGraceTicks = 150;
    const string ViewChannel = "isekai.cacheview";

    static readonly Dictionary<int, int> emptySince = new();
    static readonly HashSet<int> cached = new();
    static readonly Dictionary<int, int> views = new();
    static int allowDestroy;
    static bool channelReady;

    internal static bool IsCached(Map? map) => map != null && cached.Contains(map.uniqueID);

    internal static bool Cacheable(Map? map)
    {
        if (map == null || map.Disposed) return false;
        if (Bind.IsPocketFloor(map)) return true;
        if (map.IsPocketMap && map.components.Any(c => c?.GetType().FullName == "IsekaiDungeons.DungeonMapComponent"))
            return true;
        return IsContractSite(map);
    }

    internal static bool HasPlayerPawn(Map map)
    {
        foreach (var pawn in map.mapPawns.AllPawnsSpawned)
        {
            if (pawn == null || pawn.Dead) continue;
            if (pawn.Faction?.IsPlayer == true || pawn.IsPrisonerOfColony || pawn.HostFaction?.IsPlayer == true)
                return true;
        }
        return false;
    }

    internal static void Install(Harmony harmony)
    {
        PatchPrefix(harmony, "IsekaiDungeons.TowerFloors", "Open", nameof(OpenTowerPrefix), new[] { typeof(int) });
        PatchPrefix(harmony, "IsekaiDungeons.MultiFloorFloors", "Open", nameof(OpenDeepPrefix));
        PatchPrefix(harmony, "IsekaiDungeons.TowerFloors", "Retire", nameof(RetirePrefix), new[] { typeof(Map), typeof(Map) });
        PatchPrefix(harmony, "IsekaiDungeons.TowerFloors", "PollAbandoned", nameof(PollAbandonedPrefix));
        PatchPostfix(harmony, "IsekaiDungeons.TowerFloors", "get_LiveFloor", nameof(LiveFloorPostfix));
        PatchPostfix(harmony, "IsekaiDungeons.MultiFloorFloors", "LiveFloorOf", nameof(LiveFloorOfPostfix));

        var destroy = AccessTools.Method(typeof(PocketMapUtility), nameof(PocketMapUtility.DestroyPocketMap), new[] { typeof(Map) });
        if (destroy != null)
            harmony.Patch(destroy, prefix: new HarmonyMethod(typeof(DungeonCache), nameof(DestroyPocketPrefix)));
        else
            Bind.WarnMissing("PocketMapUtility.DestroyPocketMap");

        var site = Bind.Type("IsekaiDungeons.DungeonContractSite");
        var remove = site == null ? null : AccessTools.Method(site, "ShouldRemoveMapNow");
        if (remove != null)
            harmony.Patch(remove, prefix: new HarmonyMethod(typeof(DungeonCache), nameof(KeepContractMapPrefix)));

        AllowDestroyOn(harmony, "IsekaiDungeons.Building_DungeonGate", "Collapse");
        AllowDestroyOn(harmony, "IsekaiDungeons.Building_DungeonGate", "FinishBreach");
        AllowDestroyOn(harmony, "IsekaiDungeons.MultiFloorFloors", "CloseAllFloorsOf");
        AllowDestroyOn(harmony, "IsekaiDungeons.TowerComponent", "EndTower");

        harmony.Patch(AccessTools.Method(typeof(Pawn), nameof(Pawn.SpawnSetup)),
            postfix: new HarmonyMethod(typeof(DungeonCache), nameof(PawnSpawned)));
        harmony.Patch(AccessTools.Method(typeof(Map), nameof(Map.MapPreTick)),
            prefix: new HarmonyMethod(typeof(DungeonCache), nameof(SkipMap)));
        harmony.Patch(AccessTools.Method(typeof(Map), nameof(Map.MapPostTick)),
            prefix: new HarmonyMethod(typeof(DungeonCache), nameof(SkipMap)));
        harmony.Patch(AccessTools.Method(typeof(Thing), nameof(Thing.DoTick)),
            prefix: new HarmonyMethod(typeof(DungeonCache), nameof(SkipThing)));
        harmony.Patch(AccessTools.Method(typeof(Thing), nameof(Thing.TickRare)),
            prefix: new HarmonyMethod(typeof(DungeonCache), nameof(SkipRare)));
        harmony.Patch(AccessTools.Method(typeof(Thing), nameof(Thing.TickLong)),
            prefix: new HarmonyMethod(typeof(DungeonCache), nameof(SkipRare)));
    }

    static bool SkipMap(Map __instance) => !SkipSimulation(__instance);

    static bool SkipThing(Thing __instance)
    {
        if (!IsCached(__instance.MapHeld)) return true;
        return __instance is Fire || __instance is Projectile;
    }

    static bool SkipRare(Thing __instance) => !IsCached(__instance.MapHeld);

    internal static void Register()
    {
        if (channelReady || !Multiplayer.Available) return;
        Multiplayer.RegisterPlayerHandler(ViewChannel, payload => { });
        Multiplayer.RegisterInputChannel(ViewChannel, ReceiveView);
        channelReady = true;
    }

    internal static void ReportView()
    {
        if (!Multiplayer.InSession || Multiplayer.IsHost) return;
        int id = WorldRendererUtility.WorldSelected || Find.CurrentMap == null ? -1 : Find.CurrentMap.uniqueID;
        Multiplayer.SendInput(ViewChannel, id.ToString());
    }

    internal static void TickHost()
    {
        if (Multiplayer.InSession && !Multiplayer.IsHost) return;
        if (Find.Maps == null) return;

        int now = Find.TickManager.TicksGame;
        foreach (var map in Find.Maps)
        {
            if (!Cacheable(map)) continue;
            if (HasPlayerPawn(map) || Viewed(map))
            {
                Wake(map);
                continue;
            }

            if (!emptySince.TryGetValue(map.uniqueID, out int since))
            {
                emptySince[map.uniqueID] = now;
                continue;
            }

            if (now - since >= EmptyGraceTicks)
                Sleep(map);
        }

        if (cached.Count == 0) return;
        foreach (var map in Find.Maps)
        {
            if (!IsCached(map)) continue;
            TickHeldFire(map);
        }
    }

    internal static bool SkipSimulation(Map? map)
    {
        if (!IsCached(map)) return false;
        if (Multiplayer.InSession && !Multiplayer.IsHost) return true;
        return true;
    }

    internal static void Wake(Map map)
    {
        emptySince.Remove(map.uniqueID);
        if (!cached.Remove(map.uniqueID)) return;
        try
        {
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            map.mapDrawer.RegenerateEverythingNow();
        }
        catch (Exception e)
        {
            Log.Warning(Bind.Log + "Dungeon cache wake failed: " + e.Message);
        }
    }

    static void Sleep(Map map)
    {
        emptySince[map.uniqueID] = Find.TickManager.TicksGame;
        cached.Add(map.uniqueID);
    }

    static bool Viewed(Map map)
    {
        if (!WorldRendererUtility.WorldSelected && Find.CurrentMap == map) return true;
        if (!Multiplayer.InSession) return false;
        foreach (var player in Multiplayer.Players)
        {
            if (!player.Connected || player.IsSpectator) continue;
            if (views.TryGetValue(player.Slot, out int id) && id == map.uniqueID) return true;
        }
        return false;
    }

    static void ReceiveView(int slot, string payload)
    {
        if (int.TryParse(payload, out int id)) views[slot] = id;
    }

    static void TickHeldFire(Map map)
    {
        var fires = map.listerThings.ThingsOfDef(ThingDefOf.Fire);
        for (int i = fires.Count - 1; i >= 0; i--)
        {
            var fire = fires[i];
            if (fire == null || fire.Destroyed) continue;
            try { fire.DoTick(); }
            catch (Exception e) { Log.ErrorOnce(Bind.Log + "Cached fire tick: " + e, fire.thingIDNumber); }
        }

        var things = map.listerThings.AllThings;
        for (int i = things.Count - 1; i >= 0; i--)
        {
            if (things[i] is not Projectile projectile || projectile.Destroyed) continue;
            try { projectile.DoTick(); }
            catch (Exception e) { Log.ErrorOnce(Bind.Log + "Cached projectile tick: " + e, projectile.thingIDNumber); }
        }
    }

    static bool OpenTowerPrefix(int floor, ref Map? __result)
    {
        var existing = FindTowerFloor(floor);
        if (existing == null) return true;
        Wake(existing);
        __result = existing;
        return false;
    }

    static bool OpenDeepPrefix(object dungeon, int floor, ref Map? __result)
    {
        var existing = FindDeepFloor(dungeon, floor);
        if (existing == null) return true;
        Wake(existing);
        __result = existing;
        return false;
    }

    static bool RetirePrefix(Map floorMap, Map destination)
    {
        if (!Cacheable(floorMap) || !Bind.IsTowerOrDeepFloor(floorMap)) return true;
        if (destination != null)
        {
            // Climb still moves the party. DestroyPocketMap is skipped so the
            // emptied floor stays cached with its loot and fog.
            return true;
        }

        CacheExit(floorMap);
        return false;
    }

    static bool PollAbandonedPrefix() => false;

    static void LiveFloorPostfix(ref Map? __result)
    {
        if (__result != null && IsCached(__result) && !HasPlayerPawn(__result))
            __result = null;
    }

    static void LiveFloorOfPostfix(ref Map? __result) => LiveFloorPostfix(ref __result);

    static bool DestroyPocketPrefix(Map map)
    {
        if (allowDestroy > 0 || !Cacheable(map)) return true;
        Sleep(map);
        return false;
    }

    static bool KeepContractMapPrefix(MapParent __instance, ref bool __result, ref bool alsoRemoveWorldObject)
    {
        if (__instance?.Map == null || !IsContractSite(__instance.Map)) return true;
        if (!ContractOpen(__instance)) return true;
        __result = false;
        alsoRemoveWorldObject = false;
        if (!HasPlayerPawn(__instance.Map) && !Viewed(__instance.Map))
            Sleep(__instance.Map);
        return false;
    }

    static void AllowDestroyOn(Harmony harmony, string type, string method)
    {
        var target = Bind.Method(type, method);
        if (target == null)
        {
            Bind.WarnMissing(type + "." + method);
            return;
        }
        harmony.Patch(target,
            prefix: new HarmonyMethod(typeof(DungeonCache), nameof(BeginDestroy)),
            finalizer: new HarmonyMethod(typeof(DungeonCache), nameof(EndDestroy)));
    }

    static void BeginDestroy() => allowDestroy++;

    static void EndDestroy()
    {
        if (allowDestroy > 0) allowDestroy--;
    }

    static void PawnSpawned(Pawn __instance)
    {
        var map = __instance?.Map;
        if (map != null && IsCached(map) && HasPlayerPawn(map))
            Wake(map);
    }

    static void CacheExit(Map floorMap)
    {
        if (floorMap == null || floorMap.Disposed || !Find.Maps.Contains(floorMap)) return;
        Bind.CallStatic("IsekaiDungeons.TowerFloors", "HarvestRecord", floorMap);

        var rescued = new List<Pawn>();
        foreach (var pawn in floorMap.mapPawns.AllPawnsSpawned.ToList())
        {
            if (pawn == null || pawn.Dead) continue;
            bool ours = pawn.Faction?.IsPlayer == true || pawn.IsPrisonerOfColony || pawn.HostFaction?.IsPlayer == true;
            if (!ours) continue;
            pawn.DeSpawn();
            rescued.Add(pawn);
        }

        var deep = Bind.CallStatic("IsekaiDungeons.MultiFloorFloors", "OwnerOf", floorMap);
        var tile = ExitTile(floorMap, deep);
        var deliver = AccessTools.Method(Bind.Type("IsekaiDungeons.TowerFloors"), "DeliverToWorld");
        if (deliver != null)
            deliver.Invoke(null, new object?[] { rescued, new List<Thing>(), tile, deep });
        else
            Log.Error(Bind.Log + "TowerFloors.DeliverToWorld not found; party left the cached floor without a caravan.");

        Sleep(floorMap);
    }

    static PlanetTile ExitTile(Map floorMap, object? deep)
    {
        var method = AccessTools.Method(Bind.Type("IsekaiDungeons.TowerFloors"), "ExitTileFor");
        if (method?.Invoke(null, new[] { floorMap, deep }) is PlanetTile tile && tile.Valid)
            return tile;
        if (floorMap.Parent != null && floorMap.Parent.Tile.Valid)
            return floorMap.Parent.Tile;
        return floorMap.Tile;
    }

    static Map? FindTowerFloor(int floor)
    {
        int colony = Multiplayer.InSession ? Multiplayer.Player(Multiplayer.CurrentPlayer)?.Colony ?? -1 : -1;
        Map? fallback = null;
        foreach (var map in Find.Maps)
        {
            if (!Bind.IsTowerFloor(map)) continue;
            if (Expeditions.Installed && Expeditions.FloorNumber(map) != floor) continue;
            if (!Expeditions.Installed && (int)(Bind.Get(map.Parent, "floor") ?? 0) != floor) continue;
            if (colony > 0 && !MapBelongsToColony(map, colony) && HasPlayerPawn(map)) continue;
            if (IsCached(map) || !HasPlayerPawn(map)) return map;
            fallback ??= map;
        }
        return fallback;
    }

    static Map? FindDeepFloor(object dungeon, int floor)
    {
        int ownerId = Bind.Get(dungeon, "ID") is int id ? id : -1;
        if (ownerId < 0 && dungeon is WorldObject world) ownerId = world.ID;
        foreach (var map in Find.Maps)
        {
            if (!Bind.IsMultiFloor(map)) continue;
            if ((int)(Bind.Get(map.Parent, "floor") ?? 0) != floor) continue;
            if (ownerId >= 0 && (int)(Bind.Get(map.Parent, "ownerId") ?? -1) != ownerId) continue;
            return map;
        }
        return null;
    }

    static bool MapBelongsToColony(Map map, int colony)
    {
        foreach (var pawn in map.mapPawns.AllPawnsSpawned)
        {
            if (pawn?.Faction?.IsPlayer != true) continue;
            if (Multiplayer.ThingColony(pawn) == colony) return true;
        }
        return !HasPlayerPawn(map);
    }

    static bool IsContractSite(Map map) =>
        map.Parent?.GetType().FullName == "IsekaiDungeons.DungeonContractSite";

    static bool ContractOpen(MapParent site)
    {
        var compType = Bind.Type("IsekaiDungeons.WorldObjectComp_DungeonContract");
        if (compType == null) return true;
        var get = AccessTools.Method(site.GetType(), "GetComponent")?.MakeGenericMethod(compType)
            ?? site.GetType().GetMethods().FirstOrDefault(m => m.Name == "GetComponent" && m.IsGenericMethod);
        object? comp = null;
        try { comp = get?.Invoke(site, null); }
        catch { comp = null; }
        if (comp == null) return true;
        return Bind.Get(comp, "contractResolved") is not true;
    }

    static void PatchPrefix(Harmony harmony, string type, string method, string patch, Type[]? args = null)
    {
        var target = args == null ? Bind.Method(type, method) : Bind.Method(type, method, args);
        if (target == null)
        {
            var found = Bind.Type(type)?.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == method);
            target = found;
        }
        if (target == null) { Bind.WarnMissing(type + "." + method); return; }
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(DungeonCache), patch) { priority = Priority.First });
    }

    static void PatchPostfix(Harmony harmony, string type, string method, string patch)
    {
        var target = Bind.Method(type, method) ?? Bind.Type(type)?.GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance);
        if (target == null) { Bind.WarnMissing(type + "." + method); return; }
        harmony.Patch(target, postfix: new HarmonyMethod(typeof(DungeonCache), patch) { priority = Priority.Last });
    }
}

