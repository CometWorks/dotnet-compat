using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace Shared.Tools;

public static class PatchCategoryHelpers
{
    // Like Harmony.PatchCategory, but a patch class that fails does not stop the rest from
    // being applied. A game update that changes one patched method then breaks only that
    // patch. The failures are rethrown together at the end, so the loader still reports them.
    public static void PatchCategoryEach(this Harmony harmony, Assembly assembly, string category)
    {
        var failures = new List<Exception>();

        foreach (
            var type in AccessTools
                .GetTypesFromAssembly(assembly)
                .Where(t => t.GetCustomAttribute<HarmonyPatchCategory>()?.info.category == category)
        )
        {
            try
            {
                harmony.CreateClassProcessor(type).Patch();
            }
            catch (Exception e)
            {
                failures.Add(new Exception($"Failed to apply {type.FullName}", e));
            }
        }

        if (failures.Count != 0)
            throw new AggregateException(
                $"DotNetCompat: {failures.Count} patch class(es) failed in category {category}, the others are applied",
                failures
            );
    }
}
