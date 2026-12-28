using Verse;
using RimWorld;
using RimWorld.Planet;
using HarmonyLib;
using UnityEngine;
using ManaOdyssey.Core;
using ManaOdyssey.Hud;
using MP = RimworldMultiplayer.Api.Multiplayer;

namespace ManaOdysseyClockFix;

internal static class MageMenu
{
    const string LearnChannel="mana.learn2", ResultChannel="mana.result2";
    


    internal static void Install(Harmony h)
    {
        if (!MP.Available) return;
        MP.RegisterInputChannel(LearnChannel, Receive);
        MP.RegisterPlayerHandler(ResultChannel, Notice);
        h.Patch(AccessTools.Method(typeof(CompManaCore),nameof(CompManaCore.Learn)),
            prefix:new HarmonyMethod(typeof(MageMenu),nameof(Learn)));
        PatchTree(h);
    }

    internal static void PatchTree(Harmony h)
    {
        var t=typeof(Window_MagicTree);
        h.Patch(AccessTools.DeclaredMethod(t,"PreOpen"),prefix:new HarmonyMethod(typeof(MageMenu),nameof(Quick)),transpiler:new HarmonyMethod(typeof(MageMenu),nameof(Clock)));
        h.Patch(AccessTools.DeclaredMethod(t,"WindowUpdate"),
            transpiler:new HarmonyMethod(typeof(MageMenu),nameof(Clock)),
            prefix:new HarmonyMethod(typeof(MageMenu),nameof(Mark)));
        h.Patch(AccessTools.DeclaredMethod(t,"DoWindowContents"),prefix:new HarmonyMethod(typeof(MageMenu),nameof(EnsureUpdate)));
    }

    static readonly System.Diagnostics.Stopwatch timer=System.Diagnostics.Stopwatch.StartNew();
    static float Seconds()=> MP.InSession ? (float)timer.Elapsed.TotalSeconds : RealTime.LastRealTime;
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Window_MagicTree,Frame> frames=new();
    sealed class Frame { internal bool Updated; }

    // Use the mod's own quick-open layout and skip the camera flight.
    static void Quick(ref bool ___quick,Window_MagicTree __instance)
    {
        if(!MP.InSession) return;
        ___quick=true;
        frames.GetOrCreateValue(__instance).Updated=false;
    }

    static IEnumerable<CodeInstruction> Clock(IEnumerable<CodeInstruction> instructions)
    {
        bool found=false;
        foreach(var i in instructions){
            if(i.operand is System.Reflection.MemberInfo m && m.DeclaringType==typeof(RealTime) && (m.Name=="get_LastRealTime" || m.Name=="LastRealTime")){
                found=true;
                yield return new CodeInstruction(System.Reflection.Emit.OpCodes.Call,AccessTools.Method(typeof(MageMenu),nameof(Seconds))).MoveLabelsFrom(i).MoveBlocksFrom(i);
            } else yield return i;
        }
        if(!found) throw new InvalidOperationException("Mana tree clock missing");
    }

    static void Mark(Window_MagicTree __instance) => frames.GetOrCreateValue(__instance).Updated=true;
    static void EnsureUpdate(Window_MagicTree __instance)
    {
        if(Event.current?.type!=EventType.Repaint || !MP.InSession) return;
        var state=frames.GetOrCreateValue(__instance);
        if(!state.Updated) __instance.WindowUpdate();
        state.Updated=false;
    }

    static void Notice(string text) => Messages.Message(text, MessageTypeDefOf.NeutralEvent,false);

    static bool Own(Pawn p,int slot)
    {
        if (p.Dead || p.Faction?.IsPlayer != true || p.IsPrisoner || p.GetComp<CompManaCore>()==null) return false;
        var player=MP.Player(slot);
        if (player==null || player.IsSpectator || !player.Connected) return false;
        int colony=MP.ThingColony(p);
        return colony>0 ? colony==player.Colony : MP.CanControl(slot,p);
    }

    static IEnumerable<Pawn> Candidates() => Find.Maps.SelectMany(m=>m.mapPawns.AllPawnsSpawned)
        .Concat(Find.WorldObjects.Caravans.SelectMany(c=>c.PawnsListForReading)).Distinct();

    static bool Learn(CompManaCore __instance,MagicTree __0,MagicTree.Node __1,ref bool __result)
    {
        if(!MP.InSession || MP.IsHost) return true;
        __result=false;
        if(__instance.parent is Pawn p && Own(p,MP.LocalPlayer) && __0!=null && __1!=null)
        {
            var payload=$"{p.thingIDNumber}|{__0.affinity}|{__0.nodes.IndexOf(__1)}|{__instance.SpellPoints}|{__1.id}";
            if(!MP.SendInput(LearnChannel,payload)) Notice("Не удалось отправить запрос хосту.");
        }
        return false;
    }

    static void Receive(int slot,string payload)
    {
        if(!MP.InSession || !MP.IsHost || string.IsNullOrEmpty(payload) || payload.Length>512) return;
        var x=payload.Split('|');
        if(x.Length!=5 || !int.TryParse(x[0],out int id) || !int.TryParse(x[2],out int i) || !int.TryParse(x[3],out int points)) return;
        var p=Candidates().FirstOrDefault(p=>p.thingIDNumber==id);
        bool ok=false;
        if(p!=null && Own(p,slot))
        {
            using var scope=MP.ColonyScope(p.Faction);
            using var personal=MP.MessagesFor(slot);
            var core=p.GetComp<CompManaCore>();
            if(core.IsMage && core.SpellPoints==points && (x[1]=="Mana" || core.AttunedAffinities.Contains(x[1]))){
                var tree=MagicTree.For(x[1]);
                if(tree!=null && (uint)i<(uint)tree.nodes.Count && (tree.nodes[i].id??"")==x[4])
                    ok=core.Learn(tree,tree.nodes[i]);
            }
        }
        MP.SendToPlayer(slot,ResultChannel,ok?"Навык изучен.":"Хост отклонил запрос. Проверьте владельца, очки и условия навыка.");
    }
}
