using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace MapSimLod;

// ChildPocketMaps can yield null while a pocket parent survives in the vault.
// The vanilla removal check recursively dereferences every child.
[HarmonyPatch(typeof(MapPawns), nameof(MapPawns.AnyPawnBlockingMapRemoval), MethodType.Getter)]
static class Patch_MissingPocket
{
    internal static bool Incomplete(Map? child) => child == null || child.Disposed || child.mapPawns == null;

    static bool Prefix(Map ___map, ref bool __result)
    {
        if (___map == null || Find.World?.pocketMaps == null) return true;
        foreach (var child in ___map.ChildPocketMaps)
        {
            if (!Incomplete(child)) continue;
            __result = true;
            return false;
        }
        return true;
    }
}

// Need_Food queries stats before the pawn's needs tracker has been assigned.
[HarmonyPatch(typeof(Hediff_Addiction), nameof(Hediff_Addiction.Need), MethodType.Getter)]
static class Patch_RestoringAddiction
{
    static bool Prefix(Hediff_Addiction __instance, ref Need_Chemical? __result)
    {
        if (!MapSnapshot.Restoring || (__instance.pawn?.needs != null && Scribe.mode != LoadSaveMode.LoadingVars))
            return true;
        __result = null;
        return false;
    }
}

[HarmonyPatch(typeof(GameDataSaveLoader), nameof(GameDataSaveLoader.SaveGame))]
static class Patch_SaveKeepsSnapshots
{
    static void Prefix() => MapVault.BeforeSave();


}

[HarmonyPatch(typeof(GetOrGenerateMapUtility), nameof(GetOrGenerateMapUtility.GetOrGenerateMap),
    typeof(PlanetTile), typeof(IntVec3), typeof(WorldObjectDef), typeof(IEnumerable<GenStepWithParams>), typeof(bool))]
static class Patch_GenerateRestoresSnapshot
{
    static bool Prefix(PlanetTile tile, ref Map? __result)
    {
        var parent = Find.WorldObjects.MapParentAt(tile);
        if (parent == null || !MapVault.Holds(parent)) return true;
        var map = MapVault.RestoreParent(parent.ID);
        // A failed restore must not replace the only stored map with a fresh one.
        if (map == null) Log.Error(LodState.Prefix + $"Cannot restore parent={parent.ID}; generation blocked.");
        __result = map;
        return false;
    }
}

[HarmonyPatch(typeof(MapParent), nameof(MapParent.ShouldRemoveMapNow))]
static class Patch_KeepVaultParent
{
    static bool Prefix(MapParent __instance, ref bool __result, ref bool alsoRemoveWorldObject)
    {
        if (!MapVault.Holds(__instance) && (__instance == null || __instance.HasMap)) return true;
        if (!MapVault.Holds(__instance)) return true;
        __result = false;
        alsoRemoveWorldObject = false;
        return false;
    }
}

[HarmonyPatch(typeof(WorldObject), nameof(WorldObject.GetFloatMenuOptions), typeof(Caravan))]
static class Patch_EnterVaultedMap
{
    static void Postfix(WorldObject __instance, Caravan caravan, ref IEnumerable<FloatMenuOption> __result)
    {
        if (__instance is not MapParent parent || caravan == null || parent.HasMap) return;
        bool hostVault = MapVault.Holds(parent);
        if(hostVault && (!RimworldMultiplayer.Api.Multiplayer.InSession || RimworldMultiplayer.Api.Multiplayer.IsHost)) MapVault.Prefetch(parent.ID);
        bool guestMissing = RimworldMultiplayer.Api.Multiplayer.InSession
            && !RimworldMultiplayer.Api.Multiplayer.IsHost
            && MapVault.GuestMissing(parent);
        if (!hostVault && !guestMissing) return;
        var __instanceParent = parent;
        __result = __result.Concat(CaravanArrivalActionUtility.GetFloatMenuOptions(
            () => true,
            () => new VaultEnterAction(__instanceParent),
            "Войти",
            caravan,
            __instanceParent.Tile,
            __instanceParent));
    }
}

[HarmonyPatch(typeof(Verse.CameraJumper), nameof(Verse.CameraJumper.TryJump), typeof(GlobalTargetInfo), typeof(Verse.CameraJumper.MovementMode))]
static class Patch_GuestJumpRequestsMap
{
    static void Prefix(GlobalTargetInfo target)
    {
        if (!RimworldMultiplayer.Api.Multiplayer.InSession || RimworldMultiplayer.Api.Multiplayer.IsHost) return;
        if (!target.HasThing && target.Map == null) return;
        int unique = target.Map?.uniqueID ?? target.Thing?.MapHeld?.uniqueID ?? -1;
        if (unique >= 0) MapVault.RequestUnique(unique);
    }
}

public sealed class VaultEnterAction : CaravanArrivalAction
{
    MapParent? parent;

    public VaultEnterAction() { }

    public VaultEnterAction(MapParent parent) => this.parent = parent;

    public override string Label => "Войти";

    public override string ReportString => "Вход.";

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_References.Look(ref parent, "vaultParent");
    }

    public override FloatMenuAcceptanceReport StillValid(Caravan caravan, PlanetTile destinationTile)
    {
        if (parent == null || !parent.Spawned || parent.Tile != destinationTile) return false;
        return base.StillValid(caravan, destinationTile);
    }

    public override void Arrived(Caravan caravan)
    {
        if (parent == null || !parent.Spawned || caravan.Tile != parent.Tile) return;
        if (RimworldMultiplayer.Api.Multiplayer.InSession && !RimworldMultiplayer.Api.Multiplayer.IsHost)
        {
            MapVault.RequestParent(parent);
            return;
        }
        var map = MapVault.ForArrival(parent,caravan);
        if (map == null || map.Disposed || map.Parent != parent)
        {
            Log.Warning(LodState.Prefix + $"Cannot enter stored map parent={parent.ID}, caravan={caravan.ID}");
            Messages.Message("Не удалось восстановить карту. Караван остался на месте. Повторите вход с карты мира.", caravan, MessageTypeDefOf.RejectInput, false);
            return;
        }
        using (RimworldMultiplayer.Api.Multiplayer.ColonyScope(caravan.Faction))
        {
            if (!CaravanArrivalAction_Enter.CanEnter(caravan, parent))
            {
                Messages.Message("Вход на карту пока недоступен.", caravan, MessageTypeDefOf.RejectInput, false);
                return;
            }
            new CaravanArrivalAction_Enter(parent).Arrived(caravan);
        }
    }
}

// Scribe and Map.FinalizeLoading catch exceptions internally. Treat logged
// failures as failed restores too, without suppressing the original error.
[HarmonyPatch(typeof(Log), nameof(Log.Error), typeof(string))]
static class Patch_RestoreError
{
    static void Prefix()
    {
        if (MapSnapshot.Restoring || MapSnapshot.Capturing) MapSnapshot.Failed = true;
    }
}

// Capture ownership before vanilla empties the caravan, even for an arrival on a later world tick.
[HarmonyPatch(typeof(CaravanEnterMapUtility),nameof(CaravanEnterMapUtility.Enter),
    typeof(Caravan),typeof(Map),typeof(CaravanEnterMode),typeof(CaravanDropInventoryMode),typeof(bool),typeof(Predicate<IntVec3>))]
static class Patch_RuinOwner
{
    static void Prefix(Caravan __0, Map __1)
    {
        try { MapVault.OfferOwners(__0,__1); }
        catch(Exception e){ Log.Warning(LodState.Prefix+"Could not offer ruins to caravan owner: "+e); }
    }
}
