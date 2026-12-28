using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RimworldMultiplayer.Api;
using Verse;
using Verse.AI;

namespace IsekaiDungeonsMultiplayer;

internal static class Movement
{
    private const string TowerExitType = "IsekaiDungeons.Building_TowerExit";
    private const string TowerStairType = "IsekaiDungeons.Building_TowerStair";
    private const string MultiStairType = "IsekaiDungeons.Building_MultiFloorStair";
    private const string FloorChannel = "isekai.floor10";
    private const string FloorReplyChannel = "isekai.floor10.reply";

    private static string? exitAction;
    private static FieldInfo? pendingLeaver;
    private static Type? towerExitType;
    private static Type? towerStairType;
    private static Type? multiStairType;

    internal static void Install(Harmony harmony)
    {
        towerExitType = Bind.Type(TowerExitType);
        towerStairType = Bind.Type(TowerStairType);
        multiStairType = Bind.Type(MultiStairType);

        Multiplayer.RegisterPlayerHandler(FloorReplyChannel, ShowNotice);
        var channelStatus = Multiplayer.RegisterInputChannel(FloorChannel, ReceiveFloorInput);
        Log.Message(Bind.Log + "Tower floor channel v10: " + channelStatus);

        Patch(harmony, "Building_TowerStair", "OrderClimb", new[] { typeof(Pawn) },
            nameof(OrderClimb), "pendingClimber");
        Patch(harmony, "Building_MultiFloorStair", "OrderDescend", new[] { typeof(Pawn) },
            nameof(OrderDescend), "pendingMover");
        Patch(harmony, "CaravanArrivalAction_EnterTower", "Arrived", new[] { typeof(Caravan) },
            nameof(ArrivalPrefix), finalizer: nameof(ArrivalFinalizer));
        Patch(harmony, "CaravanArrivalAction_EnterMultiFloor", "Arrived", new[] { typeof(Caravan) },
            nameof(ArrivalPrefix), finalizer: nameof(ArrivalFinalizer));
        PatchTowerExit(harmony);
        PatchTowerExitLeave(harmony);
        PatchBuildingMenusAndGizmos(harmony);
        harmony.Patch(AccessTools.DeclaredMethod(typeof(Pawn), nameof(Pawn.GetGizmos)),
            postfix: new HarmonyMethod(typeof(Movement), nameof(PawnExitGizmo)));
    }

    static readonly Dictionary<int, (int slot, int pawn)> requested = new();
    internal static void ResetExitRequests() => requested.Clear();

    static bool CanRequestExit(Pawn pawn) =>
        Multiplayer.InSession && !Multiplayer.IsHost && pawn.Spawned && !pawn.Dead &&
        pawn.Map == Find.CurrentMap && Bind.IsPocketFloor(pawn.Map) &&
        TowerMove.OwnsPawn(pawn, Multiplayer.LocalPlayer);

    static void AskExit(Pawn pawn)
    {
        if (!CanRequestExit(pawn)) return;
        SendFloorCommand("findexit", pawn.Map.uniqueID, 0, pawn.thingIDNumber);
    }

    static IEnumerable<Gizmo> PawnExitGizmo(IEnumerable<Gizmo> values, Pawn __instance)
    {
        foreach (var item in values) yield return item;
        if (!CanRequestExit(__instance)) yield break;
        if (!Bind.IsTowerOrDeepFloor(__instance.Map) && __instance.Map.Parent != null &&
            !__instance.Map.listerThings.AllThings.Any(t => towerExitType?.IsInstanceOfType(t) == true)) yield break;
        yield return new Command_Action
        {
            defaultLabel = "Покинуть башню",
            defaultDesc = "Подойти к выходу с этажа. Хост проверит путь. Ctrl+Shift+E",
            icon = DefDatabase<ThingDef>.GetNamedSilentFail("IsekaiDungeons_TowerExit")?.uiIcon ?? BaseContent.BadTex,
            action = new LocalTrigger("pawnexit:" + __instance.thingIDNumber, () => AskExit(__instance)).Invoke
        };
    }

    internal static void GuestExitKey()
    {
        var e = UnityEngine.Event.current;
        if (e == null || e.type != UnityEngine.EventType.KeyDown || !e.control || !e.shift ||
            e.keyCode != UnityEngine.KeyCode.E || !Multiplayer.InSession || Multiplayer.IsHost ||
            WorldRendererUtility.WorldSelected || Find.Selector.SingleSelectedThing is not Pawn pawn ||
            !CanRequestExit(pawn)) return;
        e.Use();
        AskExit(pawn);
    }

    private static void PatchTowerExitLeave(Harmony harmony)
    {
        var leave = Bind.Method(TowerExitType, "Leave", Type.EmptyTypes);
        if (leave == null)
        {
            Bind.WarnMissing(TowerExitType + ".Leave");
            return;
        }
        harmony.Patch(leave, prefix: new HarmonyMethod(typeof(Movement), nameof(LeavePrefix)) { priority = Priority.High });
    }

    // Newer Workshop builds of IsekaiDungeons open Dialog_FormCaravan(reform: true)
    // inside Building_TowerExit.Leave(). On pocket maps without a world tile that
    // crashes VehicleFramework and shows guests a blank uncloseable window.
    // Bypass Dialog_FormCaravan in multiplayer and retire the floor straight to
    // per-colony caravans on the tower/dungeon tile.
    private static bool LeavePrefix(Building __instance)
    {
        if (!Multiplayer.InSession) return true;
        if (!Multiplayer.IsHost) return false;

        Map? here = __instance?.Map;
        if (here == null) return false;

        int slot = Multiplayer.CurrentPlayer;
        if (requested.Remove(__instance!.thingIDNumber, out var request))
        {
            var pawn = here.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.thingIDNumber == request.pawn);
            if (pawn != null && pawn.Position.AdjacentTo8WayOrInside(__instance) && TowerMove.OwnsPawn(pawn, request.slot))
                slot = request.slot;
        }
        RetireFloorToWorld(here, slot);
        return false;
    }

    private static void PatchBuildingMenusAndGizmos(Harmony harmony)
    {
        // Route guest gizmo & float-menu clicks on tower/deep-dungeon exits and
        // stairs directly over our input channel so they never hit ChoiceKeys or
        // neutral-building OwnershipRule refusals.
        PatchMenuAndGizmos(harmony, towerExitType, nameof(ExitGizmosPostfix), nameof(ExitFloatMenuPostfix));
        PatchMenuAndGizmos(harmony, towerStairType, nameof(StairGizmosPostfix), nameof(StairFloatMenuPostfix));
        PatchMenuAndGizmos(harmony, multiStairType, nameof(MultiStairGizmosPostfix), nameof(MultiStairFloatMenuPostfix));
    }

    private static void PatchMenuAndGizmos(Harmony harmony, Type? type, string gizmoPostfix, string menuPostfix)
    {
        if (type == null) return;
        try
        {
            var gizmos = type.GetMethod("GetGizmos", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly);
            if (gizmos != null)
                harmony.Patch(gizmos, postfix: new HarmonyMethod(typeof(Movement), gizmoPostfix));

            var menu = type.GetMethod("GetFloatMenuOptions", BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly,
                null, new[] { typeof(Pawn) }, null);
            if (menu != null)
                harmony.Patch(menu, postfix: new HarmonyMethod(typeof(Movement), menuPostfix));
        }
        catch (Exception exception)
        {
            Log.Warning(Bind.Log + $"Could not patch gizmos/menu on {type.Name}: {exception}");
        }
    }

    private static void PatchTowerExit(Harmony harmony)
    {
        var type = towerExitType;
        pendingLeaver = type?.GetField("pendingLeaver", AccessTools.allDeclared);
        if (type == null || pendingLeaver?.FieldType != typeof(Pawn))
        {
            Bind.WarnMissing(TowerExitType + ".pendingLeaver");
            return;
        }

        try
        {
            // The exit's walk order lives in the float-menu closure, unlike the stair orders.
            var callbacks = type.GetNestedTypes(BindingFlags.NonPublic)
                .Where(nested => nested.GetField("<>4__this")?.FieldType == type
                              && nested.GetField("selPawn")?.FieldType == typeof(Pawn))
                .SelectMany(nested => nested.GetMethods(AccessTools.allDeclared))
                .Where(method => method.Name.StartsWith("<GetFloatMenuOptions>b__", StringComparison.Ordinal)
                              && method.ReturnType == typeof(void) && method.GetParameters().Length == 0
                              && PatchProcessor.GetOriginalInstructions(method)
                                  .Any(instruction => instruction.operand is FieldInfo field && field == pendingLeaver))
                .ToArray();
            if (callbacks.Length != 1)
            {
                Bind.WarnMissing(TowerExitType + " walk order");
                return;
            }

            exitAction = Multiplayer.RegisterAction(typeof(Movement), nameof(OrderTowerExit),
                policy: ActionPolicy.CancelNullArguments);
            if (!string.IsNullOrEmpty(exitAction))
                harmony.Patch(callbacks[0], prefix: new HarmonyMethod(typeof(Movement), nameof(ExitMenuPrefix)));
        }
        catch (Exception exception)
        {
            Log.Warning(Bind.Log + "Could not sync the tower exit walk order: " + exception);
        }
    }

    private static IEnumerable<Gizmo> ExitGizmosPostfix(IEnumerable<Gizmo> gizmos, Building __instance)
    {
        bool guest = Multiplayer.InSession && !Multiplayer.IsHost;
        foreach (var gizmo in gizmos)
        {
            if (guest && gizmo is Command_Action cmd && !cmd.Disabled && cmd.action != null
                && cmd.action.Method.Name == "Leave" && __instance.Map != null)
            {
                var exit = __instance;
                cmd.action = new LocalTrigger("exitgizmo:" + exit.thingIDNumber, () =>
                    SendFloorCommand("exitleave", exit.Map.uniqueID, exit.thingIDNumber, 0)).Invoke;
            }
            yield return gizmo;
        }
    }

    private static IEnumerable<FloatMenuOption> ExitFloatMenuPostfix(IEnumerable<FloatMenuOption> options,
        Building __instance, Pawn selPawn)
    {
        bool guest = Multiplayer.InSession && !Multiplayer.IsHost;
        foreach (var opt in options)
        {
            if (opt == null) continue;
            if (guest && !opt.Disabled && opt.action != null && __instance.Map != null
                && selPawn != null && TowerMove.OwnsPawn(selPawn, Multiplayer.LocalPlayer))
            {
                var exit = __instance;
                var pawn = selPawn;
                opt.action = new LocalTrigger("exitwalk:" + exit.thingIDNumber, () =>
                    SendFloorCommand("exitwalk", exit.Map.uniqueID, exit.thingIDNumber, pawn.thingIDNumber)).Invoke;
            }
            yield return opt;
        }
    }

    private static IEnumerable<Gizmo> StairGizmosPostfix(IEnumerable<Gizmo> gizmos, Building __instance)
    {
        bool guest = Multiplayer.InSession && !Multiplayer.IsHost;
        foreach (var gizmo in gizmos)
        {
            if (guest && gizmo is Command_Action cmd && !cmd.Disabled && cmd.action != null
                && cmd.action.Method.Name == "Climb" && __instance.Map != null)
            {
                var stair = __instance;
                cmd.action = new LocalTrigger("climbgizmo:" + stair.thingIDNumber, () =>
                    SendFloorCommand("climbnow", stair.Map.uniqueID, stair.thingIDNumber, 0)).Invoke;
            }
            yield return gizmo;
        }
    }

    private static IEnumerable<FloatMenuOption> StairFloatMenuPostfix(IEnumerable<FloatMenuOption> options,
        Building __instance, Pawn selPawn)
    {
        bool guest = Multiplayer.InSession && !Multiplayer.IsHost;
        string devLabel = "IsekaiDungeons.Tower.ClimbAnyDev".Translate();
        foreach (var opt in options)
        {
            if (opt == null) continue;
            if (guest && !opt.Disabled && opt.action != null && __instance.Map != null
                && selPawn != null && TowerMove.OwnsPawn(selPawn, Multiplayer.LocalPlayer)
                && opt.Label != devLabel)
            {
                var stair = __instance;
                var pawn = selPawn;
                opt.action = new LocalTrigger("climbwalk:" + stair.thingIDNumber, () =>
                    SendFloorCommand("climbwalk", stair.Map.uniqueID, stair.thingIDNumber, pawn.thingIDNumber)).Invoke;
            }
            yield return opt;
        }
    }

    private static IEnumerable<Gizmo> MultiStairGizmosPostfix(IEnumerable<Gizmo> gizmos, Building __instance)
    {
        bool guest = Multiplayer.InSession && !Multiplayer.IsHost;
        foreach (var gizmo in gizmos)
        {
            if (guest && gizmo is Command_Action cmd && !cmd.Disabled && cmd.action != null
                && cmd.action.Method.Name == "Descend" && __instance.Map != null)
            {
                var stair = __instance;
                cmd.action = new LocalTrigger("descendgizmo:" + stair.thingIDNumber, () =>
                    SendFloorCommand("descendnow", stair.Map.uniqueID, stair.thingIDNumber, 0)).Invoke;
            }
            yield return gizmo;
        }
    }

    private static IEnumerable<FloatMenuOption> MultiStairFloatMenuPostfix(IEnumerable<FloatMenuOption> options,
        Building __instance, Pawn selPawn)
    {
        bool guest = Multiplayer.InSession && !Multiplayer.IsHost;
        foreach (var opt in options)
        {
            if (opt == null) continue;
            if (guest && !opt.Disabled && opt.action != null && __instance.Map != null
                && selPawn != null && TowerMove.OwnsPawn(selPawn, Multiplayer.LocalPlayer))
            {
                var stair = __instance;
                var pawn = selPawn;
                opt.action = new LocalTrigger("descendwalk:" + stair.thingIDNumber, () =>
                    SendFloorCommand("descendwalk", stair.Map.uniqueID, stair.thingIDNumber, pawn.thingIDNumber)).Invoke;
            }
            yield return opt;
        }
    }

    private static void SendFloorCommand(string verb, int mapId, int buildingId, int pawnId)
    {
        string payload = $"{verb}|{mapId}|{buildingId}|{pawnId}";
        if (!Multiplayer.SendInput(FloorChannel, payload))
            ShowNotice("Не удалось отправить команду хосту.");
        else
            Log.Message(Bind.Log + $"Tower floor v10 sent slot={Multiplayer.LocalPlayer} {payload}");
    }

    internal static void RequestFloorLeave(Map map)
    {
        if (map == null || !Bind.IsTowerOrDeepFloor(map)) return;
        if (!Multiplayer.InSession || Multiplayer.IsHost)
        {
            ExecuteFloorLeave(Multiplayer.LocalPlayer, map, null);
            return;
        }
        SendFloorCommand("exitleave", map.uniqueID, 0, 0);
    }

    private static void ShowNotice(string text) =>
        Messages.Message("Башня · " + text, MessageTypeDefOf.NeutralEvent, false);

    private static void Reply(int slot, string text)
    {
        if (slot == Multiplayer.LocalPlayer) ShowNotice(text);
        else Multiplayer.SendToPlayer(slot, FloorReplyChannel, text);
    }

    private static void ReceiveFloorInput(int slot, string payload)
    {
        if (!Multiplayer.InSession || !Multiplayer.IsHost || string.IsNullOrEmpty(payload)) return;
        var parts = payload.Split('|');
        if (parts.Length != 4
            || !int.TryParse(parts[1], out int mapId)
            || !int.TryParse(parts[2], out int buildingId)
            || !int.TryParse(parts[3], out int pawnId))
            return;

        string verb = parts[0];
        Log.Message(Bind.Log + $"Tower floor v10 received slot={slot} verb={verb} map={mapId} bld={buildingId} pawn={pawnId}");

        try
        {
            Map? map = Find.Maps.FirstOrDefault(m => m.uniqueID == mapId && Bind.IsTowerOrDeepFloor(m));
            Building? building = null;
            if (buildingId > 0)
            {
                building = map?.listerThings.AllThings.OfType<Building>()
                    .FirstOrDefault(b => b.thingIDNumber == buildingId);
                if (building == null)
                {
                    building = Find.Maps.Where(Bind.IsTowerOrDeepFloor)
                        .SelectMany(m => m.listerThings.AllThings.OfType<Building>())
                        .FirstOrDefault(b => b.thingIDNumber == buildingId);
                    if (building != null) map = building.Map;
                }
            }

            if (map == null || !Bind.IsTowerOrDeepFloor(map))
            {
                Reply(slot, "Хост не нашёл этаж башни.");
                return;
            }

            if (verb == "exitleave")
            {
                ExecuteFloorLeave(slot, map, building);
                return;
            }

            if (verb is "climbnow" or "descendnow")
            {
                ExecuteStairNow(slot, map, building, verb == "climbnow");
                return;
            }

            Pawn? pawn = map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.thingIDNumber == pawnId);
            if (pawn == null || !TowerMove.OwnsPawn(pawn, slot))
            {
                Reply(slot, "Хост не нашёл пешку твоей колонии на этаже.");
                return;
            }
            if (verb == "findexit")
            {
                if (pawn.Dead || pawn.Downed || pawn.InMentalState || pawn.jobs == null || pawn.Faction?.def.isPlayer != true)
                {
                    Reply(slot, "Пешка сейчас не может идти к выходу.");
                    return;
                }
                using var scope = Multiplayer.ColonyScope(pawn.Faction);
                using var clock = TowerMove.EnterFloor(map);
                TowerMove.PrepareFloor(map, pawn);
                building = map.listerThings.AllThings.OfType<Building>()
                    .Where(b => towerExitType?.IsInstanceOfType(b) == true && b.Spawned &&
                        !b.Position.Fogged(map) && pawn.CanReach(b, PathEndMode.Touch, Danger.Deadly))
                    .OrderBy(b => b.Position.DistanceToSquared(pawn.Position)).FirstOrDefault();
                if (building == null || pendingLeaver == null)
                {
                    Reply(slot, "На этаже нет открытого доступного выхода.");
                    return;
                }
                verb = "exitwalk";
            }
            if (building == null || building.Map != map)
            {
                Reply(slot, "Хост не нашёл выход или лестницу на этаже.");
                return;
            }

            using (TowerMove.EnterFloor(map))
            using (Multiplayer.ColonyScope(pawn.Faction))
            {
                if (verb == "exitwalk" && towerExitType?.IsInstanceOfType(building) == true && pendingLeaver != null)
                {
                    if (pendingLeaver.GetValue(building) is Pawn busy && busy != pawn && busy.Spawned && busy.Map == map)
                    {
                        Reply(slot, "К выходу уже идёт другая пешка.");
                        return;
                    }
                    Pawn? pending = null;
                    OrderApproach(building, pawn, ref pending);
                    if (pending == null) { Reply(slot, "Не удалось проложить путь к выходу."); return; }
                    pendingLeaver.SetValue(building, pending);
                    requested[building.thingIDNumber] = (slot, pawn.thingIDNumber);
                    Reply(slot, "Хост принял приказ выхода.");
                }
                else if (verb == "climbwalk" && towerStairType?.IsInstanceOfType(building) == true)
                {
                    Bind.Call(building, "OrderClimb", pawn);
                }
                else if (verb == "descendwalk" && multiStairType?.IsInstanceOfType(building) == true)
                {
                    Bind.Call(building, "OrderDescend", pawn);
                }
            }
        }
        catch (Exception exception)
        {
            Log.Error(Bind.Log + $"Tower floor v10 {verb} failed: {exception}");
            Reply(slot, "Ошибка на хосте при выполнении действия на этаже.");
        }
    }

    internal static bool SlotHasPawnsOnMap(int slot, Map map)
    {
        return map.mapPawns.AllPawnsSpawned.Any(p => !p.Dead && TowerMove.OwnsPawn(p, slot));
    }

    private static Faction? FactionForSlotOnMap(int slot, Map map)
    {
        return map.mapPawns.AllPawnsSpawned
            .FirstOrDefault(p => !p.Dead && p.Faction?.IsPlayer == true && TowerMove.OwnsPawn(p, slot))?.Faction;
    }

    private static int retiringMapId = -1;

    private static MethodInfo? FindRetireMethod()
    {
        var exact = Bind.Method("IsekaiDungeons.TowerFloors", "Retire", typeof(Map), typeof(Map));
        if (exact != null) return exact;
        var floors = Bind.Type("IsekaiDungeons.TowerFloors");
        return floors?.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static)
            .FirstOrDefault(m =>
            {
                if (m.Name != "Retire") return false;
                var ps = m.GetParameters();
                return ps.Length >= 2 && ps[0].ParameterType == typeof(Map) && ps[1].ParameterType == typeof(Map);
            });
    }

    internal static void RetireFloorToWorld(Map map, int initiatorSlot)
    {
        if (map == null || map.Disposed || !Find.Maps.Contains(map)) return;
        if (retiringMapId == map.uniqueID) return;

        var retire = FindRetireMethod();
        if (retire == null)
        {
            Log.Error(Bind.Log + "TowerFloors.Retire not found; cannot evacuate tower floor.");
            return;
        }

        retiringMapId = map.uniqueID;
        Contracts.SetExitTile(map);
        Travel.BeforeFloorLeave(map, initiatorSlot);
        var faction = FactionForSlotOnMap(initiatorSlot, map)
            ?? map.mapPawns.AllPawnsSpawned.FirstOrDefault(p => !p.Dead && p.Faction?.IsPlayer == true)?.Faction;
        try
        {
            var ps = retire.GetParameters();
            var args = new object?[ps.Length];
            args[0] = map;
            args[1] = null;
            for (int i = 2; i < ps.Length; i++)
                args[i] = ps[i].HasDefaultValue ? ps[i].DefaultValue : null;

            using (TowerMove.EnterFloor(map))
            using (faction != null ? Multiplayer.ColonyScope(faction) : null)
                retire.Invoke(null, args);

            Log.Message(Bind.Log + $"Tower floor v10 retired map={map.uniqueID} initiator={initiatorSlot}");
        }
        finally
        {
            retiringMapId = -1;
            Travel.LeavePostfix();
            Contracts.ClearExitTile();
        }
    }

    private static void ExecuteFloorLeave(int slot, Map map, Building? exitBuilding)
    {
        if (!SlotHasPawnsOnMap(slot, map))
        {
            Reply(slot, "На этом этаже нет пешек твоей колонии.");
            return;
        }

        RetireFloorToWorld(map, slot);
    }

    private static void ExecuteStairNow(int slot, Map map, Building? stair, bool isTower)
    {
        if (!SlotHasPawnsOnMap(slot, map))
        {
            Reply(slot, "На этом этаже нет пешек твоей колонии.");
            return;
        }

        var expectedType = isTower ? towerStairType : multiStairType;
        stair ??= map.listerThings.AllThings.OfType<Building>()
            .FirstOrDefault(b => expectedType?.IsInstanceOfType(b) == true);
        if (stair == null)
        {
            Reply(slot, "Хост не нашёл лестницу на этаже.");
            return;
        }

        var faction = FactionForSlotOnMap(slot, map);
        using (TowerMove.EnterFloor(map))
        using (faction != null ? Multiplayer.ColonyScope(faction) : null)
        {
            if (isTower)
            {
                if (AccessTools.Property(expectedType, "FloorBeaten")?.GetValue(stair) is false)
                {
                    Reply(slot, "Лестница запечатана — этаж ещё не зачищен.");
                    return;
                }
                AccessTools.Method(expectedType, "Climb", Type.EmptyTypes)?.Invoke(stair, null);
            }
            else
            {
                if (AccessTools.Property(expectedType, "FloorBeaten")?.GetValue(stair) is false)
                {
                    Reply(slot, "Путь дальше ещё запечатан.");
                    return;
                }
                AccessTools.Method(expectedType, "Descend", Type.EmptyTypes)?.Invoke(stair, null);
            }
        }
    }

    private static bool ExitMenuPrefix(object __instance)
    {
        if (!Multiplayer.InSession || exitAction == null)
            return true;

        var exit = Bind.Get(__instance, "<>4__this") as Building;
        var pawn = Bind.Get(__instance, "selPawn") as Pawn;
        if (exit == null || pawn == null)
            return false;

        if (Multiplayer.IsHost)
            OrderTowerExit(exit, pawn);
        else if (exit.Map != null)
            SendFloorCommand("exitwalk", exit.Map.uniqueID, exit.thingIDNumber, pawn.thingIDNumber);
        return false;
    }

    private static void OrderTowerExit(Thing exit, Pawn pawn)
    {
        if (!Multiplayer.InSession || !Multiplayer.IsHost || exit is not Building building
            || pendingLeaver == null || pendingLeaver.DeclaringType != building.GetType()
            || pawn?.Faction == null)
            return;

        if (Colonies.Separate)
        {
            int player = Multiplayer.CurrentPlayer;
            if (!TowerMove.OwnsPawn(pawn, player))
                return;
        }
        else if (pawn.Faction != Faction.OfPlayer)
        {
            return;
        }

        var pending = (Pawn?)pendingLeaver.GetValue(building);
        OrderApproach(building, pawn, ref pending);
        pendingLeaver.SetValue(building, pending);
    }

    private static void Patch(Harmony harmony, string typeName, string methodName,
        Type[] parameters, string prefix, string? pendingField = null, string? finalizer = null)
    {
        var type = AccessTools.TypeByName("IsekaiDungeons." + typeName);
        var method = type?.GetMethod(methodName, AccessTools.allDeclared, null, parameters, null);
        var field = pendingField == null ? null : type?.GetField(pendingField, AccessTools.allDeclared);
        if (method == null || (pendingField != null && field?.FieldType != typeof(Pawn)))
        {
            Log.Warning($"[Isekai Dungeons Multiplayer] Movement patch skipped {typeName}.{methodName}.");
            return;
        }

        try
        {
            harmony.Patch(method, prefix: new HarmonyMethod(typeof(Movement), prefix)
                { priority = Priority.Last },
                finalizer: finalizer == null ? null : new HarmonyMethod(typeof(Movement), finalizer));
        }
        catch (Exception exception)
        {
            Log.Warning($"[Isekai Dungeons Multiplayer] Movement patch failed for {typeName}.{methodName}: {exception}");
        }
    }

    private static bool OrderClimb(Building __instance, Pawn __0, ref Pawn? ___pendingClimber)
    {
        return OrderApproach(__instance, __0, ref ___pendingClimber);
    }

    private static bool OrderDescend(Building __instance, Pawn __0, ref Pawn? ___pendingMover)
    {
        return OrderApproach(__instance, __0, ref ___pendingMover);
    }

    private static bool OrderApproach(Building stair, Pawn pawn, ref Pawn? pending)
    {
        // Let the MP sync prefix dispatch stair orders before changing jobs.
        if (!Multiplayer.InSession || !Multiplayer.IsHost)
            return true;

        var map = stair.Map;
        var faction = pawn?.Faction;
        if (map == null || pawn?.jobs == null || !pawn.Spawned || pawn.Map != map
            || pawn.Downed || pawn.InMentalState || faction?.IsPlayer != true)
            return false;

        using var colony = Multiplayer.ColonyScope(faction);
        TowerMove.PrepareFloor(map, pawn);
        if (pawn.Position.AdjacentTo8WayOrInside(stair))
        {
            pending = pawn;
            return false;
        }

        var destination = IntVec3.Invalid;
        int closest = int.MaxValue;
        bool chosenReachable = false;
        foreach (var cell in GenAdj.CellsAdjacent8Way(stair))
        {
            if (!cell.InBounds(map) || !cell.Standable(map) || cell.Fogged(map))
                continue;

            bool reachable = pawn.CanReach(cell, PathEndMode.OnCell, Danger.Deadly);
            int distance = (cell - pawn.Position).LengthHorizontalSquared;
            if (destination.IsValid && chosenReachable && !reachable)
                continue;
            if (destination.IsValid && chosenReachable == reachable && distance >= closest)
                continue;

            destination = cell;
            closest = distance;
            chosenReachable = reachable;
        }

        if (destination.IsValid && chosenReachable)
        {
            var job = JobMaker.MakeJob(JobDefOf.Goto, destination);
            job.playerForced = true;
            if (pawn.jobs.TryTakeOrderedJob(job, JobTag.Misc))
                pending = pawn;
        }

        return false;
    }

    private static void ArrivalPrefix(Caravan __0, out IDisposable? __state)
    {
        __state = null;
        if (Multiplayer.InSession && Multiplayer.IsHost && __0?.Faction is { IsPlayer: true } faction)
            __state = Multiplayer.ColonyScope(faction);
    }

    private static void ArrivalFinalizer(IDisposable? __state)
    {
        __state?.Dispose();
    }
}
