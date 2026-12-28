using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RimworldMultiplayer.Api;
using UnityEngine;
using Verse;

namespace IsekaiDungeonsMultiplayer;

/// <summary>
/// Tower and deep-dungeon floors are pocket maps. Arrival unfogs only some
/// entries, and the camera jump runs on whichever game executed the order.
/// The host reveals the arrival room; every guest whose colony moved onto or
/// off the floor is told to follow, even when the move fired from a building
/// Tick (where CurrentPlayer is 0). The host's camera is restored whenever
/// the host colony was not part of the move.
/// </summary>
internal static class Travel
{
    internal const string Channel = "isekai.view10";

    static Map? hostMap;
    static IntVec3 hostCell;
    static bool hostWorld;
    static bool restoreHost;
    internal static bool HostParticipates { get; private set; } = true;

    static readonly HashSet<int> departingGuests = new();
    static readonly Dictionary<int, int> exitCaravansByFaction = new();

    static int pendingMapId = -1;
    static int pendingX;
    static int pendingZ;
    static int pendingWorldCaravanId = -1;
    static float pendingDeadline;

    internal static void Register()
    {
        Multiplayer.RegisterPlayerHandler(Channel, JumpLocal);
    }

    internal static void RecordExitCaravan(Faction faction, Caravan caravan)
    {
        if (faction != null && caravan != null)
            exitCaravansByFaction[faction.loadID] = caravan.ID;
    }

    internal static void BeforeMove()
    {
        CaptureHostView();
        departingGuests.Clear();
        exitCaravansByFaction.Clear();
        if (!Multiplayer.InSession || !Multiplayer.IsHost)
        {
            HostParticipates = true;
            restoreHost = false;
            return;
        }
        int actor = Multiplayer.CurrentPlayer;
        if (actor != Multiplayer.LocalPlayer)
            departingGuests.Add(actor);
        HostParticipates = actor == Multiplayer.LocalPlayer;
        restoreHost = !HostParticipates;
    }

    internal static void BeforeArrival(Caravan? __0)
    {
        CaptureHostView();
        departingGuests.Clear();
        exitCaravansByFaction.Clear();
        if (!Multiplayer.InSession || !Multiplayer.IsHost)
        {
            HostParticipates = true;
            restoreHost = false;
            return;
        }

        int hostColony = Multiplayer.Player(Multiplayer.LocalPlayer)?.Colony ?? 0;
        int caravanColony = __0?.PawnsListForReading
            .Select(p => Multiplayer.ThingColony(p))
            .FirstOrDefault(c => c > 0) ?? 0;

        if (caravanColony > 0)
        {
            foreach (var player in Multiplayer.Players)
            {
                if (player.Connected && !player.IsSpectator && player.Colony == caravanColony
                    && player.Slot != Multiplayer.LocalPlayer)
                    departingGuests.Add(player.Slot);
            }
            HostParticipates = hostColony > 0 && hostColony == caravanColony;
        }
        else
        {
            int actor = Multiplayer.CurrentPlayer;
            if (actor != Multiplayer.LocalPlayer)
                departingGuests.Add(actor);
            HostParticipates = actor == Multiplayer.LocalPlayer;
        }
        restoreHost = !HostParticipates;
    }

    internal static void BeforeBuildingMove(object? __instance)
    {
        BeforeFloorLeave(Bind.MapOf(__instance), Multiplayer.CurrentPlayer);
    }

    internal static void BeforeFloorLeave(Map? map, int explicitSlot)
    {
        CaptureHostView();
        departingGuests.Clear();
        exitCaravansByFaction.Clear();
        if (!Multiplayer.InSession || !Multiplayer.IsHost)
        {
            HostParticipates = true;
            restoreHost = false;
            return;
        }

        int hostColony = Multiplayer.Player(Multiplayer.LocalPlayer)?.Colony ?? 0;
        var coloniesOnMap = new HashSet<int>();
        if (map != null)
        {
            foreach (var pawn in map.mapPawns.AllPawnsSpawned)
            {
                if (pawn == null || pawn.Dead || pawn.Faction?.IsPlayer != true) continue;
                int colony = Multiplayer.ThingColony(pawn);
                if (colony > 0) coloniesOnMap.Add(colony);
            }
        }

        if (coloniesOnMap.Count > 0)
        {
            foreach (var player in Multiplayer.Players)
            {
                if (player.Connected && !player.IsSpectator && player.Slot != Multiplayer.LocalPlayer
                    && coloniesOnMap.Contains(player.Colony))
                    departingGuests.Add(player.Slot);
            }
            HostParticipates = hostColony > 0 && coloniesOnMap.Contains(hostColony);
        }
        else
        {
            if (explicitSlot != Multiplayer.LocalPlayer && explicitSlot >= 0)
                departingGuests.Add(explicitSlot);
            HostParticipates = departingGuests.Count == 0;
        }

        if (explicitSlot != Multiplayer.LocalPlayer && explicitSlot >= 0)
            departingGuests.Add(explicitSlot);

        restoreHost = !HostParticipates;
    }

    static void CaptureHostView()
    {
        hostMap = Find.CurrentMap;
        hostCell = Find.CameraDriver?.MapPosition ?? IntVec3.Invalid;
        hostWorld = WorldRendererUtility.WorldSelected;
    }

    static void RestoreHostCamera()
    {
        if (!restoreHost) return;
        restoreHost = false;
        if (hostWorld)
        {
            CameraJumper.TryShowWorld();
        }
        else if (hostMap != null && Find.Maps.Contains(hostMap))
        {
            Current.Game.CurrentMap = hostMap;
            if (hostCell.IsValid) Find.CameraDriver?.JumpToCurrentMapLoc(hostCell);
        }
    }

    internal static void AfterArrived(Map? map)
    {
        if (map == null) return;
        Reveal(map);
        Follow(map);
    }

    internal static void AfterOpen(Map? map)
    {
        if (map != null) Reveal(map);
    }

    internal static void Reveal(Map map)
    {
        if (Multiplayer.InSession && !Multiplayer.IsHost) return;
        IntVec3 cell = Arrival(map);
        if (!cell.IsValid || !cell.InBounds(map)) return;
        try { FloodFillerFog.FloodUnfog(cell, map); }
        catch (Exception e) { Log.Warning(Bind.Log + "Could not reveal the arrival room: " + e.Message); }
    }

    internal static void Follow(Map map)
    {
        if (!Multiplayer.InSession || !Multiplayer.IsHost) return;
        IntVec3 cell = Arrival(map);
        string payload = map.uniqueID + "," + cell.x + "," + cell.z;

        var recipients = new HashSet<int>(departingGuests);
        foreach (var pawn in map.mapPawns.AllPawnsSpawned)
        {
            if (pawn == null || pawn.Dead || pawn.Faction?.IsPlayer != true) continue;
            int colony = Multiplayer.ThingColony(pawn);
            if (colony <= 0) continue;
            foreach (var player in Multiplayer.Players)
            {
                if (player.Connected && !player.IsSpectator && player.Slot != Multiplayer.LocalPlayer
                    && player.Colony == colony)
                    recipients.Add(player.Slot);
            }
        }

        if (Multiplayer.CurrentPlayer != Multiplayer.LocalPlayer && Multiplayer.CurrentPlayer >= 0)
            recipients.Add(Multiplayer.CurrentPlayer);

        RestoreHostCamera();
        foreach (int slot in recipients)
            Multiplayer.SendToPlayer(slot, Channel, payload);

        departingGuests.Clear();
        HostParticipates = true;
    }

    static void CloseStuckCaravanDialogs()
    {
        var stack = Find.WindowStack;
        if (stack == null) return;
        foreach (var window in stack.Windows.OfType<Dialog_FormCaravan>().ToArray())
            window.Close(false);
    }

    static void JumpLocal(string payload)
    {
        var bits = payload.Split(',');
        if (bits.Length != 3) return;
        CloseStuckCaravanDialogs();

        if (bits[0] == "world")
        {
            pendingMapId = -1;
            CameraJumper.TryShowWorld();
            if (int.TryParse(bits[1], out int caravanId) && caravanId > 0)
            {
                var caravan = Find.WorldObjects.Caravans.FirstOrDefault(c => c.ID == caravanId);
                if (caravan != null)
                {
                    CameraJumper.TryJumpAndSelect(caravan);
                    pendingWorldCaravanId = -1;
                }
                else
                {
                    pendingWorldCaravanId = caravanId;
                    pendingDeadline = Time.realtimeSinceStartup + 5f;
                }
            }
            return;
        }

        if (!int.TryParse(bits[0], out int mapId) || !int.TryParse(bits[1], out int x) || !int.TryParse(bits[2], out int z))
            return;
        Map? map = Find.Maps.FirstOrDefault(m => m.uniqueID == mapId);
        if (map == null)
        {
            // The pocket map may still be replicating to the client; retry shortly.
            pendingMapId = mapId;
            pendingX = x;
            pendingZ = z;
            pendingWorldCaravanId = -1;
            pendingDeadline = Time.realtimeSinceStartup + 45f;
            return;
        }
        pendingMapId = -1;
        Current.Game.CurrentMap = map;
        Find.CameraDriver?.JumpToCurrentMapLoc(new IntVec3(x, 0, z));
    }

    internal static void TickPendingJump()
    {
        if (!Multiplayer.InSession)
        {
            pendingMapId = -1;
            pendingWorldCaravanId = -1;
            return;
        }
        if (pendingMapId < 0 && pendingWorldCaravanId < 0) return;
        if (Time.realtimeSinceStartup > pendingDeadline)
        {
            pendingMapId = -1;
            pendingWorldCaravanId = -1;
            return;
        }
        if (pendingMapId >= 0)
        {
            Map? map = Find.Maps.FirstOrDefault(m => m.uniqueID == pendingMapId);
            if (map != null)
            {
                CloseStuckCaravanDialogs();
                Current.Game.CurrentMap = map;
                Find.CameraDriver?.JumpToCurrentMapLoc(new IntVec3(pendingX, 0, pendingZ));
                pendingMapId = -1;
            }
        }
        else if (pendingWorldCaravanId > 0)
        {
            var caravan = Find.WorldObjects.Caravans.FirstOrDefault(c => c.ID == pendingWorldCaravanId);
            if (caravan != null)
            {
                CameraJumper.TryShowWorld();
                CameraJumper.TryJumpAndSelect(caravan);
                pendingWorldCaravanId = -1;
            }
        }
    }

    internal static IntVec3 Arrival(Map map)
    {
        var arrival = Bind.Method("IsekaiDungeons.TowerFloors", "ArrivalCell", typeof(Map));
        if (arrival?.Invoke(null, new object[] { map }) is IntVec3 cell && cell.IsValid)
            return cell;
        return map.Center;
    }

    internal static Map? MapFromArrived(object arrival)
    {
        if (arrival.GetType().Name.Contains("Tower"))
            return Bind.CallStatic("IsekaiDungeons.TowerFloors", "get_LiveFloor") as Map
                ?? LiveTowerFloor();
        var dungeon = Bind.Get(arrival, "dungeon");
        if (dungeon == null) return null;
        var live = Bind.Method("IsekaiDungeons.MultiFloorFloors", "LiveFloorOf");
        return live?.Invoke(null, new[] { dungeon }) as Map;
    }

    static Map? LiveTowerFloor()
    {
        var prop = AccessTools.Property(Bind.Type("IsekaiDungeons.TowerFloors"), "LiveFloor");
        return prop?.GetValue(null) as Map;
    }

    internal static void ArrivedPostfix(object __instance) => AfterArrived(MapFromArrived(__instance));

    internal static void OpenPostfix(Map? __result) => AfterOpen(__result);

    internal static void StairPostfix()
    {
        Map? floor = LiveTowerFloor();
        if (floor != null) AfterArrived(floor);
        else RestoreHostCamera();
    }

    internal static void LeavePostfix()
    {
        if (!Multiplayer.InSession || !Multiplayer.IsHost) return;

        var recipients = new HashSet<int>(departingGuests);
        if (Multiplayer.CurrentPlayer != Multiplayer.LocalPlayer && Multiplayer.CurrentPlayer >= 0)
            recipients.Add(Multiplayer.CurrentPlayer);

        RestoreHostCamera();
        foreach (int slot in recipients)
            Multiplayer.SendToPlayer(slot, Channel, "world," + CaravanIdFor(slot) + ",0");

        departingGuests.Clear();
        exitCaravansByFaction.Clear();
        HostParticipates = true;
    }

    static int CaravanIdFor(int slot)
    {
        int colony = Multiplayer.Player(slot)?.Colony ?? 0;
        var tower = TowerParty.Tower;
        Caravan? match = null;
        foreach (var caravan in Find.WorldObjects.Caravans)
        {
            if (colony > 0)
            {
                if (!TowerParty.Owns(caravan, colony)) continue;
            }
            else if (!caravan.PawnsListForReading.Any(pawn => Multiplayer.CanControl(slot, pawn)))
                continue;
            if (caravan.Faction != null && exitCaravansByFaction.TryGetValue(caravan.Faction.loadID, out int recorded)
                && caravan.ID == recorded)
                return caravan.ID;
            if (tower != null && caravan.Tile != tower.Tile) continue;
            match = caravan;
        }
        return match?.ID ?? 0;
    }

    // A removed floor leaves CurrentMap pointing at nothing. Put that player
    // back on the planet instead of a blank map view.
    internal static void RecoverLostMap()
    {
        if (!Multiplayer.InSession || WorldRendererUtility.WorldSelected) return;
        if (Find.CurrentMap != null && Find.Maps.Contains(Find.CurrentMap)) return;
        CloseStuckCaravanDialogs();
        CameraJumper.TryShowWorld();
    }

    internal static void DeepStairPostfix(object __instance)
    {
        var dungeon = Bind.Get(__instance, "dungeon");
        var live = Bind.Method("IsekaiDungeons.MultiFloorFloors", "LiveFloorOf");
        Map? map = dungeon == null ? null : live?.Invoke(null, new[] { dungeon }) as Map;
        map ??= Bind.MapOf(__instance);
        if (map != null) AfterArrived(map);
        else RestoreHostCamera();
    }
}
