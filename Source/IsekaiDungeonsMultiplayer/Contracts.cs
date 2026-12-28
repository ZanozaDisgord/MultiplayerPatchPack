using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RimworldMultiplayer.Api;
using Verse;

namespace IsekaiDungeonsMultiplayer;

/// <summary>
/// Guild contracts pay goodwill and the finder fee to Faction.OfPlayer and
/// AnyPlayerHomeMap. With separate colonies that is the host, even when a
/// guest party cleared the site.
/// </summary>
internal static class Contracts
{
    internal static void Install(Harmony harmony)
    {
        Prefix(harmony, "IsekaiDungeons.QuestPart_DungeonContract", "GrantGuildGoodwill", nameof(GrantGuildGoodwillPrefix));
        Prefix(harmony, "IsekaiDungeons.QuestPart_DungeonContract", "PayFinderFee", nameof(PayFinderFeePrefix));
        Postfix(harmony, "IsekaiDungeons.QuestPart_DungeonContract", "Resolve", nameof(ResolvePostfix));
        Prefix(harmony, "IsekaiDungeons.MultiFloorRun", "GrantGoodwill", nameof(GrantDeepGoodwillPrefix));
        Prefix(harmony, "IsekaiDungeons.TowerFloors", "DeliverToWorld", nameof(DeliverToWorldPrefix));
    }

    static void Prefix(Harmony harmony, string type, string method, string patch)
    {
        var target = Bind.Method(type, method);
        if (target == null) { Bind.WarnMissing(type + "." + method); return; }
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(Contracts), patch));
    }

    static void Postfix(Harmony harmony, string type, string method, string patch)
    {
        var target = Bind.Method(type, method);
        if (target == null) { Bind.WarnMissing(type + "." + method); return; }
        harmony.Patch(target, postfix: new HarmonyMethod(typeof(Contracts), patch));
    }

    internal static bool GrantGuildGoodwillPrefix(object __instance)
    {
        if (!Colonies.Separate) return true;
        int amount = GuildGoodwill(Bind.Get(__instance, "rank"));
        PayGuild(amount, Bind.Get(__instance, "site"));
        return false;
    }

    internal static bool GrantDeepGoodwillPrefix(object d)
    {
        if (!Colonies.Separate) return true;
        try
        {
            var def = Bind.Get(d, "Def") ?? AccessTools.Property(d.GetType(), "Def")?.GetValue(d);
            object? maxRank = def == null ? null : AccessTools.Field(def.GetType(), "maxRank")?.GetValue(def)
                ?? AccessTools.Property(def.GetType(), "maxRank")?.GetValue(def);
            int amount = GuildGoodwill(maxRank) * 2;
            PayGuild(amount, d);
        }
        catch (Exception e)
        {
            Log.Warning(Bind.Log + "Deep-dungeon goodwill failed: " + e.Message);
        }
        return false;
    }

    internal static void ResolvePostfix(object __instance, QuestEndOutcome outcome)
    {
        if (!Colonies.Separate) return;
        var kind = Bind.Get(__instance, "kind");
        if (kind == null || Convert.ToInt32(kind) != FactionRescueKind()) return;
        if (Bind.Get(__instance, "rescueFaction") is not Faction rescue || rescue.IsPlayer) return;
        int shift = outcome == QuestEndOutcome.Success ? RescueGoodwill() : RescueFailureGoodwill();
        AffectOtherColonies(rescue, shift, canSendHostilityLetter: true, Bind.Get(__instance, "site"));
    }

    internal static bool PayFinderFeePrefix(object __instance)
    {
        if (!Colonies.Separate) return true;
        Map? drop = Colonies.HomeMapFor(SiteMap(__instance));
        if (drop == null) return false;

        int amount = FeeFor(Bind.Get(__instance, "kind"), Bind.Get(__instance, "rank"));
        if (amount <= 0) return false;

        try
        {
            var stacks = new List<Thing>();
            int left = amount;
            while (left > 0)
            {
                Thing silver = ThingMaker.MakeThing(ThingDefOf.Silver);
                silver.stackCount = Math.Min(left, ThingDefOf.Silver.stackLimit);
                left -= silver.stackCount;
                stacks.Add(silver);
            }

            IntVec3 cell = DropCellFinder.TradeDropSpot(drop);
            DropPodUtility.DropThingsNear(cell, drop, stacks, canRoofPunch: false, forbid: false);

            Find.LetterStack.ReceiveLetter(
                "IsekaiDungeons.Contract.Fee.Label".Translate(),
                "IsekaiDungeons.Contract.Fee.Text".Translate(
                    amount.ToString("N0").Named("SILVER"),
                    RankString(Bind.Get(__instance, "rank")).Named("RANK")),
                LetterDefOf.PositiveEvent,
                new LookTargets(cell, drop));
        }
        catch (Exception e)
        {
            Log.Warning(Bind.Log + "Could not deliver the contract fee: " + e.Message);
        }
        return false;
    }

    [ThreadStatic] static PlanetTile exitTileOverride = PlanetTile.Invalid;

    internal static void SetExitTile(Map? map)
    {
        exitTileOverride = PlanetTile.Invalid;
        if (map?.Parent == null) return;
        if (Bind.IsMultiFloor(map))
        {
            var owner = AccessTools.Property(map.Parent.GetType(), "Owner")?.GetValue(map.Parent) as WorldObject;
            if (owner != null && owner.Tile.Valid)
            {
                exitTileOverride = owner.Tile;
                return;
            }
        }
        var tower = Bind.CallStatic("IsekaiDungeons.TowerFloors", "get_Tower") as WorldObject
            ?? AccessTools.Property(Bind.Type("IsekaiDungeons.TowerFloors"), "Tower")?.GetValue(null) as WorldObject;
        if (tower != null && tower.Tile.Valid)
        {
            exitTileOverride = tower.Tile;
            return;
        }
        if (map.Tile.Valid)
            exitTileOverride = map.Tile;
    }

    internal static void ClearExitTile() => exitTileOverride = PlanetTile.Invalid;

    internal static bool DeliverToWorldPrefix(List<Pawn> __0, List<Thing> __1)
    {
        var pawns = __0;
        var things = __1;
        if (!Colonies.Separate) return true;
        if (pawns == null) return true;

        PlanetTile tile = exitTileOverride;
        if (!tile.Valid)
        {
            var tower = Bind.CallStatic("IsekaiDungeons.TowerFloors", "get_Tower") as WorldObject
                ?? AccessTools.Property(Bind.Type("IsekaiDungeons.TowerFloors"), "Tower")?.GetValue(null) as WorldObject;
            tile = tower?.Tile ?? PlanetTile.Invalid;
        }

        if (pawns.Count == 0)
        {
            if (things is { Count: > 0 })
                DropRecoveredThings(things, tile);
            return false;
        }

        try
        {
            var buckets = new Dictionary<Faction, List<Pawn>>();
            var escorts = new List<Pawn>();
            foreach (var pawn in pawns)
            {
                if (pawn == null) continue;
                if (pawn.Faction is { IsPlayer: true } colony)
                {
                    if (!buckets.TryGetValue(colony, out var members))
                        buckets[colony] = members = new List<Pawn>();
                    members.Add(pawn);
                }
                else escorts.Add(pawn);
            }
            Faction escortColony = buckets.Keys.FirstOrDefault() ?? Faction.OfPlayer;
            if (escorts.Count > 0)
            {
                if (!buckets.TryGetValue(escortColony, out var members))
                    buckets[escortColony] = members = new List<Pawn>();
                members.AddRange(escorts);
            }

            Caravan? camera = null;
            int walked = 0;
            bool handedLoot = false;
            foreach (var pair in buckets)
            {
                walked += pair.Value.Count;
                Caravan caravan = CaravanMaker.MakeCaravan(pair.Value, pair.Key, tile, addToWorldPawnsIfNotAlready: true);
                Travel.RecordExitCaravan(pair.Key, caravan);
                camera ??= caravan;
                if (!handedLoot && things != null)
                {
                    for (int i = 0; i < things.Count; i++)
                        CaravanInventoryUtility.GiveThing(caravan, things[i]);
                    handedLoot = true;
                }
            }
            if (camera != null)
            {
                Messages.Message("IsekaiDungeons.Tower.LeftTower".Translate(walked.Named("COUNT")),
                    camera, MessageTypeDefOf.NeutralEvent);
                if (Travel.HostParticipates)
                    CameraJumper.TryJumpAndSelect(camera);
            }
        }
        catch (Exception e)
        {
            Log.Error(Bind.Log + "Could not form a caravan leaving the tower: " + e);
            for (int i = 0; i < pawns.Count; i++)
            {
                if (pawns[i] != null && !pawns[i].Dead && pawns[i].holdingOwner == null)
                    Find.WorldPawns.PassToWorld(pawns[i]);
            }
        }
        return false;
    }

    // The last colonist died on the floor. Isekai collects the corpse and gear,
    // then drops them because nobody living is left to form a caravan.
    static void DropRecoveredThings(List<Thing> things, PlanetTile tile)
    {
        Map? home = null;
        Faction? colony = null;
        foreach (var thing in things)
        {
            if (thing is Corpse { InnerPawn.Faction: { IsPlayer: true } faction })
            {
                colony = faction;
                break;
            }
        }
        if (colony != null)
        {
            foreach (var map in Find.Maps)
            {
                if (!map.IsPlayerHome) continue;
                if (map.mapPawns.AllPawns.Any(p => p.Faction == colony))
                {
                    home = map;
                    break;
                }
            }
        }
        home ??= Find.AnyPlayerHomeMap;
        if (home == null)
        {
            KeepCorpses(things);
            Log.Warning(Bind.Log + things.Count + " recovered item(s) had no living pawn and no colony map to return to.");
            return;
        }

        IntVec3 cell = DropCellFinder.TradeDropSpot(home);
        int placed = 0;
        foreach (var thing in things)
        {
            if (thing == null || thing.Destroyed) continue;
            if (thing.Spawned) thing.DeSpawn();
            if (GenPlace.TryPlaceThing(thing, cell, home, ThingPlaceMode.Near))
                placed++;
            else if (thing is Corpse { InnerPawn: { } inner } && !inner.IsWorldPawn())
                Find.WorldPawns.PassToWorld(inner);
        }
        Log.Message(Bind.Log + placed + " recovered item(s) returned to " + home + " after the floor closed with no living pawn.");
        Messages.Message("IsekaiDungeons.Tower.NothingWalkedOut".Translate(),
            new TargetInfo(cell, home), MessageTypeDefOf.NegativeEvent, historical: true);
    }

    static void KeepCorpses(List<Thing> things)
    {
        foreach (var thing in things)
        {
            if (thing is Corpse { InnerPawn: { } inner } && !inner.IsWorldPawn())
                Find.WorldPawns.PassToWorld(inner);
        }
    }

    static void PayGuild(int amount, object? lookTarget)
    {
        if (amount <= 0) return;
        string defName = GuildDefName();
        FactionDef? def = DefDatabase<FactionDef>.GetNamedSilentFail(defName);
        if (def == null) return;
        Faction? guild = Find.FactionManager?.FirstFactionOfDef(def);
        if (guild == null || guild.defeated) return;
        AffectAllColonies(guild, amount, canSendHostilityLetter: false, lookTarget);
    }

    static void AffectAllColonies(Faction faction, int amount, bool canSendHostilityLetter, object? lookTarget) =>
        AffectColonies(faction, amount, canSendHostilityLetter, lookTarget, skipHost: false);

    static void AffectOtherColonies(Faction faction, int amount, bool canSendHostilityLetter, object? lookTarget) =>
        AffectColonies(faction, amount, canSendHostilityLetter, lookTarget, skipHost: true);

    static void AffectColonies(Faction faction, int amount, bool canSendHostilityLetter, object? lookTarget, bool skipHost)
    {
        GlobalTargetInfo target = lookTarget as WorldObject ?? lookTarget as Thing ?? GlobalTargetInfo.Invalid;
        foreach (var colony in Colonies.PlayerColonies())
        {
            if (skipHost && colony == Faction.OfPlayer) continue;
            if (faction.HostileTo(colony)) continue;
            faction.TryAffectGoodwillWith(colony, amount,
                canSendMessage: true, canSendHostilityLetter: canSendHostilityLetter, reason: null, lookTarget: target);
        }
    }

    static Map? SiteMap(object questPart)
    {
        if (Bind.Get(questPart, "site") is MapParent site && site.HasMap)
            return site.Map;
        return null;
    }

    static int GuildGoodwill(object? rank)
    {
        var tuning = Bind.Type("IsekaiDungeons.DungeonQuestTuning");
        var method = tuning == null ? null : AccessTools.Method(tuning, "GuildGoodwillFor");
        if (method == null || rank == null) return 0;
        return Convert.ToInt32(method.Invoke(null, new[] { Convert.ChangeType(rank, method.GetParameters()[0].ParameterType) }));
    }

    static int FeeFor(object? kind, object? rank)
    {
        var tuning = Bind.Type("IsekaiDungeons.DungeonQuestTuning");
        var kindType = Bind.Type("IsekaiDungeons.DungeonQuestKind");
        var method = tuning == null || kindType == null ? null : AccessTools.Method(tuning, "FeeFor", new[] { kindType, typeof(int) });
        if (method == null || kind == null || rank == null) return 0;
        return Convert.ToInt32(method.Invoke(null, new[] { kind, Convert.ToInt32(rank) }));
    }

    static string RankString(object? rank)
    {
        var util = AccessTools.TypeByName("IsekaiLeveling.MobRanking.MobRankUtility")
            ?? AccessTools.TypeByName("IsekaiDungeons.DungeonRankUtil");
        var method = util == null ? null : AccessTools.Method(util, "GetRankString") ?? AccessTools.Method(util, "ColoredRankString");
        if (method == null || rank == null) return rank?.ToString() ?? "";
        return method.Invoke(null, new[] { Convert.ChangeType(rank, method.GetParameters()[0].ParameterType) })?.ToString() ?? "";
    }

    static int FactionRescueKind()
    {
        var type = Bind.Type("IsekaiDungeons.DungeonQuestKind");
        if (type == null) return 2;
        try { return Convert.ToInt32(Enum.Parse(type, "FactionRescue")); }
        catch { return 2; }
    }

    static int RescueGoodwill() => TuningInt("RescueGoodwill", 18);
    static int RescueFailureGoodwill() => TuningInt("RescueFailureGoodwill", -12);

    static string GuildDefName()
    {
        var field = Bind.Field("IsekaiDungeons.DungeonQuestTuning", "GuildFactionDefName");
        return field?.GetValue(null) as string ?? "GuildFaction_AdventurersGuild";
    }

    static int TuningInt(string name, int fallback)
    {
        var prop = AccessTools.Property(Bind.Type("IsekaiDungeons.DungeonQuestTuning"), name);
        if (prop?.GetValue(null) is { } value) return Convert.ToInt32(value);
        var field = Bind.Field("IsekaiDungeons.DungeonQuestTuning", name);
        if (field?.GetValue(null) is { } stored) return Convert.ToInt32(stored);
        return fallback;
    }
}
