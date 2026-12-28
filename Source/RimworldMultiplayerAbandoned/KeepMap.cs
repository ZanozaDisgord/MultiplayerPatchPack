using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RimworldMultiplayer.Api;
using Verse;

namespace RimworldMultiplayerAbandoned;

internal static class KeepMap
{
    internal static bool Active =>
        Multiplayer.Available && Multiplayer.InSession && AbandonedSettings.AllowEnter;

    internal static bool PrefixAbandon(Settlement settlement, bool wasGravshipLaunch)
    {
        if (!Active || wasGravshipLaunch) return true;
        if (!settlement.HasMap) return true;
        if (settlement.Tile.LayerDef != PlanetLayerDefOf.Surface) return true;
        var map = settlement.Map;
        if (map == null) return true;
        if (settlement.Faction?.def.isPlayer != true) return true;
        Preserve(settlement, map);
        return false;
    }

    internal static void Preserve(Settlement settlement, Map map)
    {
        var previousOwner = settlement.Faction;
        var name = settlement.Name;
        if (name.NullOrEmpty()) name = settlement.Label;
        var tile = settlement.Tile;
        var abandoned = (AbandonedColony)WorldObjectMaker.MakeWorldObject(AbandonedColonyDef);
        abandoned.colonyName = name;
        abandoned.Tile = tile;
        map.info.parent = abandoned;
        Find.WorldObjects.Add(abandoned);
        if (!settlement.Destroyed) settlement.Destroy();
        MpOwnership.Release(map, previousOwner);
        Log.Message(Startup.Log + $"Preserved map={map.uniqueID} tile={tile}");
    }

    internal static bool Stored(MapParent parent)
    {
        var type = AccessTools.TypeByName("MapSimLod.MapVault");
        if (type == null) return false;
        string query = Multiplayer.InSession && !Multiplayer.IsHost ? "GuestMissing" : "Holds";
        return AccessTools.Method(type, query, new[] { typeof(MapParent) })?.Invoke(null, new object[] { parent }) is true;
    }

    internal static void RestoreIfStored(MapParent colony)
    {
        if (colony == null || colony.HasMap) return;
        var type = AccessTools.TypeByName("MapSimLod.MapVault");
        var restore = type == null ? null : AccessTools.Method(type, "EnsureMap", new[] { typeof(MapParent) });
        try { restore?.Invoke(null, new object[] { colony }); }
        catch (Exception e) { Log.Warning(Startup.Log + "Could not restore the stored colony map: " + e.InnerException?.Message); }
    }

    internal static bool ColonyHasLivingColonist(Faction? faction)
    {
        if (faction == null) return false;
        foreach (var pawn in PawnsFinder.AllMapsWorldAndTemporary_Alive)
        {
            if (pawn == null || pawn.Dead || !pawn.RaceProps.Humanlike) continue;
            if (pawn.Faction != faction || pawn.IsPrisoner) continue;
            return true;
        }
        return false;
    }

    internal static void Settle(Caravan caravan, AbandonedColony colony)
    {
        if (Multiplayer.InSession && !Multiplayer.IsHost) return;
        if (!colony.Spawned || caravan.Tile != colony.Tile || caravan.Faction?.def.isPlayer != true) return;
        RestoreIfStored(colony);
        var faction = caravan.Faction;
        if (faction == null || !colony.HasMap)
        {
            Messages.Message("RMA_CannotSettle".Translate(), MessageTypeDefOf.RejectInput, false);
            return;
        }
        if (HasHome(faction))
        {
            Messages.Message("RMA_AlreadyHasHome".Translate(), MessageTypeDefOf.RejectInput, false);
            return;
        }
        using (Multiplayer.ColonyScope(faction))
        {
            if (SettleUtility.PlayerSettlementsCountLimitReached)
            {
                Messages.Message("RMA_SettlementLimit".Translate(), MessageTypeDefOf.RejectInput, false);
                return;
            }

            var map = colony.Map;
            var name = colony.colonyName;
            var tile = colony.Tile;
            var home = (Settlement)WorldObjectMaker.MakeWorldObject(tile.LayerDef.SettlementWorldObjectDef);
            home.Tile = tile;
            home.SetFaction(faction);
            home.Name = name.NullOrEmpty() ? SettlementNameGenerator.GenerateSettlementName(home) : name;
            map.info.parent = home;
            Find.WorldObjects.Add(home);
            if (!colony.Destroyed) colony.Destroy();

            var pawn = caravan.PawnsListForReading.FirstOrDefault();
            var colonyId = pawn == null ? -1 : MpOwnership.ColonyOf(pawn);
            MpOwnership.Claim(map, faction, colonyId);
            CaravanEnterMapUtility.Enter(caravan, map, CaravanEnterMode.Edge, CaravanDropInventoryMode.DoNotDrop, false);
            TaleRecorder.RecordTale(TaleDefOf.TileSettled).customLabel = "NewSettlement".Translate();
            if (Find.IdeoManager != null) Find.IdeoManager.lastResettledTick = GenTicks.TicksGame;
        }
    }

    internal static bool HasHome(Faction faction)
    {
        foreach (var map in Find.Maps)
        {
            var parent = map.Parent;
            if (parent is Settlement && parent.Faction == faction && parent.def.canBePlayerHome)
                return true;
        }
        return false;
    }

    internal static bool Frozen(Map? map)
    {
        // Abandoned settlements stay loaded and keep simulating. Pausing is
        // the colony clock's job, not a permanent freeze.
        return false;
    }

    internal static WorldObjectDef AbandonedColonyDef =>
        DefDatabase<WorldObjectDef>.GetNamed("RMA_AbandonedColony");
}

[HarmonyPatch(typeof(Settlement), nameof(Settlement.Abandon))]
static class Patch_SettlementAbandon
{
    [HarmonyPriority(Priority.First)]
    static bool Prefix(Settlement __instance, bool wasGravshipLaunch) =>
        KeepMap.PrefixAbandon(__instance, wasGravshipLaunch);
}

[HarmonyPatch(typeof(Map), nameof(Map.MapPreTick))]
static class Patch_MapPreTick
{
    static bool Prefix(Map __instance) => !KeepMap.Frozen(__instance);
}

[HarmonyPatch(typeof(Map), nameof(Map.MapPostTick))]
static class Patch_MapPostTick
{
    static bool Prefix(Map __instance) => !KeepMap.Frozen(__instance);
}

[HarmonyPatch(typeof(Thing), nameof(Thing.DoTick))]
static class Patch_ThingTick
{
    static bool Prefix(Thing __instance)
    {
        if (!KeepMap.Frozen(__instance.MapHeld)) return true;
        return __instance is Fire || __instance is Projectile;
    }
}

[HarmonyPatch]
static class Patch_CoreVisit
{
    static System.Reflection.MethodBase TargetMethod() =>
        AccessTools.PropertyGetter(typeof(ModContentPack), nameof(ModContentPack.IsCoreMod));

    static void Postfix(ModContentPack __instance, ref bool __result)
    {
        if (__result || __instance == null) return;
        if (string.Equals(__instance.PackageId, "zanozadisgord.mapsimlod", StringComparison.OrdinalIgnoreCase))
            __result = true;
    }
}

[HarmonyPatch]
static class Patch_AbandonedLand
{
    static System.Reflection.MethodBase? TargetMethod()
    {
        var type = AccessTools.TypeByName("ColonyTogether.SettlementData");
        return type == null ? null : AccessTools.Method(type, "CellOwner");
    }

    static bool Prepare() => TargetMethod() != null;

    static void Postfix(Map map, ref int __result)
    {
        if (map?.Parent is AbandonedColony) __result = 0;
    }
}

[HarmonyPatch]
static class Patch_AbandonedOwner
{
    static System.Reflection.MethodBase? TargetMethod()
    {
        var type = AccessTools.TypeByName("ColonyTogether.SettlementData");
        return type == null ? null : AccessTools.Method(type, "Owner", new[] { typeof(Thing) });
    }

    static bool Prepare() => TargetMethod() != null;

    static void Postfix(Thing thing, ref int __result)
    {
        if (thing is not Pawn && thing?.MapHeld?.Parent is AbandonedColony && thing.Faction == null) __result = 0;
    }
}

