using System.Reflection;
using HarmonyLib;
using Verse;

namespace RimworldMultiplayerQuests;

internal static class Bind
{
    internal const string Log = "[RimworldMultiplayerQuests] ";
    internal static void Warning(string text) => Verse.Log.Warning(text);

    internal static Type? Type(string name) => AccessTools.TypeByName(name);

    internal static MethodInfo? Method(string type, string method, Type[]? args = null)
    {
        var found = Type(type);
        if (found == null) return null;
        return args == null ? AccessTools.Method(found, method) : AccessTools.Method(found, method, args);
    }

    internal static FieldInfo? Field(string type, string field)
    {
        var found = Type(type);
        return found == null ? null : AccessTools.Field(found, field);
    }

    internal static object? Get(object? instance, string field)
    {
        if (instance == null) return null;
        return AccessTools.Field(instance.GetType(), field)?.GetValue(instance)
            ?? AccessTools.Property(instance.GetType(), field)?.GetValue(instance);
    }

    internal static void Set(object? instance, string field, object? value)
    {
        if (instance == null) return;
        AccessTools.Field(instance.GetType(), field)?.SetValue(instance, value);
    }

    internal static object? Call(object? instance, string method, params object?[] args)
    {
        if (instance == null) return null;
        return AccessTools.Method(instance.GetType(), method)?.Invoke(instance, args);
    }

    internal static object? CallStatic(string type, string method, params object?[] args) =>
        Method(type, method)?.Invoke(null, args);

    internal static void WarnMissing(string what) =>
        Verse.Log.Warning(Log + "Source not found: " + what);

    internal static bool Loaded(string assemblyName) =>
        AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name == assemblyName);
}
