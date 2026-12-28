using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RimworldMultiplayer.Api;
using Verse;

namespace MapSimLod;

[StaticConstructorOnStartup]
public static class Startup
{
    static Startup()
    {
        LongEventHandler.ExecuteWhenFinished(InitializePack);
    }

    static void InitializePack()
    {
        var ownAssembly = typeof(Startup).Assembly;
        var pack = LoadedModManager.RunningModsListForReading.FirstOrDefault(
            mod => mod.assemblies.loadedAssemblies.Contains(ownAssembly));
        if (pack == null)
        {
            Log.Error(LodState.Prefix + "Could not locate the multiplayer patch pack.");
            return;
        }

        Initialize("RimworldMultiplayerOfflinePause");
        Initialize("RimworldMultiplayerAbandoned");
        Initialize("ManaOdysseyClockFix");
        Initialize("PrepareCarefullyPresetMp");
        Initialize("IsekaiDungeonsMultiplayer");
        Init();
        Initialize("RimworldMultiplayerQuests");

        void Initialize(string assemblyName)
        {
            var assembly = pack.assemblies.loadedAssemblies.FirstOrDefault(
                item => item.GetName().Name == assemblyName);
            if (assembly == null) return;

            try
            {
                var startup = assembly.GetType(assemblyName + ".Startup", throwOnError: true)!;
                var initialize = startup.GetMethod("Initialize") ??
                    throw new MissingMethodException(startup.FullName, "Initialize");
                initialize.Invoke(null, null);
            }
            catch (Exception exception)
            {
                Log.Error(LodState.Prefix + assemblyName + " startup failed: " + exception.GetBaseException());
            }
        }
    }

    static void Init()
    {
        var harmony = new Harmony("zanozadisgord.mapsimlod");
        try
        {
            harmony.PatchAll(typeof(Startup).Assembly);
            var visual=new Harmony("zanozadisgord.mapsimlod.visual");
            try { GuestView.Install(visual); }
            catch(Exception e){visual.UnpatchAll(visual.Id); Log.Warning("[GuestProfile] "+e.Message);}
            if (Multiplayer.Available)
            {
                try { PersonalEvents.Install(harmony); } catch (Exception ex) { Log.Error(LodState.Prefix + ex); }
                Multiplayer.RegisterInputChannel(LodState.ViewChannel, LodState.ReceiveView);
                Multiplayer.RegisterPlayerHandler(LodState.ViewChannel, _ => { });
                Multiplayer.RegisterInputChannel(MapVault.NeedChannel, MapVault.ReceiveNeed);
                Multiplayer.RegisterInputChannel(MapVault.AckChannel, MapVault.ReceiveAck);
                Multiplayer.RegisterPlayerHandler(MapVault.PartChannel, MapVault.ReceivePart);
                Multiplayer.RegisterPlayerHandler(MapVault.DropChannel, MapVault.ReceiveDrop);
            }
            Log.Message(LodState.Prefix + "Map simulation LOD ready.");
        }
        catch (Exception e)
        {
            Log.Error(LodState.Prefix + "Could not start: " + e);
            harmony.UnpatchAll(harmony.Id);
        }
    }
}

public sealed class LodComponent : GameComponent
{
    int lastReport = -2;
    Map? lastViewed;

    public LodComponent(Game game) { LodState.Reset(); MapVault.Reset(); PersonalEvents.Reset(); GuestView.Reset(); }

    public override void ExposeData()
    {
        base.ExposeData();
        List<VaultRecord>? records = Scribe.mode == LoadSaveMode.Saving ? MapVault.Records.ToList() : null;
        Scribe_Collections.Look(ref records, "lodStoredMaps", LookMode.Deep);
        if (Scribe.mode == LoadSaveMode.LoadingVars) MapVault.ReplaceRecords(records);
    }

    public override void GameComponentUpdate()
    {
        MapVault.Pump();
        GuestView.Frame();
        int id = LodState.LocalViewedMapId();
        if (id == lastReport && ReferenceEquals(lastViewed, Find.CurrentMap)) return;
        lastViewed = Find.CurrentMap;
        lastReport = id;
        LodState.ReportLocalView();
        WakeLocalMap();
    }

    public override void GameComponentOnGUI() => GuestView.Panel();

    public override void GameComponentTick()
    {
        if (Find.TickManager.TicksGame % 120 == 0) LodState.ReportLocalView();
        MapVault.Tick();
    }

    static void WakeLocalMap()
    {
        var map = Find.CurrentMap;
        if (map == null || WorldRendererUtility.WorldSelected) return;
        try
        {
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            if (GuestView.FullRefresh(map)) map.mapDrawer.RegenerateEverythingNow();
            foreach (var pawn in map.mapPawns.AllPawnsSpawned)
                pawn.Drawer?.renderer?.SetAllGraphicsDirty();
        }
        catch (Exception e)
        {
            GuestView.FailSafe();
            Log.Warning(LodState.Prefix + "Local map wake failed: " + e.Message);
        }
    }
}

[HarmonyPatch(typeof(Map), nameof(Map.MapPreTick))]
static class Patch_MapPreTick
{
    static bool Prefix(Map __instance)
    {
        if (Multiplayer.InSession && !Multiplayer.IsHost) return LodState.ClientKeepsLive(__instance);
        return LodState.AllowMapSystems(__instance);
    }
}

[HarmonyPatch(typeof(Map), nameof(Map.MapPostTick))]
static class Patch_MapPostTick
{
    static bool Prefix(Map __instance)
    {
        if (Multiplayer.InSession && !Multiplayer.IsHost) return LodState.ClientKeepsLive(__instance);
        return LodState.AllowMapSystems(__instance);
    }
}

[HarmonyPatch(typeof(Thing), nameof(Thing.DoTick))]
static class Patch_ThingTick
{
    // RimWorld 1.7 dispatches rare and long ticks through DoTick.
    static bool Prefix(Thing __instance)
    {
        var map = __instance.MapHeld;
        if (map == null) return true;
        return LodState.TickAllowed(__instance,map);
    }
}

[HarmonyPatch(typeof(Map), nameof(Map.MapUpdate))]
static class Patch_MapUpdate
{
    static bool Prefix(Map __instance)
    {
        // Each client, including the host, draws and locally updates only the
        // map that client is looking at. Other maps stay loaded in the cache.
        if (LodState.ClientKeepsLive(__instance)) return true;
        if (Find.CurrentMap == null && !WorldRendererUtility.WorldSelected) return true;
        return false;
    }
}

[HarmonyPatch(typeof(MapDrawer), nameof(MapDrawer.DrawMapMesh))]
static class Patch_DrawMapMesh
{
    static bool Prefix(MapDrawer __instance)
    {
        var map = Find.CurrentMap;
        return map != null && map.mapDrawer == __instance && LodState.ClientKeepsLive(map);
    }
}

[HarmonyPatch(typeof(WeatherManager), nameof(WeatherManager.WeatherManagerUpdate))]
static class Patch_WeatherUpdate
{
    static bool Prefix(WeatherManager __instance)
    {
        var map = Find.CurrentMap;
        return map != null && map.weatherManager == __instance && LodState.ClientKeepsLive(map);
    }
}
