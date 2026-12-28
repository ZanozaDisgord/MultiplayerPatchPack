using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimworldMultiplayer.Api;
using Verse;

namespace IsekaiDungeonsMultiplayer;

/// <summary>
/// Only the host simulates. Dungeon map ticks wake rooms, spring traps and
/// pay clears, so a player's game must not run them. The title card is local
/// presentation and is driven here from the map the player is actually viewing.
/// </summary>
internal static class ClientTicks
{
    static readonly Dictionary<int, bool> wasCurrent = new();

    internal static bool SimulationPrefix()
    {
        if (!Multiplayer.InSession || Multiplayer.IsHost) return true;
        return false;
    }

    internal static bool DungeonTickPrefix(object __instance)
    {
        if (!Multiplayer.InSession) return true;
        if (Multiplayer.IsHost)
        {
            if (__instance is MapComponent component)
                Current.Game.GetComponent<DungeonSession>()?.FloorTick(component.map);
            return true;
        }
        ShowTitleCard(__instance);
        return false;
    }

    internal static void ShowTitleCard(object component)
    {
        if (component is not MapComponent mapComponent) return;
        Map map = mapComponent.map;
        bool isCurrent = Find.CurrentMap == map;
        wasCurrent.TryGetValue(map.uniqueID, out bool was);
        wasCurrent[map.uniqueID] = isCurrent;
        if (!isCurrent || was) return;

        var card = Bind.Get(component, "titleCard");
        if (card == null) return;
        var rank = AccessTools.Property(component.GetType(), "Rank")?.GetValue(component);
        var kind = AccessTools.Property(component.GetType(), "Kind")?.GetValue(component);
        if (rank == null || kind == null) return;

        try
        {
            if (map.Parent?.GetType().Name == "TowerFloorMapParent")
            {
                string title = Bind.CallStatic("IsekaiDungeons.DungeonNarrative", "TitleFloorName", map.Parent) as string ?? map.Parent.Label;
                Trigger(card, title, rank, kind);
            }
            else if (map.Parent?.GetType().Name == "MultiFloorMapParent")
            {
                var plan = AccessTools.Property(map.Parent.GetType(), "Plan")?.GetValue(map.Parent);
                var floor = AccessTools.Field(map.Parent.GetType(), "floor")?.GetValue(map.Parent);
                string place = plan == null ? map.Parent.Label : (AccessTools.Property(plan.GetType(), "LabelCap")?.GetValue(plan)?.ToString() ?? map.Parent.Label);
                string title = "IsekaiDungeons.MultiFloor.FloorTileName".Translate(place.Named("PLACE"), (floor ?? 0).Named("FLOOR"));
                Trigger(card, title, rank, kind);
            }
            else
            {
                AccessTools.Method(card.GetType(), "Trigger", new[] { kind.GetType(), rank.GetType() })
                    ?.Invoke(card, new[] { kind, rank });
            }
        }
        catch (Exception e)
        {
            Log.Warning(Bind.Log + "Title card failed: " + e.Message);
        }
    }

    static void Trigger(object card, string title, object rank, object kind)
    {
        string rankLine = Bind.CallStatic("IsekaiDungeons.DungeonNarrative", "TitleRankLine", rank) as string ?? "";
        string tagline = Bind.CallStatic("IsekaiDungeons.DungeonNarrative", "TitleTagline", kind) as string ?? "";
        AccessTools.Method(card.GetType(), "Trigger", new[] { typeof(string), typeof(string), typeof(string), rank.GetType() })
            ?.Invoke(card, new[] { title, rankLine, tagline, rank });
    }

    internal static void Install(Harmony harmony)
    {
        PatchTick(harmony, "IsekaiDungeons.DungeonMapComponent", "MapComponentTick", nameof(DungeonTickPrefix));
        PatchTick(harmony, "IsekaiDungeons.DungeonTracker", "GameComponentTick", nameof(SimulationPrefix));
        PatchTick(harmony, "IsekaiDungeons.TowerComponent", "GameComponentTick", nameof(SimulationPrefix));
        PatchTick(harmony, "IsekaiDungeons.DungeonQuestTracker", "GameComponentTick", nameof(SimulationPrefix));
        PatchTick(harmony, "IsekaiDungeons.Building_DungeonGate", "Tick", nameof(SimulationPrefix));
        PatchTick(harmony, "IsekaiDungeons.Building_TowerStair", "Tick", nameof(SimulationPrefix));
        PatchTick(harmony, "IsekaiDungeons.Building_TowerExit", "Tick", nameof(SimulationPrefix));
        PatchTick(harmony, "IsekaiDungeons.Building_MultiFloorStair", "Tick", nameof(SimulationPrefix));
        PatchTick(harmony, "IsekaiDungeons.Building_MultiFloorExit", "Tick", nameof(SimulationPrefix));
    }

    static void PatchTick(Harmony harmony, string typeName, string method, string prefix)
    {
        var type = Bind.Type(typeName);
        var target = type?.GetMethod(method, BindingFlags.Instance | BindingFlags.Public |
            BindingFlags.NonPublic, null, Type.EmptyTypes, null);
        if (target == null)
        {
            Bind.WarnMissing(typeName + "." + method);
            return;
        }
        // MultiFloorExit inherits TowerExit.Tick. Harmony requires the declaring type,
        // and the base hook already covers the inherited implementation.
        if (target.DeclaringType != type || target.IsAbstract) return;
        try
        {
            harmony.Patch(target, prefix: new HarmonyMethod(typeof(ClientTicks), prefix));
        }
        catch (Exception error)
        {
            Log.Warning(Bind.Log + $"Skipped {typeName}.{method}: {error}");
        }
    }
}
