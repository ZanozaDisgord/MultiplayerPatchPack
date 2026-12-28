using System.Collections;
using HarmonyLib;
using RimWorld;
using RimworldMultiplayer.Api;
using Verse;

namespace RimworldMultiplayerAbandoned;

internal static class IdeoCleanup
{
    // Only ColonyTogether copies are disposable. Its IdeoManager.Remove
    // postfix also clears the origin, owner and per-colony copy tables.
    internal static void Run()
    {
        if (!ModsConfig.IdeologyActive || !Multiplayer.InSession || !Multiplayer.IsHost ||
            Scribe.mode != LoadSaveMode.Inactive || Find.IdeoManager == null) return;
        var type = AccessTools.TypeByName("ColonyTogether.ColonyProgression");
        if (type == null) return;
        var game = AccessTools.Property(type, "Game")?.GetValue(null);
        if (game == null) return;
        var start = AccessTools.Field(game.GetType(), "StartingIdeology");
        if (start == null || AccessTools.Field(game.GetType(), "Colonies")?.GetValue(game) is not IEnumerable colonies) return;
        var copies = new HashSet<Ideo>();
        var keep = new HashSet<Ideo>();
        if (start.GetValue(game) is Ideo original) keep.Add(original);
        foreach (var state in colonies)
        {
            if (state == null) return;
            var main = AccessTools.Field(state.GetType(), "Ideology");
            if (main == null || AccessTools.Field(state.GetType(), "IdeologyCopies")?.GetValue(state)
                is not Dictionary<int, Ideo> table) return;
            if (main.GetValue(state) is Ideo primary) keep.Add(primary);
            copies.UnionWith(table.Values);
        }
        if (copies.Count == 0) return;
        foreach (var faction in Find.FactionManager.AllFactions)
            if (faction.ideos != null) keep.UnionWith(faction.ideos.AllIdeos);
        foreach (var pawn in PawnsFinder.AllMapsWorldAndTemporary_Alive)
            if (pawn.ideo?.Ideo is Ideo faith) keep.Add(faith);
        var manager = Find.IdeoManager;
        foreach (var faith in manager.IdeosListForReading.ToArray())
        {
            if (faith == null || faith.hidden || !copies.Contains(faith) || keep.Contains(faith)) continue;
            if (manager.Remove(faith))
                Log.Message(Startup.Log + $"Removed unused multiplayer ideology copy id={faith.id}");
        }
    }
}
