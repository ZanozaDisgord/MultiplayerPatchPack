using HarmonyLib;
using RimWorld;
using Verse;
using MP=RimworldMultiplayer.Api.Multiplayer;
using System.Reflection.Emit;
using System.Reflection;
using System.Diagnostics;

namespace MapSimLod;

internal static class PersonalEvents
{
    const string Channel="lod.personal4";
    static readonly Dictionary<(int,string,string),long> recent=new();
    static bool replay;
    static readonly Dictionary<Letter,int> owners=new();
    static int ownerTick=int.MinValue;
    static int LetterOwner(Letter letter)
    {
        int now=Find.TickManager.TicksGame;
        if(now<ownerTick || (long)now-ownerTick>=120){owners.Clear();ownerTick=now;}
        if(!owners.TryGetValue(letter,out int id))owners[letter]=id=Owner(letter.lookTargets);
        return id;
    }
    internal static void Reset(){recent.Clear();owners.Clear();ownerTick=int.MinValue;}

    internal static void Install(Harmony h)
    {
        MP.RegisterPlayerHandler(Channel,Receive);
        h.Patch(AccessTools.Method(typeof(Messages),"Message",new[]{typeof(Message),typeof(bool)}),
            prefix:new HarmonyMethod(typeof(PersonalEvents),nameof(Filter)){priority=Priority.First});
        h.Patch(AccessTools.Method(typeof(LetterStack),"ReceiveLetter",new[]{typeof(Letter),typeof(string),typeof(int),typeof(bool)}),
            prefix:new HarmonyMethod(typeof(PersonalEvents),nameof(Silence)));
        h.Patch(AccessTools.Method(typeof(LetterStack),"LettersOnGUI"),
            transpiler:new HarmonyMethod(typeof(PersonalEvents),nameof(View)));
    }

    static int Owner(LookTargets? targets)
    {
        if(targets?.targets==null) return 0;
        int owner=0;
        foreach(var t in targets.targets)
        {
            var thing=t.Thing;
            int id=0;
            if(thing?.Faction?.IsPlayer==true) id=MP.ThingColony(thing);
            else if(t.Map is { } map && map.ParentFaction?.IsPlayer==true && !map.IsPocketMap)
                id=map.mapPawns.AllPawnsSpawned.Where(p=>p.Faction==map.ParentFaction)
                    .Select(p=>MP.ThingColony(p)).FirstOrDefault(n=>n>0);
            else if(t.WorldObject is RimWorld.Planet.Caravan caravan)
                id=caravan.PawnsListForReading.Where(p=>p.Faction==caravan.Faction).Select(p=>MP.ThingColony(p)).FirstOrDefault(n=>n>0);
            if(id<=0 || (owner!=0 && owner!=id)) return 0;
            owner=id;
        }
        return owner;
    }

    internal static bool OtherColony(int owner,int local,bool spectator) =>
        !spectator && owner>0 && local>0 && owner!=local;

    static bool Foreign(int owner)
    {
        if(owner<=0) return false;
        var me=MP.Player(MP.LocalPlayer);
        return me!=null && OtherColony(owner,me.Colony,me.IsSpectator);
    }

    static void Receive(string payload)
    {
        if(MP.IsHost || string.IsNullOrEmpty(payload)) return;
        int cut=payload.IndexOf('|');
        if(cut<=0) return;
        var def=DefDatabase<MessageTypeDef>.GetNamedSilentFail(payload[..cut]);
        if(def==null) return;
        try { replay=true; Messages.Message(payload[(cut+1)..],def,true); }
        finally { replay=false; }
    }

    static bool Filter(Message __0)
    {
        if(replay || MapSnapshot.Restoring || MapSnapshot.Capturing || !MP.InSession || __0?.def==null || __0.quest!=null || string.IsNullOrEmpty(__0.text)) return true;
        int owner=Owner(__0.lookTargets);
        if(owner<=0) return true;
        if(!MP.IsHost) return !Foreign(owner);
        var recipients=MP.Players.Where(p=>p.Connected && !p.IsSpectator && p.Colony==owner).ToList();
        if(recipients.Count==0) return true; // Keep events for offline colonies in the shared archive.
        var key=(owner,__0.def.defName,__0.text);
        long now=Stopwatch.GetTimestamp();
        if(__0.def==MessageTypeDefOf.NeutralEvent || __0.def==MessageTypeDefOf.PositiveEvent)
        {
            if(recent.TryGetValue(key,out var last) && now-last<2L*Stopwatch.Frequency) return false;
            if(recent.Count>=256) recent.Clear();
            recent[key]=now;
        }
        if(!Foreign(owner)) return true;
        foreach(var player in recipients)
            if(!MP.SendToPlayer(player.Slot,Channel,__0.def.defName+"|"+__0.text)) return true;
        return false;
    }

    static bool Hidden(Letter l) => l is StandardLetter {quest:null} && l.GetType()==typeof(StandardLetter)
        && Foreign(LetterOwner(l));
    static void Silence(Letter __0,ref bool __3)
    {
        if(__0!=null && MP.InSession && Hidden(__0)) __3=false;
    }

    // Only the rendered list changes. The authoritative archive and quest choices stay intact.
    static List<Letter> Visible(LetterStack stack)
    {
        var all=stack.LettersListForReading;
        if(!MP.InSession || all.Count==0) return all;
        var me=MP.Player(MP.LocalPlayer);
        if(me==null || me.IsSpectator || me.Colony<=0) return all;
        List<Letter>? view=null;
        for(int i=0;i<all.Count;i++){
            var l=all[i];
            if(l is StandardLetter {quest:null} && l.GetType()==typeof(StandardLetter) &&
                OtherColony(LetterOwner(l),me.Colony,me.IsSpectator))
                view??=all.GetRange(0,i);
            else view?.Add(l);
        }
        return view??all;
    }

    static IEnumerable<CodeInstruction> View(IEnumerable<CodeInstruction> instructions,ILGenerator generator)
    {
        var list=generator.DeclareLocal(typeof(List<Letter>));
        yield return new CodeInstruction(OpCodes.Ldarg_0);
        yield return new CodeInstruction(OpCodes.Call,AccessTools.Method(typeof(PersonalEvents),nameof(Visible)));
        yield return new CodeInstruction(OpCodes.Stloc,list);
        var field=AccessTools.Field(typeof(LetterStack),"letters");
        foreach(var i in instructions){
            if(i.LoadsField(field)){
                yield return new CodeInstruction(OpCodes.Pop).MoveLabelsFrom(i);
                yield return new CodeInstruction(OpCodes.Ldloc,list);
            } else yield return i;
        }
    }
}
