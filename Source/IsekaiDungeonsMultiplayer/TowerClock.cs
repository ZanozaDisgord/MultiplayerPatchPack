using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Verse;

namespace IsekaiDungeonsMultiplayer;

internal static class TowerClock
{
    static Type? dungeonParent;

    internal static void Install(Harmony harmony)
    {
        try
        {
            dungeonParent = Bind.Type("IsekaiDungeons.DungeonMapParent");
            var clocks = Bind.Type("ColonyTogether.ColonyClocks");
            var clock = Bind.Type("ColonyTogether.MapClock");
            if (dungeonParent == null || clocks == null || clock == null)
            {
                Bind.WarnMissing("DungeonMapParent / ColonyClocks / MapClock");
                return;
            }

            var ready = AccessTools.DeclaredMethod(clocks, "MapReady", new[] { typeof(Map), clock });
            if (ready == null || !ready.IsStatic)
            {
                Bind.WarnMissing("ColonyClocks.MapReady(Map, MapClock)");
                return;
            }

            var lookup = AccessTools.DeclaredMethod(clocks, "Of", new[] { typeof(Map) });
            if (lookup == null || !lookup.IsStatic || lookup.ReturnType != clock)
            {
                Bind.WarnMissing("ColonyClocks.Of(Map)");
                return;
            }
            // Registration, tick dispatch and Entering(map) must use the same clock.
            var patch = new HarmonyMethod(typeof(TowerClock), nameof(UseTowerClock));
            harmony.Patch(ready, transpiler: patch);
            try { harmony.Patch(lookup, transpiler: patch); }
            catch
            {
                harmony.Unpatch(ready, HarmonyPatchType.Transpiler, harmony.Id);
                throw;
            }
            Log.Message(Bind.Log + "Tower v10 async clock hook installed.");
        }
        catch (Exception exception)
        {
            Log.Error(Bind.Log + "Tower v10 async clock hook failed: " + exception);
        }
    }

    // Change the pocket check in MapReady and Of(Map). MapReady still checks host/async mode,
    // preserves loaded ticks and transfers registered things to its own tick lists.
    static IEnumerable<CodeInstruction> UseTowerClock(IEnumerable<CodeInstruction> instructions)
    {
        var code = instructions.ToList();
        var getter = AccessTools.PropertyGetter(typeof(Map), nameof(Map.IsPocketMap));
        var reads = code.Where(i => i.Calls(getter)).ToArray();
        if (reads.Length == 0)
            throw new InvalidOperationException("Unexpected clock pocket-map check count: " + reads.Length);

        // Of also checks the source map. Leave that second check untouched.
        reads[0].opcode = OpCodes.Call;
        reads[0].operand = AccessTools.Method(typeof(TowerClock), nameof(UseParentClock));
        return code;
    }

    static bool UseParentClock(Map map)
    {
        if (!map.IsPocketMap) return false;
        return !Bind.IsPocketFloor(map);
    }
}
