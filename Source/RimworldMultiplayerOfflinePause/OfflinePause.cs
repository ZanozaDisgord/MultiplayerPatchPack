using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimworldMultiplayerOfflinePause;

/// <summary>
/// With own colony clocks, a solo offline colony follows its colony speed, but a
/// visited offline home is left at normal speed. This pauses only that colony's
/// maps, and only while the host setting Pause when someone disconnects is on.
/// </summary>
internal static class OfflinePause
{
    static readonly Type? AuthorityType = AccessTools.TypeByName("ColonyTogether.Authority");
    static readonly Type? BridgeType = AccessTools.TypeByName("ColonyTogether.Bridge");
    static readonly Type? LobbyType = AccessTools.TypeByName("ColonyTogether.SessionRuntime");
    static readonly Type? SettingsType = AccessTools.TypeByName("ColonyTogether.SessionSettings");
    static readonly Type? ClockType = AccessTools.TypeByName("ColonyTogether.MapClock");
    static readonly Type? ClocksType = AccessTools.TypeByName("ColonyTogether.ColonyClocks");
    static readonly Type? FactionsType = AccessTools.TypeByName("ColonyTogether.ColonyFactions");
    static readonly Type? SettlementType = AccessTools.TypeByName("ColonyTogether.SettlementData");
    static readonly Type? LobbySessionType = AccessTools.TypeByName("ColonyTogether.SessionLobby");
    static readonly Type? MemberType = AccessTools.TypeByName("ColonyTogether.Member");

    static readonly PropertyInfo? ClockSpeedsOn = AuthorityType == null ? null : AccessTools.Property(AuthorityType, "ClockSpeedsOn");
    static readonly PropertyInfo? Settlement = AuthorityType == null ? null : AccessTools.Property(AuthorityType, "Settlement");
    static readonly MethodInfo? ColonyOnline = AuthorityType == null ? null : AccessTools.Method(AuthorityType, "ColonyOnline", new[] { typeof(int) });
    static readonly FieldInfo? HostField = BridgeType == null ? null : AccessTools.Field(BridgeType, "Host");
    static readonly PropertyInfo? Lobby = LobbyType == null ? null : AccessTools.Property(LobbyType, "Lobby");
    static readonly FieldInfo? LobbySettings = LobbySessionType == null ? null : AccessTools.Field(LobbySessionType, "Settings");
    static readonly PropertyInfo? PauseOnDisconnect = SettingsType == null ? null : AccessTools.Property(SettingsType, "PauseOnDisconnect");
    static readonly FieldInfo? ClockMaps = ClockType == null ? null : AccessTools.Field(ClockType, "Maps");
    static readonly MethodInfo? ColonyOfMap = FactionsType == null || SettlementType == null ? null : AccessTools.Method(FactionsType, "ColonyOfMap", new[] { SettlementType, typeof(Map) });
    static readonly MethodInfo? ColonyOf = FactionsType == null || SettlementType == null ? null : AccessTools.Method(FactionsType, "ColonyOf", new[] { SettlementType, typeof(Faction) });
    static readonly MethodInfo? Repace = ClocksType == null ? null : AccessTools.Method(ClocksType, "Repace");

    static bool warned;

    internal static void Install(Harmony harmony)
    {
        if (AuthorityType == null || ClockType == null || ClockSpeedsOn == null || Settlement == null || ColonyOnline == null
            || HostField == null || Lobby == null || LobbySettings == null || PauseOnDisconnect == null
            || ClockMaps == null || ColonyOfMap == null || ColonyOf == null || Repace == null || LobbySessionType == null || MemberType == null)
        {
            throw new InvalidOperationException("RimWorld Multiplayer clock or lobby members were not found.");
        }

        var clockSpeed = AccessTools.Method(AuthorityType, "ClockSpeedOf", new[] { ClockType });
        if (clockSpeed == null)
            throw new MissingMethodException("ColonyTogether.Authority.ClockSpeedOf");

        var memberLeft = AccessTools.Method(LobbySessionType, "MemberLeft", new[] { MemberType });
        if (memberLeft == null)
            throw new MissingMethodException("ColonyTogether.SessionLobby.MemberLeft");

        harmony.Patch(clockSpeed, postfix: new HarmonyMethod(typeof(OfflinePause), nameof(ClockSpeedPostfix)));
        harmony.Patch(memberLeft, postfix: new HarmonyMethod(typeof(OfflinePause), nameof(MemberLeftPostfix)));
    }

    static void ClockSpeedPostfix(object __instance, object clock, ref ValueTuple<int, int, ValueTuple<int, int>[]> __result)
    {
        try
        {
            if (clock == null)
                return;
            __result.Item1 = PauseRule.Apply(__result.Item1, ShouldPause(clock));
        }
        catch (Exception e)
        {
            Warn(e);
        }
    }

    static void MemberLeftPostfix()
    {
        try
        {
            if (!Enabled())
                return;
            Repace!.Invoke(null, null);
        }
        catch (Exception e)
        {
            Warn(e);
        }
    }

    static bool ShouldPause(object clock)
    {
        if (!Enabled())
            return false;

        var host = HostField!.GetValue(null);
        var settlement = Settlement!.GetValue(host);
        if (host == null || settlement == null)
            return false;

        var maps = new List<MapPresence>();
        foreach (var map in MapsOf(clock))
        {
            if (map == null || map.Disposed)
                continue;

            var present = new List<int>();
            foreach (var pawn in map.mapPawns.AllPawnsSpawned)
            {
                if (pawn == null || pawn.Dead || pawn.HostFaction != null)
                    continue;
                var colony = ColonyId(settlement, pawn.Faction);
                if (colony > 0)
                    present.Add(colony);
            }

            maps.Add(new MapPresence(OwnerColony(settlement, map), present));
        }

        return PauseRule.ShouldPause(
            Current.ProgramState == ProgramState.Playing,
            host: true,
            ownClocks: true,
            pauseOnDisconnect: true,
            maps,
            colony => Online(host, colony));
    }

    static bool Enabled()
    {
        var host = HostField!.GetValue(null);
        var lobby = Lobby!.GetValue(null);
        var settings = lobby == null ? null : LobbySettings!.GetValue(lobby);
        return PauseRule.ShouldPause(
            Current.ProgramState == ProgramState.Playing,
            host != null,
            host != null && ClockSpeedsOn!.GetValue(host) is true,
            settings != null && PauseOnDisconnect!.GetValue(settings) is true,
            new[] { new MapPresence(1, Array.Empty<int>()) },
            _ => false);
    }

    static bool Online(object host, int colony) => ColonyOnline!.Invoke(host, new object[] { colony }) is true;

    static int OwnerColony(object settlement, Map map)
    {
        var current = map;
        for (var i = 0; i < 8 && current != null; i++)
        {
            var owner = ColonyOfMap!.Invoke(null, new object[] { settlement, current }) is int id ? id : 0;
            if (owner > 0)
                return owner;
            if (!current.IsPocketMap)
                break;
            var source = current.PocketMapParent?.sourceMap;
            if (source == null || source == current)
                break;
            current = source;
        }
        return 0;
    }

    static int ColonyId(object settlement, Faction? faction)
    {
        if (faction == null)
            return 0;
        return ColonyOf!.Invoke(null, new object?[] { settlement, faction }) is int id ? id : 0;
    }

    static List<Map> MapsOf(object clock)
    {
        var maps = new List<Map>();
        if (ClockMaps!.GetValue(clock) is System.Collections.IEnumerable listed)
        {
            foreach (var item in listed)
            {
                if (item is Map map && !maps.Contains(map))
                    maps.Add(map);
            }
        }

        if (clock is MapComponent component && component.map != null && !maps.Contains(component.map))
            maps.Add(component.map);
        return maps;
    }

    static void Warn(Exception e)
    {
        if (warned)
            return;
        warned = true;
        Log.Warning(Startup.Log + "Offline pause check failed: " + e.Message);
    }
}
