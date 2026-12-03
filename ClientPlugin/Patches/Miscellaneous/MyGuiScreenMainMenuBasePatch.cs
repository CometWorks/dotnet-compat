using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.InteropServices;
using HarmonyLib;
using Sandbox.Game.Screens;
using Shared.Tools;

namespace ClientPlugin.Patches.Miscellaneous;

[HarmonyPatchCategory("Init")]
[HarmonyPatch(typeof(MyGuiScreenMainMenuBase))]
public static class MyGuiScreenMainMenuBasePatch
{
    [HarmonyTranspiler]
    [HarmonyPatch(nameof(MyGuiScreenMainMenuBase.DrawAppVersion))]
    private static IEnumerable<CodeInstruction> DrawAppVersionTranspiler(
        IEnumerable<CodeInstruction> instructions,
        MethodBase patchedMethod
    )
    {
        var il = instructions.ToList();
        il.RecordOriginalCode(patchedMethod);

        il.VerifyCodeHash(patchedMethod, "0b48c03f");

        var concatIndex = il.FindIndex(ci =>
            ci.opcode == OpCodes.Call
            && ci.operand is MethodInfo mi
            && mi.Name == "Concat"
            && mi.DeclaringType == typeof(string)
            && mi.GetParameters().Length == 2
        );

        if (concatIndex == -1)
            throw new Exception(
                "Failed to find String.Concat call in the IL code of method DrawAppVersion"
            );

        il.Insert(
            concatIndex + 1,
            new CodeInstruction(
                OpCodes.Call,
                typeof(MyGuiScreenMainMenuBasePatch).GetMethod(
                    nameof(AppendFrameworkDescription),
                    BindingFlags.Public | BindingFlags.Static,
                    null,
                    new[] { typeof(string) },
                    null
                )
            )
        );

        il.RecordPatchedCode(patchedMethod);
        return il;
    }

    public static string AppendFrameworkDescription(string text)
    {
        var os = OperatingSystem.IsLinux() ? "Linux " : "";
        return $"{text} on {os}{RuntimeInformation.FrameworkDescription}";
    }
}
