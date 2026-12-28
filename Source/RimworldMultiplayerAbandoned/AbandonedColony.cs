using RimWorld;
using RimWorld.Planet;
using Verse;

namespace RimworldMultiplayerAbandoned;

public class AbandonedColony : MapParent
{
    public string colonyName = "";

    public override string Label => colonyName.NullOrEmpty() ? base.Label : colonyName;

    public override bool ShouldRemoveMapNow(out bool alsoRemoveWorldObject)
    {
        alsoRemoveWorldObject = false;
        return false;
    }

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref colonyName, "colonyName", "");
    }

    public override string GetInspectString()
    {
        var text = base.GetInspectString();
        var extra = "RMA_Inspect".Translate();
        return text.NullOrEmpty() ? extra : text + "\n" + extra;
    }

    public override IEnumerable<FloatMenuOption> GetFloatMenuOptions(Caravan caravan)
    {
        foreach (var option in base.GetFloatMenuOptions(caravan))
            yield return option;
        foreach (var option in CaravanArrivalAction_SettleAbandoned.GetFloatMenuOptions(caravan, this))
            yield return option;
    }
}

public class CaravanArrivalAction_SettleAbandoned : CaravanArrivalAction
{
    AbandonedColony? colony;

    public override string Label => "RMA_Settle".Translate();

    public override string ReportString => "RMA_Settling".Translate(colony?.Label ?? "");

    public CaravanArrivalAction_SettleAbandoned()
    {
    }

    public CaravanArrivalAction_SettleAbandoned(AbandonedColony colony)
    {
        this.colony = colony;
    }

    public override FloatMenuAcceptanceReport StillValid(Caravan caravan, PlanetTile destinationTile)
    {
        var valid = base.StillValid(caravan, destinationTile);
        if (!valid) return valid;
        if (colony == null || colony.Tile != destinationTile) return false;
        // KeepMap.Settle restores once on arrival, never on a path validity tick.
        return CanSettle(caravan, colony);
    }

    public override void Arrived(Caravan caravan)
    {
        if (colony != null && colony.Spawned && caravan.Tile == colony.Tile) KeepMap.Settle(caravan, colony);
    }

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_References.Look(ref colony, "colony");
    }

    public static FloatMenuAcceptanceReport CanSettle(Caravan caravan, AbandonedColony colony)
    {
        // Menu validation must not deserialize a map or mutate the world.
        if (!colony.Spawned || (!colony.HasMap && !KeepMap.Stored(colony))) return false;
        if (caravan.Faction == null || !caravan.Faction.IsPlayer) return false;
        if (KeepMap.HasHome(caravan.Faction))
            return FloatMenuAcceptanceReport.WithFailMessage("RMA_AlreadyHasHome".Translate());
        if (SettleUtility.PlayerSettlementsCountLimitReached)
            return FloatMenuAcceptanceReport.WithFailMessage("RMA_SettlementLimit".Translate());
        return true;
    }

    public static IEnumerable<FloatMenuOption> GetFloatMenuOptions(Caravan caravan, AbandonedColony colony)
    {
        return CaravanArrivalActionUtility.GetFloatMenuOptions(
            () => CanSettle(caravan, colony),
            () => new CaravanArrivalAction_SettleAbandoned(colony),
            "RMA_Settle".Translate(),
            caravan,
            colony.Tile,
            colony);
    }
}
