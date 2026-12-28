using RimWorld;
using RimworldMultiplayer.Api;
using HarmonyLib;
using Verse;

namespace RimworldMultiplayerQuests;

internal static class Colonies
{
    [ThreadStatic] static Faction? generating;
    [ThreadStatic] static Map? rewardMap;

    internal static bool Separate =>
        Multiplayer.Available && Multiplayer.InSession && Find.FactionManager is { } factions &&
        factions.AllFactionsListForReading.Count(f => f.IsPlayer) > 1;

    internal static bool HostSim => !Multiplayer.InSession || Multiplayer.IsHost;

    internal static Faction? Generating => generating;

    internal static Map? RewardMap => rewardMap;

    internal static IEnumerable<Faction> PlayerColonies()
    {
        var factions = Find.FactionManager?.AllFactionsListForReading;
        if (factions == null) yield break;
        foreach (var faction in factions)
        {
            if (faction is { IsPlayer: true })
                yield return faction;
        }
    }

    internal static Faction? FactionForPlayer(int slot)
    {
        var player = Multiplayer.Player(slot);
        if (player == null || player.IsSpectator) return null;
        int colony = player.Colony;
        if (colony > 0)
        {
            foreach (var map in Find.Maps)
            {
                foreach (var pawn in map.mapPawns.AllPawnsSpawned)
                {
                    if (pawn?.Faction is { IsPlayer: true } faction && Multiplayer.ThingColony(pawn) == colony)
                        return faction;
                }
            }
            foreach (var faction in PlayerColonies())
            {
                if (faction.loadID == colony)
                    return faction;
            }
        }
        if (player.IsHost)
        {
            // На машине хоста Faction.OfPlayer — колония хоста, а не первая фракция в списке.
            if ((!Multiplayer.InSession || Multiplayer.IsHost) && Faction.OfPlayer is { IsPlayer: true })
                return Faction.OfPlayer;
            return FirstPlayerFaction();
        }
        return null;
    }

    static Faction FirstPlayerFaction()
    {
        foreach (var faction in PlayerColonies())
            return faction;
        return Faction.OfPlayer;
    }

    internal static Faction LocalFaction()
    {
        if (Multiplayer.InSession)
        {
            var mapped = FactionForPlayer(Multiplayer.LocalPlayer);
            if (mapped != null) return mapped;
            // На клиенте Multiplayer подменяет Faction.OfPlayer колонией этого игрока.
            if (Faction.OfPlayer is { IsPlayer: true })
                return Faction.OfPlayer;
        }
        return Faction.OfPlayer;
    }

    internal static Faction ActingFaction()
    {
        if (Multiplayer.InSession)
        {
            var mapped = FactionForPlayer(Multiplayer.CurrentPlayer);
            if (mapped != null) return mapped;
        }
        return LocalFaction();
    }

    internal static Faction HostFaction()
    {
        if (Multiplayer.InSession)
        {
            foreach (var player in Multiplayer.Players)
            {
                if (!player.IsHost) continue;
                var mapped = FactionForPlayer(player.Slot);
                if (mapped != null) return mapped;
                return FirstPlayerFaction();
            }
        }
        foreach (var faction in PlayerColonies())
            return faction;
        return Faction.OfPlayer;
    }

    internal static Map? HomeMap(Faction? faction)
    {
        if (faction == null) return Find.AnyPlayerHomeMap;
        foreach (var map in Find.Maps)
        {
            if (map == null || !map.IsPlayerHome) continue;
            if (map.mapPawns.FreeColonists.Any(p => p.Faction == faction))
                return map;
        }
        foreach (var map in Find.Maps)
        {
            if (map != null && MapFaction(map) == faction)
                return map;
        }
        return null;
    }

    internal static Faction? MapFaction(Map? map)
    {
        if (map == null) return null;
        foreach (var pawn in map.mapPawns.FreeColonists)
        {
            if (pawn?.Faction is { IsPlayer: true } faction)
                return faction;
        }
        if (map.ParentFaction is { IsPlayer: true } parent)
            return parent;
        return null;
    }

    internal static int ColonyDay(Faction? faction)
    {
        var map = HomeMap(faction);
        int ticks = ColonyTicks(map);
        return ticks / 60000;
    }

    internal static int ColonyTicks(Map? map)
    {
        if (map != null)
        {
            try
            {
                var clocks = Bind.Type("ColonyTogether.ColonyClocks");
                if (clocks != null)
                {
                    foreach (var method in clocks.GetMethods(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic))
                    {
                        var args = method.GetParameters();
                        if (args.Length != 1 || args[0].ParameterType != typeof(Map)) continue;
                        var clock = method.Invoke(null, new object[] { map });
                        if (clock == null) continue;
                        var tick = AccessTools.Property(clock.GetType(), "Tick")?.GetValue(clock);
                        if (tick is int value && value > 0)
                            return value;
                    }
                }
            }
            catch
            {
                // Shared world clock is the fallback when colony clocks are unavailable.
            }
        }
        return Find.TickManager.TicksGame;
    }

    internal static IDisposable Enter(Faction? faction)
    {
        var previous = generating;
        var previousMap = rewardMap;
        generating = faction;
        rewardMap = HomeMap(faction);
        IDisposable? scope = null;
        if (faction != null && Multiplayer.InSession && Multiplayer.Supports(nameof(Multiplayer.ColonyScope)))
            scope = Multiplayer.ColonyScope(faction);
        return new Scope(previous, previousMap, scope);
    }

    sealed class Scope : IDisposable
    {
        readonly Faction? previous;
        readonly Map? previousMap;
        readonly IDisposable? inner;

        internal Scope(Faction? previous, Map? previousMap, IDisposable? inner)
        {
            this.previous = previous;
            this.previousMap = previousMap;
            this.inner = inner;
        }

        public void Dispose()
        {
            generating = previous;
            rewardMap = previousMap;
            inner?.Dispose();
        }
    }
}
