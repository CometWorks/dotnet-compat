using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using ClientPlugin.Rewriter;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace ModStringHashTests;

// Compiles a mod-like source with the game's Roslyn as C# 6, the way the game compiles mods,
// runs it on .NET 10 and compares the string hashes it gets with those of .NET Framework 4.8.
//
//   vanilla: without StringHashRewriter, the hashes must differ from .NET 4.8 (the bug, SE-2178)
//   patched: with it, every hash must equal the .NET 4.8 value
//
// Prints PASS or FAIL lines and exits with 0 only if every check passed.
internal static class Program
{
    // .NET Framework 4.8 x64 values: string.GetHashCode (= StringComparer.Ordinal and
    // EqualityComparer<string>.Default) and StringComparer.OrdinalIgnoreCase. Computed from the
    // reference source algorithms by an independent implementation (Python), not this plugin.
    private static readonly (string Text, int Ordinal, int IgnoreCase)[] Expected =
    [
        ("", 371857150, 5381),
        ("a", 372029373, 177636),
        ("abc", 1099313834, 193443493),
        ("odd", 292745107, 193454442),
        ("Hello World", -1694160966, 1530598149),
        ("Earth", 237251754, 201805007),
        ("Mars-Moon_01", -1726024723, 496410520),
        ("Ünïcode ñ", 987368873, -1464969308),
        ("nul\0after", -1985799593, 193451666),
    ];

    // Every way the mod sees a string hash, one line per call: "<api>|<index>=<value>"
    private const string ModSource =
        @"using System;
using System.Collections.Generic;

namespace TestMod
{
    public class Body
    {
        public string Name;
        public override int GetHashCode() { return Name?.GetHashCode() ?? 0; }
    }

    public static class HashProbe
    {
        public static List<string> Run(string[] texts)
        {
            var lines = new List<string>();
            IEqualityComparer<string> ignoreCase = StringComparer.OrdinalIgnoreCase;
            for (int i = 0; i < texts.Length; i++)
            {
                string s = texts[i];
                lines.Add(""string|"" + i + ""="" + s.GetHashCode());
                lines.Add(""conditional|"" + i + ""="" + s?.GetHashCode());
                lines.Add(""body|"" + i + ""="" + new Body { Name = s }.GetHashCode());
                lines.Add(""ordinal|"" + i + ""="" + StringComparer.Ordinal.GetHashCode(s));
                lines.Add(""ordinal-object|"" + i + ""="" + StringComparer.Ordinal.GetHashCode((object)s));
                lines.Add(""default|"" + i + ""="" + EqualityComparer<string>.Default.GetHashCode(s));
                lines.Add(""ignore-case|"" + i + ""="" + StringComparer.OrdinalIgnoreCase.GetHashCode(s));
                lines.Add(""ignore-case-interface|"" + i + ""="" + ignoreCase.GetHashCode(s));
                lines.Add(""invariant|"" + i + ""="" + StringComparer.InvariantCulture.GetHashCode(s));
                lines.Add(""seed|"" + i + ""="" + (int)(s == null ? 1 : (s + ""x"").Substring(0, s.Length).GetHashCode()));
            }

            string none = null;
            lines.Add(""null-conditional="" + (none?.GetHashCode() == null));
            lines.Add(""null-default="" + EqualityComparer<string>.Default.GetHashCode(none));
            lines.Add(""null-string="" + Throws(() => none.GetHashCode()));
            lines.Add(""null-ordinal="" + Throws(() => StringComparer.Ordinal.GetHashCode(none)));
            lines.Add(""null-ignore-case="" + Throws(() => StringComparer.OrdinalIgnoreCase.GetHashCode(none)));
            return lines;
        }

        private static string Throws(Func<int> f)
        {
            try { f(); return ""none""; }
            catch (Exception e) { return e.GetType().Name; }
        }
    }
}
";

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
        var mode = args.FirstOrDefault() ?? "patched";
        if (mode != "vanilla" && mode != "patched")
        {
            Console.WriteLine("Usage: ModStringHashTests vanilla|patched");
            return 2;
        }

        var compilation = Compile(ModSource);
        var untouched = Compile("namespace TestMod { public class Plain { public int X; } }");
        if (mode == "patched")
        {
            compilation = StringHashRewriter.Rewrite(compilation);
            Check(
                compilation.SyntaxTrees.Any(t =>
                    t.FilePath == StringHashRewriter.HelperName + ".cs"
                ),
                "the helper class is added"
            );
            Check(
                ReferenceEquals(StringHashRewriter.Rewrite(untouched), untouched),
                "a compilation without GetHashCode calls is left alone"
            );
        }

        var lines = Run(compilation);
        if (lines == null)
            return 1;

        var values = lines.Select(l => l.Split('=', 2)).ToDictionary(p => p[0], p => p[1]);

        var ordinalApis = new[]
        {
            "string",
            "conditional",
            "body",
            "ordinal",
            "ordinal-object",
            "default",
        };
        var ignoreCaseApis = new[] { "ignore-case", "ignore-case-interface" };
        var matching = 0;
        var total = 0;
        for (var i = 0; i < Expected.Length; i++)
        {
            var (text, ordinal, ignoreCase) = Expected[i];
            foreach (var api in ordinalApis.Concat(ignoreCaseApis))
            {
                var expected = ignoreCaseApis.Contains(api) ? ignoreCase : ordinal;
                var actual = values[$"{api}|{i}"];
                total++;
                if (actual == expected.ToString())
                    matching++;
                if (mode == "patched")
                    Check(
                        actual == expected.ToString(),
                        $"{api}({Show(text)}) is the .NET 4.8 value",
                        $"expected {expected}, got {actual}"
                    );
            }

            // Substring keeps the text, only builds a new string at run time
            if (mode == "patched")
            {
                Check(values[$"seed|{i}"] == ordinal.ToString(), $"seed({Show(text)})");
                Check(
                    values[$"invariant|{i}"]
                        == StringComparer.InvariantCulture.GetHashCode(text).ToString(),
                    $"invariant({Show(text)}) is passed on to the comparer"
                );
            }
        }

        if (mode == "vanilla")
        {
            // A random seed matching a few by chance is fine, the bug is that most differ
            Check(
                matching < total / 2,
                ".NET 10 hashes differ from .NET 4.8 without the rewriter",
                $"{matching} of {total} match"
            );
            return failures == 0 ? 0 : 1;
        }

        Check(values["null-conditional"] == "True", "null?.GetHashCode() is null");
        Check(values["null-default"] == "0", "EqualityComparer<string>.Default of null is 0");
        Check(
            values["null-string"] == nameof(NullReferenceException),
            "null.GetHashCode() throws NullReferenceException",
            values["null-string"]
        );
        Check(
            values["null-ordinal"] == nameof(ArgumentNullException),
            "Ordinal of null throws ArgumentNullException",
            values["null-ordinal"]
        );
        Check(
            values["null-ignore-case"] == nameof(ArgumentNullException),
            "OrdinalIgnoreCase of null throws ArgumentNullException",
            values["null-ignore-case"]
        );

        Console.WriteLine(failures == 0 ? "ALL PASSED" : $"{failures} FAILED");
        return failures == 0 ? 0 : 1;
    }

    private static string Show(string text) => "\"" + text.Replace("\0", "\\0") + "\"";

    private static CSharpCompilation Compile(string source)
    {
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES"))
            .Split(Path.PathSeparator)
            .Where(p =>
                Path.GetFileName(p)
                    is "System.Private.CoreLib.dll"
                        or "System.Runtime.dll"
                        or "System.Collections.dll"
            )
            .Select(p => MetadataReference.CreateFromFile(p));
        return CSharpCompilation.Create(
            "TestMod",
            [
                CSharpSyntaxTree.ParseText(
                    source,
                    new CSharpParseOptions(LanguageVersion.CSharp6),
                    "HashProbe.cs"
                ),
            ],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
    }

    private static List<string> Run(CSharpCompilation compilation)
    {
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream);
        foreach (var d in result.Diagnostics.Where(d => d.Severity >= DiagnosticSeverity.Warning))
            Console.WriteLine($"  {d}");
        Check(result.Success, "the mod compiles");
        if (!result.Success)
            return null;

        var assembly = Assembly.Load(stream.ToArray());
        var run = assembly.GetType("TestMod.HashProbe").GetMethod("Run");
        return (List<string>)run.Invoke(null, [Expected.Select(e => e.Text).ToArray()]);
    }
}
