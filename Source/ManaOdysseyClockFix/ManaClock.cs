using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace ManaOdysseyClockFix;

/// <summary>
/// ColonyTogether gives each colony its own tick. Mana Odyssey reads and
/// writes Find.TickManager.TicksGame, which is whichever colony is active
/// right now. These helpers return the tick of the pawn's own map instead.
/// </summary>
internal static class ManaClock
{
    static readonly Type? ClockType = AccessTools.TypeByName("ColonyTogether.MapClock");
    static readonly FieldInfo? ClockOn = ClockType == null ? null : AccessTools.Field(ClockType, "On");
    static readonly FieldInfo? ClockTicks = ClockType == null ? null : AccessTools.Field(ClockType, "Ticks");
    static readonly MethodInfo? ShownTickOf = AccessTools.Method(AccessTools.TypeByName("ColonyTogether.ColonyClocks"), "ShownTick", new[] { typeof(Map) });
    static readonly PropertyInfo? WorldNow = AccessTools.Property(AccessTools.TypeByName("ColonyTogether.ColonyClocks"), "WorldNow");
    static readonly PropertyInfo? ClocksOn = AccessTools.Property(AccessTools.TypeByName("ColonyTogether.ColonyClocks"), "On");

    internal static bool ColonyClocksActive
    {
        get
        {
            try
            {
                return ClocksOn?.GetValue(null) is true;
            }
            catch (Exception e)
            {
                Log.Warning(Startup.Log + "Colony clock state read failed: " + e.Message);
                return false;
            }
        }
    }

    internal static int Now(ThingComp comp) => NowOf(comp?.parent);

    internal static int NowFromComp(ThingComp comp) => Now(comp);

    internal static int NowOf(Thing? thing)
    {
        if (thing == null) return FallbackTick();

        Map? map = thing.MapHeld ?? thing.Map;
        if (TryMapTick(map, out int mapTick)) return mapTick;

        if (thing is Pawn pawn)
        {
            Caravan? caravan = pawn.GetCaravan();
            if (caravan != null && TryFactionTick(caravan.Faction, out int caravanTick))
                return caravanTick;
            if (TryFactionTick(pawn.Faction, out int factionTick))
                return factionTick;
        }

        return FallbackTick();
    }

    internal static bool ClockReady(ThingComp comp)
    {
        if (!ColonyClocksActive) return true;
        Thing? parent = comp?.parent;
        Map? map = parent?.MapHeld ?? parent?.Map;
        if (map != null) return TryMapTick(map, out _);
        if (parent is Pawn pawn && TryFactionTick(pawn.Faction ?? pawn.GetCaravan()?.Faction, out _)) return true;
        return WorldTick() != null;
    }

    static bool TryMapTick(Map? map, out int tick)
    {
        tick = 0;
        if (map == null) return false;

        if (TryOwnClock(map, out tick)) return true;

        if (map.IsPocketMap)
        {
            Map? source = map.PocketMapParent?.sourceMap;
            if (source != null && source != map && TryMapTick(source, out tick)) return true;
        }

        if (ShownTickOf != null)
        {
            try
            {
                if (ShownTickOf.Invoke(null, new object[] { map }) is int shown)
                {
                    tick = shown;
                    return true;
                }
            }
            catch (Exception e)
            {
                Log.Warning(Startup.Log + "ShownTick failed: " + e.Message);
            }
        }

        return false;
    }

    static bool TryOwnClock(Map map, out int tick)
    {
        tick = 0;
        if (ClockType == null || ClockOn == null || ClockTicks == null) return false;
        foreach (var component in map.components)
        {
            if (component == null || !ClockType.IsInstanceOfType(component)) continue;
            if (ClockOn.GetValue(component) is not true) return false;
            if (ClockTicks.GetValue(component) is int ticks)
            {
                tick = ticks;
                return true;
            }
        }
        return false;
    }

    static bool TryFactionTick(Faction? faction, out int tick)
    {
        tick = 0;
        if (faction == null || Find.Maps == null) return false;
        foreach (Map map in Find.Maps)
        {
            if (map?.ParentFaction != faction) continue;
            if (TryMapTick(map, out tick)) return true;
        }
        return false;
    }

    static int FallbackTick()
    {
        int? world = WorldTick();
        if (world != null) return world.Value;
        return Find.TickManager?.TicksGame ?? 0;
    }

    static int? WorldTick()
    {
        try
        {
            if (WorldNow?.GetValue(null) is int ticks) return ticks;
        }
        catch (Exception e)
        {
            Log.Warning(Startup.Log + "World clock read failed: " + e.Message);
        }
        return null;
    }
}
