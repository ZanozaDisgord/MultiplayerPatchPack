using RimWorld;
using RimWorld.Planet;
using RimworldMultiplayer.Api;
using Verse;
using Verse.AI;

namespace MapSimLod;

/// <summary>
/// Running player settlements always simulate in full, including while nobody
/// is watching, so async colony clocks keep the settlement alive. A paused
/// settlement is the only one that takes the cheap path.
/// </summary>
internal static class LodState
{
    internal const int CoarseInterval = 15;
    internal const string ViewChannel = "maps.lod.view";
    internal const string Prefix = "[MapSimLod] ";

    static readonly Dictionary<int, int> views = new();
    static readonly Dictionary<int, MapLod> layers = new();
    static readonly Dictionary<int, int> missed = new();
    static readonly HashSet<int> warmed = new();
    static bool guest;
    static int decidedAt = int.MinValue;

    internal static void Reset()
    {
        views.Clear();
        layers.Clear();
        missed.Clear();
        warmed.Clear();
        decidedAt = int.MinValue;
    }

    internal static void ReceiveView(int slot, string payload)
    {
        if (int.TryParse(payload, out int id)) views[slot] = id;
    }

    internal static void ReportLocalView()
    {
        if (!Multiplayer.InSession) return;
        int id = LocalViewedMapId();
        if (Multiplayer.IsHost) views[Multiplayer.LocalPlayer] = id;
        else Multiplayer.SendInput(ViewChannel, id.ToString());
    }

    internal static bool Watching(int slot, int mapId) => views.TryGetValue(slot, out int id) && id == mapId;

    internal static bool MapViewed(Map map)
    {
        if (map == null) return false;
        if (!Multiplayer.InSession)
            return !WorldRendererUtility.WorldSelected && Find.CurrentMap == map;
        if (Multiplayer.IsHost && LocalViewedMapId() == map.uniqueID) return true;
        foreach (var player in Multiplayer.Players)
        {
            if (!player.Connected || player.IsSpectator) continue;
            if (views.TryGetValue(player.Slot, out int id) && id == map.uniqueID) return true;
        }
        return false;
    }

    internal static int LocalViewedMapId()
    {
        if (WorldRendererUtility.WorldSelected || Find.CurrentMap == null) return -1;
        return Find.CurrentMap.uniqueID;
    }

    internal static bool IsPlayerSettlement(Map? map)
    {
        if (map?.Parent == null) return false;
        if (map.IsPlayerHome) return true;
        if (map.Parent.GetType().Name == "AbandonedColony") return true;
        return map.Parent is RimWorld.Planet.Settlement && map.ParentFaction?.IsPlayer == true;
    }

    internal static bool ClientKeepsLive(Map map)
    {
        if (map == null) return false;
        bool current = Find.CurrentMap == map;
        if ((current && !WorldRendererUtility.WorldSelected) || !IsPlayerSettlement(map)) return true;
        return !IsPaused(map);
    }

    internal static bool IsPaused(Map map)
    {
        if (TryClockSpeed(map, out int speed, out bool on))
            return LodRules.ColonyPaused(on, speed, Find.TickManager?.Paused == true);
        return LodRules.ColonyPaused(false, 1, Find.TickManager?.Paused == true);
    }

    static System.Reflection.FieldInfo? onField,speedField;
    static Type? lastClockType;

    static bool TryClockSpeed(Map map, out int speed, out bool on)
    {
        speed = 1;
        on = false;
        try
        {
            var of = AccessToolsClockOf();
            if (of?.Invoke(null, new object[] { map }) is not object clock) return false;
            var type = clock.GetType();
            if(type!=lastClockType){
                onField=type.GetField("On");
                speedField=type.GetField("Speed");
                lastClockType=type;
            }
            on = onField?.GetValue(clock) is true;
            if (speedField?.GetValue(clock) is int value) speed = value;
            return true;
        }
        catch (Exception e)
        {
            Verse.Log.Warning(Prefix + "Colony pause read failed: " + e.Message);
            return false;
        }
    }

    static System.Reflection.MethodInfo? clockOf;
    static bool clockResolved;

    static System.Reflection.MethodInfo? AccessToolsClockOf()
    {
        if (clockResolved) return clockOf;
        clockResolved = true;
        var type = HarmonyLib.AccessTools.TypeByName("ColonyTogether.ColonyClocks");
        clockOf = type == null ? null : HarmonyLib.AccessTools.Method(type, "Of", new[] { typeof(Map) });
        return clockOf;
    }

    internal static MapLod Of(Map? map)
    {
        if (map == null) return MapLod.Full;
        Refresh();
        return layers.TryGetValue(map.uniqueID, out var lod) ? lod : MapLod.Full;
    }

    internal static bool AllowMapSystems(Map map)
    {
        if (CatchingUp(map)) return true;
        return LodRules.HostSimulates(Of(map));
    }

    internal static bool TickAllowed(Thing thing, Map map)
    {
        if (Of(map)==MapLod.Full) return true;
        return guest && ((!WorldRendererUtility.WorldSelected && Find.CurrentMap==map) || Critical(thing));
    }

    internal static bool AllowThing(Thing thing)
    {
        var map = thing.MapHeld;
        if (map == null) return true;
        return LodRules.HostSimulates(Of(map));
    }

    internal static bool Critical(Thing thing)
    {
        if (thing is Fire || thing is Projectile) return true;
        if (thing is not Pawn pawn) return false;
        if (pawn.Drafted) return true;
        if (pawn.InMentalState) return true;
        if (pawn.mindState?.enemyTarget != null) return true;
        var job = pawn.CurJobDef;
        return job == JobDefOf.AttackMelee || job == JobDefOf.AttackStatic || job == JobDefOf.Wait_Combat
            || job == JobDefOf.Flee || job == JobDefOf.FleeAndCower;
    }

    internal static void NoteSkipped(Map map)
    {
        var lod = Of(map);
        if (lod == MapLod.Full) return;
        missed[map.uniqueID] = missed.GetValueOrDefault(map.uniqueID) + 1;
    }

    internal static bool CatchingUp(Map map) => warmed.Contains(map.uniqueID);

    internal static void BeginCatchUp()
    {
        warmed.Clear();
        Refresh();
        foreach (var map in Find.Maps)
        {
            if (Of(map) != MapLod.Full) continue;
            if (!missed.TryGetValue(map.uniqueID, out int behind) || behind <= 0) continue;
            warmed.Add(map.uniqueID);
        }
    }

    internal static void FinishCatchUp()
    {
        if (warmed.Count == 0) return;
        foreach (var map in Find.Maps)
        {
            if (!warmed.Contains(map.uniqueID)) continue;
            int behind = Math.Min(missed.GetValueOrDefault(map.uniqueID), CoarseInterval);
            missed[map.uniqueID] = 0;
            CatchUp(map, behind);
        }
        warmed.Clear();
    }

    static void CatchUp(Map map, int ticks)
    {
        if (ticks <= 0) return;
        try
        {
            for (int i = 0; i < ticks; i++)
            {
                map.MapPreTick();
                var things = map.listerThings.AllThings;
                for (int t = things.Count - 1; t >= 0; t--)
                {
                    var thing = things[t];
                    if (thing == null || thing.Destroyed || Critical(thing)) continue;
                    thing.DoTick();
                }
                map.MapPostTick();
            }
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
        }
        catch (Exception e)
        {
            Verse.Log.Warning(Prefix + "Catch-up failed on map " + map.uniqueID + ": " + e.Message);
        }
    }

    static bool CoarsePulse(Map map)
    {
        int tick = Find.TickManager?.TicksGame ?? 0;
        return (tick + map.uniqueID) % CoarseInterval == 0;
    }

    static void Refresh()
    {
        int now = Find.TickManager?.TicksGame ?? 0;
        if (now == decidedAt && layers.Count > 0) return;
        decidedAt = now;
        layers.Clear();
        if (Find.Maps == null) return;

        guest=Multiplayer.InSession && !Multiplayer.IsHost;
        if (!guest && Multiplayer.InSession)
            views[Multiplayer.LocalPlayer] = LocalViewedMapId();

        foreach (var map in Find.Maps)
            layers[map.uniqueID] = Decide(map);
    }

    static MapLod Decide(Map map) =>
        LodRules.Decide(IsPlayerSettlement(map), IsPaused(map));

    static bool Watched(Map map)
    {
        if (!Multiplayer.InSession)
            return !WorldRendererUtility.WorldSelected && Find.CurrentMap == map;

        if (Multiplayer.IsHost && LocalViewedMapId() == map.uniqueID) return true;
        foreach (var player in Multiplayer.Players)
        {
            if (!player.Connected || player.IsSpectator) continue;
            if (views.TryGetValue(player.Slot, out int id) && id == map.uniqueID) return true;
        }
        return false;
    }

}
