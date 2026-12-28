using RimWorld;
using RimworldMultiplayer.Api;
using UnityEngine;
using Verse;

namespace RimworldMultiplayerAbandoned;

public class AbandonedMod : Mod
{
    internal static HostSettings? LocalSettings { get; private set; }

    public AbandonedMod(ModContentPack content) : base(content)
    {
        LocalSettings = GetSettings<HostSettings>();
    }

    public override string SettingsCategory() => "MPP_Settings".Translate();

    public override void DoSettingsWindowContents(Rect inRect)
    {
        var listing = new Listing_Standard();
        listing.Begin(inRect);
        var allowed = AbandonedSettings.AllowEnter;
        var host = !Multiplayer.Available || !Multiplayer.InSession || Multiplayer.IsHost;
        listing.CheckboxLabeled("RMA_Setting".Translate(), ref allowed, "RMA_SettingDesc".Translate());
        if (!host)
        {
            listing.Label("RMA_HostOnly".Translate());
        }
        else if (allowed != AbandonedSettings.AllowEnter)
        {
            AbandonedSettings.AllowEnter = allowed;
        }
        if (host && LocalSettings != null)
        {
            listing.CheckboxLabeled("MPP_DisableTimedAutosave".Translate(),
                ref LocalSettings.DisableTimedAutosave, "MPP_DisableTimedAutosaveTip".Translate());
        }
        listing.End();
    }
}

public sealed class HostSettings : ModSettings
{
    public bool DisableTimedAutosave;

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref DisableTimedAutosave, "disableTimedAutosave", false);
    }
}

public static class AbandonedSettings
{
    public static bool AllowEnter = true;
}
