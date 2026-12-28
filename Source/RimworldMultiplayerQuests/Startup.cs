using HarmonyLib;
using RimworldMultiplayer.Api;
using Verse;

namespace RimworldMultiplayerQuests;

public static class Startup
{
    public static void Initialize()
    {
        if (!Multiplayer.Available)
        {
            Log.Warning(Bind.Log + "Rimworld Multiplayer API is not available.");
            return;
        }

        var harmony = new Harmony("rimworldmultiplayer.quests");
        try
        {
            QuestUi.Install(harmony);
            TryInstall("hunts", () => HuntOffers.Install(harmony));
            TryInstall("dungeons", () => DungeonOffers.Install(harmony));
            TryInstall("guild board", () => GuildBoard.Install(harmony));
            GuildBoard.Register();
            Multiplayer.RegisterCompatibilityFor(typeof(Startup), "rimworld.multiplayer");
            LogSources();
            Log.Message(Bind.Log + "Quest colony patch ready.");
        }
        catch (Exception e)
        {
            Log.Error(Bind.Log + "Could not start: " + e);
            harmony.UnpatchAll(harmony.Id);
        }
    }

    static void TryInstall(string name, Action install)
    {
        try { install(); }
        catch (Exception e) { Log.Error(Bind.Log + "Could not patch " + name + ": " + e); }
    }

    static void LogSources()
    {
        if (!Bind.Loaded("IsekaiLeveling") && Bind.Type("IsekaiLeveling.Quests.IsekaiHuntTracker") == null)
            Log.Message(Bind.Log + "Isekai Leveling is not loaded; hunt offers stay vanilla.");
        if (Bind.Type("GuildFactionAddon.GuildQuestBoardWorldComponent") == null)
            Log.Message(Bind.Log + "Guild faction addon is not loaded; the quest board is unchanged.");
        if (Bind.Type("IsekaiCreatures.Quests.IncidentWorker_IsekaiCreatureQuest") == null)
            Log.Message(Bind.Log + "Isekai Creatures is not loaded; creature board rows are unchanged.");
        if (Bind.Type("IsekaiDungeons.DungeonQuestTracker") == null)
            Log.Message(Bind.Log + "Isekai Dungeons is not loaded; dungeon contracts stay vanilla.");
    }
}
