using Verse;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using HarmonyLib;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using MP=RimworldMultiplayer.Api.Multiplayer;

namespace MapSimLod;

static class GuestView
{
    static FrameWindow stats=new();
    static readonly ConditionalWeakTable<Map,object> seen=new();
    static Mode mode;
    static bool open,guest,disabled;
    static long last,measured,logged;
    static int frames;
    static string summary="";
    static int prefetchId=-1;
    static readonly double[] times=new double[6];

    internal static void Reset()
    {
        stats=new();seen.Clear();mode=Mode.Diagnostics;open=guest=disabled=false;
        last=measured=logged=frames=0;summary="";prefetchId=-1;Array.Clear(times);
    }

    internal static void FailSafe(){mode=Mode.Diagnostics;seen.Clear();}
    internal static bool FullRefresh(Map map)
    {
        bool again=seen.TryGetValue(map,out _);
        if(!again)seen.Add(map,new object());
        last=0;
        return FrameWindow.NeedFull(mode,guest,again,map.IsPocketMap,false);
    }

    internal static void Frame()
    {
        if(disabled)return;
        try{
            long now=Stopwatch.GetTimestamp();
            if(measured==0 || now-measured>=Stopwatch.Frequency){
                guest=MP.InSession && !MP.IsHost;
                if(!guest && WorldRendererUtility.WorldSelected && Find.WorldSelector?.SingleSelectedObject is MapParent parent && parent.ID!=prefetchId){
                    prefetchId=parent.ID;MapVault.Prefetch(parent.ID);
                }
                if(measured!=0 && frames>0){
                    double interval=Stopwatch.GetElapsedTime(measured,now).TotalSeconds;
                    stats.Measure(Math.Min(interval,1.1),guest && mode==Mode.Balance);
                    summary=$"{mode}   FPS {stats.Fps:F0}   p95 {stats.P95:F1}   p99 {stats.P99:F1} ms"+
                        $"\n>50 ms {stats.Slow}   >100 ms {stats.VerySlow}   Maps {Find.Maps.Count}   Cache hits {WarmCache.Hits}"+
                        $"\nMap {times[0]/frames:F2}   Background {times[1]/frames:F2}   Dynamic {times[2]/frames:F2} ms"+
                        $"\nFlecks {times[3]/frames:F2}   UI {times[4]/frames:F2}   Snapshot {times[5]/frames:F2} ms";
                    if(guest && mode!=Mode.Quality && now-logged>60L*Stopwatch.Frequency){
                        logged=now;Log.Message("[GuestProfile] "+summary.Replace('\n',' '));
                    }
                }
                measured=now;frames=0;Array.Clear(times);
            }
            if(!open && (!guest || mode==Mode.Quality)){last=0;return;}
            if(LongEventHandler.AnyEventNowOrWaiting){last=0;return;}
            if(last!=0 && now>last)stats.Sample(Stopwatch.GetElapsedTime(last,now).TotalMilliseconds);
            last=now;frames++;
        }catch(Exception e){Reset();disabled=true;Log.Warning("[GuestProfile] "+e.Message);}
    }

    internal static void Panel()
    {
        var e=Event.current;
        if(e==null || disabled)return;
        if(e.type==EventType.KeyDown && e.control && e.shift && e.keyCode==KeyCode.F10){
            open=!open;e.Use();
        }
        if(!open)return;
        var rect=new Rect(12,86,504,156);
        Widgets.DrawWindowBackground(rect);
        Widgets.Label(new Rect(22,92,486,100),summary);
        if(guest && Widgets.ButtonText(new Rect(22,194,225,36),"Режим: "+mode)){
            mode=(Mode)(((int)mode+1)%4);stats=new();seen.Clear();
        }
        if(Widgets.ButtonText(new Rect(256,194,248,36),"Перерисовать карту") && Find.CurrentMap is Map map && !WorldRendererUtility.WorldSelected){
            try{
                map.mapDrawer.RegenerateEverythingNow();
                foreach(var pawn in map.mapPawns.AllPawnsSpawned)pawn.Drawer?.renderer?.SetAllGraphicsDirty();
            }catch(Exception ex){FailSafe();Log.Warning("[GuestProfile] refresh: "+ex.Message);}
        }
        if(rect.Contains(e.mousePosition) && e.isMouse)e.Use();
    }

    internal static void Install(Harmony h)
    {
        void Hook(Type t,string name,string prefix,string? post=null)
        {
            h.Patch(AccessTools.Method(t,name),prefix:new HarmonyMethod(typeof(GuestView),prefix),
                postfix:post==null?null:new HarmonyMethod(typeof(GuestView),post));
        }
        Hook(typeof(Map),"MapUpdate",nameof(Start),nameof(End));
        Hook(typeof(DynamicDrawManager),"DrawDynamicThings",nameof(Start),nameof(End));
        Hook(typeof(FleckManager),"FleckManagerDraw",nameof(Start),nameof(End));
        Hook(typeof(Messages),"MessagesDoGUI",nameof(Start),nameof(End));
        Hook(typeof(LetterStack),"LettersOnGUI",nameof(Start),nameof(End));
        Hook(typeof(MapVault),"ReceivePart",nameof(Start),nameof(End));
        Hook(typeof(WeatherOverlayDualPanner),"DrawOverlay",nameof(Weather));
    }
    static void Start(out long __state)=>__state=(guest && mode!=Mode.Quality) || open ? Stopwatch.GetTimestamp():0;
    static void End(object? __instance,System.Reflection.MethodBase __originalMethod,long __state)
    {
        if(__state==0)return;
        int i=__originalMethod.Name switch{
            "MapUpdate"=>ReferenceEquals(__instance,Find.CurrentMap)?0:1,
            "DrawDynamicThings"=>2,"FleckManagerDraw"=>3,"ReceivePart"=>5,_=>4};
        times[i]+=Stopwatch.GetElapsedTime(__state).TotalMilliseconds;
    }

    static bool Weather(WeatherOverlayDualPanner __instance)
    {
        if(!guest || !FrameWindow.Lite(mode,stats.Reduced))return true;
        var type=__instance.GetType();
        return type!=typeof(WeatherOverlay_Rain) && type!=typeof(WeatherOverlay_SnowGentle);
    }
}
