using System.Reflection;
using HarmonyLib;
using Verse;

namespace IsekaiDungeonsMultiplayer;

/// <summary>Looks up Isekai Dungeons types by name so this add-on does not reference their DLL.</summary>
internal static class Bind
{
    internal const string Log = "[Isekai Dungeons Multiplayer] ";

    static Type? towerFloorParent;
    static Type? multiFloorParent;
    static Type? dungeonMapParent;

    internal static Type? Type(string name) => AccessTools.TypeByName(name);

    internal static bool IsTowerFloor(Map? map)
    {
        towerFloorParent ??= Type("IsekaiDungeons.TowerFloorMapParent");
        return towerFloorParent?.IsInstanceOfType(map?.Parent) == true;
    }

    internal static bool IsMultiFloor(Map? map)
    {
        multiFloorParent ??= Type("IsekaiDungeons.MultiFloorMapParent");
        return multiFloorParent?.IsInstanceOfType(map?.Parent) == true;
    }

    internal static bool IsTowerOrDeepFloor(Map? map) => IsTowerFloor(map) || IsMultiFloor(map);

    internal static bool IsPocketFloor(Map? map)
    {
        if (IsTowerOrDeepFloor(map)) return true;
        dungeonMapParent ??= Type("IsekaiDungeons.DungeonMapParent");
        if (dungeonMapParent?.IsInstanceOfType(map?.Parent) == true) return true;
        // The join snapshot can have a null or temporary parent until FinalizeInit.
        return map is { IsPocketMap: true } && PocketRepair.HasDungeonComponent(map);
    }

    internal static MethodInfo? Method(string type, string method, params Type[] args)
    {
        var t = Type(type);
        if (t == null) return null;
        return args.Length == 0
            ? AccessTools.Method(t, method)
            : AccessTools.Method(t, method, args);
    }

    internal static FieldInfo? Field(string type, string field)
    {
        var t = Type(type);
        return t == null ? null : AccessTools.Field(t, field);
    }

    internal static object? Get(object? target, string field)
    {
        if (target == null) return null;
        return AccessTools.Field(target.GetType(), field)?.GetValue(target);
    }

    internal static void Set(object? target, string field, object? value)
    {
        if (target == null) return;
        AccessTools.Field(target.GetType(), field)?.SetValue(target, value);
    }

    internal static object? Call(object? target, string method, params object?[] args)
    {
        if (target == null) return null;
        var types = args.Select(a => a?.GetType() ?? typeof(object)).ToArray();
        var info = AccessTools.Method(target.GetType(), method) ?? AccessTools.Method(target.GetType(), method, types);
        return info?.Invoke(target, args);
    }

    internal static object? CallStatic(string type, string method, params object?[] args)
    {
        var info = Method(type, method);
        return info?.Invoke(null, args);
    }

    internal static Map? MapOf(object? thing) => thing is Thing t ? t.MapHeld ?? t.Map : null;

    internal static void WarnMissing(string what) =>
        Verse.Log.Warning(Log + "Skipped " + what + ": this Isekai Dungeons build does not have it.");
}

/// <summary>
/// Registered as a local method with Rimworld Multiplayer so guest float-menu
/// and gizmo actions run locally on the client and dispatch through our own
/// host input channels instead of fragile menu-snapshot replay.
/// </summary>
internal sealed class LocalTrigger
{
    readonly string key;
    readonly Action run;

    internal LocalTrigger(string key, Action run)
    {
        this.key = key;
        this.run = run;
    }

    internal void Invoke() => run();

    public override string ToString() => key;
}
