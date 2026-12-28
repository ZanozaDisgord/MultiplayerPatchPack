using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimworldMultiplayer.Api;
using Verse;

namespace RimworldMultiplayerQuests;

internal static class HuntOffers
{
    internal static bool Installed { get; private set; }

    internal static void Install(Harmony harmony)
    {
        var tracker = Bind.Type("IsekaiLeveling.Quests.IsekaiHuntTracker");
        if (tracker == null)
        {
            Bind.WarnMissing("IsekaiLeveling.Quests.IsekaiHuntTracker");
            return;
        }

        var tick = AccessTools.Method(tracker, "GameComponentTick");
        if (tick != null)
            harmony.Patch(tick, prefix: new HarmonyMethod(typeof(HuntOffers), nameof(HuntTickPrefix)));

        var spawnMap = Bind.Type("IsekaiLeveling.Quests.QuestPart_IsekaiLocalHunt");
        PatchSpawn(harmony, spawnMap);
        PatchSpawn(harmony, Bind.Type("IsekaiLeveling.Quests.QuestPart_IsekaiWorldHunt"));

        var hunt = Bind.Type("IsekaiLeveling.Quests.IncidentWorker_IsekaiHunt");
        var create = hunt == null ? null : AccessTools.Method(hunt, "CreateHuntQuest");
        if (create != null)
            harmony.Patch(create, prefix: new HarmonyMethod(typeof(HuntOffers), nameof(CreateHuntPrefix)));

        foreach (var method in tracker.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                     .Where(m => m.Name == "OnCreatureKilledByQuest" && m.GetParameters().Any(p => p.ParameterType == typeof(Quest))))
        {
            harmony.Patch(method,
                prefix: new HarmonyMethod(typeof(HuntOffers), nameof(RewardPrefix)),
                finalizer: new HarmonyMethod(typeof(HuntOffers), nameof(RewardFinalizer)));
        }

        var boss = Bind.Type("IsekaiLeveling.WorldBoss.QuestPart_WorldBoss");
        if (boss != null)
        {
            foreach (var method in boss.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                         .Where(m => m.Name is "CompleteWorldBoss" or "AwardWorldBossXP" or "AwardWorldBossSilver" or "AwardWorldBossLoot"))
            {
                harmony.Patch(method,
                    prefix: new HarmonyMethod(typeof(HuntOffers), nameof(BossRewardPrefix)),
                    finalizer: new HarmonyMethod(typeof(HuntOffers), nameof(RewardFinalizer)));
            }
        }

        Installed = true;
    }

    static void PatchSpawn(Harmony harmony, Type? part)
    {
        if (part == null) return;
        var method = AccessTools.Method(part, "FindValidSpawnMap");
        if (method == null) return;
        harmony.Patch(method, postfix: new HarmonyMethod(typeof(HuntOffers), nameof(SpawnMapPostfix)));
    }

    internal static bool HuntTickPrefix(object __instance)
    {
        if (!Colonies.Separate) return true;
        if (!Colonies.HostSim) return false;

        if (!QuestsEnabled()) return false;
        if (Find.TickManager.TicksGame % 250 != 0) return false;

        Bind.CallStatic("IsekaiLeveling.Quests.QuestPart_IsekaiLocalHunt", "TryResolvePendingSpawns");
        Bind.Call(__instance, "CheckForStuckQuests");

        var store = QuestColonies.Get();
        if (store == null) return false;
        int interval = TicksBetweenQuests();
        int now = Find.TickManager.TicksGame;
        foreach (var colony in Colonies.PlayerColonies())
        {
            int last = store.HuntTick(colony.loadID);
            if (last < 0)
            {
                store.SetHuntTick(colony.loadID, now);
                continue;
            }
            if (now - last < interval) continue;
            bool success = SpawnFor(colony);
            if (success)
                store.SetHuntTick(colony.loadID, now);
            else
                store.SetHuntTick(colony.loadID, now - interval + Math.Max(1, interval / 4));
        }
        return false;
    }

    internal static void CreateHuntPrefix(ref Map homeMap)
    {
        if (!Colonies.Separate) return;
        var faction = Colonies.Generating ?? Colonies.MapFaction(homeMap) ?? Colonies.ActingFaction();
        var home = Colonies.HomeMap(faction);
        if (home != null)
            homeMap = home;
    }

    internal static void SpawnMapPostfix(object __instance, ref Map __result)
    {
        if (!Colonies.Separate) return;
        var quest = Bind.Get(__instance, "quest") as Quest;
        var owner = Ownership.OwnerFaction(quest);
        if (owner == null) return;
        if (__result != null && Colonies.MapFaction(__result) == owner) return;
        var home = Colonies.HomeMap(owner);
        if (home != null)
            __result = home;
    }

    internal static void RewardPrefix(Quest? quest, ref IDisposable? __state)
    {
        __state = null;
        if (!Colonies.Separate) return;
        var owner = Ownership.OwnerFaction(quest) ?? Colonies.Generating ?? Colonies.ActingFaction();
        __state = Colonies.Enter(owner);
    }

    internal static void BossRewardPrefix(object __instance, ref IDisposable? __state)
    {
        __state = null;
        if (!Colonies.Separate) return;
        var quest = Bind.Get(__instance, "quest") as Quest;
        var owner = Ownership.OwnerFaction(quest) ?? Colonies.Generating ?? Colonies.ActingFaction();
        __state = Colonies.Enter(owner);
    }

    internal static void RewardFinalizer(IDisposable? __state) => __state?.Dispose();

    static bool SpawnFor(Faction colony)
    {
        var map = Colonies.HomeMap(colony);
        if (map == null || !HasIsekai(map, colony)) return false;
        var incident = DefDatabase<IncidentDef>.GetNamedSilentFail("Isekai_HuntSpawn");
        if (incident?.Worker == null) return false;
        var parms = StorytellerUtility.DefaultParmsNow(incident.category, map);
        parms.target = map;
        using (Colonies.Enter(colony))
            return incident.Worker.TryExecute(parms);
    }

    static bool HasIsekai(Map map, Faction colony)
    {
        var compType = Bind.Type("IsekaiLeveling.IsekaiComponent");
        foreach (var pawn in map.mapPawns.FreeColonists)
        {
            if (pawn.Faction != colony) continue;
            if (compType == null) return true;
            if (pawn.AllComps.Any(c => compType.IsInstanceOfType(c)))
                return true;
        }
        return false;
    }

    static bool QuestsEnabled()
    {
        var settings = Bind.Get(Bind.Type("IsekaiLeveling.IsekaiMod"), "Settings")
            ?? AccessTools.Property(Bind.Type("IsekaiLeveling.IsekaiMod"), "Settings")?.GetValue(null);
        if (settings == null) return true;
        var enabled = Bind.Get(settings, "EnableGuildQuests");
        return enabled is not false;
    }

    static int TicksBetweenQuests()
    {
        var settings = AccessTools.Property(Bind.Type("IsekaiLeveling.IsekaiMod"), "Settings")?.GetValue(null)
            ?? Bind.Get(Bind.Type("IsekaiLeveling.IsekaiMod"), "Settings");
        float days = 1f;
        if (settings != null && Bind.Get(settings, "GuildQuestFrequency") is float value)
            days = value;
        return Math.Max(1, (int)(days * 60000));
    }
}
