using System.Collections;
using System.Reflection;
using HarmonyLib;
using Verse;

namespace IsekaiDungeonsMultiplayer;

/// <summary>
/// Drop ranch partitions whose map is no longer loaded, before ColonyTogether
/// saves colony ranch settings. Home maps stay in the list. Live tower and
/// dungeon floors stay too, so their colony slaughter settings keep working.
/// </summary>
internal static class RanchPrune
{
    static readonly Type? ComponentType = Bind.Type("ColonyTogether.MultiplayerGameComponent");
    static readonly FieldInfo? RanchField = ComponentType == null ? null : AccessTools.Field(ComponentType, "Ranch");
    static readonly FieldInfo? PartitionsField = Bind.Type("ColonyTogether.RanchData") == null
        ? null
        : AccessTools.Field(Bind.Type("ColonyTogether.RanchData"), "Partitions");
    static readonly FieldInfo? MapIdField = Bind.Type("ColonyTogether.RanchPartition") == null
        ? null
        : AccessTools.Field(Bind.Type("ColonyTogether.RanchPartition"), "MapId");
    static readonly FieldInfo? HostField = Bind.Type("ColonyTogether.Bridge") == null
        ? null
        : AccessTools.Field(Bind.Type("ColonyTogether.Bridge"), "Host");
    static readonly FieldInfo? HostComponentField = Bind.Type("ColonyTogether.Authority") == null
        ? null
        : AccessTools.Field(Bind.Type("ColonyTogether.Authority"), "component");
    static readonly FieldInfo? RanchManagersField = Bind.Type("ColonyTogether.Authority") == null
        ? null
        : AccessTools.Field(Bind.Type("ColonyTogether.Authority"), "ranchManagers");

    static string lastSignature = "";
    static bool warned;

    internal static void Install(Harmony harmony)
    {
        var authority = Bind.Type("ColonyTogether.Authority");
        var ranchManager = authority == null ? null : AccessTools.Method(authority, "RanchManager");
        var saveRanch = authority == null ? null : AccessTools.Method(authority, "SaveRanchManager");
        if (ranchManager == null || saveRanch == null || RanchField == null || PartitionsField == null || MapIdField == null)
        {
            Log.Warning(Bind.Log + "Ranch prune skipped: ColonyTogether ranch save was not found.");
            return;
        }

        var prefix = new HarmonyMethod(typeof(RanchPrune), nameof(BeforeRanchSave));
        harmony.Patch(ranchManager, prefix: prefix);
        harmony.Patch(saveRanch, prefix: prefix);
        Log.Message(Bind.Log + "Ranch prune installed.");
    }

    static void BeforeRanchSave() => Prune();

    internal static void PruneIfChanged()
    {
        if (Find.Maps == null) return;
        string signature = Signature();
        if (signature == lastSignature) return;
        Prune();
    }

    internal static void Prune()
    {
        try
        {
            PruneCore();
        }
        catch (Exception exception)
        {
            if (warned) return;
            warned = true;
            Log.Warning(Bind.Log + "Ranch prune failed: " + exception.Message);
        }
    }

    static void PruneCore()
    {
        if (Find.Maps == null || Find.Maps.Count == 0) return;
        if (RanchField == null || PartitionsField == null || MapIdField == null) return;

        var live = LiveMaps();
        if (live.Count == 0) return;

        object? ranch = RanchOf(Component());
        if (ranch == null || PartitionsField.GetValue(ranch) is not IList partitions) return;

        int removed = 0;
        for (int i = partitions.Count - 1; i >= 0; i--)
        {
            object? partition = partitions[i];
            if (partition == null)
            {
                partitions.RemoveAt(i);
                removed++;
                continue;
            }

            int mapId = MapIdField.GetValue(partition) is int id ? id : -1;
            if (RanchRules.Keep(mapId, live)) continue;
            partitions.RemoveAt(i);
            removed++;
        }

        DropDeadManagers(live);
        lastSignature = Signature();
        if (removed > 0)
            Log.Message(Bind.Log + $"Ranch prune removed {removed} closed-map partitions, left {partitions.Count}.");
    }

    static HashSet<int> LiveMaps()
    {
        var live = new HashSet<int>();
        foreach (var map in Find.Maps)
        {
            if (map != null) live.Add(map.uniqueID);
        }
        if (Bind.Type("MapSimLod.MapVault") is Type vault &&
            vault.GetMethod("StoredMapIds")?.Invoke(null, null) is int[] stored)
            live.UnionWith(stored);
        return live;
    }

    static object? Component()
    {
        if (Current.Game?.components != null && ComponentType != null)
        {
            foreach (var component in Current.Game.components)
            {
                if (component != null && ComponentType.IsInstanceOfType(component))
                    return component;
            }
        }

        object? host = HostField?.GetValue(null);
        return host == null ? null : HostComponentField?.GetValue(host);
    }

    static object? RanchOf(object? component) =>
        component == null || RanchField == null ? null : RanchField.GetValue(component);

    static void DropDeadManagers(HashSet<int> live)
    {
        object? host = HostField?.GetValue(null);
        if (host == null || RanchManagersField?.GetValue(host) is not IDictionary managers) return;

        var dead = new List<object>();
        foreach (object key in managers.Keys)
        {
            if (key == null) continue;
            object? mapId = key.GetType().GetField("Item1")?.GetValue(key)
                ?? key.GetType().GetField("Map")?.GetValue(key);
            if (mapId is int id && !live.Contains(id))
                dead.Add(key);
        }

        foreach (object key in dead)
            managers.Remove(key);
    }

    static string Signature()
    {
        if (Find.Maps == null) return "";
        var ids = Find.Maps.Where(map => map != null).Select(map => map.uniqueID).OrderBy(id => id);
        return string.Join(",", ids);
    }
}
