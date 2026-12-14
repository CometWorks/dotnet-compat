using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace WhitelistParityTests;

// DotNetCompat replaces MySpaceGameDefaultIlChecker.AllowDefaultNamespaces with its own copy of
// the whitelist (AllowDefaultNamespacesPrefix). A type or member the game whitelists but the copy
// leaves out gets mods rejected on .NET 10 only, like TypeCode in DIS-0171.
//
// Reads both method bodies with Cecil and checks that every type (ldtoken) and member name
// (ldstr) the game's method whitelists is also in the copy, apart from the known .NET 10
// differences below. Prints PASS or FAIL lines and exits with 0 only if every check passed.
//
//   dotnet run -- <Bin64 folder> <DotNetCompat.dll>
internal static class Program
{
    // Left out of the copy on purpose, each covered on .NET 10 another way.
    private static readonly Dictionary<string, string> KnownDifferences = new()
    {
        // Only names its namespace for AllowNamespaceOfTypes; HashSet<> names the same one.
        ["System.Collections.Generic.IEnumerator`1"] = "namespace covered by HashSet<>",
        // Only names its namespace; ConcurrentBag<> names the same one.
        ["System.Collections.Concurrent.ConcurrentDictionary`2"] =
            "namespace covered by ConcurrentBag<>",
        // RuntimeType has no op_Inequality on .NET 10, GetMethod would return null.
        ["op_Inequality"] = "not a RuntimeType method on .NET 10",
    };

    private static int Main(string[] args)
    {
        if (args.Length != 2)
        {
            Console.Error.WriteLine(
                "Usage: WhitelistParityTests <Bin64 folder> <DotNetCompat.dll>"
            );
            return 2;
        }

        var vanilla = Whitelisted(
            Path.Combine(args[0], "SpaceEngineers.Game.dll"),
            "SpaceEngineers.Game.MySpaceGameDefaultIlChecker",
            "AllowDefaultNamespaces"
        );
        var patched = Whitelisted(
            args[1],
            "Shared.Patches.Scripting.MySpaceGameDefaultIlCheckerPatch",
            "AllowDefaultNamespacesPrefix"
        );

        var failed = 0;
        foreach (var name in vanilla.OrderBy(n => n, StringComparer.Ordinal))
        {
            if (patched.Contains(name))
                continue;
            if (KnownDifferences.TryGetValue(name, out var reason))
            {
                Console.WriteLine($"SKIP {name}: {reason}");
                continue;
            }
            Console.WriteLine($"FAIL {name}: whitelisted by the game, missing from the patch");
            failed++;
        }

        // Guard against a vacuous pass, like reading the wrong method.
        if (vanilla.Count < 100)
        {
            Console.WriteLine($"FAIL read only {vanilla.Count} names from the game's method");
            failed++;
        }

        Console.WriteLine(
            failed == 0
                ? $"PASS all {vanilla.Count} names the game whitelists are in the patch"
                : $"FAIL {failed} missing"
        );
        return failed == 0 ? 0 : 1;
    }

    // Types (ldtoken) and member names (ldstr) a whitelist method passes to the batch.
    private static HashSet<string> Whitelisted(
        string assemblyPath,
        string typeName,
        string methodName
    )
    {
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(assemblyPath)));
        using var module = ModuleDefinition.ReadModule(
            assemblyPath,
            new ReaderParameters { AssemblyResolver = resolver }
        );
        var type =
            module.GetType(typeName)
            ?? throw new InvalidOperationException($"{typeName} not found");
        var method =
            type.Methods.SingleOrDefault(m => m.Name == methodName)
            ?? throw new InvalidOperationException($"{typeName}.{methodName} not found");

        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var instruction in method.Body.Instructions)
        {
            switch (instruction.Operand)
            {
                case TypeReference t when instruction.OpCode == OpCodes.Ldtoken:
                    names.Add(t.GetElementType().FullName);
                    break;
                case string s when instruction.OpCode == OpCodes.Ldstr:
                    names.Add(s);
                    break;
            }
        }
        return names;
    }
}
