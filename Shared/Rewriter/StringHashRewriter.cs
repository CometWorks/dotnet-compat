using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

#if MAGNETAR
namespace ServerPlugin.Rewriter;

#else
namespace ClientPlugin.Rewriter;

#endif

// Gives mods and in-game scripts the string hash codes of .NET Framework 4.8 (SE-2178).
//
// On .NET Framework 4.8 (64-bit) string.GetHashCode, StringComparer.Ordinal and
// OrdinalIgnoreCase, and EqualityComparer<string>.Default return the same value in every run.
// .NET 10 seeds them randomly per process, so a mod deriving anything from them, like the noise
// seeds of Real Solar Systems, works differently on every launch. Changing the runtime's own
// hashing would slow down the game's dictionaries, so only the mod's code is changed instead:
// each such call in the compilation is redirected to a class added to it, which computes the
// .NET Framework 4.8 value.
//
// Redirected calls, by the static type the call binds to:
//   s.GetHashCode(), s?.GetHashCode()            string
//   c.GetHashCode(x)                             StringComparer (both overloads)
//   c.GetHashCode(s)                             EqualityComparer<string>, IEqualityComparer<string>
// The comparer helpers pass any comparer other than Ordinal, OrdinalIgnoreCase and the default
// one on to the comparer itself.
//
// The algorithms are those of the .NET Framework reference source: String.GetHashCode (the
// 64-bit branch) and, for OrdinalIgnoreCase, the native HashiStringKnownLower80 / HashString of
// the upper cased string. Both stop at the first '\0' character, as the originals do.
internal static class StringHashRewriter
{
    public const string HelperName = "__DotNetCompatStringHash";

    private const string HelperPrefix = "global::" + HelperName + ".";

    // Must parse as C# 6, the language version the game compiles scripts and mods with.
    private const string HelperSource =
        @"internal static class __DotNetCompatStringHash
{
    public static int Hash(string s)
    {
        unchecked
        {
            int length = s.Length;
            int hash1 = 5381;
            int hash2 = 5381;
            for (int i = 0; i < length; i += 2)
            {
                int c = s[i];
                if (c == 0)
                    break;
                hash1 = ((hash1 << 5) + hash1) ^ c;
                if (i + 1 == length)
                    break;
                c = s[i + 1];
                if (c == 0)
                    break;
                hash2 = ((hash2 << 5) + hash2) ^ c;
            }
            return hash1 + hash2 * 1566083941;
        }
    }

    public static int? HashOrNull(string s)
    {
        return s == null ? (int?)null : Hash(s);
    }

    public static int HashIgnoreCase(string s)
    {
        unchecked
        {
            uint hash = 5381;
            for (int i = 0; i < s.Length; i++)
            {
                int c = s[i];
                if (c == 0)
                    break;
                if (c >= 'a' && c <= 'z')
                    c &= ~0x20;
                else if (c >= 0x80)
                    c = char.ToUpperInvariant((char)c);
                hash = ((hash << 5) + hash) ^ (uint)c;
            }
            return (int)hash;
        }
    }

    public static int Hash(System.StringComparer comparer, string s)
    {
        if (comparer == System.StringComparer.Ordinal)
        {
            if (s == null)
                throw new System.ArgumentNullException(""obj"");
            return Hash(s);
        }
        if (comparer == System.StringComparer.OrdinalIgnoreCase)
        {
            if (s == null)
                throw new System.ArgumentNullException(""obj"");
            return HashIgnoreCase(s);
        }
        return comparer.GetHashCode(s);
    }

    public static int Hash(System.StringComparer comparer, object o)
    {
        string s = o as string;
        return s != null ? Hash(comparer, s) : comparer.GetHashCode(o);
    }
GENERIC}
";

    private const string GenericHelperSource =
        @"
    public static int Hash(System.Collections.Generic.IEqualityComparer<string> comparer, string s)
    {
        if ((object)comparer == (object)System.Collections.Generic.EqualityComparer<string>.Default)
            return s == null ? 0 : Hash(s);
        System.StringComparer stringComparer = comparer as System.StringComparer;
        return stringComparer != null ? Hash(stringComparer, s) : comparer.GetHashCode(s);
    }
";

    public static CSharpCompilation Rewrite(CSharpCompilation compilation)
    {
        var usesGeneric = false;
        var changed = false;
        foreach (var tree in compilation.SyntaxTrees)
        {
            var root = tree.GetRoot();

            // Binding is expensive, skip the trees without a GetHashCode call
            if (
                !root.DescendantNodes()
                    .OfType<InvocationExpressionSyntax>()
                    .Any(i => CalledName(i) == "GetHashCode")
            )
                continue;

            var rewriter = new Visitor(compilation.GetSemanticModel(tree));
            var newRoot = rewriter.Visit(root);
            if (ReferenceEquals(root, newRoot))
                continue;

            usesGeneric |= rewriter.UsesGeneric;
            changed = true;
            compilation = compilation.ReplaceSyntaxTree(
                tree,
                tree.WithRootAndOptions(newRoot, tree.Options)
            );
        }

        if (!changed)
            return compilation;

        var source = HelperSource.Replace("GENERIC", usesGeneric ? GenericHelperSource : "");
        var helper = CSharpSyntaxTree.ParseText(
            source,
            (CSharpParseOptions)compilation.SyntaxTrees.First().Options,
            HelperName + ".cs",
            Encoding.UTF8
        );
        return compilation.AddSyntaxTrees(helper);
    }

    private static string CalledName(InvocationExpressionSyntax invocation) =>
        invocation.Expression switch
        {
            MemberAccessExpressionSyntax m => m.Name.Identifier.ValueText,
            MemberBindingExpressionSyntax b => b.Name.Identifier.ValueText,
            _ => null,
        };

    private sealed class Visitor(SemanticModel model) : CSharpSyntaxRewriter
    {
        public bool UsesGeneric;

        // s?.GetHashCode() on a string s
        public override SyntaxNode VisitConditionalAccessExpression(
            ConditionalAccessExpressionSyntax node
        )
        {
            if (
                node.WhenNotNull
                    is InvocationExpressionSyntax
                    {
                        Expression: MemberBindingExpressionSyntax,
                        ArgumentList.Arguments.Count: 0,
                    } call
                && CalledName(call) == "GetHashCode"
                && Kind(model.GetSymbolInfo(call).Symbol as IMethodSymbol) == HashKind.String
            )
            {
                var receiver = (ExpressionSyntax)Visit(node.Expression);
                return Call("HashOrNull", receiver).WithTriviaFrom(node);
            }

            return base.VisitConditionalAccessExpression(node);
        }

        public override SyntaxNode VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            if (
                node.Expression is not MemberAccessExpressionSyntax member
                || member.Name.Identifier.ValueText != "GetHashCode"
                || member.Expression is BaseExpressionSyntax
            )
                return base.VisitInvocationExpression(node);

            var kind = Kind(model.GetSymbolInfo(node).Symbol as IMethodSymbol);
            if (kind == HashKind.None)
                return base.VisitInvocationExpression(node);

            UsesGeneric |= kind == HashKind.Generic;

            var visited = (InvocationExpressionSyntax)base.VisitInvocationExpression(node);
            var receiver = ((MemberAccessExpressionSyntax)visited.Expression).Expression;
            var arguments = visited.ArgumentList.Arguments;
            var call =
                kind == HashKind.String
                    ? Call("Hash", receiver)
                    : Call("Hash", receiver, arguments[0].Expression);
            return call.WithTriviaFrom(node);
        }

        private static InvocationExpressionSyntax Call(
            string method,
            params ExpressionSyntax[] args
        ) =>
            SyntaxFactory.InvocationExpression(
                SyntaxFactory.ParseExpression(HelperPrefix + method),
                SyntaxFactory.ArgumentList(
                    SyntaxFactory.SeparatedList(
                        args.Select(a => SyntaxFactory.Argument(a.WithoutTrivia()))
                    )
                )
            );
    }

    private enum HashKind
    {
        None,
        String,
        Comparer,
        Generic,
    }

    private static HashKind Kind(IMethodSymbol method)
    {
        if (method is not { Name: "GetHashCode", IsStatic: false })
            return HashKind.None;

        var type = method.ContainingType;
        switch (method.Parameters.Length)
        {
            case 0:
                return type.SpecialType == SpecialType.System_String
                    ? HashKind.String
                    : HashKind.None;

            case 1:
                if (type.ToDisplayString() == "System.StringComparer")
                    return HashKind.Comparer;

                var definition = type.OriginalDefinition.ToDisplayString();
                if (
                    (
                        definition == "System.Collections.Generic.EqualityComparer<T>"
                        || definition == "System.Collections.Generic.IEqualityComparer<T>"
                    )
                    && type.TypeArguments[0].SpecialType == SpecialType.System_String
                )
                    return HashKind.Generic;

                return HashKind.None;

            default:
                return HashKind.None;
        }
    }
}
