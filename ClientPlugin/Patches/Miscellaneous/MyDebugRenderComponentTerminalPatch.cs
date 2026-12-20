using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using Sandbox.Game.Components;
using Shared.Tools;

namespace ClientPlugin.Patches.Miscellaneous;

[HarmonyPatchCategory("Finish")]
[HarmonyPatch(
    typeof(MyDebugRenderComponentTerminal),
    nameof(MyDebugRenderComponentTerminal.DebugDraw)
)]
public static class MyDebugRenderComponentTerminalPatch
{
    [HarmonyPrepare]
    private static bool Prepare() => Environment.Version.Major >= 11;

    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> DebugDrawTranspiler(
        IEnumerable<CodeInstruction> instructions
    )
    {
        var il = instructions.ToList();
        var conversions = il.FindAllIndex(ci => ci.opcode == OpCodes.Conv_U1);
        if (conversions.Count != 1)
            throw new InvalidOperationException("Expected one byte conversion in DebugDraw");

        var i = conversions[0];
        if (
            i < 3
            || il[i - 3].opcode != OpCodes.Sub
            || il[i - 2].opcode != OpCodes.Ldc_R8
            || !Equals(il[i - 2].operand, 12.75)
            || il[i - 1].opcode != OpCodes.Mul
        )
            throw new InvalidOperationException(
                "Expected byte conversion of (15 - distance) * 12.75"
            );

        // Between 15 and 35 meters, the negative alpha calculation wraps into
        // the byte range on .NET 10. Saturation on .NET 11 makes every label
        // in that distance range invisible. Preserve the old narrowing.
        il[i].opcode = OpCodes.Conv_I4;
        il.Insert(i + 1, new CodeInstruction(OpCodes.Conv_U1));

        return il;
    }
}
