using System.Reflection;
using HarmonyLib;
using RimworldMultiplayer.Api;
using Verse;

namespace IsekaiDungeonsMultiplayer;

public static class Startup
{
    static readonly string[] PersonalSettings =
    {
        "titleCardEnabled", "gateLabelsEnabled", "gateLabelScale", "gateEffectsStrength",
        "reelSpinSeconds", "dungeonMusicEnabled", "musicFadeOutSeconds", "musicGapSeconds",
        "musicFadeInSeconds", "towerMusicSplitFloor", "showDescriptions", "godhoodHaloEnabled",
    };

    public static void Initialize()
    {
        var dungeon = AppDomain.CurrentDomain.GetAssemblies()
            .FirstOrDefault(a => a.GetName().Name == "IsekaiDungeons");
        if (dungeon == null)
        {
            Log.Warning(Bind.Log + "Isekai Dungeons is not loaded.");
            return;
        }
        if (!Multiplayer.Available) return;

        var harmony = new Harmony("isekaidungeons.multiplayer");
        try
        {
            TowerClock.Install(harmony);
            PocketRepair.Install(harmony);
            DungeonUnload.Install(harmony);
            RanchPrune.Install(harmony);
            RegisterActions();
            RegisterLocalState();
            RegisterWindows();
            PatchTravel(harmony);
            Movement.Install(harmony);
            TowerMove.Install(harmony);
            Treasure.Install(harmony);
            ClientTicks.Install(harmony);
            Colonies.Install(dungeon, harmony);
            Contracts.Install(harmony);
            Travel.Register();
            Treasure.Register();
            Multiplayer.RegisterCompatibilityFor(typeof(Startup), "Poupun.IsekaiDungeonsAddon");
            Expeditions.Install();
            LogProblems();
            Log.Message(Bind.Log + "Tower v10 startup complete.");
        }
        catch (Exception e)
        {
            Log.Error(Bind.Log + "Could not start: " + e);
            harmony.UnpatchAll(harmony.Id);
        }
    }

    static void RegisterActions()
    {
        Sync("IsekaiDungeons.DungeonAutopilot", "SetOn", typeof(Pawn), typeof(bool));
        Sync("IsekaiDungeons.Building_TowerStair", "OrderClimb", typeof(Pawn));
        Sync("IsekaiDungeons.Building_TowerStair", "Climb");
        Sync("IsekaiDungeons.Building_TowerStair", "JumpTo", typeof(int));
        Sync("IsekaiDungeons.Building_TowerExit", "Leave");
        Sync("IsekaiDungeons.Building_MultiFloorStair", "OrderDescend", typeof(Pawn));
        Sync("IsekaiDungeons.Building_MultiFloorStair", "Descend");
        SyncTravel();
        Sync("IsekaiDungeons.TreasureChest", "BeginOpening", typeof(Pawn));
        Sync("IsekaiDungeons.TreasureChest", "Award", typeof(Thing));
    }

    static void SyncTravel()
    {
        var caravan = AccessTools.TypeByName("RimWorld.Planet.Caravan");
        if (caravan == null)
        {
            Bind.WarnMissing("RimWorld.Planet.Caravan");
            return;
        }
        Sync("IsekaiDungeons.WorldObject_Tower", "Travel", caravan, typeof(int));
    }

    static void Sync(string typeName, string method, params Type[] args)
    {
        var info = Bind.Method(typeName, method, args);
        if (info == null)
        {
            Bind.WarnMissing(typeName + "." + method);
            return;
        }
        string? status = Multiplayer.RegisterSyncMethod(info);
        if (status != null && !status.StartsWith("installed", StringComparison.Ordinal) && !status.StartsWith("ok", StringComparison.Ordinal))
            Log.Warning(Bind.Log + typeName + "." + method + ": " + status);
    }

    static void RegisterLocalState()
    {
        // Let our LocalTrigger-wrapped float menus and gizmos run on the client
        // so guests dispatch directly over our host input channels.
        string? localTriggerStatus = Multiplayer.RegisterLocalMethod(typeof(LocalTrigger), nameof(LocalTrigger.Invoke));
        if (localTriggerStatus != null
            && !localTriggerStatus.StartsWith("installed", StringComparison.Ordinal)
            && !localTriggerStatus.StartsWith("ok", StringComparison.Ordinal))
            Log.Warning(Bind.Log + "LocalTrigger.Invoke: " + localTriggerStatus);

        LocalField("IsekaiDungeons.DungeonMapComponent", "wasCurrentMap");
        LocalField("IsekaiDungeons.DungeonMapComponent", "titleCard");
        LocalField("IsekaiDungeons.Building_DungeonGate", "arcState");
        LocalField("IsekaiDungeons.Building_DungeonGate", "spawnRealTime");
        LocalField("IsekaiDungeons.Building_DungeonExit", "arcState");
        LocalField("IsekaiDungeons.Building_DungeonExit", "spawnRealTime");
        HostField("IsekaiDungeons.Building_TowerStair", "pendingClimber");
        HostField("IsekaiDungeons.Building_TowerExit", "pendingLeaver");
        HostField("IsekaiDungeons.Building_MultiFloorStair", "pendingMover");

        var settings = Bind.Type("IsekaiDungeons.IsekaiDungeonsSettings");
        if (settings != null && Multiplayer.Supports(nameof(Multiplayer.RegisterPersonalSettings)))
            Multiplayer.RegisterPersonalSettings(settings, PersonalSettings);

        var tracker = Bind.Type("IsekaiDungeons.DungeonTracker");
        if (tracker != null && Multiplayer.Supports(nameof(Multiplayer.RegisterLocalStaticField)))
            Multiplayer.RegisterLocalStaticField(tracker, "gatesByMap");
    }

    static void LocalField(string type, string field)
    {
        var t = Bind.Type(type);
        if (t == null || AccessTools.Field(t, field) == null) { Bind.WarnMissing(type + "." + field); return; }
        Multiplayer.RegisterLocalField(t, field);
    }

    static void HostField(string type, string field)
    {
        var t = Bind.Type(type);
        if (t == null || AccessTools.Field(t, field) == null) { Bind.WarnMissing(type + "." + field); return; }
        Multiplayer.RegisterHostField(t, field);
    }

    static void RegisterWindows()
    {
        if (!Multiplayer.Supports(nameof(Multiplayer.RegisterWindowRule))) return;
        var picker = Bind.Type("IsekaiDungeons.Dialog_TowerFloorPicker");
        if (picker != null) Multiplayer.RegisterWindowRule(picker, "local");
        var reel = Bind.Type("IsekaiDungeons.Window_TreasureReel");
        // Each player spins their own local reel fed by the host's roll;
        // do not mirror the window to other players.
        if (reel != null) Multiplayer.RegisterWindowRule(reel, "local");
    }

    static void PatchTravel(Harmony harmony)
    {
        Prefix(harmony, "IsekaiDungeons.CaravanArrivalAction_EnterTower", "Arrived", nameof(Travel.BeforeArrival));
        Postfix(harmony, "IsekaiDungeons.CaravanArrivalAction_EnterTower", "Arrived", nameof(Travel.ArrivedPostfix));
        Prefix(harmony, "IsekaiDungeons.CaravanArrivalAction_EnterMultiFloor", "Arrived", nameof(Travel.BeforeArrival));
        Postfix(harmony, "IsekaiDungeons.CaravanArrivalAction_EnterMultiFloor", "Arrived", nameof(Travel.ArrivedPostfix));

        Prefix(harmony, "IsekaiDungeons.Building_TowerStair", "Climb", nameof(Travel.BeforeBuildingMove));
        Postfix(harmony, "IsekaiDungeons.Building_TowerStair", "Climb", nameof(Travel.StairPostfix));
        Prefix(harmony, "IsekaiDungeons.Building_TowerStair", "JumpTo", nameof(Travel.BeforeBuildingMove));
        Postfix(harmony, "IsekaiDungeons.Building_TowerStair", "JumpTo", nameof(Travel.StairPostfix));
        Prefix(harmony, "IsekaiDungeons.Building_MultiFloorStair", "Descend", nameof(Travel.BeforeBuildingMove));
        Postfix(harmony, "IsekaiDungeons.Building_MultiFloorStair", "Descend", nameof(Travel.DeepStairPostfix));
        Prefix(harmony, "IsekaiDungeons.Building_TowerExit", "Leave", nameof(Travel.BeforeBuildingMove));
        Postfix(harmony, "IsekaiDungeons.Building_TowerExit", "Leave", nameof(Travel.LeavePostfix));

        Postfix(harmony, "IsekaiDungeons.TowerFloors", "Open", nameof(Travel.OpenPostfix));
        Postfix(harmony, "IsekaiDungeons.MultiFloorFloors", "Open", nameof(Travel.OpenPostfix));
    }

    static void Prefix(Harmony harmony, string type, string method, string patch)
    {
        var target = Bind.Method(type, method);
        if (target == null) { Bind.WarnMissing(type + "." + method); return; }
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(Travel), patch));
    }

    static void Postfix(Harmony harmony, string type, string method, string patch)
    {
        var target = Bind.Method(type, method);
        if (target == null)
        {
            var t = Bind.Type(type);
            target = t?.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == method && m.ReturnType == typeof(Map));
        }
        if (target == null) { Bind.WarnMissing(type + "." + method); return; }
        harmony.Patch(target, postfix: new HarmonyMethod(typeof(Travel), patch));
    }

    static void LogProblems()
    {
        var bad = Multiplayer.Declarations()
            .Where(line => line.Contains("isekaidungeons.multiplayer", StringComparison.OrdinalIgnoreCase)
                           && !line.Contains("|installed|", StringComparison.Ordinal)
                           && !line.Contains("|ok|", StringComparison.Ordinal))
            .ToArray();
        Log.Message(Bind.Log + (bad.Length == 0
            ? "Ready."
            : "Started with refused declarations: " + string.Join("; ", bad)));
    }
}
