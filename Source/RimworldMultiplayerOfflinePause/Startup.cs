using HarmonyLib;
using RimworldMultiplayer.Api;
using Verse;

namespace RimworldMultiplayerOfflinePause;

public static class Startup
{
    internal const string Log = "[RimworldMultiplayerOfflinePause] ";

    public static void Initialize()
    {
        if (!Multiplayer.Available)
        {
            Verse.Log.Warning(Log + "Rimworld Multiplayer API is not available.");
            return;
        }

        var harmony = new Harmony("rimworldmultiplayer.offlinepause");
        try
        {
            OfflinePause.Install(harmony);
            Multiplayer.RegisterCompatibilityFor(typeof(Startup), "rimworld.multiplayer");
            Verse.Log.Message(Log + "Offline colony pause ready.");
        }
        catch (Exception e)
        {
            Verse.Log.Error(Log + "Could not start: " + e);
            harmony.UnpatchAll(harmony.Id);
        }
    }
}
