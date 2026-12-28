using RimWorld;
using RimWorld.Planet;
using RimworldMultiplayer.Api;
using UnityEngine;
using Verse;

namespace IsekaiDungeonsMultiplayer;

internal static class TowerParty
{
    const string Channel = "isekai.party8";
    const string Notice = "isekai.party8.notice";
    static bool show;

    internal static void Register()
    {
        Multiplayer.RegisterPlayerHandler(Notice, Feedback);
        Multiplayer.RegisterInputChannel(Channel, Handle);
    }

    static void Feedback(string text) => Messages.Message("Башня · " + text, MessageTypeDefOf.NeutralEvent, false);

    static void Tell(int slot, string message)
    {
        if (Multiplayer.LocalPlayer == slot) Feedback(message);
        else Multiplayer.SendToPlayer(slot, Notice, message);
    }

    internal static void NotifyColony(int colony, string message)
    {
        foreach (var player in Multiplayer.Players.Where(p => p.Colony == colony && !p.IsSpectator))
            Tell(player.Slot, message);
    }

    internal static void Draw()
    {
        var key = Event.current;
        if (!Expeditions.Installed || key == null) return;
        if (key.type == EventType.KeyDown && key.control && key.keyCode == KeyCode.T && Multiplayer.InSession)
        {
            show = !show;
            key.Use();
        }
        if (!show || !Multiplayer.InSession) return;
        var player = Multiplayer.Player(Multiplayer.LocalPlayer);
        if (player == null || player.IsSpectator || player.Colony <= 0) return;
        var caravan = WorldRendererUtility.WorldSelected ? Find.WorldSelector.SingleSelectedObject as Caravan : null;
        var pawn = !WorldRendererUtility.WorldSelected ? Find.Selector.SingleSelectedThing as Pawn : null;
        bool inside = pawn != null && Expeditions.Tower(pawn.Map);
        var others = Multiplayer.Players.Where(p => p.Connected && !p.IsSpectator && p.Colony > 0
            && p.Colony != player.Colony).GroupBy(p => p.Colony).Select(group => group.First()).ToList();
        float left = (UI.screenWidth - 420) / 2f;
        float top = 100;
        var rect = new Rect(left, top, 420, 144 + others.Count * 36);
        Widgets.DrawWindowBackground(rect);
        Widgets.Label(new Rect(left + 12, top + 8, 320, 30), "Башня богов · Ctrl+T");
        if (Widgets.ButtonText(new Rect(left + 375, top + 6, 35, 28), "×")) show = false;
        top += 42;
        void Button(string label, string request)
        {
            if (Widgets.ButtonText(new Rect(left + 12, top, 396, 32), label))
            {
                if (!Multiplayer.SendInput(Channel, request)) Feedback("Хост не получил запрос.");
                show = false;
            }
            top += 36;
        }

        if (caravan != null)
        {
            Button("Отдельный поход с 1 этажа", $"solo,{caravan.ID},0");
            foreach (var other in others)
                Button($"Принять приглашение от {other.Name}", $"join,{caravan.ID},{other.Colony}");
            Widgets.Label(new Rect(left + 12, top, 396, 62), "При совместном походе переходы и выход общие. Прогресс хранится у пригласившей колонии.");
        }
        else if (inside)
        {
            foreach (var other in others)
                Button($"Пригласить {other.Name} на этот этаж", $"invite,{pawn!.thingIDNumber},{other.Colony}");
            Button("Отозвать приглашение", $"cancel,{pawn!.thingIDNumber},0");
            Widgets.Label(new Rect(left + 12, top, 396, 60), "Приглашение действует до смены этажа. В группе могут быть две колонии.");
        }
        else Widgets.Label(new Rect(left + 12, top, 396, 72), "Выбери свой караван на карте мира или свою пешку внутри башни.");
        if (rect.Contains(key.mousePosition) && key.isMouse) key.Use();
    }

    internal static WorldObject? Tower => Bind.CallStatic("IsekaiDungeons.TowerFloors", "get_Tower") as WorldObject;

    internal static bool Available => Tower?.Spawned == true &&
        Bind.Get(Bind.CallStatic("IsekaiDungeons.TowerComponent", "get_Get"), "summitClaimed") is false;

    internal static bool Owns(Caravan caravan, int colony) => caravan.Faction?.IsPlayer == true &&
        caravan.PawnsListForReading.Any(p => p.Faction == caravan.Faction && Multiplayer.ThingColony(p) == colony);

    static void Handle(int slot, string payload)
    {
        if (!Multiplayer.IsHost || !Expeditions.Installed || !Colonies.Separate) return;
        var sender = Multiplayer.Player(slot);
        if (sender == null || sender.IsSpectator || sender.Colony <= 0) return;
        var parts = payload.Split(',');
        if (parts.Length != 3 || !int.TryParse(parts[1], out int id) || !int.TryParse(parts[2], out int other)) return;
        if (!Available) { Tell(slot, "Башня закрыта."); return; }

        if (parts[0] is "invite" or "cancel")
        {
            var pawn = Find.Maps.Where(Expeditions.Tower).SelectMany(m => m.mapPawns.AllPawnsSpawned)
                .FirstOrDefault(p => p.thingIDNumber == id);
            if (pawn?.Faction == null || Multiplayer.ThingColony(pawn) != sender.Colony) return;
            var run = Expeditions.State.OnMap(pawn.Map);
            if (run == null || run.owner != pawn.Faction.loadID || run.guest >= 0)
            {
                Tell(slot, "Приглашать может владелец этажа без гостя.");
                return;
            }
            if (parts[0] == "cancel")
            {
                run.invited = 0;
                Expeditions.SyncState();
                Tell(slot, "Приглашение отозвано.");
                return;
            }
            var recipients = Multiplayer.Players.Where(p => p.Colony == other && p.Connected && !p.IsSpectator).ToList();
            if (other <= 0 || other == sender.Colony || recipients.Count == 0) return;
            run.invited = other;
            run.leader = sender.Colony;
            Expeditions.SyncState();
            foreach (var recipient in recipients)
                Tell(recipient.Slot, $"{sender.Name} приглашает на этаж {Expeditions.FloorNumber(pawn.Map)}. Выбери караван и нажми Ctrl+T.");
            Tell(slot, "Приглашение отправлено. Дождись каравана на этом этаже.");
            return;
        }

        if (parts[0] is not ("solo" or "join")) return;
        var caravan = Find.WorldObjects.Caravans.FirstOrDefault(c => c.ID == id);
        if (caravan == null || !Owns(caravan, sender.Colony)) { Tell(slot, "Выбери свой караван."); return; }
        using var scope = Multiplayer.ColonyScope(caravan.Faction);
        if (Expeditions.Floor(Expeditions.State.ForCaravan(caravan).mapId) != null)
        {
            Tell(slot, "Твоя колония уже в башне.");
            return;
        }
        var tower = Tower!;
        CaravanArrivalAction action;
        if (parts[0] == "solo")
        {
            var type = Bind.Type("IsekaiDungeons.CaravanArrivalAction_EnterTower")!;
            action = (CaravanArrivalAction)Activator.CreateInstance(type, tower, 1)!;
        }
        else
        {
            var run = Expeditions.State.Invitation(other, sender.Colony);
            if (run == null) { Tell(slot, "Активного приглашения от этой колонии нет."); return; }
            action = new JoinTower(run.mapId, other, sender.Colony);
        }
        caravan.pather.StartPath(tower.Tile, action, repathImmediately: true);
    }
}

public sealed class JoinTower : CaravanArrivalAction
{
    int mapId;
    int leader;
    int guest;
    public JoinTower() { }
    internal JoinTower(int mapId, int leader, int guest)
    {
        this.mapId = mapId;
        this.leader = leader;
        this.guest = guest;
    }
    public override string Label => "Присоединиться к походу";
    public override string ReportString => "Идёт к Башне богов";
    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref mapId, "mapId");
        Scribe_Values.Look(ref leader, "leader");
        Scribe_Values.Look(ref guest, "guest");
    }

    public override FloatMenuAcceptanceReport StillValid(Caravan caravan, PlanetTile destinationTile)
    {
        var valid = base.StillValid(caravan, destinationTile);
        if (!valid) return valid;
        if (!Multiplayer.IsHost) return valid;
        if (!TowerParty.Available || TowerParty.Tower!.Tile != destinationTile ||
            Expeditions.State.Invitation(leader, guest)?.mapId != mapId || !TowerParty.Owns(caravan, guest) ||
            Expeditions.Floor(Expeditions.State.ForCaravan(caravan).mapId) != null)
            return FloatMenuAcceptanceReport.WasRejected;
        return valid;
    }

    public override void Arrived(Caravan caravan)
    {
        if (!Multiplayer.IsHost) return;
        if (!StillValid(caravan, caravan.Tile))
        {
            TowerParty.NotifyColony(guest, "Приглашение уже не действует. Караван остался у башни.");
            return;
        }
        var run = Expeditions.State.Invitation(leader, guest)!;
        var floor = Expeditions.Floor(mapId)!;
        var anchor = Travel.Arrival(floor);
        using var scope = Multiplayer.ColonyScope(caravan.Faction);
        var cell = LandingCell(floor, anchor, 6);
        if (!cell.IsValid)
        {
            TowerParty.NotifyColony(guest, "На этаже нет свободной клетки у входа. Караван остался у башни.");
            return;
        }
        int faction = caravan.Faction.loadID;
        CaravanEnterMapUtility.Enter(caravan, floor, _ =>
        {
            var landing = LandingCell(floor, cell, 4);
            return landing.IsValid ? landing : cell;
        }, CaravanDropInventoryMode.DoNotDrop, draftColonists: true);
        run.guest = faction;
        run.invited = 0;
        Expeditions.SyncState();
        foreach (var player in Multiplayer.Players.Where(p => p.Colony == guest && !p.IsSpectator))
            Multiplayer.SendToPlayer(player.Slot, Travel.Channel, $"{mapId},{cell.x},{cell.z}");
    }

    static IntVec3 LandingCell(Map floor, IntVec3 anchor, int radius)
    {
        var cell = CellFinder.RandomClosewalkCellNear(anchor, floor, radius,
            c => c.Standable(floor) && !c.Fogged(floor));
        if (cell.IsValid && cell.InBounds(floor) && cell.Standable(floor) && !cell.Fogged(floor))
            return cell;
        cell = CellFinder.StandableCellNear(anchor, floor, 20);
        if (cell.IsValid && cell.InBounds(floor) && cell.Standable(floor) && !cell.Fogged(floor))
            return cell;
        return IntVec3.Invalid;
    }
}
