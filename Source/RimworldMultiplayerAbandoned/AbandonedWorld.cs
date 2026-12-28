using RimWorld.Planet;
using Verse;

namespace RimworldMultiplayerAbandoned;

public class AbandonedWorld : WorldComponent
{
    public AbandonedWorld(World world) : base(world)
    {
    }

    readonly RuinTravel travel = new();
    int retryFrames, retryTicks;

    public override void WorldComponentUpdate()
    {
        if (retryFrames > 0) { retryFrames--; return; }
        try { travel.Update(); }
        catch (Exception e) { retryFrames = 120; travel.Invalidate(); Log.Warning(Startup.Log + "Travel refresh: " + e); }
    }

    int untilCleanup = 600;

    public override void WorldComponentTick()
    {
        if (retryTicks > 0) retryTicks--;
        else
        {
            try { travel.Tick(); }
            catch (Exception e) { retryTicks = 120; Log.Warning(Startup.Log + "Travel tick: " + e); }
        }
        if (--untilCleanup > 0) return;
        untilCleanup = 60000;
        try { IdeoCleanup.Run(); }
        catch (Exception e) { Log.Warning(Startup.Log + "Ideology cleanup stopped: " + e); }
    }

    public override void ExposeData()
    {
        base.ExposeData();
        travel.ExposeData();
        Scribe_Values.Look(ref AbandonedSettings.AllowEnter, "allowEnterAbandonedColonies", true);
    }
}


