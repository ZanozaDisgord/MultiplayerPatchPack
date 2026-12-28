using System.Diagnostics;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RimworldMultiplayer.Api;
using Verse;

namespace MapSimLod;

public sealed class VaultRecord : IExposable
{
    public int parentId = -1;
    public int uniqueId = -1;
    public int floor;
    public string kind = "";
    public string packed = "";

    public void ExposeData()
    {
        Scribe_Values.Look(ref parentId, "parentId", -1);
        Scribe_Values.Look(ref uniqueId, "uniqueId", -1);
        Scribe_Values.Look(ref floor, "floor", 0);
        Scribe_Values.Look(ref kind, "kind", "");
        Scribe_Values.Look(ref packed, "packed", "");
    }
}

/// <summary>
/// Host snapshots empty maps and controls drop and restore order. A guest
/// never independently evicts a map or drops a viewed or occupied floor.
/// </summary>
public static class MapVault
{
    public const string NeedChannel = "maps.vault.need";
    public const string PartChannel = "maps.vault.part7";
    public const string DropChannel = "maps.vault.drop";
    const int EmptyGraceTicks = 150;
    internal const string AckChannel = "maps.vault.ack7";

    static readonly Dictionary<int, VaultRecord> held = new();
    static readonly Dictionary<int, int> emptySince = new();

    static readonly HashSet<int> guestDropped = new();
    static readonly Dictionary<int, int> guestUniqueToParent = new();
    static readonly HashSet<int> restoring = new();
    static readonly HashSet<int> quarantine = new();
    internal static void Reset()
    {
        WarmCache.Reset();
        recipients.Clear(); nextRoster=0;
        held.Clear(); transfer.Clear(); guestDropped.Clear();
        guestUniqueToParent.Clear(); emptySince.Clear(); restoring.Clear(); quarantine.Clear();
        readyAtTick = -1;
    }
    static int readyAtTick = -1;

    public static IEnumerable<VaultRecord> Records => held.Values;

    public static void ReplaceRecords(List<VaultRecord>? records)
    {
        WarmCache.Reset();
        held.Clear();
        if (records == null) return;
        foreach (var record in records)
        {
            if (record == null || record.packed.NullOrEmpty()) continue;
            held[record.parentId] = record;
            if (record.uniqueId >= 0) guestUniqueToParent[record.uniqueId] = record.parentId;
        }
    }

    public static int[] StoredMapIds() => held.Values.Select(r => r.uniqueId)
        .Concat(guestUniqueToParent.Keys).Distinct().ToArray();

    internal static void Prefetch(int parentId)
    {
        if(held.TryGetValue(parentId,out var r)) WarmCache.Prepare(r);
    }

    public static bool Holds(int parentId) => held.ContainsKey(parentId);

    public static bool Holds(MapParent? parent) => parent != null && held.ContainsKey(parent.ID);

    public static bool GuestMissing(MapParent? parent) =>
        parent != null && !parent.HasMap && (guestDropped.Contains(parent.ID) || Holds(parent) || IsColonyOrDungeonParent(parent));

    static bool IsColonyOrDungeonParent(MapParent parent)
    {
        string name = parent.GetType().Name;
        return parent is Settlement && parent.Faction?.IsPlayer == true
            || name is "AbandonedColony" or "TowerFloorMapParent" or "MultiFloorMapParent" or "DungeonContractSite" or "DungeonMapParent";
    }

    public static void Tick()
    {
        if (Current.ProgramState != ProgramState.Playing || Find.Maps == null) return;
        if (MapSnapshot.Restoring || Scribe.mode != LoadSaveMode.Inactive) return;
        if (readyAtTick < 0) readyAtTick = (Find.TickManager?.TicksGame ?? 0) + 120;
        if ((Find.TickManager?.TicksGame ?? 0) < readyAtTick) return;

        if (Multiplayer.InSession && !Multiplayer.IsHost)
        {
            // Only host-authorized drops can alter the guest map list.
            if (Find.TickManager?.TicksGame % 60 == 0) RequestViewedMap();
            return;
        }

        if (Find.TickManager?.TicksGame % 300 == 0) UnloadEligible();
    }

    public static void BeforeSave()
    {
        if (Scribe.mode != LoadSaveMode.Inactive || MapSnapshot.Restoring) return;
        if (Multiplayer.InSession && !Multiplayer.IsHost) return;
        HostProfile.SaveStarted(held.Count);
    }

    public static Map? EnsureMap(MapParent? parent)
    {
        if (parent == null) return null;
        if (parent.HasMap) return parent.Map;
        return RestoreParent(parent.ID);
    }

    public static Map? RestoreParent(int parentId) => RestoreFor(parentId, -1);

    internal static Map? ForArrival(MapParent parent,Caravan caravan) =>
        parent.HasMap ? parent.Map : RestoreFor(parent.ID,-1,caravan);

    static Map? RestoreFor(int parentId, int requester,Caravan? arriving=null)
    {
        var live = Find.Maps?.FirstOrDefault(map => map.Parent?.ID == parentId);
        if (live != null) return live;
        if (!held.TryGetValue(parentId, out var record)) return null;
        if (Multiplayer.InSession && !Multiplayer.IsHost)
        {
            Multiplayer.SendInput(NeedChannel, parentId.ToString());
            return null;
        }
        var parent = FindParent(parentId);
        if (parent == null || parent.Destroyed || Scribe.mode != LoadSaveMode.Inactive) return null;
        if (!restoring.Add(parentId)) return null;
        try
        {
            var raw = WarmCache.Consume(record);
            var map = MapSnapshot.Restore(raw==null ? MapSnapshot.UnpackText(record.packed) : Array.Empty<byte>(), parent, record.uniqueId, raw);
            if (map == null) return null;
            held.Remove(parentId);
            guestUniqueToParent.Remove(record.uniqueId);
            guestDropped.Remove(parentId);
            emptySince.Remove(parentId);
            Log.Message(LodState.Prefix + $"Restored map={map.uniqueID} parent={parentId}");
            if (Multiplayer.InSession && Multiplayer.IsHost)
            {
                if(arriving!=null)
                {
                    try { OfferOwners(arriving,map,record.packed); }
                    catch(Exception ex){Log.Warning(LodState.Prefix+"Arrival delivery: "+ex);}
                }
                foreach (var player in Multiplayer.Players.Where(p => p.Connected && !p.IsHost &&
                    (p.Slot == requester || LodState.Watching(p.Slot, map.uniqueID) ||
                    (arriving==null && p.Slot == Multiplayer.CurrentPlayer))).ToList())
                {
                    try { SendMap(player.Slot, map, record.packed); }
                    catch (Exception ex) { Log.Warning(LodState.Prefix + $"Map delivery to {player.Slot} failed: {ex.Message}"); }
                }
            }
            return map;
        }
        catch (Exception e)
        {
            Log.Error(LodState.Prefix + $"Vault restore parent={parentId}: {e}");
            if (held.ContainsKey(parentId)) return null;
            return Find.Maps.FirstOrDefault(m => m.Parent == parent && m.uniqueID == record.uniqueId);
        }
        finally { restoring.Remove(parentId); }
    }

    public static Map? RestoreTower(int floor) => RestoreFloor("tower", floor, null);

    public static Map? RestoreDeep(int ownerId, int floor) => RestoreFloor("deep", floor, ownerId);

    public static void DropParent(int parentId)
    {
        transfer.Forget(parentId);
        if (held.Remove(parentId, out var saved)) { WarmCache.Forget(saved.uniqueId); guestUniqueToParent.Remove(saved.uniqueId); }
        emptySince.Remove(parentId);
    }

    public static void DropDungeonVaults()
    {
        // Closing one gate must not invalidate another expedition.
        foreach (var id in held.Keys.ToArray())
            if (FindParent(id) is { Destroyed: true }) DropParent(id);
    }

    // Called only after a successful explicit end of the expedition, never
    // on a normal exit or a change of floor.
    public static void EndExpedition(string kind, int owner)
    {
        if (kind != "tower" && (kind != "deep" || owner < 0)) return;
        foreach (var record in held.Values.ToArray())
        {
            if (record.kind != kind) continue;
            var parent = FindParent(record.parentId);
            if (kind == "deep" && OwnerOf(parent) != owner) continue;
            DropParent(record.parentId);
        }
    }

    public static bool UnloadMap(Map map)
    {
        if (map?.Parent == null || map.Disposed || !Find.Maps.Contains(map) || MapSnapshot.Restoring ||
            Scribe.mode != LoadSaveMode.Inactive || held.ContainsKey(map.Parent.ID) ||
            quarantine.Contains(map.uniqueID) || !ShouldHostUnload(map)) return false;
        if (Multiplayer.InSession && !Multiplayer.IsHost) return false;
        try
        {
            var record = new VaultRecord
            {
                parentId = map.Parent.ID,
                uniqueId = map.uniqueID,
                floor = FloorOf(map),
                kind = KindOf(map),
                packed = MapSnapshot.PackText(MapSnapshot.Capture(map))
            };
            int unique = map.uniqueID;
            held.Add(record.parentId, record);
            Exception? cleanup=null;
            try { MapSnapshot.Detach(map); }
            catch(Exception e)
            {
                if (Find.Maps.Contains(map)) { held.Remove(record.parentId); throw; }
                cleanup=e; // Committed detach: keep the only copy and synchronize the drop.
                quarantine.Add(unique);
                Log.Error(LodState.Prefix+$"Snapshot retained after incomplete cleanup parent={record.parentId}: {e}");
            }
            emptySince.Remove(record.parentId);
            transfer.Forget(record.parentId);
            if (Multiplayer.InSession && Multiplayer.IsHost)
                Multiplayer.SendToAll(DropChannel, record.parentId.ToString());
            if(cleanup!=null)return false;
            if(record.kind is "tower" or "deep") WarmCache.Prepare(record);
            Log.Message(LodState.Prefix + $"Unloaded map={unique} parent={record.parentId} kind={record.kind}");
            return true;
        }
        catch (Exception e)
        {
            quarantine.Add(map.uniqueID);
            Log.Error(LodState.Prefix + "Unload failed: " + e);
            return false;
        }
    }

    public static void ReceiveNeed(int slot, string payload)
    {
        if (!Multiplayer.IsHost || Scribe.mode != LoadSaveMode.Inactive) return;
        if (!int.TryParse(payload, out int parentId)) return;
        if (Holds(parentId))
        {
            RestoreFor(parentId, slot);
            return;
        }
        var map = Find.Maps.FirstOrDefault(item => item.Parent?.ID == parentId);
        if (map == null || map.Disposed) return;
        try { SendMap(slot, map); }
        catch (Exception e) { Log.Warning(LodState.Prefix + $"Cannot send map={map.uniqueID}: {e.Message}"); }
    }

    static bool Live(int parent,int id) => Find.Maps.Any(m=>m.uniqueID==id && !m.Disposed && m.Parent?.ID==parent);
    static readonly MapTransfer transfer=new(
        (slot,msg)=>{
            if(!Multiplayer.SendToPlayer(slot,PartChannel,msg))
                throw new IOException($"Map packet declined for slot={slot}");
        },
        msg=>Multiplayer.SendInput(AckChannel,msg), Live,
        (parent,id)=> {
            if(Scribe.mode!=LoadSaveMode.Inactive || MapSnapshot.Restoring || MapSnapshot.Capturing)return null;
            var map=Find.Maps.FirstOrDefault(m=>m.uniqueID==id && m.Parent?.ID==parent && !m.Disposed);
            return map==null?null:MapSnapshot.PackText(MapSnapshot.Capture(map));
        }, RestoreGuest, msg=>Log.Warning(LodState.Prefix+msg));

    static long nextRoster;
    static readonly HashSet<(int slot,int colony)> recipients=new();

    internal static bool Recipient(MpPlayer player,HashSet<int> owners,int current) =>
        player.Connected && !player.IsHost && !player.IsSpectator &&
        (owners.Contains(player.Colony) || (owners.Count==0 && player.Slot==current));

    static void Reconnect()
    {
        var active=Multiplayer.Players.Where(p=>p.Connected && !p.IsHost && !p.IsSpectator && p.Colony>0)
            .Select(p=>(slot:p.Slot,colony:p.Colony)).ToHashSet();
        foreach(var old in recipients.Where(p=>!active.Contains(p)).ToArray())
        {
            transfer.Disconnect(old.slot);
            recipients.Remove(old);
        }
        foreach(var joined in active.Where(p=>!recipients.Contains(p)))
        {
            foreach(var map in Find.Maps)
            {
                if(map.Disposed || map.Parent?.GetType().Name!="AbandonedColony")continue;
                if(map.mapPawns.AllPawnsSpawned.Any(p=>p!=null && !p.Dead && !p.IsPrisoner &&
                    Multiplayer.ThingColony(p)==joined.colony))SendMap(joined.slot,map);
            }
            recipients.Add(joined);
        }
    }

    internal static void Pump()
    {
        if(Current.ProgramState!=ProgramState.Playing || Scribe.mode!=LoadSaveMode.Inactive)return;
        long now=Environment.TickCount64;
        if(now>=nextRoster)
        {
            nextRoster=now+2000;
            if(!Multiplayer.InSession){transfer.Clear();recipients.Clear();return;}
            if(Multiplayer.IsHost)
            {
                try { Reconnect(); }
                catch(Exception e){nextRoster=now+30000;Log.Warning(LodState.Prefix+"Roster refresh: "+e);}
            }
        }
        if(transfer.Pending!=0 || transfer.Partial!=0)transfer.Pump(Environment.TickCount64);
    }

    internal static void ReceiveAck(int slot,string payload)
    {
        if(Multiplayer.IsHost && !string.IsNullOrEmpty(payload))transfer.Reply(slot,payload);
    }

    public static void ReceivePart(string payload)
    {
        if(Multiplayer.IsHost || string.IsNullOrEmpty(payload))return;
        try { transfer.Receive(payload,Environment.TickCount64); }
        catch(Exception e){Log.Warning(LodState.Prefix+"Guest map receive failed: "+e);}
    }

    static bool RestoreGuest(int parentId,int unique,string text)
    {
        if(Find.Maps.Any(m=>m.uniqueID==unique || m.Parent?.ID==parentId))return false;
        var parent=FindParent(parentId);
        if(parent==null || MapSnapshot.Restore(MapSnapshot.UnpackText(text),parent,unique)==null)return false;
        held.Remove(parentId);
        guestDropped.Remove(parentId);
        guestUniqueToParent.Remove(unique);
        Log.Message(LodState.Prefix+$"Guest received map={unique} parent={parentId}");
        return Live(parentId,unique);
    }

    internal static void OfferOwners(Caravan caravan,Map map,string? snapshot=null)
    {
        if(!Multiplayer.InSession || !Multiplayer.IsHost || map?.Parent?.GetType().Name!="AbandonedColony")return;
        var owners=new HashSet<int>();
        foreach(var pawn in caravan.PawnsListForReading)
        {
            if(pawn==null || pawn.Dead || pawn.IsPrisoner || pawn.Faction!=caravan.Faction)continue;
            int id=Multiplayer.ThingColony(pawn);
            if(id>0)owners.Add(id);
        }
        int current=Multiplayer.CurrentPlayer;
        foreach(var player in Multiplayer.Players.Where(p=>Recipient(p,owners,current)))
            SendMap(player.Slot,map,snapshot);
    }

    public static void RequestUnique(int uniqueId)
    {
        if (!Multiplayer.InSession || Multiplayer.IsHost) return;
        if (Find.Maps.Any(map => map.uniqueID == uniqueId)) return;
        if (!guestUniqueToParent.TryGetValue(uniqueId, out int parentId)) return;
        Multiplayer.SendInput(NeedChannel, parentId.ToString());
    }

    public static void ReceiveDrop(string payload)
    {
        if (Multiplayer.IsHost) return;
        if (!int.TryParse(payload, out int parentId)) return;
        transfer.Forget(parentId);
        var map = Find.Maps.FirstOrDefault(item => item.Parent?.ID == parentId);
        if (map == null) return;
        if (Pinned(map) || GuestKeeps(map) || HasPlayerPawn(map) || Scribe.mode != LoadSaveMode.Inactive) return;
        guestUniqueToParent[map.uniqueID] = parentId;
        try { MapSnapshot.Detach(map); }
        catch(Exception e){Log.Error(LodState.Prefix+$"Guest cleanup parent={parentId}: {e}");}
        if(!Find.Maps.Contains(map))guestDropped.Add(parentId);
    }

    static void UnloadEligible(bool force = false)
    {
        if (Find.Maps == null || MapSnapshot.Restoring || Scribe.mode != LoadSaveMode.Inactive) return;
        int now = Find.TickManager?.TicksGame ?? 0;
        foreach (var map in Find.Maps.ToList())
        {
            if (!ShouldHostUnload(map))
            {
                if (map?.Parent != null) emptySince.Remove(map.Parent.ID);
                continue;
            }
            int key = map.Parent?.ID ?? -map.uniqueID;
            if (!force)
            {
                if (!emptySince.TryGetValue(key, out int since))
                {
                    emptySince[key] = now;
                    continue;
                }
                if (now - since < EmptyGraceTicks) continue;
            }
            if (UnloadMap(map)) break;
        }
    }

    static bool Pinned(Map map) => map.Parent?.GetType().Name == "AbandonedColony"
        || KindOf(map) == "contract" || map.ChildPocketMaps.Any();

    static bool ShouldHostUnload(Map map)
    {
        if (map == null || map.Disposed || quarantine.Contains(map.uniqueID)) return false;
        try { return Eligible(map); }
        catch (Exception e)
        {
            quarantine.Add(map.uniqueID);
            Log.Warning(LodState.Prefix + $"Keeping map={map.uniqueID} after unsafe removal check: {e}");
            return false;
        }
    }

    static bool Eligible(Map map)
    {
        if (map.Parent == null || Find.Maps.Count <= 1 || Pinned(map) || HasPlayerPawn(map)) return false;
        bool viewed = Viewed(map);
        if (KindOf(map) == "pocket") return false;
        if (IsDungeon(map))
            return !UnloadRules.HostKeepsDungeon(map.mapPawns.AnyPawnBlockingMapRemoval, viewed)
                && !map.AnyBuildingBlockingMapRemoval && !TransporterUtility.IncomingTransporterPreventingMapRemoval(map);
        if (!IsColonyMap(map)) return false;
        var owner = map.Parent.Faction;
        bool living = ColonyAlive(owner);
        return !UnloadRules.HostKeepsColony(living, ForeignPlayerPawn(map, owner), viewed);
    }

    static bool ColonyAlive(Faction? faction)
    {
        if (faction == null) return false;
        foreach (var pawn in PawnsFinder.AllMapsWorldAndTemporary_Alive)
        {
            if (pawn == null || pawn.Dead || !pawn.RaceProps.Humanlike) continue;
            if (pawn.Faction != faction) continue;
            if (pawn.IsPrisoner) continue;
            return true;
        }
        return false;
    }

    static bool ForeignPlayerPawn(Map map, Faction? owner)
    {
        foreach (var pawn in map.mapPawns.AllPawnsSpawned)
        {
            if (pawn == null || pawn.Dead) continue;
            if (pawn.Faction?.IsPlayer != true && pawn.HostFaction?.IsPlayer != true && !pawn.IsPrisonerOfColony)
                continue;
            if (owner != null && pawn.Faction == owner) continue;
            return true;
        }
        return false;
    }

    static bool HasPlayerPawn(Map map)
    {
        foreach (var pawn in map.mapPawns.AllPawnsSpawned)
        {
            if (pawn == null || pawn.Dead) continue;
            if (pawn.Faction?.IsPlayer == true || pawn.IsPrisonerOfColony || pawn.HostFaction?.IsPlayer == true)
                return true;
        }
        return false;
    }

    static void RequestViewedMap()
    {
        if (WorldRendererUtility.WorldSelected) return;
        var selected = Find.WorldSelector?.SingleSelectedObject as MapParent;
        MapParent? parent = selected;
        if (parent == null && Find.CurrentMap == null)
            return;
        if (Find.CurrentMap != null) return;
        if (parent == null || parent.HasMap) return;
        Multiplayer.SendInput(NeedChannel, parent.ID.ToString());
    }

    internal static void RequestParent(MapParent parent)
    {
        if (parent == null) return;
        if (parent.HasMap) return;
        if (Multiplayer.InSession && !Multiplayer.IsHost)
            Multiplayer.SendInput(NeedChannel, parent.ID.ToString());
        else
            RestoreParent(parent.ID);
    }

    static bool GuestKeeps(Map map)
    {
        bool viewing = !WorldRendererUtility.WorldSelected && Find.CurrentMap == map;
        return UnloadRules.GuestKeepsMap(viewing, OwnColonistOnMap(map));
    }

    static bool OwnColonistOnMap(Map map)
    {
        int colony = Multiplayer.InSession ? Multiplayer.Player(Multiplayer.LocalPlayer)?.Colony ?? 0 : 0;
        foreach (var pawn in map.mapPawns.AllPawnsSpawned)
        {
            if (pawn == null || pawn.Dead || pawn.Faction?.IsPlayer != true) continue;
            if (colony > 0)
            {
                if (Multiplayer.ThingColony(pawn) == colony) return true;
            }
            else if (pawn.IsColonist) return true;
        }
        return false;
    }

    static bool Viewed(Map map)
    {
        if (!WorldRendererUtility.WorldSelected && Find.CurrentMap == map) return true;
        if (!Multiplayer.InSession) return false;
        LodState.ReportLocalView();
        return LodState.MapViewed(map);
    }

    static void SendMap(int slot, Map map, string? snapshot = null)
    {
        transfer.Offer(slot,map.Parent?.ID ?? -1,map.uniqueID,snapshot,Environment.TickCount64);
    }

    public static bool StoredFloor(string kind, int floor, int ownerId) =>
        held.Values.Any(record => record.kind == kind && record.floor == floor &&
            (ownerId < 0 || OwnerOf(FindParent(record.parentId)) == ownerId));

    static Map? RestoreFloor(string kind, int floor, int? ownerId)
    {
        foreach (var map in Find.Maps)
        {
            if (KindOf(map) != kind || FloorOf(map) != floor) continue;
            if (ownerId != null && OwnerOf(map) != ownerId) continue;
            return map;
        }
        foreach (var record in held.Values.ToList())
        {
            if (record.kind != kind || record.floor != floor) continue;
            if (ownerId != null)
            {
                var parent = FindParent(record.parentId);
                if (parent == null || OwnerOf(parent) != ownerId) continue;
            }
            return RestoreParent(record.parentId);
        }
        return null;
    }

    static MapParent? FindParent(int parentId)
    {
        if (Find.WorldObjects == null) return null;
        foreach (var worldObject in Find.WorldObjects.AllWorldObjects)
            if (worldObject.ID == parentId) return worldObject as MapParent;
        if (Find.World?.pocketMaps != null)
            foreach (var pocket in Find.World.pocketMaps)
                if (pocket.ID == parentId) return pocket;
        return null;
    }

    internal static bool IsColonyMap(Map map)
    {
        if (map?.Parent == null) return false;
        if (map.Parent.GetType().Name == "AbandonedColony") return true;
        return map.Parent is Settlement && map.Parent.Faction?.IsPlayer == true;
    }

    internal static bool IsDungeon(Map map)
    {
        string kind = KindOf(map);
        return kind is "tower" or "deep" or "contract" or "pocket";
    }

    internal static string KindOf(Map map)
    {
        string name = map?.Parent?.GetType().Name ?? "";
        if (name == "TowerFloorMapParent") return "tower";
        if (name == "MultiFloorMapParent") return "deep";
        if (name == "DungeonContractSite" || name == "DungeonMapParent") return "contract";
        if (map is { IsPocketMap: true }) return "pocket";
        return "colony";
    }

    static int FloorOf(Map map)
    {
        var field = map.Parent?.GetType().GetField("floor", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        return field?.GetValue(map.Parent) is int floor ? floor : 0;
    }

    static int OwnerOf(Map map) => OwnerOf(map.Parent);

    static int OwnerOf(MapParent? parent)
    {
        var field = parent?.GetType().GetField("ownerId", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        return field?.GetValue(parent) is int owner ? owner : -1;
    }

}
