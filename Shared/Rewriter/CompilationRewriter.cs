using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using VRage.Scripting;
using static Microsoft.CodeAnalysis.SpecialType;

#if MAGNETAR
namespace ServerPlugin.Rewriter;

#else
namespace ClientPlugin.Rewriter;

#endif

internal static class CompilationRewriter
{
    public static CSharpCompilation Rewrite(CSharpCompilation compilation, MyApiTarget target)
    {
        if (target != MyApiTarget.Mod && target != MyApiTarget.Ingame)
            return compilation;

        compilation = RewriteTrees(compilation, model => new NarrowingCastRewriter(model));
        compilation = StringHashRewriter.Rewrite(compilation);

        if (
            target != MyApiTarget.Mod
            || !compilation.GetDiagnostics().Any(d => d.Severity == DiagnosticSeverity.Error)
        )
            return compilation;

        Dictionary<IMethodSymbol, List<IMethodSymbol>> conflicts = [];

        foreach (var tree in compilation.SyntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree);
            new ConflictingExtensionCollector(model, conflicts).Visit(tree.GetRoot());
        }

        return RewriteTrees(
            compilation,
            model => new ConflictingExtensionRewriter(model, conflicts)
        );
    }

    private static CSharpCompilation RewriteTrees(
        CSharpCompilation compilation,
        Func<SemanticModel, CSharpSyntaxRewriter> createRewriter
    )
    {
        var replacements = new List<(SyntaxTree OldTree, SyntaxTree NewTree)>();
        foreach (var tree in compilation.SyntaxTrees)
        {
            var root = tree.GetRoot();
            var model = compilation.GetSemanticModel(tree);
            var rewrittenRoot = createRewriter(model).Visit(root);
            if (ReferenceEquals(root, rewrittenRoot))
                continue;

            replacements.Add((tree, tree.WithRootAndOptions(rewrittenRoot, tree.Options)));
        }

        foreach (var (oldTree, newTree) in replacements)
            compilation = compilation.ReplaceSyntaxTree(oldTree, newTree);

        return compilation;
    }

    // .NET 11 saturates floating-point casts to small integers. Keep .NET 10's
    // x64 behavior by narrowing through int, e.g. (byte)f becomes (byte)(int)f.
    private sealed class NarrowingCastRewriter(SemanticModel model) : CSharpSyntaxRewriter
    {
        public override SyntaxNode VisitCastExpression(CastExpressionSyntax node)
        {
            var cast = (CastExpressionSyntax)base.VisitCastExpression(node);
            if (
                model.GetOperation(node) is not IConversionOperation { IsChecked: false } op
                || !op.Conversion.Exists
                || op.Conversion.IsUserDefined
                || Unwrap(op.Operand.Type)?.SpecialType is not (System_Single or System_Double)
            )
                return cast;

            var target = Unwrap(op.Type);
            var storage = (target as INamedTypeSymbol)?.EnumUnderlyingType ?? target;
            if (!IsSmallInteger(storage))
                return cast;

            var intermediate = SyntaxFactory.ParseTypeName(
                IsNullable(op.Operand.Type) ? "int?" : "int"
            );
            return cast.WithExpression(SyntaxFactory.CastExpression(intermediate, cast.Expression));
        }

        private static bool IsSmallInteger(ITypeSymbol type) =>
            type?.SpecialType
                is System_Byte
                    or System_SByte
                    or System_Int16
                    or System_UInt16
                    or System_Char;

        public override SyntaxNode VisitInvocationExpression(InvocationExpressionSyntax node)
        {
            var call = (InvocationExpressionSyntax)base.VisitInvocationExpression(node);
            var name = (call.Expression as MemberAccessExpressionSyntax)?.Name ?? call.Expression;
            if (
                name is not GenericNameSyntax { Identifier.ValueText: "ConvertToInteger" } generic
                || model.GetSymbolInfo(node).Symbol is not IMethodSymbol method
                || method.ContainingType.SpecialType is not (System_Single or System_Double)
                || !IsSmallInteger(method.ReturnType)
            )
                return call;

            // Convert through int and narrow without changing the argument's checked context.
            var wide = call.ReplaceNode(
                generic.TypeArgumentList.Arguments.Single(),
                SyntaxFactory.ParseTypeName("int")
            );
            // char implements CreateTruncating explicitly.
            return method.ReturnType.SpecialType == System_Char
                ? Invoke("global::System.Convert.ToChar", Invoke("ushort.CreateTruncating", wide))
                : Invoke(method.ReturnType.ToDisplayString() + ".CreateTruncating", wide);
        }

        private static InvocationExpressionSyntax Invoke(
            string method,
            ExpressionSyntax argument
        ) =>
            SyntaxFactory
                .InvocationExpression(SyntaxFactory.ParseExpression(method))
                .AddArgumentListArguments(SyntaxFactory.Argument(argument));

        private static bool IsNullable(ITypeSymbol type) =>
            type?.OriginalDefinition.SpecialType == System_Nullable_T;

        private static ITypeSymbol Unwrap(ITypeSymbol type) =>
            IsNullable(type) ? ((INamedTypeSymbol)type).TypeArguments[0] : type;
    }
}
