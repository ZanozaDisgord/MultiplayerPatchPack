using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;
using MP=RimworldMultiplayer.Api.Multiplayer;

namespace MapSimLod;

[HarmonyPatch(typeof(ColonistBarColonistDrawer),nameof(ColonistBarColonistDrawer.HandleClicks))]
static class PortraitJump
{
    static void Prefix(Rect __0,Pawn __1)
    {
        var e=Event.current;
        if(e==null || e.type!=EventType.MouseDown || e.button!=0 || e.shift || e.control || e.alt ||
            __1==null || !Mouse.IsOver(__0) || !MP.InSession) return;
        // A portrait can still reference the instance from the previous snapshot.
        int id=__1.thingIDNumber;
        if(id<=0) return;
        foreach(var map in Find.Maps)
        {
            if(map.Disposed) continue;
            var pawn=map.mapPawns.AllPawnsSpawned.FirstOrDefault(p=>p.thingIDNumber==id);
            if(pawn==null) continue;
            if(!MP.CanControl(MP.LocalPlayer,pawn)) return;
            if(!pawn.Spawned || pawn.Map!=map || !pawn.Position.InBounds(map) ||
                !map.thingGrid.ThingsListAtFast(pawn.Position).Contains(pawn))
            {
                e.Use();
                Find.ColonistBar.MarkColonistsDirty();
                Messages.Message("Позиция пешки ещё не синхронизирована.",MessageTypeDefOf.NeutralEvent,false);
                return;
            }
            e.Use();
            CameraJumper.TryHideWorld();
            if(Find.CurrentMap!=map) Current.Game.CurrentMap=map;
            if(Find.CurrentMap!=map) return;
            Find.Selector.ClearSelection();
            Find.Selector.Select(pawn);
            Find.CameraDriver.JumpToCurrentMapLoc(pawn.Position);
            return;
        }
        foreach(var caravan in Find.WorldObjects.Caravans)
        {
            var pawn=caravan.PawnsListForReading.FirstOrDefault(p=>p.thingIDNumber==id);
            if(pawn==null || !MP.CanControl(MP.LocalPlayer,pawn)) continue;
            e.Use();
            CameraJumper.TryJumpAndSelect(caravan);
            return;
        }
    }
}
