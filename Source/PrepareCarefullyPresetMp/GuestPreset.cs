using System.Reflection;
using EdB.PrepareCarefully;
using HarmonyLib;
using RimWorld;
using Verse;

namespace PrepareCarefullyPresetMp;

internal static class GuestPreset
{
    const string LogPrefix = "[PrepareCarefullyPresetMp] ";

    static readonly Type? ColonistPageType = AccessTools.TypeByName("ColonyTogether.ColonistPage");
    static readonly FieldInfo? ActiveField = ColonistPageType == null ? null : AccessTools.Field(ColonistPageType, "Active");
    static readonly FieldInfo? HostField = ColonistPageType == null ? null : AccessTools.Field(ColonistPageType, "host");

    public static bool IsGuestLobby()
    {
        if (ActiveField == null || HostField == null) return false;
        var active = ActiveField.GetValue(null);
        if (active == null) return false;
        return HostField.GetValue(active) is bool host && !host;
    }

    public static bool LoadPreset(ControllerPage page, string filename)
    {
        if (page?.PresetLoader == null || page.ManagerPawns == null || page.State?.Customizations == null)
            return true;

        PresetLoaderResult loaded;
        try
        {
            loaded = page.PresetLoader.LoadFromFile(filename);
        }
        catch (Exception e)
        {
            Log.Warning(LogPrefix + "preset file failed: " + e.Message);
            return true;
        }

        loaded?.Problems?.ForEach(problem =>
        {
            if (problem.Severity == 1) Logger.Warning(problem.Message);
            else Logger.Debug(problem.Message);
        });

        var customizations = loaded?.Customizations;
        if (customizations == null || customizations.ColonyPawns.Count < 1)
        {
            Messages.Message("EdB.PC.Dialog.Preset.Error.FailedToLoad".Translate(filename), MessageTypeDefOf.ThreatBig, true);
            return false;
        }

        var lobby = page.State.Customizations.ColonyPawns;
        int applied = PresetSlotRules.AppliedCount(lobby.Count, customizations.ColonyPawns.Count, guest: true);
        int skippedRace = 0;
        int appliedOk = 0;

        for (int i = 0; i < applied; i++)
        {
            var slot = lobby[i];
            var incoming = customizations.ColonyPawns[i];
            if (slot?.Pawn == null || incoming?.Customizations == null) continue;
            if (!PresetSlotRules.SameRace(slot.Pawn.def?.defName, RaceDef(incoming.Customizations, slot.Pawn)))
            {
                skippedRace++;
                continue;
            }

            try
            {
                ApplyOnto(page, slot, incoming.Customizations);
                appliedOk++;
            }
            catch (Exception e)
            {
                Log.Warning(LogPrefix + "could not apply preset pawn " + i + ": " + e.Message);
            }
        }

        page.MarkCostsForRecalculation();
        if (appliedOk == 0)
        {
            Messages.Message(LogPrefix + "Пресет не применён ни к одной пешке лобби.", MessageTypeDefOf.RejectInput, false);
            return false;
        }
        page.PawnTabViewController?.SelectPawn(lobby.FirstOrDefault());
        Messages.Message("EdB.PC.Dialog.Preset.Loaded".Translate(filename), MessageTypeDefOf.TaskCompletion, true);

        int extra = customizations.ColonyPawns.Count - lobby.Count;
        if (extra > 0 || skippedRace > 0)
        {
            Messages.Message(
                LogPrefix + "гость оставляет слоты лобби: применено " + appliedOk
                + (extra > 0 ? ", лишних в пресете " + extra : "")
                + (skippedRace > 0 ? ", другая раса " + skippedRace : ""),
                MessageTypeDefOf.RejectInput,
                false);
        }

        return false;
    }

    public static bool LoadPawn(ManagerPawns manager, CustomizedPawnType pawnType, string file, ref PawnLoaderResult result)
    {
        result = new PawnLoaderResult();
        if (manager?.State?.Customizations == null || manager.PawnLoader == null)
            return true;

        if (pawnType != CustomizedPawnType.Colony)
        {
            Messages.Message(LogPrefix + "гость не добавляет мировых персонажей из файла.", MessageTypeDefOf.RejectInput, false);
            result.AddWarning("guest world pawn skipped");
            return false;
        }

        PawnLoaderResult loaded;
        try
        {
            loaded = manager.PawnLoader.Load(file);
        }
        catch (Exception e)
        {
            Log.Warning(LogPrefix + "character file failed: " + e.Message);
            result.AddWarning(e.Message);
            return false;
        }

        if (loaded?.Pawn?.Customizations == null)
        {
            result.AddWarning("Failed to load pawn");
            return false;
        }

        var lobby = manager.State.Customizations.ColonyPawns;
        // The current EdB ModState has no ViewState property. Applying to the
        // first existing lobby slot also avoids creating an untracked pawn.
        var target = lobby.FirstOrDefault();

        if (target?.Pawn == null)
        {
            result.AddWarning("no lobby pawn");
            return false;
        }

        if (!PresetSlotRules.SameRace(target.Pawn.def?.defName, RaceDef(loaded.Pawn.Customizations, target.Pawn)))
        {
            Messages.Message(LogPrefix + "гость оставляет расу колониста из лобби.", MessageTypeDefOf.RejectInput, false);
            result.AddWarning("Раса персонажа из файла отличается от расы пешки лобби.");
            return false;
        }

        try
        {
            ApplyOnto(manager, target, loaded.Pawn.Customizations);
            result.Pawn = target;
            result.Problems = loaded.Problems;
            result.Mods = loaded.Mods;
        }
        catch (Exception e)
        {
            Log.Warning(LogPrefix + "could not apply character: " + e.Message);
            result.AddWarning(e.Message);
        }

        return false;
    }

    static void ApplyOnto(ControllerPage page, CustomizedPawn slot, CustomizationsPawn customizations)
    {
        ApplyOnto(page.ManagerPawns, slot, customizations, page.PawnCustomizer ?? page.ManagerPawns.Customizer);
        page.MarkCostsForRecalculation();
    }

    static void ApplyOnto(ManagerPawns manager, CustomizedPawn slot, CustomizationsPawn customizations)
    {
        ApplyOnto(manager, slot, customizations, manager.Customizer);
    }

    static void ApplyOnto(ManagerPawns manager, CustomizedPawn slot, CustomizationsPawn customizations, PawnCustomizer customizer)
    {
        var pawn = slot.Pawn;
        if (customizations.Gender != Gender.None && pawn.gender != customizations.Gender)
            pawn.gender = customizations.Gender;

        customizer.ApplyAllCustomizationsToPawn(pawn, customizations);
        slot.Customizations = customizations;
        manager.MapCustomizationsForPawn(slot);
        PortraitsCache.SetDirty(pawn);
        pawn.Drawer?.renderer?.SetAllGraphicsDirty();
    }

    static string? RaceDef(CustomizationsPawn customizations, Pawn lobbyPawn)
    {
        if (customizations.AlienRace?.ThingDef != null)
            return customizations.AlienRace.ThingDef.defName;
        if (customizations.PawnKind?.race != null)
            return customizations.PawnKind.race.defName;
        return lobbyPawn.def?.defName;
    }
}
