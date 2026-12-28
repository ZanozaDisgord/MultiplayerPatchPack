using HarmonyLib;
using RimWorld;
using Verse;

namespace RimworldMultiplayerQuests;

internal static class DungeonOffers
{
    internal static bool Installed { get; private set; }

    internal static void Install(Harmony harmony)
    {
        var tracker = Bind.Type("IsekaiDungeons.DungeonQuestTracker");
        if (tracker == null)
        {
            Bind.WarnMissing("IsekaiDungeons.DungeonQuestTracker");
            return;
        }
        var schedule = AccessTools.Method(tracker, "TickSchedule");
        if (schedule == null)
        {
            Bind.WarnMissing("DungeonQuestTracker.TickSchedule");
            return;
        }
        harmony.Patch(schedule, prefix: new HarmonyMethod(typeof(DungeonOffers), nameof(SchedulePrefix)));

        var tryPost = Bind.Method("IsekaiDungeons.DungeonContractFactory", "TryPost");
        if (tryPost != null)
            harmony.Patch(tryPost,
                prefix: new HarmonyMethod(typeof(DungeonOffers), nameof(MapScopePrefix)),
                finalizer: new HarmonyMethod(typeof(DungeonOffers), nameof(ScopeFinalizer)));

        var survey = Bind.Method("IsekaiDungeons.MultiFloorReports", "TryPost");
        if (survey != null)
            harmony.Patch(survey,
                prefix: new HarmonyMethod(typeof(DungeonOffers), nameof(MapScopePrefix)),
                finalizer: new HarmonyMethod(typeof(DungeonOffers), nameof(ScopeFinalizer)));

        Installed = true;
    }

    internal static bool SchedulePrefix(object __instance)
    {
        if (!Colonies.Separate) return true;
        if (!Colonies.HostSim) return false;

        var settings = AccessTools.Property(Bind.Type("IsekaiDungeons.IsekaiDungeonsSettings"), "Current")?.GetValue(null);
        if (settings == null) return true;
        float perSeason = Bind.Get(settings, "questsPerSeason") is float rate ? rate : 0f;
        if (perSeason <= 0.01f) return false;
        bool contracts = Bind.Get(settings, "guildContractsEnabled") is not false;
        bool surveys = Bind.Get(settings, "deepDungeonsEnabled") is not false;
        if (!contracts && !surveys) return false;

        float firstDay = StaticFloat("IsekaiDungeons.DungeonQuestTuning", "FirstQuestDay", 0f);
        if (GenDate.DaysPassedFloat < firstDay) return false;

        int next = Bind.Get(__instance, "nextContractTick") is int tick ? tick : -1;
        float scheduled = Bind.Get(__instance, "scheduledPerSeason") is float previous ? previous : -1f;
        if (next < 0 || (scheduled >= 0f && Math.Abs(scheduled - perSeason) > 0.001f))
        {
            ScheduleNext(__instance, perSeason);
            return false;
        }
        if (scheduled < 0f)
            Bind.Set(__instance, "scheduledPerSeason", perSeason);
        if (Find.TickManager.TicksGame < next) return false;

        ScheduleNext(__instance, perSeason);

        int cap = StaticInt("IsekaiDungeons.DungeonQuestTuning", "MaxActiveQuests", 3);
        float surveyChance = StaticFloat("IsekaiDungeons.DungeonQuestTuning", "ChancePostedDeepReport", 0.25f);
        foreach (var colony in Colonies.PlayerColonies())
        {
            if (LiveContracts(colony) >= cap) continue;
            var map = HomeWithColonists(colony);
            if (map == null) continue;
            using (Colonies.Enter(colony))
            {
                bool surveyRoll = !contracts || Rand.Value < surveyChance;
                if (surveys && surveyRoll && Bind.CallStatic("IsekaiDungeons.MultiFloorReports", "TryPost", map) is true)
                    continue;
                if (contracts)
                {
                    var kind = Bind.CallStatic("IsekaiDungeons.DungeonQuestTracker", "RollKind")
                        ?? RollKind();
                    Bind.CallStatic("IsekaiDungeons.DungeonContractFactory", "TryPost", map, kind);
                }
            }
        }
        return false;
    }

    internal static void MapScopePrefix(Map colonyMap, ref IDisposable? __state)
    {
        __state = null;
        if (!Colonies.Separate) return;
        __state = Colonies.Enter(Colonies.MapFaction(colonyMap) ?? Colonies.Generating);
    }

    internal static void ScopeFinalizer(IDisposable? __state) => __state?.Dispose();

    static void ScheduleNext(object tracker, float perSeason)
    {
        float jitter = StaticFloat("IsekaiDungeons.DungeonQuestTuning", "IntervalJitter", 0.2f);
        float meanDays = 15f / Math.Max(0.01f, perSeason);
        float days = meanDays * Rand.Range(1f - jitter, 1f + jitter);
        Bind.Set(tracker, "nextContractTick", Find.TickManager.TicksGame + Math.Max(1, (int)(days * GenDate.TicksPerDay)));
        Bind.Set(tracker, "scheduledPerSeason", perSeason);
    }

    static int LiveContracts(Faction colony)
    {
        var partType = Bind.Type("IsekaiDungeons.QuestPart_DungeonContract");
        if (partType == null || Find.QuestManager == null) return 0;
        int n = 0;
        foreach (var quest in Find.QuestManager.QuestsListForReading)
        {
            if (quest == null) continue;
            if (quest.State is QuestState.EndedSuccess or QuestState.EndedFailed or QuestState.EndedOfferExpired or QuestState.EndedInvalid)
                continue;
            if (Ownership.ReadOwner(quest) != colony.loadID) continue;
            foreach (var part in quest.PartsListForReading)
            {
                if (!partType.IsInstanceOfType(part)) continue;
                if (Bind.Get(part, "Resolved") is true) continue;
                n++;
                break;
            }
        }
        return n;
    }

    static Map? HomeWithColonists(Faction colony)
    {
        var map = Colonies.HomeMap(colony);
        if (map != null && map.mapPawns.FreeColonistsSpawnedCount > 0)
            return map;
        return null;
    }

    static object RollKind()
    {
        var kindType = Bind.Type("IsekaiDungeons.DungeonQuestKind");
        float rescue = StaticFloat("IsekaiDungeons.DungeonQuestTuning", "ChancePostedRescue", 0.15f);
        float broken = StaticFloat("IsekaiDungeons.DungeonQuestTuning", "ChancePostedBroken", 0.15f);
        float roll = Rand.Value;
        int value = roll < rescue ? 2 : roll < rescue + broken ? 1 : 0;
        return kindType == null ? value : Enum.ToObject(kindType, value);
    }

    static float StaticFloat(string type, string name, float fallback)
    {
        var found = Bind.Type(type);
        var value = AccessTools.Property(found, name)?.GetValue(null) ?? AccessTools.Field(found, name)?.GetValue(null);
        return value is float f ? f : value is int i ? i : fallback;
    }

    static int StaticInt(string type, string name, int fallback)
    {
        var found = Bind.Type(type);
        var value = AccessTools.Property(found, name)?.GetValue(null) ?? AccessTools.Field(found, name)?.GetValue(null);
        return value is int i ? i : fallback;
    }
}
