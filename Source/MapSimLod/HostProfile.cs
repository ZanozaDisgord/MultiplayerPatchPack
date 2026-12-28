using HarmonyLib;
using Verse;
using System.Reflection;
using System.Diagnostics;
using RimworldMultiplayer.Api;

namespace MapSimLod;

[HarmonyPatch]
static class HostProfile
{
    static readonly Dictionary<MethodBase,(int n,double total,double peak)> samples=new();
    static long report=Stopwatch.GetTimestamp();
    static IEnumerable<MethodBase> TargetMethods()
    {
        yield return AccessTools.Method(typeof(TickManager),"DoSingleTick");
        yield return AccessTools.Method(typeof(Map),"MapPreTick");
        yield return AccessTools.Method(typeof(Map),"MapPostTick");
        yield return AccessTools.Method(typeof(Messages),"MessagesDoGUI");
        yield return AccessTools.Method(typeof(LetterStack),"LettersOnGUI");
        yield return AccessTools.Method(typeof(MapVault),"UnloadEligible");
        yield return AccessTools.Method(typeof(MapVault),"RestoreFor");
        yield return AccessTools.Method(typeof(GameDataSaveLoader),"SaveGame");
    }

    internal static void SaveStarted(int count) =>
        Log.Message($"[HostProfile] save: {count} packed maps retained, no mass restore");
    static void Prefix(out long __state) => __state=Stopwatch.GetTimestamp();
    static void Postfix(MethodBase __originalMethod,long __state)
    {
        if(__state==0) return;
        long now=Stopwatch.GetTimestamp();
        double ms=(now-__state)*1000d/Stopwatch.Frequency;
        lock(samples){
            var s=samples.GetValueOrDefault(__originalMethod);
            samples[__originalMethod]=(s.n+1,s.total+ms,Math.Max(ms,s.peak));
            if(now-report<60L*Stopwatch.Frequency || __originalMethod.Name!="DoSingleTick") return;
            report=now;
            if(Multiplayer.InSession && Multiplayer.IsHost)
                Log.Message("[HostProfile] calls/avg-ms/max-ms "+string.Join(" ",samples.Select(p=>
                  $"{p.Key.Name}={p.Value.n}/{p.Value.total/p.Value.n:F3}/{p.Value.peak:F2}")));
            samples.Clear();
        }
    }
}
