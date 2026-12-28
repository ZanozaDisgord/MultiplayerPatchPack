using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using UnityEngine;
using Verse;

namespace ManaOdysseyClockFix;

internal static class ManaPatches
{
    static Type? castType;
    static FieldInfo? manaAtField;
    static FieldInfo? manaTickField;
    static PropertyInfo? maxManaProperty;
    static PropertyInfo? regenProperty;
    static bool pendingLoadRepair;

    internal static void Install(Harmony harmony)
    {
        castType = AccessTools.TypeByName("ManaOdyssey.CompManaCast");
        if (castType == null)
        {
            Log.Error(Startup.Log + "ManaOdyssey.CompManaCast was not found.");
            return;
        }

        manaAtField = AccessTools.Field(castType, "manaAt");
        manaTickField = AccessTools.Field(castType, "manaTick");
        maxManaProperty = AccessTools.Property(castType, "MaxMana");
        regenProperty = AccessTools.Property(castType, "RegenPerSecond");
        if (manaAtField == null || manaTickField == null || maxManaProperty == null || regenProperty == null)
        {
            Log.Error(Startup.Log + "CompManaCast mana fields were not found.");
            return;
        }

        PatchPrefix(harmony, "get_Mana", nameof(ManaPrefix));
        PatchPrefix(harmony, "SetMana", nameof(SetManaPrefix));
        PatchTranspiler(harmony, "CooldownLeft");
        PatchTranspiler(harmony, "StartCooldown");
        PatchTranspiler(harmony, "Hasten");
        PatchExpose(harmony);
        PatchGameInit(harmony);
        PatchTick(harmony);
        Log.Message(Startup.Log + "Mana clock patches installed.");
    }

    static void PatchPrefix(Harmony harmony, string method, string prefix)
    {
        var target = AccessTools.Method(castType, method);
        if (target == null)
        {
            Log.Error(Startup.Log + "Missing CompManaCast." + method);
            return;
        }
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(ManaPatches), prefix));
    }

    static void PatchTranspiler(Harmony harmony, string method)
    {
        var target = AccessTools.Method(castType, method);
        if (target == null)
        {
            Log.Error(Startup.Log + "Missing CompManaCast." + method);
            return;
        }
        harmony.Patch(target, transpiler: new HarmonyMethod(typeof(ManaPatches), nameof(UsePawnClock)));
    }

    static void PatchExpose(Harmony harmony)
    {
        var target = AccessTools.Method(castType, "PostExposeData");
        if (target == null)
        {
            Log.Error(Startup.Log + "Missing CompManaCast.PostExposeData");
            return;
        }
        harmony.Patch(
            target,
            transpiler: new HarmonyMethod(typeof(ManaPatches), nameof(UsePawnClock)),
            postfix: new HarmonyMethod(typeof(ManaPatches), nameof(AfterExpose)));
    }

    static void PatchGameInit(Harmony harmony)
    {
        var target = AccessTools.Method(typeof(Game), nameof(Game.FinalizeInit));
        if (target == null)
        {
            Log.Error(Startup.Log + "Missing Game.FinalizeInit");
            return;
        }
        harmony.Patch(target, postfix: new HarmonyMethod(typeof(ManaPatches), nameof(AfterGameInit)));
    }

    static bool ManaPrefix(ThingComp __instance, ref float __result)
    {
        __result = Read(__instance);
        return false;
    }

    static bool SetManaPrefix(ThingComp __instance, float value)
    {
        float max = MaxMana(__instance);
        manaAtField!.SetValue(__instance, Mathf.Clamp(value, 0f, max));
        manaTickField!.SetValue(__instance, ManaClock.Now(__instance));
        return false;
    }

    static void AfterExpose(ThingComp __instance)
    {
        if (Scribe.mode == LoadSaveMode.PostLoadInit)
            LiftNegative(__instance);
    }

    static void PatchTick(Harmony harmony)
    {
        var target = AccessTools.Method(typeof(TickManager), nameof(TickManager.DoSingleTick));
        if (target == null)
        {
            Log.Error(Startup.Log + "Missing TickManager.DoSingleTick");
            return;
        }
        harmony.Patch(target, postfix: new HarmonyMethod(typeof(ManaPatches), nameof(AfterTick)));
    }

    static void AfterGameInit()
    {
        pendingLoadRepair = true;
        RepairAll();
    }

    static void AfterTick()
    {
        if (!pendingLoadRepair) return;
        RepairAll();
    }

    internal static void RepairAll()
    {
        if (Current.Game == null) return;
        int lifted = 0;
        int rebased = 0;
        int waiting = 0;

        foreach (Map map in Find.Maps)
        {
            if (map?.mapPawns == null) continue;
            foreach (Pawn pawn in map.mapPawns.AllPawns)
                Count(RepairPawn(pawn), ref lifted, ref rebased, ref waiting);
        }

        if (Find.WorldPawns != null)
        {
            foreach (Pawn pawn in Find.WorldPawns.AllPawnsAliveOrDead)
                Count(RepairPawn(pawn), ref lifted, ref rebased, ref waiting);
        }

        if (Find.WorldObjects != null)
        {
            foreach (Caravan caravan in Find.WorldObjects.Caravans)
            {
                if (caravan?.PawnsListForReading == null) continue;
                foreach (Pawn pawn in caravan.PawnsListForReading)
                    Count(RepairPawn(pawn), ref lifted, ref rebased, ref waiting);
            }
        }

        if (waiting == 0) pendingLoadRepair = false;
        if (lifted > 0 || rebased > 0)
            Log.Message(Startup.Log + $"Repaired mana pools: lifted {lifted} negative, rebased {rebased} clocks.");
    }

    static void Count(RepairResult result, ref int lifted, ref int rebased, ref int waiting)
    {
        if (result == RepairResult.Lifted) lifted++;
        else if (result == RepairResult.Rebased) rebased++;
        else if (result == RepairResult.Waiting) waiting++;
    }

    static RepairResult RepairPawn(Pawn? pawn)
    {
        if (pawn == null || castType == null) return RepairResult.None;
        ThingComp? comp = pawn.AllComps?.FirstOrDefault(c => c != null && castType.IsInstanceOfType(c));
        if (comp == null) return RepairResult.None;
        if (!ManaClock.ClockReady(comp)) return RepairResult.Waiting;
        return Repair(comp);
    }

    static float Read(ThingComp comp)
    {
        if (pendingLoadRepair) Repair(comp);
        else LiftNegative(comp);

        float max = MaxMana(comp);
        float manaAt = ManaAt(comp);
        if (pendingLoadRepair && ManaTick(comp) != ManaClock.Now(comp))
            return Mathf.Clamp(manaAt, 0f, max);
        if (manaAt >= max) return max;

        int now = ManaClock.Now(comp);
        int manaTick = ManaTick(comp);
        if (now < manaTick)
        {
            manaTickField!.SetValue(comp, now);
            manaTick = now;
        }

        int elapsed = now - manaTick;
        if (elapsed < 0) elapsed = 0;
        float mana = manaAt + Regen(comp) * elapsed / 60f;
        return Mathf.Clamp(mana, 0f, max);
    }

    static void LiftNegative(ThingComp comp)
    {
        if (ManaAt(comp) >= 0f) return;
        manaAtField!.SetValue(comp, 0f);
        manaTickField!.SetValue(comp, ManaClock.Now(comp));
    }

    static RepairResult Repair(ThingComp comp)
    {
        if (!ManaClock.ClockReady(comp)) return RepairResult.None;

        float manaAt = ManaAt(comp);
        int manaTick = ManaTick(comp);
        int now = ManaClock.Now(comp);
        bool lifted = manaAt < 0f;
        bool rebased = manaTick != now;
        if (!lifted && !rebased) return RepairResult.None;

        if (lifted) manaAt = 0f;
        float max = MaxMana(comp);
        if (max > 0f && manaAt > max && manaAt < float.MaxValue / 2f) manaAt = max;
        manaAtField!.SetValue(comp, manaAt);
        manaTickField!.SetValue(comp, now);
        return lifted ? RepairResult.Lifted : RepairResult.Rebased;
    }

    static float ManaAt(ThingComp comp) => manaAtField!.GetValue(comp) is float value ? value : 0f;

    static int ManaTick(ThingComp comp) => manaTickField!.GetValue(comp) is int value ? value : 0;

    static float MaxMana(ThingComp comp) => maxManaProperty!.GetValue(comp) is float value ? value : 0f;

    static float Regen(ThingComp comp) => regenProperty!.GetValue(comp) is float value ? value : 0f;

    static IEnumerable<CodeInstruction> UsePawnClock(IEnumerable<CodeInstruction> instructions)
    {
        var findTick = AccessTools.PropertyGetter(typeof(Find), nameof(Find.TickManager));
        var ticksGame = AccessTools.PropertyGetter(typeof(TickManager), nameof(TickManager.TicksGame));
        var now = AccessTools.Method(typeof(ManaClock), nameof(ManaClock.NowFromComp));
        var code = instructions.ToList();
        int replaced = 0;

        for (int i = 0; i < code.Count - 1; i++)
        {
            if (!code[i].Calls(findTick) || !code[i + 1].Calls(ticksGame)) continue;

            var load = new CodeInstruction(OpCodes.Ldarg_0).MoveLabelsFrom(code[i]).MoveBlocksFrom(code[i]);
            var call = new CodeInstruction(OpCodes.Call, now).MoveLabelsFrom(code[i + 1]).MoveBlocksFrom(code[i + 1]);
            code[i] = load;
            code[i + 1] = call;
            replaced++;
        }

        if (replaced == 0)
            throw new InvalidOperationException("No TickManager.TicksGame read found to replace.");
        return code;
    }

    enum RepairResult
    {
        None,
        Lifted,
        Rebased,
        Waiting,
    }
}
