using System.Reflection.Emit;
using EdB.PrepareCarefully;
using HarmonyLib;

namespace PrepareCarefullyPresetMp;

public static class PresetRelationships
{
    public static void Install(Harmony harmony)
    {
        harmony.Patch(
            AccessTools.Method(typeof(PresetLoaderV5), "LoadRelationships"),
            transpiler: new HarmonyMethod(typeof(PresetRelationships), nameof(IncludeTemporaryPawns)));
    }

    static IEnumerable<CodeInstruction> IncludeTemporaryPawns(IEnumerable<CodeInstruction> instructions)
    {
        var getter = AccessTools.PropertyGetter(typeof(Customizations), nameof(Customizations.AllPawns));
        var replacement = AccessTools.Method(typeof(PresetRelationships), nameof(RelationshipPawns));
        var code = instructions.ToList();
        var calls = code.Where(instruction => instruction.Calls(getter)).ToArray();
        if (calls.Length != 1)
            throw new InvalidOperationException("Expected one preset relationship pawn lookup.");
        calls[0].opcode = OpCodes.Call;
        calls[0].operand = replacement;
        return code;
    }

    static IEnumerable<CustomizedPawn> RelationshipPawns(Customizations customizations) =>
        customizations.TemporaryPawns.Concat(customizations.AllPawns);
}
