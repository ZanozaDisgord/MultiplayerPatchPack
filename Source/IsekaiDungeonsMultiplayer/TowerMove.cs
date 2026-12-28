using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RimworldMultiplayer.Api;
using Verse;
using Verse.AI;

namespace IsekaiDungeonsMultiplayer;

internal static class TowerMove
{
    static string? moveAction;
    const string InputChannel = "isekai.walk10";
    const string ReplyChannel = "isekai.walk10.reply";
    static float awaitingReplyUntil;

    static readonly FieldInfo? FormMapField = AccessTools.Field(typeof(Dialog_FormCaravan), "map");
    static readonly FieldInfo? FormReformField = AccessTools.Field(typeof(Dialog_FormCaravan), "reform");
    static readonly FieldInfo? FormPawnsTransferField = AccessTools.Field(typeof(Dialog_FormCaravan), "pawnsTransfer");
    static readonly MethodInfo? ColonyClocksEntering = Bind.Type("ColonyTogether.ColonyClocks")?.GetMethod(
        "Entering",
        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
        null, new[] { typeof(Map) }, null);

    internal static void Install(Harmony harmony)
    {
        if (Bind.Type("IsekaiDungeons.TowerFloorMapParent") == null
            || !Multiplayer.Supports(nameof(Multiplayer.ThingColony))
            || !Multiplayer.Supports(nameof(Multiplayer.ColonyScope)))
            return;

        try
        {
            Multiplayer.RegisterPlayerHandler(ReplyChannel, ShowReply);
            var status = Multiplayer.RegisterInputChannel(InputChannel, ReceiveInput);

            harmony.Patch(AccessTools.Method(typeof(Selector), "SelectorOnGUI"),
                prefix: new HarmonyMethod(typeof(TowerMove), nameof(GuestClick)) { priority = Priority.First + 400 });
            harmony.Patch(AccessTools.Method(typeof(Selector), "HandleMapClicks"),
                prefix: new HarmonyMethod(typeof(TowerMove), nameof(GuestClick)) { priority = Priority.First + 400 });
            harmony.Patch(AccessTools.Method(typeof(FormCaravanComp), nameof(FormCaravanComp.GetGizmos)),
                postfix: new HarmonyMethod(typeof(TowerMove), nameof(HideTowerReform)));

            // Block Dialog_FormCaravan ("Продолжить путь") BEFORE WindowStack.Add calls
            // PostOpen(), so neither vanilla PostOpen nor VehicleFramework's patch can
            // throw on a dungeon pocket map or disposed map.
            harmony.Patch(AccessTools.Method(typeof(WindowStack), nameof(WindowStack.Add), new[] { typeof(Window) }),
                prefix: new HarmonyMethod(typeof(TowerMove), nameof(WindowStackAddPrefix)) { priority = Priority.First });
            harmony.Patch(AccessTools.Method(typeof(Dialog_FormCaravan), nameof(Dialog_FormCaravan.DoWindowContents)),
                prefix: new HarmonyMethod(typeof(TowerMove), nameof(FormCaravanDrawPrefix)) { priority = Priority.First },
                finalizer: new HarmonyMethod(typeof(TowerMove), nameof(FormCaravanDrawFinalizer)));

            // Ensure host regions and colony scope are current before float-menu
            // providers evaluate CanReach on an async floor the host is not viewing.
            var getOptions = AccessTools.Method(typeof(FloatMenuMakerMap), nameof(FloatMenuMakerMap.GetOptions));
            if (getOptions != null)
            {
                harmony.Patch(getOptions,
                    prefix: new HarmonyMethod(typeof(TowerMove), nameof(FloatMenuPrefix)) { priority = Priority.First },
                    finalizer: new HarmonyMethod(typeof(TowerMove), nameof(FloatMenuFinalizer)));
            }

            Log.Message(Bind.Log + "Tower walk v10: " + status);
            moveAction = Multiplayer.RegisterAction(typeof(TowerMove), nameof(ReceiveOrder),
                policy: ActionPolicy.CancelNullArguments);
            if (string.IsNullOrEmpty(moveAction))
                return;

            harmony.Patch(AccessTools.Method(typeof(FloatMenuOptionProvider_DraftedMove),
                    nameof(FloatMenuOptionProvider_DraftedMove.PawnCanGoto)),
                prefix: new HarmonyMethod(typeof(TowerMove), nameof(CheckPathPrefix)),
                postfix: new HarmonyMethod(typeof(TowerMove), nameof(PawnCanGotoPostfix)),
                finalizer: new HarmonyMethod(typeof(TowerMove), nameof(CheckPathFinalizer)));
            harmony.Patch(AccessTools.Method(typeof(FloatMenuOptionProvider_DraftedMove),
                    nameof(FloatMenuOptionProvider_DraftedMove.PawnGotoAction)),
                prefix: new HarmonyMethod(typeof(TowerMove), nameof(GotoPrefix)) { priority = Priority.First });
            harmony.Patch(AccessTools.Method(typeof(FloatMenuOptionProvider_DraftedMove), "GetSingleOption"),
                postfix: new HarmonyMethod(typeof(TowerMove), nameof(GotoOptionPostfix)));
        }
        catch (Exception exception)
        {
            Log.Warning(Bind.Log + "Could not sync drafted movement on tower floors: " + exception);
        }
    }

    internal static bool IsDungeonFloor(Map? map) => Bind.IsPocketFloor(map);

    static bool InSeparateColony() => Multiplayer.InSession &&
        Multiplayer.Player(Multiplayer.CurrentPlayer) is { Colony: > 0, IsSpectator: false };

    internal static bool OwnsPawn(Pawn? pawn, int slot)
    {
        var player = Multiplayer.Player(slot);
        if (player == null || player.IsSpectator || pawn?.Faction == null) return false;
        if (player.Colony > 0 && Multiplayer.ThingColony(pawn) == player.Colony) return true;
        return Multiplayer.CanControl(slot, pawn);
    }

    static void FloatMenuPrefix(List<Pawn>? selectedPawns, out IDisposable? __state)
    {
        __state = null;
        if (!Multiplayer.InSession || !Multiplayer.IsHost || selectedPawns == null || selectedPawns.Count == 0)
            return;

        Pawn? lead = selectedPawns.FirstOrDefault(p => p is { Spawned: true, Faction.IsPlayer: true }
            && Bind.IsPocketFloor(p.Map));
        if (lead?.Map == null) return;

        PrepareFloor(lead.Map, lead);
        __state = Multiplayer.ColonyScope(lead.Faction);
    }

    static void FloatMenuFinalizer(IDisposable? __state) => __state?.Dispose();

    static void CheckPathPrefix(Pawn __0, out IDisposable? __state)
    {
        __state = null;
        if (__0 != null && IsDungeonFloor(__0.Map) && InSeparateColony()
            && OwnsPawn(__0, Multiplayer.CurrentPlayer))
        {
            if (Multiplayer.IsHost)
                PrepareFloor(__0.Map, __0);
            __state = Multiplayer.ColonyScope(__0.Faction);
        }
    }

    static void PawnCanGotoPostfix(Pawn __0, IntVec3 __1, ref AcceptanceReport __result)
    {
        if (__result.Accepted || __0?.Map is not { } map || !IsDungeonFloor(map)
            || !InSeparateColony() || !OwnsPawn(__0, Multiplayer.CurrentPlayer))
            return;
        if (CanEnter(__0, map, __1))
            __result = AcceptanceReport.WasAccepted;
    }

    static void CheckPathFinalizer(IDisposable? __state) => __state?.Dispose();

    // Send plain guest drafted movement clicks (single or multi-pawn) directly
    // to the host before Rimworld Multiplayer snapshots the float menu.
    static bool GuestClick()
    {
        var e = UnityEngine.Event.current;
        if (e == null || e.type != UnityEngine.EventType.MouseDown || e.button != 1
            || e.control || e.alt || e.command || Multiplayer.IsHost || !Multiplayer.InSession
            || Find.CurrentMap is not { } map || !IsDungeonFloor(map) || WorldRendererUtility.WorldSelected)
            return true;

        var selected = Find.Selector.SelectedObjectsListForReading;
        if (selected == null || selected.Count == 0) return true;

        var pawns = new List<Pawn>(selected.Count);
        for (int i = 0; i < selected.Count; i++)
        {
            if (selected[i] is not Pawn { Drafted: true } pawn || pawn.Map != map
                || !OwnsPawn(pawn, Multiplayer.LocalPlayer))
                return true;
            pawns.Add(pawn);
        }

        var cell = UI.MouseCell();
        if (!cell.InBounds(map)) return true;
        if (!cell.Fogged(map) && cell.GetThingList(map).Any(t => t is not Building_Door &&
            (t is Pawn || t is Building || t.def.category == ThingCategory.Item)))
            return true;

        bool queue = e.shift || KeyBindingDefOf.QueueOrder?.IsDown == true;
        SendWalkInput(pawns, map, cell, queue);
        e.Use();
        return true;
    }

    static void SendWalkInput(List<Pawn> pawns, Map map, IntVec3 cell, bool queue)
    {
        string ids = string.Join(",", pawns.Select(p => p.thingIDNumber));
        string payload = $"{map.uniqueID}|{cell.x}|{cell.z}|{(queue ? 1 : 0)}|{ids}";
        if (!Multiplayer.SendInput(InputChannel, payload))
        {
            if (moveAction != null && pawns.Count == 1)
                SubmitMove(pawns[0], map, cell, queue);
            else
                ShowReply("Не удалось отправить приказ хосту.");
        }
    }

    static void DispatchWalk(List<Pawn> pawns, Map map, IntVec3 cell)
    {
        bool queue = KeyBindingDefOf.QueueOrder?.IsDown == true;
        if (Multiplayer.IsHost)
        {
            HandleMultiMove(Multiplayer.CurrentPlayer, pawns.Select(p => p.thingIDNumber).ToArray(),
                map.uniqueID, cell.x, cell.z, queue, manual: false);
        }
        else
        {
            SendWalkInput(pawns, map, cell, queue);
        }
    }

    // Reforming a caravan on a dungeon pocket map has no valid map edge.
    static IEnumerable<Gizmo> HideTowerReform(IEnumerable<Gizmo> gizmos, FormCaravanComp __instance)
    {
        if (__instance?.parent is MapParent parent && parent.HasMap && Bind.IsPocketFloor(parent.Map))
            yield break;
        foreach (var gizmo in gizmos)
            yield return gizmo;
    }

    static bool WindowStackAddPrefix(Window? window)
    {
        if (!Multiplayer.InSession || window is not Dialog_FormCaravan dialog) return true;
        var map = FormMapField?.GetValue(dialog) as Map;
        bool reform = FormReformField?.GetValue(dialog) is true;
        if (map == null || map.Disposed || !Find.Maps.Contains(map))
        {
            Log.Warning(Bind.Log + "Blocked Dialog_FormCaravan for missing/disposed map.");
            return false;
        }
        if (Bind.IsPocketFloor(map))
        {
            if (reform && Bind.IsTowerOrDeepFloor(map))
            {
                if (!Multiplayer.IsHost)
                {
                    Log.Message(Bind.Log + $"Redirected guest Dialog_FormCaravan(reform) on map={map.uniqueID} to tower exit.");
                    Movement.RequestFloorLeave(map);
                }
                else if (Movement.SlotHasPawnsOnMap(Multiplayer.LocalPlayer, map))
                {
                    Log.Message(Bind.Log + $"Redirected host Dialog_FormCaravan(reform) on map={map.uniqueID} to tower exit.");
                    Movement.RetireFloorToWorld(map, Multiplayer.LocalPlayer);
                }
                else
                {
                    Log.Message(Bind.Log + $"Suppressed stray Dialog_FormCaravan(reform) on map={map.uniqueID}.");
                }
            }
            return false;
        }
        return true;
    }

    static bool FormCaravanDrawPrefix(Dialog_FormCaravan __instance)
    {
        if (!Multiplayer.InSession) return true;
        var map = FormMapField?.GetValue(__instance) as Map;
        var transfer = FormPawnsTransferField?.GetValue(__instance);
        if (map == null || map.Disposed || !Find.Maps.Contains(map) || Bind.IsPocketFloor(map) || transfer == null)
        {
            Log.Warning(Bind.Log + $"Closed broken Dialog_FormCaravan safely (map={map?.uniqueID ?? -1}, transfer={(transfer != null ? "ok" : "null")}).");
            __instance.Close(false);
            return false;
        }
        return true;
    }

    static Exception? FormCaravanDrawFinalizer(Dialog_FormCaravan __instance, Exception? __exception)
    {
        if (__exception == null || !Multiplayer.InSession) return __exception;
        var map = FormMapField?.GetValue(__instance) as Map;
        Log.Error(Bind.Log + $"Dialog_FormCaravan threw on map={map?.uniqueID ?? -1} ({map?.Parent?.GetType().Name ?? "none"}): {__exception}");
        __instance.Close(false);
        return null;
    }

    static bool GotoPrefix(Pawn __1, IntVec3 __2)
    {
        if (__1?.Map is not { } map || !IsDungeonFloor(map) || !InSeparateColony() || moveAction == null)
            return true;

        bool queue = KeyBindingDefOf.QueueOrder?.IsDown == true;
        if (Multiplayer.IsHost)
            HandleMultiMove(Multiplayer.CurrentPlayer, new[] { __1.thingIDNumber }, map.uniqueID, __2.x, __2.z, queue, manual: false);
        else
            SendWalkInput(new List<Pawn> { __1 }, map, __2, queue);
        return false;
    }

    static void GotoOptionPostfix(FloatMenuContext __0, ref FloatMenuOption? __result)
    {
        if (!IsDungeonFloor(__0.map) || !InSeparateColony() || moveAction == null)
            return;

        var map = __0.map;
        var cell = __0.ClickedCell;
        if (!cell.InBounds(map)) return;

        var pawns = new List<Pawn>();
        foreach (var candidate in __0.ValidSelectedPawns)
        {
            if (candidate is { Drafted: true } && candidate.Map == map && OwnsPawn(candidate, Multiplayer.CurrentPlayer))
                pawns.Add(candidate);
        }
        if (pawns.Count == 0) return;

        bool anyCanEnter = pawns.Any(p => CanEnter(p, map, cell));
        if (!anyCanEnter) return;

        // Always use one single LocalTrigger method so host and client share
        // the exact same ChoiceKey, and guests dispatch straight over InputChannel.
        string key = pawns.Count == 1 ? "walk:" + pawns[0].thingIDNumber : "walk:group:" + pawns.Count;
        var trigger = new LocalTrigger(key, () => DispatchWalk(pawns, map, cell));
        if (__result?.action != null)
        {
            __result.action = trigger.Invoke;
        }
        else
        {
            __result = new FloatMenuOption("GoHere".Translate(), trigger.Invoke)
            {
                isGoto = true,
                autoTakeable = true
            };
        }
    }

    static bool CanEnter(Pawn pawn, Map map, IntVec3 cell)
    {
        if (!cell.InBounds(map)) return false;
        if (cell.Fogged(map)) return true;
        if (cell.GetEdifice(map) is Building_Door door)
            return door.FreePassage || door.PawnCanOpen(pawn);
        return cell.Standable(map) || cell.StandableBy(map, pawn);
    }

    internal static void PrepareFloor(Map? map, Pawn? pawn = null)
    {
        if (map == null || map.Disposed) return;
        try
        {
            if (!map.regionAndRoomUpdater.Enabled)
                map.regionAndRoomUpdater.Enabled = true;
            map.regionAndRoomUpdater.TryRebuildDirtyRegionsAndRooms();
            if (pawn != null && pawn.Spawned && pawn.Map == map && pawn.Position.GetRegion(map) == null)
                map.regionAndRoomUpdater.RebuildAllRegionsAndRooms();
        }
        catch (Exception exception)
        {
            Log.Warning(Bind.Log + "Tower floor regions: " + exception.Message);
        }
    }

    // Input orders are not wrapped by Multiplayer's map scope. The floor clock
    // has to be active or the job is stamped with the wrong tick.
    internal static IDisposable EnterFloor(Map? map)
    {
        if (map == null) return new NoClock();
        try
        {
            if (ColonyClocksEntering?.Invoke(null, new object[] { map }) is IDisposable scope)
                return scope;
        }
        catch (Exception exception)
        {
            Log.Warning(Bind.Log + "Tower floor clock: " + exception.Message);
        }
        return new NoClock();
    }

    sealed class NoClock : IDisposable
    {
        public void Dispose() { }
    }

    static bool CanWalkTo(Pawn pawn, Map map, IntVec3 cell)
    {
        if (pawn.CanReach(cell, PathEndMode.OnCell, Danger.Deadly)) return true;
        return cell.GetEdifice(map) is Building_Door
            && pawn.CanReach(cell, PathEndMode.Touch, Danger.Deadly);
    }

    static void SubmitMove(Pawn pawn, Map map, IntVec3 destination, bool queue)
    {
        if (moveAction == null) return;
        if (Multiplayer.IsHost)
            ReceiveOrder(pawn.thingIDNumber, map.uniqueID, destination.x, destination.z, queue);
        else
            Multiplayer.RequestAction(moveAction, 1,
                new object[] { pawn.thingIDNumber, map.uniqueID, destination.x, destination.z, queue },
                (status, _, reason) =>
                {
                    if (status is ActionStatus.Rejected or ActionStatus.Faulted)
                        ShowReply("Приказ отклонён. " + reason);
                });
    }

    // Independent of the float menu, including when another mod consumes the right click.
    internal static void OnGUI()
    {
        if (awaitingReplyUntil > 0 && UnityEngine.Time.realtimeSinceStartup > awaitingReplyUntil)
            ShowReply("За 5 секунд хост не ответил на приказ.");

        var key = UnityEngine.Event.current;
        if (key == null || key.type != UnityEngine.EventType.KeyDown || !key.control
            || key.keyCode != UnityEngine.KeyCode.G || !Multiplayer.InSession
            || Find.CurrentMap is not { } map || !IsDungeonFloor(map) || WorldRendererUtility.WorldSelected)
            return;

        key.Use();
        if (Find.Selector.SingleSelectedThing is not Pawn pawn || pawn.Map != map)
        {
            ShowReply("Выбери одну пешку на этаже.");
            return;
        }

        var cell = UI.MouseCell();
        awaitingReplyUntil = UnityEngine.Time.realtimeSinceStartup + 5;
        if (!Multiplayer.SendInput(InputChannel, $"{map.uniqueID},{pawn.thingIDNumber},{cell.x},{cell.z}"))
            ShowReply("Не удалось отправить приказ хосту.");
    }

    static void ShowReply(string message)
    {
        awaitingReplyUntil = 0;
        Messages.Message("Isekai · " + message, MessageTypeDefOf.NeutralEvent, false);
    }

    static void ReceiveInput(int slot, string payload)
    {
        if (string.IsNullOrEmpty(payload)) return;

        if (payload.Contains('|'))
        {
            var parts = payload.Split('|');
            if (parts.Length != 5
                || !int.TryParse(parts[0], out int mapId)
                || !int.TryParse(parts[1], out int x)
                || !int.TryParse(parts[2], out int z)
                || !int.TryParse(parts[3], out int q))
                return;

            var ids = new List<int>();
            foreach (var token in parts[4].Split(',', StringSplitOptions.RemoveEmptyEntries))
            {
                if (int.TryParse(token, out int id))
                    ids.Add(id);
            }
            if (ids.Count == 0) return;
            HandleMultiMove(slot, ids.ToArray(), mapId, x, z, q != 0, manual: false);
            return;
        }

        var fields = payload.Split(',');
        bool click = fields.Length == 5 && fields[4] == "click";
        if ((!click && fields.Length != 4) || !int.TryParse(fields[0], out int legacyMapId)
            || !int.TryParse(fields[1], out int pawnId) || !int.TryParse(fields[2], out int lx)
            || !int.TryParse(fields[3], out int lz)) return;
        HandleMultiMove(slot, new[] { pawnId }, legacyMapId, lx, lz, queue: false, manual: !click);
    }

    static void ReceiveOrder(int pawnId, int mapId, int x, int z, bool queue) =>
        HandleMultiMove(Multiplayer.CurrentPlayer, new[] { pawnId }, mapId, x, z, queue, manual: false);

    static void HandleMultiMove(int slot, int[] pawnIds, int mapId, int x, int z, bool queue, bool manual)
    {
        if (!Multiplayer.InSession || !Multiplayer.IsHost || pawnIds.Length == 0) return;
        string? error = null;
        try
        {
            var destination = new IntVec3(x, 0, z);
            var map = Find.Maps.FirstOrDefault(candidate => candidate.uniqueID == mapId);
            var resolved = new List<Pawn>(pawnIds.Length);

            foreach (int pawnId in pawnIds)
            {
                var pawn = map?.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.thingIDNumber == pawnId);
                // Only stairs can redirect an order to a different floor.
                if (pawn == null && pawnIds.Length == 1 && (map == null || Bind.IsTowerOrDeepFloor(map)))
                {
                    pawn = Find.Maps.Where(Bind.IsTowerOrDeepFloor)
                        .SelectMany(candidate => candidate.mapPawns.AllPawnsSpawned)
                        .FirstOrDefault(candidate => candidate.thingIDNumber == pawnId);
                    if (pawn != null)
                    {
                        map = pawn.Map;
                    }
                }
                if (pawn != null && OwnsPawn(pawn, slot))
                    resolved.Add(pawn);
            }

            if (map == null || !IsDungeonFloor(map))
            {
                error = "Хост не нашёл карту подземелья.";
            }
            else if (resolved.Count == 0)
            {
                error = "Хост не нашёл пешку твоей колонии на этаже.";
            }
            else
            {
                var session = Current.Game.GetComponent<DungeonSession>();
                session.CancelCheck(slot);
                using (EnterFloor(map))
                {
                    if (manual && resolved.Count == 1)
                    {
                        error = null;
                    }
                    else
                    {
                        var used = new HashSet<IntVec3>();
                        int accepted = 0;
                        string? lastError = null;
                        for (int i = 0; i < resolved.Count; i++)
                        {
                            var pawn = resolved[i];
                            IntVec3 target = destination;
                            if (resolved.Count > 1 && i > 0)
                            {
                                using var scope = Multiplayer.ColonyScope(pawn.Faction);
                                PrepareFloor(map, pawn);
                                IntVec3 spread = RCellFinder.BestOrderedGotoDestNear(destination, pawn,
                                    c => !used.Contains(c) && CanEnter(pawn, map, c));
                                if (spread.IsValid && spread.InBounds(map) && CanEnter(pawn, map, spread))
                                    target = spread;
                            }
                            used.Add(target);
                            var moveError = ApplyMove(slot, pawn, map, target, queue);
                            if (moveError == null) accepted++;
                            else lastError = moveError;
                        }
                        if (accepted == 0)
                            error = lastError ?? "Не удалось выдать приказ идти.";
                    }
                }
                if (error == null && !queue)
                    session.WatchMove(slot, resolved[0], map, destination, manual);
            }
        }
        catch (Exception exception)
        {
            Log.Error(Bind.Log + "Tower walk v10: " + exception);
            error = "Ошибка хоста. Подробности в Player.log.";
        }
        if (error == null && !manual) return;
        string message = error ?? "Хост ждёт обновления этажа.";
        if (error != null)
            Log.Warning(Bind.Log + $"Tower walk v10 slot={slot} map={mapId} cell={x},{z}: {error}");
        Reply(slot, message);
    }

    internal static void Reply(int slot, string message)
    {
        if (slot == Multiplayer.LocalPlayer) ShowReply(message);
        else Multiplayer.SendToPlayer(slot, ReplyChannel, message);
    }

    internal static void ExecuteOnFloor(int slot, Pawn pawn, Map map, IntVec3 target)
    {
        try
        {
            string? error;
            using (EnterFloor(map))
                error = ApplyMove(slot, pawn, map, target, false);
            if (error != null) Current.Game.GetComponent<DungeonSession>().CancelCheck(slot);
            Reply(slot, error ?? "Задание выдано на тике этажа.");
        }
        catch (Exception exception)
        {
            Current.Game.GetComponent<DungeonSession>().CancelCheck(slot);
            Log.Error(Bind.Log + "Tower v10: " + exception);
            Reply(slot, "Ошибка при выдаче задания. Подробности в Player.log.");
        }
    }

    static string? ApplyMove(int slot, Pawn pawn, Map map, IntVec3 destination, bool queue)
    {
        if (!IsDungeonFloor(map)) return "Этаж сменился.";
        if (pawn == null || !pawn.Spawned || pawn.Map != map) return "Хост не нашёл пешку на этаже.";
        if (!OwnsPawn(pawn, slot)) return "Хост не подтвердил принадлежность пешки твоей колонии.";

        using var colony = Multiplayer.ColonyScope(pawn.Faction);
        if (pawn.jobs == null || pawn.drafter == null || pawn.Dead || pawn.Downed || pawn.InMentalState)
            return "Пешка сейчас не может принимать приказы.";
        if (!pawn.Drafted) return "Сначала мобилизуй пешку.";
        // Modded animals can be drafted without ever counting as colonists.
        if (!pawn.IsColonistPlayerControlled &&
            !(pawn.RaceProps.Animal && pawn.Faction?.IsPlayer == true && pawn.HostFaction == null))
            return "Пешка не является управляемым колонистом или животным колонии.";
        PrepareFloor(map, pawn);
        if (!CanEnter(pawn, map, destination))
            return "Хост не нашёл путь к клетке.";
        if (pawn.Position == destination) return "Пешка уже на месте.";
        var job = JobMaker.MakeJob(JobDefOf.Goto, destination);
        job.playerForced = true;
        if (!pawn.jobs.TryTakeOrderedJob(job, JobTag.DraftedOrder, queue))
            return "Игра отклонила задание идти.";
        return null;
    }
}
