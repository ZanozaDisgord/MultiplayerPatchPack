using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RimworldMultiplayer.Api;
using Verse;

namespace IsekaiDungeonsMultiplayer;

// The original save owns the first expedition's records. Additional owners
// store the same upstream record type, including loot masks and boss state.
public sealed class Expedition : IExposable
{
    internal int owner;
    internal int mapId = -1;
    internal int guest = -1;
    internal bool original;
    internal int invited;
    internal int leader;
    internal object? records;

    public void ExposeData()
    {
        Scribe_Values.Look(ref owner, "owner");
        Scribe_Values.Look(ref mapId, "map", -1);
        Scribe_Values.Look(ref guest, "guest", -1);
        Scribe_Values.Look(ref invited, "invited");
        Scribe_Values.Look(ref leader, "leader");
        Scribe_Values.Look(ref original, "original");
        if (!original)
            AccessTools.Method(typeof(Expedition), nameof(SaveRecords))
                .MakeGenericMethod(Expeditions.RecordType).Invoke(this, null);
    }

    void SaveRecords<T>() where T : class, IExposable
    {
        var list = records as List<T>;
        Scribe_Collections.Look(ref list, "floors", LookMode.Deep);
        records = list;
    }
}

public sealed class Expeditions : GameComponent
{
    internal static Type RecordType => Bind.Type("IsekaiDungeons.TowerFloorRecord")!;
    const string Component = "IsekaiDungeons.TowerComponent";
    const string Floors = "IsekaiDungeons.TowerFloors";
    const string Arrival = "IsekaiDungeons.CaravanArrivalAction_EnterTower";
    const string Stair = "IsekaiDungeons.Building_TowerStair";
    [ThreadStatic] static Expedition? current;
    static Type? parent;
    internal static bool Installed { get; private set; }
    internal static Expeditions State => Current.Game.GetComponent<Expeditions>();
    List<Expedition> runs = new();
    public Expeditions(Game game) { }

    public override void ExposeData()
    {
        Scribe_Collections.Look(ref runs, "expeditions", LookMode.Deep);
        runs ??= new();
    }

    internal static bool Tower(Map? map) => parent?.IsInstanceOfType(map?.Parent) == true;
    internal static Map? Floor(int id) => Find.Maps.FirstOrDefault(m => m.uniqueID == id && Tower(m));
    internal static int FloorNumber(Map map) => (int)(Bind.Get(map.Parent, "floor") ?? 0);

    internal static void SyncState()
    {
        if (Multiplayer.InSession && Multiplayer.IsHost && Current.Game != null)
            Multiplayer.SendNow(State);
    }

    // Adopt a floor already open when upgrading from a single-expedition save.
    internal Expedition? OnMap(Map map)
    {
        var run = runs.FirstOrDefault(r => r.mapId == map.uniqueID);
        if (run != null || !Tower(map)) return run;
        var faction = map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.Faction?.IsPlayer == true)?.Faction;
        if (faction == null) return null;
        if (!Multiplayer.IsHost)
        {
            var existing = runs.FirstOrDefault(r => r.owner == faction.loadID);
            return existing ?? new Expedition
            {
                owner = faction.loadID,
                mapId = map.uniqueID,
                original = faction == Faction.OfPlayer && runs.All(r => !r.original),
            };
        }
        run = For(faction.loadID);
        run.mapId = map.uniqueID;
        SyncState();
        return run;
    }

    Expedition For(int id)
    {
        var run = runs.FirstOrDefault(r => r.owner == id);
        if (run != null) return run;
        bool isOriginal = Multiplayer.IsHost
            ? runs.Count == 0
            : runs.Count == 0 && id == Faction.OfPlayer?.loadID;
        run = new Expedition { owner = id, original = isOriginal };
        if (Multiplayer.IsHost)
        {
            runs.Add(run);
            SyncState();
        }
        return run;
    }

    internal Expedition ForCaravan(Caravan caravan)
    {
        foreach (var map in Find.Maps)
            if (Tower(map)) OnMap(map);
        int id = caravan.Faction.loadID;
        return runs.FirstOrDefault(r => r.guest == id && Floor(r.mapId) != null) ?? For(id);
    }

    internal Expedition? Invitation(int leader, int guest) =>
        runs.FirstOrDefault(r => leader > 0 && guest > 0 && leader != guest &&
            r.leader == leader && r.invited == guest && r.guest < 0 && Floor(r.mapId) != null);

    internal static void Install()
    {
        var patches = new Harmony("isekaidungeons.multiplayer.expeditions");
        try
        {
            parent = Bind.Type("IsekaiDungeons.TowerFloorMapParent");
            if (parent == null || RecordType == null) throw new TypeLoadException("Tower floor types");
            void Hook(string type, string method, string? before = null, string? after = null,
                      string? cleanup = null, string? rewrite = null)
            {
                var target = Bind.Method(type, method) ?? throw new MissingMethodException(type, method);
                HarmonyMethod? Patch(string? name) => name == null ? null : new HarmonyMethod(typeof(Expeditions), name);
                patches.Patch(target, prefix: Patch(before), postfix: Patch(after),
                    finalizer: Patch(cleanup), transpiler: Patch(rewrite));
            }

            foreach (string method in new[] { "EnsureRecord", "RecordIfSeen", "DiscoveredFloors" })
                Hook(Component, method, after: method == "EnsureRecord" ? nameof(RecordCreated) : null,
                    rewrite: nameof(RouteRecords));
            Hook(Floors, "get_LiveFloor", after: nameof(SelectFloor));
            Hook(Floors, "Open", after: nameof(Opened));
            Hook(Floors, "Retire", nameof(BeginRetire), nameof(Retired), nameof(Restore));
            Hook("IsekaiDungeons.WorldObject_Tower", "GetFloatMenuOptions", after: nameof(Menu));
            Hook(Arrival, "StillValid", nameof(BeginCaravan), cleanup: nameof(Restore));
            Hook(Arrival, "Arrived", nameof(BeginArrival), cleanup: nameof(Restore));
            foreach (var method in new[] { "Climb", "JumpTo", "get_FloorBeaten" })
                Hook(Stair, method, nameof(BeginStair), cleanup: nameof(Restore));
            Hook(Component, "EndTower", after: nameof(Reset));
            Hook(Component, "CheckSummitReward", nameof(BeginSummit), cleanup: nameof(Restore));
            const string picker = "IsekaiDungeons.Dialog_TowerFloorPicker";
            if (Bind.Type(picker) != null)
                Hook(picker, "BuildRows", nameof(BeginPicker), cleanup: nameof(Restore));
            TowerParty.Register();
            Installed = true;
            Log.Message(Bind.Log + "Parallel expeditions installed.");
        }
        catch (Exception ex)
        {
            patches.UnpatchAll(patches.Id);
            Log.Error(Bind.Log + "Expeditions disabled: " + ex);
        }
    }

    static void Reset()
    {
        State.runs.Clear();
        SyncState();
    }

    static IEnumerable<CodeInstruction> RouteRecords(IEnumerable<CodeInstruction> instructions)
    {
        var field = Bind.Field(Component, "records");
        var route = AccessTools.Method(typeof(Expeditions), nameof(Records)).MakeGenericMethod(RecordType);
        bool found = false;
        foreach (var instruction in instructions)
        {
            yield return instruction;
            if (instruction.opcode != OpCodes.Ldfld || !Equals(instruction.operand, field)) continue;
            found = true;
            yield return new CodeInstruction(OpCodes.Call, route);
        }
        if (!found) throw new MissingFieldException("TowerComponent.records");
    }

    static List<T> Records<T>(List<T> original)
    {
        if (current == null || current.original) return original;
        return (List<T>)(current.records ??= new List<T>());
    }

    static void RecordCreated(object __result)
    {
        if (current == null || current.original || __result == null || !Multiplayer.IsHost) return;
        // Reserve a real world ID once, before the generator seeds this floor.
        int floor = (int)Bind.Get(__result, "floor")!;
        if ((int)Bind.Get(__result, "parentId")! == (int)Bind.CallStatic("IsekaiDungeons.TowerLadder", "ParentIdFor", floor)!)
            Bind.Set(__result, "parentId", Find.UniqueIDsManager.GetNextWorldObjectID());
    }

    static void SelectFloor(ref Map? __result)
    {
        if (current != null) __result = Floor(current.mapId);
    }

    static void Menu(Caravan __0, ref IEnumerable<FloatMenuOption> __result)
    {
        if (!Colonies.Separate || __0?.Faction == null) return;
        var previous = current;
        try
        {
            current = State.ForCaravan(__0);
            // The upstream method is an iterator. Its busy test runs on enumeration.
            __result = __result.ToList();
        }
        finally { current = previous; }
    }

    static void BeginPicker(object __instance, out Expedition? __state)
    {
        __state = current;
        if (!Colonies.Separate || Bind.Get(__instance, "onPicked") is not Delegate callback ||
            callback.Target is not object target) return;
        var field = target.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .FirstOrDefault(f => f.FieldType == typeof(Caravan));
        if (field?.GetValue(target) is Caravan caravan && caravan.Faction != null)
            current = State.ForCaravan(caravan);
    }

    static void BeginCaravan(Caravan __0, out Expedition? __state)
    {
        __state = current;
        if (Colonies.Separate && __0?.Faction != null) current = State.ForCaravan(__0);
    }

    static bool BeginArrival(Caravan __0, object __instance, out Expedition? __state)
    {
        BeginCaravan(__0, out __state);
        if (current == null) return true;
        if (!Multiplayer.IsHost || Floor(current.mapId) != null) return false;
        int floor = (int)Bind.Get(__instance, "floor")!;
        if (floor == 1) return true;
        var tower = Bind.CallStatic(Component, "get_Get");
        var record = Bind.Call(tower, "RecordIfSeen", floor);
        return Bind.Get(record, "discovered") is true || DebugSettings.godMode;
    }

    static void BeginStair(Thing __instance, out Expedition? __state)
    {
        __state = current;
        if (Colonies.Separate && Tower(__instance.Map)) current = State.OnMap(__instance.Map);
    }

    static void BeginRetire(Map __0, out Expedition? __state)
    {
        __state = current;
        if (Colonies.Separate && Tower(__0))
            current = State.runs.FirstOrDefault(r => r.mapId == __0.uniqueID) ?? current ?? State.OnMap(__0);
    }

    static void Opened(Map? __result)
    {
        if (current != null && __result != null && Multiplayer.IsHost)
        {
            if (current.mapId != __result.uniqueID) current.invited = 0;
            current.mapId = __result.uniqueID;
            SyncState();
        }
    }

    static void Retired(Map __0, Map? __1)
    {
        if (current == null || !Tower(__0) && current.mapId != __0.uniqueID) return;
        current.invited = 0;
        current.mapId = __1?.uniqueID ?? -1;
        if (__1 == null) current.guest = -1;
        RanchPrune.Prune();
        SyncState();
    }

    static void BeginSummit(out Expedition? __state)
    {
        __state = current;
        if (!Colonies.Separate) return;
        foreach (var map in Find.Maps)
            if (Tower(map) && FloorNumber(map) == 100)
            {
                current = State.OnMap(map);
                return;
            }
        current = State.runs.FirstOrDefault(r => r.records is System.Collections.IEnumerable records &&
            records.Cast<object>().Any(rec => Bind.Get(rec, "floor") is 100 && Bind.Get(rec, "cleared") is true));
    }

    static void Restore(Expedition? __state) => current = __state;
}
