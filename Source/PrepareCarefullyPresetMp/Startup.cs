using System.Reflection;
using HarmonyLib;
using Verse;

namespace PrepareCarefullyPresetMp;

public static class Startup
{
    public static void Initialize()
    {
        var prepare = AccessTools.TypeByName("EdB.PrepareCarefully.ControllerPage");
        var pawns = AccessTools.TypeByName("EdB.PrepareCarefully.ManagerPawns");
        if (prepare == null || pawns == null)
        {
            Log.Warning("[PrepareCarefullyPresetMp] Prepare Carefully is not loaded.");
            return;
        }

        var harmony = new Harmony("zanozadisgord.preparecarefullypresetmp");
        try { PresetRelationships.Install(harmony); }
        catch (Exception ex) { Log.Error("[PrepareCarefullyPresetMp] Relationship repair failed: " + ex); }
        harmony.Patch(
            AccessTools.Method(prepare, "LoadPreset"),
            prefix: new HarmonyMethod(typeof(Startup), nameof(PrefixLoadPreset)) { priority = Priority.First });
        harmony.Patch(
            AccessTools.Method(pawns, "LoadPawn"),
            prefix: new HarmonyMethod(typeof(Startup), nameof(PrefixLoadPawn)) { priority = Priority.First });

        var nativeEditor = AccessTools.TypeByName("ColonyTogether.PrepareCarefullyEditor");
        if (PresetSlotRules.NativeEditorReplacesAddon &&
            nativeEditor != null &&
            AccessTools.Field(nativeEditor, "StartGame")?.GetValue(null) is MethodBase)
            YieldAddon(harmony);

        Log.Message("[PrepareCarefullyPresetMp] Guest preset patches applied.");
    }

    static bool PrefixLoadPreset(object __instance, string filename)
    {
        if (!GuestPreset.IsGuestLobby()) return true;
        if (__instance is not EdB.PrepareCarefully.ControllerPage page) return true;
        return GuestPreset.LoadPreset(page, filename);
    }

    static bool PrefixLoadPawn(
        object __instance,
        EdB.PrepareCarefully.CustomizedPawnType pawnType,
        string file,
        ref EdB.PrepareCarefully.PawnLoaderResult __result)
    {
        if (!GuestPreset.IsGuestLobby()) return true;
        if (__instance is not EdB.PrepareCarefully.ManagerPawns manager) return true;
        return GuestPreset.LoadPawn(manager, pawnType, file, ref __result);
    }

    static void YieldAddon(Harmony harmony)
    {
        var startGame = AccessTools.Method(AccessTools.TypeByName("EdB.PrepareCarefully.ControllerPage"), "StartGame");
        var addonStart = AccessTools.Method(AccessTools.TypeByName("EdBPrepareCarefullyMultiplayer.PrepareCarefullyReturnPatch"), "PrefixStartGame");
        var addonButtons = AccessTools.Method(AccessTools.TypeByName("EdBPrepareCarefullyMultiplayer.PrepareCarefullyReturnPatch"), "PrefixDoNextBackButtons");
        var addonDraw = AccessTools.Method(AccessTools.TypeByName("EdBPrepareCarefullyMultiplayer.ColonistPageButtonPatch"), "Postfix");
        var colonistDraw = AccessTools.Method(AccessTools.TypeByName("ColonyTogether.ColonistPage"), "DoWindowContents");
        var nextBack = AccessTools.Method(AccessTools.TypeByName("Verse.Page"), "DoNextBackButtons")
            ?? AccessTools.Method(AccessTools.TypeByName("EdB.PrepareCarefully.PagePrepareCarefully"), "DoNextBackButtons");

        Unpatch(harmony, startGame, addonStart);
        Unpatch(harmony, nextBack, addonButtons);
        Unpatch(harmony, colonistDraw, addonDraw);
    }

    static void Unpatch(Harmony harmony, MethodBase? original, MethodInfo? patch)
    {
        if (original == null || patch == null) return;
        try
        {
            harmony.Unpatch(original, patch);
        }
        catch (Exception e)
        {
            Log.Warning("[PrepareCarefullyPresetMp] could not remove addon patch: " + e.Message);
        }
    }
}
