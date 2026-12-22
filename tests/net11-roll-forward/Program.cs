using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using ClientPlugin.Patches.Miscellaneous;
using ClientPlugin.Rewriter;
using HarmonyLib;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Sandbox.Game.Components;
using Sandbox.Game.SessionComponents;
using Shared.Patches.Miscellaneous;
using VRage.Scripting;

if (args.Length != 1)
    throw new ArgumentException("Usage: Net11RollForwardTests <Bin64>");

var bin64 = Path.GetFullPath(args[0]);
AssemblyLoadContext.Default.Resolving += (_, name) =>
{
    var path = Path.Combine(bin64, name.Name + ".dll");
    return File.Exists(path) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
};

Console.WriteLine($"Runtime: {Environment.Version}");
Run();
Console.WriteLine("PASS .NET roll-forward compatibility");

[MethodImpl(MethodImplOptions.NoInlining)]
static void Run()
{
    CheckNarrowing();
    var harmony = new Harmony("DotNetCompat.Net11Tests");
    var invocationList = AccessTools.Method(typeof(System.DelegateExtensions), "GetInvocationList");
    var loadBrush = AccessTools.Method(
        typeof(MySessionComponentVoxelHand),
        "LoadSavedBrushSettings"
    );
    var debugDraw = AccessTools.Method(typeof(MyDebugRenderComponentTerminal), "DebugDraw");

    // The patches must apply on both .NET 10 and .NET 11.
    harmony.CreateClassProcessor(typeof(DelegateExtensionsPatch)).Patch();
    harmony.CreateClassProcessor(typeof(MySessionComponentVoxelHandPatch)).Patch();
    harmony.CreateClassProcessor(typeof(MyDebugRenderComponentTerminalPatch)).Patch();
    Check(Harmony.GetPatchInfo(invocationList)?.Prefixes.Count > 0, "delegate patch registered");
    Check(Harmony.GetPatchInfo(loadBrush)?.Transpilers.Count > 0, "voxel hand patch registered");
    Check(
        Harmony.GetPatchInfo(debugDraw)?.Transpilers.Count > 0,
        "debug terminal label patch registered"
    );

    Action first = () => { };
    Action second = () => { };
    var callbacks = new List<Delegate> { second };
    invocationList.Invoke(null, new object[] { first, callbacks });
    invocationList.Invoke(null, new object[] { first + second + first, callbacks });
    Check(
        callbacks.SequenceEqual(new Delegate[] { second, first, first, second, first }),
        "invocation order, duplicates and append behavior"
    );
    try
    {
        invocationList.Invoke(null, new object[] { null, callbacks });
        throw new InvalidOperationException("null delegate should be rejected");
    }
    catch (TargetInvocationException e) when (e.InnerException is TargetException) { }

    // Execute the conversion from the actual game's patched IL without setting
    // up the voxel-hand UI or loading a world. The final increment belongs to
    // SetMaterial, and restoring each saved material index must round-trip.
    var instructions = PatchProcessor.GetCurrentInstructions(loadBrush);
    var setMaterial = AccessTools.Method(
        typeof(MySessionComponentVoxelHand),
        "SetMaterial",
        [typeof(byte), typeof(bool)]
    );
    var call = instructions.FindIndex(ci => ci.Calls(setMaterial));
    var start = instructions.FindIndex(ci => ci.opcode == OpCodes.Ldc_R4 && Equals(ci.operand, 1f));
    Check(start >= 0 && call > start, "found saved material conversion");
    var convert = new DynamicMethod("ConvertMaterial", typeof(byte), [typeof(float)]);
    var il = convert.GetILGenerator();
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(OpCodes.Ldc_R4, 1f);
    for (var i = start + 1; i < call - 1; i++)
        il.Emit(instructions[i].opcode);
    il.Emit(OpCodes.Ret);
    var materialArgument = convert.CreateDelegate<Func<float, byte>>();
    for (var i = 0; i <= byte.MaxValue; i++)
        Check(unchecked((byte)(materialArgument(i) + 1)) == i, $"material index {i} round-trips");

    // Check the alpha calculation over the debug label's fading distance range.
    instructions = PatchProcessor.GetCurrentInstructions(debugDraw);
    var scale = instructions.FindIndex(ci =>
        ci.opcode == OpCodes.Ldc_R8 && Equals(ci.operand, 12.75)
    );
    var narrow = instructions.FindIndex(scale + 1, ci => ci.opcode == OpCodes.Conv_U1);
    Check(scale >= 3 && narrow > scale, "found terminal label alpha conversion");
    convert = new DynamicMethod("ConvertAlpha", typeof(byte), [typeof(double)]);
    il = convert.GetILGenerator();
    il.Emit(OpCodes.Ldc_R8, (double)instructions[scale - 3].operand);
    il.Emit(OpCodes.Ldarg_0);
    il.Emit(instructions[scale - 1].opcode);
    il.Emit(OpCodes.Ldc_R8, (double)instructions[scale].operand);
    for (var i = scale + 1; i <= narrow; i++)
        il.Emit(instructions[i].opcode);
    il.Emit(OpCodes.Ret);
    var alpha = convert.CreateDelegate<Func<double, byte>>();
    foreach (var distance in new[] { 15.0, 15.1, 16.0, 25.0, 34.9, 35.0 })
        Check(
            alpha(distance) == unchecked((byte)(int)((15.0 - distance) * 12.75)),
            $"terminal label alpha at {distance}m"
        );
}

static void CheckNarrowing()
{
    const string source = """
        public static class Probe
        {
            public static bool Run(double x)
            {
                foreach (byte b in new[] { x })
                    if (b != 255) return false;

                double y = x;
                var pair = (System.ValueTuple<byte, short>)
                    new System.ValueTuple<double, double>(y++, y++ + 65578);
                if (pair.Item1 != 255 || pair.Item2 != 42 || y != 1) return false;

                try
                {
                    checked { foreach (byte b in new[] { x }) return false; }
                }
                catch (System.OverflowException) { return (byte)x == 255; }
                return false;
            }
        }
        """;
    var compilation = CSharpCompilation.Create(
        "Probe",
        [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp6))],
        [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)],
        new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
    );
    foreach (var target in new[] { MyApiTarget.Mod, MyApiTarget.Ingame })
    {
        using var stream = new MemoryStream();
        var result = CompilationRewriter.Rewrite(compilation, target).Emit(stream);
        Check(result.Success, string.Join("\n", result.Diagnostics));
        var probe = Assembly.Load(stream.ToArray()).GetType("Probe").GetMethod("Run");
        Check((bool)probe.Invoke(null, [-1d]), $"{target} floating-point narrowing");
    }
}

static void Check(bool success, string message)
{
    if (!success)
        throw new InvalidOperationException(message);
}
