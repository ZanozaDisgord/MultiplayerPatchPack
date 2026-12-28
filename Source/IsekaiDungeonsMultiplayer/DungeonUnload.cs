using System.Reflection;
using HarmonyLib;
using RimWorld.Planet;
using Verse;

namespace IsekaiDungeonsMultiplayer;

/// <summary>
/// Empty tower floors, deep floors and contract maps leave memory. The same
/// floor comes back from the map snapshot. The old in-memory dungeon cache
/// stays off.
/// </summary>
internal static class DungeonUnload
{
    static int allowDestroy;
    static readonly MethodInfo? holds = Bind.Type("MapSimLod.MapVault") is Type vault
        ? AccessTools.Method(vault, "Holds", new[] { typeof(int) }) : null;
    internal static bool Stored(int parentId) => holds?.Invoke(null, new object[] { parentId }) is true;

    internal static void Install(Harmony harmony)
    {
        PatchPrefix(harmony, "IsekaiDungeons.TowerFloors", "Open", nameof(OpenTowerPrefix), new[] { typeof(int) });
        PatchPrefix(harmony, "IsekaiDungeons.MultiFloorFloors", "Open", nameof(OpenDeepPrefix));
        PatchPrefix(harmony, "IsekaiDungeons.TowerFloors", "PollAbandoned", nameof(PollAbandonedPrefix));

        var destroy = AccessTools.Method(typeof(PocketMapUtility), nameof(PocketMapUtility.DestroyPocketMap), new[] { typeof(Map) });
        if (destroy != null)
            harmony.Patch(destroy, prefix: new HarmonyMethod(typeof(DungeonUnload), nameof(DestroyPocketPrefix)));
        else
            Bind.WarnMissing("PocketMapUtility.DestroyPocketMap");

        AllowDestroyOn(harmony, "IsekaiDungeons.TowerComponent", "EndTower");
        AllowDestroyOn(harmony, "IsekaiDungeons.MultiFloorFloors", "CloseAllFloorsOf");
        AllowDestroyOn(harmony, "IsekaiDungeons.Building_DungeonGate", "Collapse");
        AllowDestroyOn(harmony, "IsekaiDungeons.Building_DungeonGate", "FinishBreach");
    }

    static bool OpenTowerPrefix(int floor, ref Map? __result)
    {
        var map = CallRestore("RestoreTower", floor) as Map;
        if (map == null) return CallRestore("StoredFloor", "tower", floor, -1) is not true;
        __result = map;
        return false;
    }

    static bool OpenDeepPrefix(object dungeon, int floor, ref Map? __result)
    {
        int owner = dungeon is WorldObject world ? world.ID : -1;
        var map = CallRestore("RestoreDeep", owner, floor) as Map;
        if (map == null) return CallRestore("StoredFloor", "deep", floor, owner) is not true;
        __result = map;
        return false;
    }

    static bool PollAbandonedPrefix() => false;

    static bool DestroyPocketPrefix(Map map)
    {
        if (allowDestroy > 0 || map == null || !Cacheable(map)) return true;
        var vault = Bind.Type("MapSimLod.MapVault");
        if (vault == null) return true;
        var unload = AccessTools.Method(vault, "UnloadMap", new[] { typeof(Map) });
        if (unload == null) return true;
        try
        {
            if (unload?.Invoke(null, new object[] { map }) is true) return false;
        }
        catch (Exception e)
        {
            Log.Warning(Bind.Log + "Could not unload the empty floor: " + e.InnerException?.Message);
        }
        // A rejected or failed unload must leave the live floor intact.
        return false;
    }

    static bool Cacheable(Map map)
    {
        if (Bind.IsPocketFloor(map)) return true;
        return map.Parent?.GetType().Name is "DungeonContractSite" or "DungeonMapParent";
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
            prefix: new HarmonyMethod(typeof(DungeonUnload), nameof(BeginDestroy)),
            postfix: method == "EndTower" ? new HarmonyMethod(typeof(DungeonUnload), nameof(TowerEnded))
                : method == "CloseAllFloorsOf" ? new HarmonyMethod(typeof(DungeonUnload), nameof(DeepEnded)) : null,
            finalizer: new HarmonyMethod(typeof(DungeonUnload), nameof(EndDestroy)));
    }

    static void TowerEnded() => CallRestore("EndExpedition", "tower", -1);

    static void DeepEnded(WorldObject __0)
    {
        if (__0 != null) CallRestore("EndExpedition", "deep", __0.ID);
    }

    static void BeginDestroy() => allowDestroy++;

    static void EndDestroy()
    {
        if (allowDestroy > 0) allowDestroy--;
        if (allowDestroy == 0 && Bind.Type("MapSimLod.MapVault") is Type vault)
            AccessTools.Method(vault, "DropDungeonVaults")?.Invoke(null, null);
    }

    static object? CallRestore(string method, params object[] args)
    {
        var target = AccessTools.TypeByName("MapSimLod.MapVault");
        if (target == null) return null;
        try { return AccessTools.Method(target, method)?.Invoke(null, args); }
        catch (Exception e)
        {
            Log.Warning(Bind.Log + "Floor restore failed: " + e.InnerException?.Message);
            return null;
        }
    }

    static void PatchPrefix(Harmony harmony, string type, string method, string patch, Type[]? args = null)
    {
        var target = args == null ? Bind.Method(type, method) : Bind.Method(type, method, args);
        if (target == null)
        {
            var found = Bind.Type(type)?.GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
                .FirstOrDefault(item => item.Name == method);
            target = found;
        }
        if (target == null) { Bind.WarnMissing(type + "." + method); return; }
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(DungeonUnload), patch) { priority = Priority.First });
    }
}
