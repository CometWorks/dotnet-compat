using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;

namespace Shared.Patches.Miscellaneous;

[HarmonyPatchCategory("Finish")]
[HarmonyPatch(
    typeof(System.DelegateExtensions),
    nameof(System.DelegateExtensions.GetInvocationList)
)]
public static class DelegateExtensionsPatch
{
    [HarmonyPrefix]
    private static bool GetInvocationListPrefix(MulticastDelegate __0, List<Delegate> __1)
    {
        // The game's reflection-based implementation rejected a null delegate.
        // Preserve that behavior when using the public enumerator.
        if (__0 is null)
            throw new TargetException("Non-static field requires a target.");

        // CoreCLR 11 removed MulticastDelegate's private _invocationList and
        // _invocationCount fields. Use the public, allocation-free enumerator.
        foreach (var callback in Delegate.EnumerateInvocationList(__0))
            __1.Add(callback);

        return false;
    }
}
