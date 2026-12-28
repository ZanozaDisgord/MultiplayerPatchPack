using System.Reflection;
using HarmonyLib;
using RimWorld;
using Verse;

namespace RimworldMultiplayerAbandoned;

internal static class MpOwnership
{
    static MethodInfo? setOwner;
    static FieldInfo? keptCells;
    static FieldInfo? settings;
    static FieldInfo? sites;
    static FieldInfo? siteMapId;
    static FieldInfo? siteTile;
    static FieldInfo? siteLayer;
    static bool resolved;

    internal static object? Rules
    {
        get
        {
            Resolve();
            return ReadRules();
        }
    }

    internal static void Release(Map map, Faction previousOwner)
    {
        var data = Rules;

        foreach (var thing in map.listerThings.AllThings.ToList())
        {
            if (thing is Pawn || (thing.Faction != null && thing.Faction != previousOwner)) continue;
            try { if (data != null) setOwner?.Invoke(data, new object?[] { thing, 0, true, "abandoned colony", "MpOwnership.cs", 0 }); }
            catch (Exception e) { Log.Warning(Startup.Log + "Could not release " + thing + ": " + e.InnerException?.Message); }
            if (thing.def.CanHaveFaction && thing.Faction == previousOwner)
                thing.SetFaction(null);
        }

        if (data == null) return;
        if (keptCells?.GetValue(data) is System.Collections.IDictionary cells)
        {
            var drop = new List<long>();
            foreach (var key in cells.Keys)
            {
                if (key is long packed && (int)(packed >> 32) == map.uniqueID)
                    drop.Add(packed);
            }
            foreach (var key in drop) cells.Remove(key);
        }

        if (settings?.GetValue(data) is System.Collections.IDictionary owned)
        {
            var drop = new List<string>();
            var token = ":" + map.uniqueID + ":";
            foreach (var key in owned.Keys)
            {
                if (key is string text && text.Contains(token))
                    drop.Add(text);
            }
            foreach (var key in drop) owned.Remove(key);
        }

        if (sites?.GetValue(data) is System.Collections.IEnumerable list)
        {
            foreach (var site in list)
            {
                if (site == null || siteMapId == null) continue;
                if (siteMapId.GetValue(site) is int id && id == map.uniqueID)
                {
                    siteMapId.SetValue(site, -1);
                    siteTile?.SetValue(site, -1);
                    siteLayer?.SetValue(site, -1);
                }
            }
        }
    }

    internal static void Claim(Map map, Faction faction, int colony)
    {
        var data = Rules;
        foreach (var thing in map.listerThings.AllThings.ToList())
        {
            if (thing is Pawn || (thing.Faction != null && thing.Faction != faction)) continue;
            if (thing.def.CanHaveFaction && thing.Faction == null)
                thing.SetFaction(faction);
            if (data != null && setOwner != null && colony > 0)
            {
                try { setOwner.Invoke(data, new object?[] { thing, colony, true, "settled colony", "MpOwnership.cs", 0 }); }
                catch (Exception e) { Log.Warning(Startup.Log + "Could not claim " + thing + ": " + e.InnerException?.Message); }
            }
        }
    }

    internal static int ColonyOf(Pawn pawn)
    {
        try { return RimworldMultiplayer.Api.Multiplayer.ThingColony(pawn); }
        catch { return -1; }
    }

    static void Resolve()
    {
        if (resolved) return;
        resolved = true;
        var dataType = AccessTools.TypeByName("ColonyTogether.SettlementData");
        if (dataType == null) return;
        setOwner = AccessTools.Method(dataType, "Set");
        keptCells = AccessTools.Field(dataType, "KeptCells");
        settings = AccessTools.Field(dataType, "Settings");
        sites = AccessTools.Field(dataType, "Sites");
        var record = AccessTools.TypeByName("ColonyTogether.SettlementRecord");
        if (record != null)
        {
            siteMapId = AccessTools.Field(record, "MapId");
            siteTile = AccessTools.Field(record, "Tile");
            siteLayer = AccessTools.Field(record, "Layer");
        }
    }

    static object? ReadRules()
    {
        foreach (var typeName in new[] { "ColonyTogether.OwnershipContext", "ColonyTogether.ColonyEventAudience", "ColonyTogether.ColonyProgression" })
        {
            var type = AccessTools.TypeByName(typeName);
            if (type == null) continue;
            foreach (var name in new[] { "Rules", "Data" })
            {
                var value = AccessTools.Property(type, name)?.GetValue(null) ?? AccessTools.Field(type, name)?.GetValue(null);
                if (value != null && value.GetType().Name == "SettlementData") return value;
            }
        }

        var bridge = AccessTools.TypeByName("ColonyTogether.Bridge");
        var host = bridge == null ? null : AccessTools.Property(bridge, "Host")?.GetValue(null) ?? AccessTools.Field(bridge, "Host")?.GetValue(null);
        if (host == null) return null;
        return AccessTools.Field(host.GetType(), "Settlement")?.GetValue(host)
            ?? AccessTools.Property(host.GetType(), "Settlement")?.GetValue(host);
    }
}

