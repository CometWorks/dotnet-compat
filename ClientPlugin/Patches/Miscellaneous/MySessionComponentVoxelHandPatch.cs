using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using Sandbox.Game.SessionComponents;
using Shared.Tools;

namespace ClientPlugin.Patches.Miscellaneous;

[HarmonyPatchCategory("Finish")]
[HarmonyPatch(typeof(MySessionComponentVoxelHand), "LoadSavedBrushSettings")]
public static class MySessionComponentVoxelHandPatch
{
    [HarmonyPrepare]
    private static bool Prepare() => Environment.Version.Major >= 11;

    [HarmonyTranspiler]
    private static IEnumerable<CodeInstruction> LoadSavedBrushSettingsTranspiler(
        IEnumerable<CodeInstruction> instructions
    )
    {
        var il = instructions.ToList();
        var setMaterial = AccessTools.Method(
            typeof(MySessionComponentVoxelHand),
            "SetMaterial",
            [typeof(byte), typeof(bool)]
        );
        var calls = il.FindAllIndex(ci => ci.Calls(setMaterial));
        if (calls.Count != 1)
            throw new InvalidOperationException("Expected one call to SetMaterial");

        var i = calls[0];
        if (
            i < 4
            || il[i - 4].opcode != OpCodes.Ldc_R4
            || !Equals(il[i - 4].operand, 1f)
            || il[i - 3].opcode != OpCodes.Sub
            || il[i - 2].opcode != OpCodes.Conv_U1
            || il[i - 1].opcode != OpCodes.Ldc_I4_1
        )
            throw new InvalidOperationException("Expected SetMaterial((byte)(value - 1f), true)");

        // The saved material index can be zero. SetMaterial increments its byte
        // argument, so restoring zero requires passing 255. .NET 11 saturates
        // a direct float-to-byte cast at zero. Narrow via int, as on .NET 10.
        il[i - 2].opcode = OpCodes.Conv_I4;
        il.Insert(i - 1, new CodeInstruction(OpCodes.Conv_U1));

        return il;
    }
}
