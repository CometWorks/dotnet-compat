using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using ClientPlugin.Patches.Audio;
using ClientPlugin.Patches.Miscellaneous;
using HarmonyLib;
using Shared.Patches.CrashReporting;
using Shared.Tools;

namespace CodeHashTests;

// Applies DotNetCompat's hash-checked Harmony transpilers to the installed game's methods, the
// way Pulsar does, so a game update that changes one of them fails here first.
//
//   alone:         only DotNetCompat patches the methods
//   prefix-first:  another plugin's bool prefix is on each method first, like the
//                  Hide Version String plugin's on DrawAppVersion (SE-2165)
//   prefix-after:  the same prefix is added after DotNetCompat's transpilers
//
// Every mode also checks that PatchCategoryEach applies the other patch classes of a category
// when one of them fails, and still reports the failure.
//
// Prints PASS or FAIL lines and exits with 0 only if every check passed. Run each mode in its
// own process, a patched method stays patched. Pass the game's Bin64 folder as the second
// argument if it is not the default Steam location on Linux.
internal static class Program
{
    private static int failures;

    private static void Check(bool condition, string what, string detail = "")
    {
        Console.WriteLine(
            $"{(condition ? "PASS" : "FAIL")} {what}{(detail == "" ? "" : " :: " + detail)}"
        );
        if (!condition)
            failures++;
    }

    private static int Main(string[] args)
    {
        var mode = args.FirstOrDefault() ?? "alone";
        if (mode != "alone" && mode != "prefix-first" && mode != "prefix-after")
        {
            Console.WriteLine("Usage: CodeHashTests alone|prefix-first|prefix-after [Bin64]");
            return 2;
        }

        var bin64 =
            args.Skip(1).FirstOrDefault()
            ?? Path.Combine(
                Environment.GetEnvironmentVariable("HOME") ?? "",
                ".steam/steam/steamapps/common/SpaceEngineers/Bin64"
            );
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            var path = Path.Combine(bin64, name.Name + ".dll");
            return File.Exists(path)
                ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path)
                : null;
        };

        CheckPatchCategoryEach();

        // Game types are only touched past this point, after the resolver is in place
        Run(mode);

        Console.WriteLine(failures == 0 ? "ALL PASS" : $"{failures} FAILED");
        return failures == 0 ? 0 : 1;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Run(string mode)
    {
        Type[] patches =
        [
            typeof(MyGuiScreenMainMenuBasePatch),
            typeof(MyPlatformAudioPatch),
            typeof(MyXAudio2Patch),
            typeof(MyInitializerPatch),
        ];

        var dotNetCompat = new Harmony("DotNetCompat");
        var otherPlugin = new Harmony("OtherPlugin");
        var prefix = new HarmonyMethod(typeof(Program), nameof(SkipOriginal));

        foreach (var patch in patches)
        {
            var processor = dotNetCompat.CreateClassProcessor(patch);
            var original = PatchTarget(patch);

            if (mode == "prefix-first")
                otherPlugin.Patch(original, prefix: prefix);

            Check(Try(() => processor.Patch()), $"{patch.Name} patches {original.Name}");

            if (mode == "prefix-after")
                Check(
                    Try(() => otherPlugin.Patch(original, prefix: prefix)),
                    $"a prefix can follow {patch.Name} on {original.Name}"
                );

            Check(
                Harmony
                    .GetPatchInfo(original)
                    ?.Transpilers.Any(p => p.PatchMethod.DeclaringType == patch) == true,
                $"{patch.Name} transpiler is registered"
            );
        }
    }

    private static void CheckPatchCategoryEach()
    {
        Exception error = null;
        try
        {
            new Harmony("Isolation").PatchCategoryEach(typeof(Program).Assembly, "Isolation");
        }
        catch (Exception e)
        {
            error = e;
        }

        Check(
            error is AggregateException { InnerExceptions.Count: 1 } ae
                && ae.InnerExceptions[0].Message.Contains(nameof(FailingPatch)),
            "PatchCategoryEach reports the failing patch class",
            error?.Message ?? "no exception"
        );
        Check(Answer() == 42, "PatchCategoryEach applies the patch classes after a failing one");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static int Answer() => 0;

    private static MethodBase PatchTarget(Type patch)
    {
        var type = patch.GetCustomAttribute<HarmonyPatch>().info.declaringType;
        var name = patch
            .GetMethods(BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)
            .Select(m => m.GetCustomAttribute<HarmonyPatch>()?.info.methodName)
            .First(n => n != null);
        return AccessTools.Method(type, name);
    }

    private static bool Try(Action action)
    {
        try
        {
            action();
            return true;
        }
        catch (Exception e)
        {
            Console.WriteLine("  " + e.GetBaseException().Message);
            return false;
        }
    }

    private static bool SkipOriginal() => false;
}

// Patch classes for CheckPatchCategoryEach. Harmony visits types in metadata order, so the
// failing one comes first.
[HarmonyPatchCategory("Isolation")]
[HarmonyPatch(typeof(Program), nameof(Program.Answer))]
internal static class FailingPatch
{
    private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> _) =>
        throw new Exception("Detected code change");
}

[HarmonyPatchCategory("Isolation")]
[HarmonyPatch(typeof(Program), nameof(Program.Answer))]
internal static class WorkingPatch
{
    private static bool Prefix(ref int __result)
    {
        __result = 42;
        return false;
    }
}
