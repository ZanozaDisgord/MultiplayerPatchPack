using HarmonyLib;
using RimworldMultiplayer.Api;
using Verse;

namespace RimworldMultiplayerAbandoned;

public static class Startup
{
    internal const string Log = "[RimworldMultiplayerAbandoned] ";

    public static void Initialize()
    {
        if (!Multiplayer.Available)
        {
            Verse.Log.Warning(Log + "Rimworld Multiplayer API is not available.");
            return;
        }

        var harmony = new Harmony("rimworldmultiplayer.abandoned");
        try
        {
            harmony.PatchAll(typeof(Startup).Assembly);
            Multiplayer.RegisterSharedStatic(typeof(AbandonedSettings), 1, nameof(AbandonedSettings.AllowEnter));
            Multiplayer.RegisterCompatibilityFor(typeof(Startup), "rimworld.multiplayer");
            Verse.Log.Message(Log + "Abandoned colony patch ready.");
        }
        catch (Exception e)
        {
            Verse.Log.Error(Log + "Could not start: " + e);
            harmony.UnpatchAll(harmony.Id);
        }

        try { TimedAutosave.Install(); }
        catch (Exception e) { Verse.Log.Error(Log + "Autosave setting could not start: " + e); }
    }
}
