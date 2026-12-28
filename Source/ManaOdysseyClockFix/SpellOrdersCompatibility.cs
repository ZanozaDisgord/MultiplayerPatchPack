using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using RimworldMultiplayer.Api;
using Verse;

namespace ManaOdysseyClockFix;

public sealed class SpellOrdersCompatibility : Mod
{
    const string Id = "zanozadisgord.manaodyssey.spellorders";
    static readonly Guid TestedBuild = new("ca784967-abe1-4e9d-83fb-dab8aff53e28");
    static ConstructorInfo? initializer;
    static FieldInfo? supportedBuilds;
    static FieldInfo? visualBuilds;
    static MethodInfo? availabilityCheck;

    public SpellOrdersCompatibility(ModContentPack content) : base(content)
    {
        var mana = FindMod("jellycreative.amanaodyssey");
        if (mana == null || !mana.assemblies.loadedAssemblies.Any(a => a.ManifestModule.ModuleVersionId == TestedBuild))
            return;

        var bridge = FindMod("rimworld.multiplayer")?.assemblies.loadedAssemblies
            .Select(a => a.GetType("ManaOdysseyMultiplayer.SpellOrders"))
            .FirstOrDefault(t => t != null);
        if (bridge == null)
            return;

        initializer = bridge.TypeInitializer;
        supportedBuilds = AccessTools.DeclaredField(bridge, "SupportedAssemblies");
        visualBuilds = AccessTools.DeclaredField(bridge, "SameVisualsAndCouncil");
        availabilityCheck = AccessTools.PropertyGetter(typeof(Multiplayer), nameof(Multiplayer.Available));
        if (initializer == null || supportedBuilds?.FieldType != typeof(HashSet<Guid>) ||
            visualBuilds?.FieldType != typeof(HashSet<Guid>) || availabilityCheck == null)
            return;

        try
        {
            new Harmony(Id).Patch(availabilityCheck, postfix: new HarmonyMethod(typeof(SpellOrdersCompatibility), nameof(AllowTestedBuild)));
        }
        catch (Exception exception)
        {
            Verse.Log.Error(Startup.Log + "Unable to patch spell order startup: " + exception.GetBaseException().Message);
        }
    }

    static ModContentPack? FindMod(string packageId) =>
        LoadedModManager.RunningModsListForReading.FirstOrDefault(
            mod => string.Equals(mod.PackageIdPlayerFacing, packageId, StringComparison.OrdinalIgnoreCase));

    static void AllowTestedBuild()
    {
        // The bridge fills both sets before checking Multiplayer.Available in its initializer.
        // Access them at that point so the original bridge still registers and validates orders.
        var caller = new StackFrame(2).GetMethod();
        if (caller != initializer && !new StackTrace().GetFrames().Any(frame => frame.GetMethod() == initializer))
            return;

        var orders = (HashSet<Guid>?)supportedBuilds!.GetValue(null);
        var visuals = (HashSet<Guid>?)visualBuilds!.GetValue(null);
        if (orders == null || visuals == null)
            return;

        orders.Add(TestedBuild);
        visuals.Add(TestedBuild);
        new Harmony(Id).Unpatch(availabilityCheck, HarmonyPatchType.Postfix, Id);
    }
}
