namespace PrepareCarefullyPresetMp;

/// <summary>
/// Правила слотов лобби при загрузке пресета гостем.
/// </summary>
public static class PresetSlotRules
{
    public static bool GuestKeepsLobbyCount => true;

    public static bool NativeEditorReplacesAddon => true;

    public static int AppliedCount(int lobbySlots, int loadedPawns, bool guest)
    {
        if (lobbySlots < 0) lobbySlots = 0;
        if (loadedPawns < 0) loadedPawns = 0;
        if (!guest) return loadedPawns;
        return Math.Min(lobbySlots, loadedPawns);
    }

    public static bool KeepSlot(int slot, int lobbySlots, int loadedPawns, bool guest)
    {
        if (slot < 0 || slot >= lobbySlots) return false;
        if (!guest) return slot < loadedPawns;
        return slot < loadedPawns;
    }

    public static bool DropLoadedPawn(int loadedIndex, int lobbySlots, bool guest)
    {
        if (!guest) return false;
        return loadedIndex >= lobbySlots;
    }

    public static bool SameRace(string? lobbyDef, string? loadedDef)
    {
        if (string.IsNullOrEmpty(lobbyDef) || string.IsNullOrEmpty(loadedDef)) return false;
        return string.Equals(lobbyDef, loadedDef, StringComparison.OrdinalIgnoreCase);
    }
}
