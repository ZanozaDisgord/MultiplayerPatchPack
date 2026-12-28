using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using Verse;

namespace MapSimLod;

/// <summary>
/// Captures one live map, removes it from memory without passing its pawns
/// into the world, and loads that same map back with the same uniqueID.
/// </summary>
internal static partial class MapSnapshot
{
    [ThreadStatic] internal static bool Restoring;
    [ThreadStatic] internal static bool Capturing;
    [ThreadStatic] internal static bool Failed;

    internal static byte[] Capture(Map map)
    {
        if (Scribe.mode != LoadSaveMode.Inactive || Restoring || Capturing)
            throw new InvalidOperationException("Snapshot cannot interrupt another Scribe operation");
        string path = TempPath(map.uniqueID);
        Failed = false;
        Capturing = true;
        try
        {
            Scribe.saver.InitSaving(path, "mapsnap");
            Map saved = map;
            Scribe_Deep.Look(ref saved, "map");
            Scribe.saver.FinalizeSaving();
            if (Failed) throw new InvalidDataException("Scribe reported an error while capturing the map");
            byte[] xml = File.ReadAllBytes(path);
            // The worker never sees a live game object or Scribe.
            var compress = Task.Run(() => Gzip(xml));
            var guard = SnapshotGuard.Read(xml, map.uniqueID);
            guard.Verify(map.spawnedThings.Select(t => t.ThingID));
            foreach (var t in map.listerThings.AllThings)
                if (t.def.isSaveable && !t.IsSaveCompressible() && !guard.Objects.Contains(t.ThingID))
                    throw new InvalidDataException("Snapshot omitted " + t.ThingID);
            return compress.GetAwaiter().GetResult();
        }
        finally
        {
            Capturing = false;
            TryDelete(path);
            if (Scribe.mode != LoadSaveMode.Inactive) Scribe.ForceStop();
        }
    }

    internal static Map? Restore(byte[] packed, MapParent? parent, int expectedId, byte[]? prepared = null)
    {
        if (parent == null || parent.Destroyed || Restoring || Capturing || Scribe.mode != LoadSaveMode.Inactive ||
            expectedId < 0 || Find.Maps.Count >= 127 || Find.Maps.Any(m => m.uniqueID == expectedId || m.Parent == parent))
            return null;
        string path = TempPath(expectedId);
        Map? map = null;
        Failed = false;
        Restoring = true;
        try
        {
            byte[] xml = SnapshotGuard.BindParent(prepared ?? Gunzip(packed),parent.ID);
            var guard = WarmCache.Guard(prepared ?? xml,xml,expectedId);
            File.WriteAllBytes(path, xml);
            Scribe.loader.InitLoading(path);
            Scribe_Deep.Look(ref map, "map");
            if (map == null || map.uniqueID != expectedId) throw new InvalidDataException("Map identity changed");

            // Match Game.LoadGame. SmashTools registers the component in the
            // cross-reference pass; calling Game.AddMap would register it twice.
            Find.Maps.Add(map);
            RegisterLiveRefs(map);
            Scribe.loader.FinalizeLoading();
            if (Failed) throw new InvalidDataException("Scribe reported an error while resolving references");
            if (map.Parent != null && map.Parent != parent)
                throw new InvalidDataException("Snapshot belongs to another parent");
            map.info.parent = parent;
            var pending = AccessTools.Field(typeof(Map), "loadedFullThings")?.GetValue(map) as List<Thing>;
            if (pending == null) throw new InvalidDataException("Map loading list unavailable");
            guard.Verify(pending.Select(t => t.ThingID));
            foreach(var corpse in pending.OfType<Corpse>())
                if(corpse.InnerPawn==null)
                    throw new InvalidDataException($"Corpse {corpse.ThingID} lacks inner pawn. Original retained.");
            map.FinalizeLoading();
            parent.FinalizeLoading();
            if (Failed) throw new InvalidDataException("Game reported a map initialization error");
            if (map.Parent != parent || map.Disposed) throw new InvalidDataException("Invalid restored parent");
            if (map.spawnedThings.Count==0)
                throw new InvalidDataException($"No spawned things on {map.uniqueID} after FinalizeLoading, expected {guard.Objects.Count}");
            guard.Verify(map.spawnedThings.Where(t => t.Map == map).Select(t => t.ThingID));
            BumpIds(map);
            Find.ColonistBar?.MarkColonistsDirty();
            return map;
        }
        catch (Exception e)
        {
            if (Scribe.mode != LoadSaveMode.Inactive) Scribe.ForceStop();
            if (map != null && Find.Maps.Contains(map))
            {
                try { Detach(map); }
                catch(Exception cleanup){ Log.Error(LodState.Prefix + $"Rollback cleanup map={expectedId}: {cleanup}"); }
            }
            Log.Error(LodState.Prefix + $"Map restore failed id={expectedId}; snapshot retained: " + e);
            return null;
        }
        finally
        {
            Restoring = false;
            TryDelete(path);
            if (Scribe.mode != LoadSaveMode.Inactive) Scribe.ForceStop();
        }
    }

    static readonly MethodInfo? clearCache = AccessTools.TypeByName("SmashTools.ComponentCache") is Type cache
        ? AccessTools.Method(cache, "ClearMap", new[] { typeof(Map) }) : null;

    internal static void Detach(Map map)
    {
        if (map == null || !Find.Maps.Contains(map)) return;
        Map? current = Find.CurrentMap;
        // Enumerate all remaining grids before touching tick lists or changing any index.
        var shift = PrepareShift(map);
        // Perform the potentially failing compatibility call before touching tick lists.
        try { clearCache?.Invoke(null, new object[] { map }); }
        catch (Exception e) when (Restoring)
        {
            Log.Warning(LodState.Prefix + "Rollback cache cleanup failed: " + e);
        }
        var errors = new List<Exception>();
        void Cleanup(string stage, Action step)
        {
            try { step(); }
            catch(Exception e){errors.Add(new InvalidOperationException($"map={map.uniqueID} {stage}",e));}
        }
        Cleanup("weather",()=>map.weatherManager?.EndAllSustainers());
        Cleanup("sound",()=>Find.SoundRoot?.sustainerManager?.EndAllInMap(map));
        Cleanup("ticks",()=>Find.TickManager.RemoveAllFromMap(map));

        // Like MapDeiniter, invalidate the outgoing grid before removing its index.
        // Do not call PassPawnsToWorld or destroy a stored colony.
        Cleanup("grid",()=>ReleaseGrid(map));
        shift();
        Find.Maps.Remove(map);
        if (current == map || current == null || !Find.Maps.Contains(current))
        {
            if (Find.Maps.Count > 0) Current.Game.CurrentMap = Find.Maps[0];
            else Current.Game.CurrentMap = null!;
            if (Find.World?.renderer != null)
                Find.World.renderer.wantedMode = WorldRenderMode.Planet;
        }
        else Current.Game.CurrentMap = current;

        Cleanup("components",()=>MapComponentUtility.MapRemoved(map));
        Cleanup("dispose",map.Dispose);
        Cleanup("bar",()=>Find.ColonistBar?.MarkColonistsDirty());
        if(errors.Count!=0) throw new AggregateException($"Map {map.uniqueID} detached with cleanup errors",errors);
    }

    internal static void ReleaseGrid(Map map)
    {
        if(map.regionGrid==null)return;
        foreach(var room in map.regionGrid.AllRooms)
            foreach(var district in room.Districts)district.Notify_MyMapRemoved();
        foreach(var region in map.regionGrid.AllRegions_NoRebuild_InvalidAllowed)
            region.Notify_MyMapRemoved();
    }

    static Action PrepareShift(Map removed)
    {
        var maps=Find.Maps;
        int index=maps.IndexOf(removed);
        if(index<0)throw new InvalidOperationException("Detached map not registered");
        var things=new List<Thing>();
        var districts=new HashSet<District>();
        var regions=new HashSet<Region>();
        for(int j=index+1;j<maps.Count;j++)
        {
            var other=maps[j];
            var spawned=other.spawnedThings;
            for(int k=0;k<spawned.Count;k++)
                things.Add(spawned[k] ?? throw new InvalidDataException("Null spawned thing"));
            foreach(var room in other.regionGrid.AllRooms)
                foreach(var district in room.Districts)
                    districts.Add(district ?? throw new InvalidDataException("Null district"));
            foreach(var region in other.regionGrid.AllRegions_NoRebuild_InvalidAllowed)
                regions.Add(region);
        }
        return () =>
        {
            foreach(var t in things)t.DecrementMapIndex();
            foreach(var d in districts)d.DecrementMapIndex();
            foreach(var r in regions)r.DecrementMapIndex();
        };
    }

    internal static void RegisterLiveRefs(Map loading)
    {
        RegisterViaReflection(Scribe.loader.crossRefs, loading);
    }

    static void RegisterViaReflection(CrossRefHandler crossRefs, Map loading)
    {
        var field = AccessTools.Field(typeof(CrossRefHandler), "loadedObjectDirectory");
        if (field?.GetValue(crossRefs) is not LoadedObjectDirectory directory)
            throw new InvalidOperationException("No Scribe reference directory");

        var registered = new HashSet<ILoadReferenceable>(ReferenceEqualityComparer.Instance);
        void Add(ILoadReferenceable? item)
        {
            if (item == null || !registered.Add(item)) return;
            directory.RegisterLoaded(item);
        }

        if (Find.FactionManager != null)
            foreach (var faction in Find.FactionManager.AllFactions) Add(faction);
        if (Find.WorldObjects != null)
            foreach (var worldObject in Find.WorldObjects.AllWorldObjects) Add(worldObject);
        if (Find.WorldObjects != null && Find.World?.pocketMaps != null)
            foreach (var pocket in Find.World.pocketMaps)
                if (!Find.WorldObjects.AllWorldObjects.Contains(pocket)) Add(pocket);
        if (Find.Maps != null)
        {
            foreach (var map in Find.Maps)
            {
                if (map == loading) continue;
                Add(map);
                foreach (var thing in map.listerThings.AllThings)
                    if (thing.thingIDNumber > 0 && thing.def.isSaveable && thing is not Mote) Add(thing);
            }
        }
        if (Find.WorldPawns != null)
            foreach (var pawn in Find.WorldPawns.AllPawnsAliveOrDead) Add(pawn);
        if (Find.IdeoManager != null)
            foreach (var ideo in Find.IdeoManager.IdeosListForReading) Add(ideo);
        if (Find.PlayLog != null)
            foreach (var entry in Find.PlayLog.AllEntries) Add(entry);
    }

    static void BumpIds(Map map)
    {
        var ids = Find.UniqueIDsManager;
        if (ids == null) return;
        Bump(ids, "nextMapID", map.uniqueID + 1);
        int highest = 0;
        foreach (var thing in map.listerThings.AllThings)
            if (thing.thingIDNumber > highest) highest = thing.thingIDNumber;
        if (highest > 0) Bump(ids, "nextThingID", highest + 1);
    }

    static void Bump(UniqueIDsManager ids, string field, int minimum)
    {
        var info = AccessTools.Field(typeof(UniqueIDsManager), field);
        if (info == null) return;
        if (info.GetValue(ids) is int current && current < minimum)
            info.SetValue(ids, minimum);
    }

    static string TempPath(int id) =>
        Path.Combine(Path.GetTempPath(), "rimworld-mapsnap-" + id + "-" + Guid.NewGuid().ToString("N") + ".xml");

    static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); }
        catch { }
    }
}
