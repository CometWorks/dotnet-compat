using System;
using System.Collections.Generic;
using HarmonyLib;

namespace Shared.Patches.Miscellaneous;

[HarmonyPatchCategory("Finish")]
[HarmonyPatch(
    typeof(System.DelegateExtensions),
    nameof(System.DelegateExtensions.GetInvocationList)
)]
public static class DelegateExtensionsPatch
{
    [HarmonyPrepare]
    private static bool Prepare() => Environment.Version.Major >= 11;

    [HarmonyPrefix]
    private static bool GetInvocationListPrefix(MulticastDelegate __0, List<Delegate> __1)
    {
        // CoreCLR 11 removed MulticastDelegate's private _invocationList and
        // _invocationCount fields. Use the public, allocation-free enumerator.
        foreach (var callback in Delegate.EnumerateInvocationList(__0))
            __1.Add(callback);

        return false;
    }
}
