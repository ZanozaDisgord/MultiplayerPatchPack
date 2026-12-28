using HarmonyLib;
using RimWorld;
using RimworldMultiplayer.Api;

namespace RimworldMultiplayerAbandoned;

internal static class TimedAutosave
{
    internal static void Install()
    {
        var tick = AccessTools.DeclaredMethod(typeof(Autosaver), nameof(Autosaver.AutosaverTick));
        var prefix = new HarmonyMethod(typeof(TimedAutosave), nameof(AllowTick)) { priority = Priority.First };
        new Harmony("foxsg.notimedautosave").Patch(tick, prefix: prefix);
    }

    static bool AllowTick() =>
        AbandonedMod.LocalSettings?.DisableTimedAutosave != true ||
        !Multiplayer.InSession || !Multiplayer.IsHost;
}
