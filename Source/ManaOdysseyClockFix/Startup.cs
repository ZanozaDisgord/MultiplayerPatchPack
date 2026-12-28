using HarmonyLib;
using RimworldMultiplayer.Api;
using Verse;

namespace ManaOdysseyClockFix;

public static class Startup
{
    internal const string Log = "[Mana Odyssey Clock Fix] ";

    public static void Initialize()
    {
        var harmony = new Harmony("zanozadisgord.manaodyssey.clockfix");
        try
        {
            ManaPatches.Install(harmony);
            try { MageMenu.Install(harmony); } catch (Exception ex) { Verse.Log.Error(Log + ex); }
            if (Multiplayer.Available)
                Multiplayer.RegisterCompatibilityFor(typeof(Startup), "JellyCreative.AManaOdyssey");
        }
        catch (Exception e)
        {
            Verse.Log.Error(Log + "Could not start: " + e);
            harmony.UnpatchAll(harmony.Id);
        }
    }
}
