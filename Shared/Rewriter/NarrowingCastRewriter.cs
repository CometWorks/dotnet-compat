using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using static Microsoft.CodeAnalysis.SpecialType;

#if MAGNETAR
namespace ServerPlugin.Rewriter;

#else
namespace ClientPlugin.Rewriter;

#endif

// .NET 11 saturates floating-point casts to small integers. Keep .NET 10's
// x64 behavior by narrowing through int, e.g. (byte)f becomes (byte)(int)f.
internal sealed class NarrowingCastRewriter(SemanticModel model) : CSharpSyntaxRewriter
{
    public override SyntaxNode VisitCastExpression(CastExpressionSyntax node)
    {
        var cast = (CastExpressionSyntax)base.VisitCastExpression(node);
        if (
            model.GetOperation(node) is not IConversionOperation { IsChecked: false } op
            || !op.Conversion.Exists
            || op.Conversion.IsUserDefined
        )
            return cast;

        var intermediate =
            op.Operand.Type is INamedTypeSymbol { IsTupleType: true } from
            && op.Type is INamedTypeSymbol { IsTupleType: true } to
            && !IsChecked(node)
                ? TupleIntermediate(from, to)
                : Intermediate(op.Operand.Type, op.Type);
        return intermediate == null
            ? cast
            : cast.WithExpression(SyntaxFactory.CastExpression(intermediate, cast.Expression));
    }

    public override SyntaxNode VisitForEachStatement(ForEachStatementSyntax node)
    {
        var loop = (ForEachStatementSyntax)base.VisitForEachStatement(node);
        if (node.Type.IsVar)
            return loop;

        var info = model.GetForEachStatementInfo(node);
        var intermediate = Intermediate(info.ElementType, model.GetTypeInfo(node.Type).Type);
        if (intermediate == null || IsChecked(node))
            return loop;

        // Let foreach perform the conversion to int, then narrow once per iteration.
        var item = SyntaxFactory.Identifier("__dotNetCompat" + node.SpanStart);
        var value = SyntaxFactory.CastExpression(loop.Type, SyntaxFactory.IdentifierName(item));
        var local = SyntaxFactory.LocalDeclarationStatement(
            SyntaxFactory
                .VariableDeclaration(loop.Type)
                .AddVariables(
                    SyntaxFactory
                        .VariableDeclarator(loop.Identifier)
                        .WithInitializer(SyntaxFactory.EqualsValueClause(value))
                )
        );
        return loop.WithType(intermediate.WithTriviaFrom(loop.Type))
            .WithIdentifier(item.WithTriviaFrom(loop.Identifier))
            .WithStatement(SyntaxFactory.Block(local, loop.Statement));
    }

    private bool IsChecked(SyntaxNode node) =>
        node.Ancestors()
            .FirstOrDefault(n => n is CheckedStatementSyntax or CheckedExpressionSyntax)
            ?.Kind()
            is { } kind
            ? kind is SyntaxKind.CheckedStatement or SyntaxKind.CheckedExpression
            : model.Compilation.Options.CheckOverflow;

    private static TypeSyntax Intermediate(ITypeSymbol source, ITypeSymbol target)
    {
        if (Unwrap(source)?.SpecialType is not (System_Single or System_Double))
            return null;

        var type = Unwrap(target);
        var storage = (type as INamedTypeSymbol)?.EnumUnderlyingType ?? type;
        return IsSmallInteger(storage)
            ? SyntaxFactory.ParseTypeName(IsNullable(source) ? "int?" : "int")
            : null;
    }

    // Cast the tuple as a whole so Roslyn evaluates the source once, in order.
    // SE1 uses C# 6, which requires the explicit ValueTuple spelling.
    private static TypeSyntax TupleIntermediate(INamedTypeSymbol from, INamedTypeSymbol to)
    {
        var source = (from.TupleUnderlyingType ?? from).TypeArguments;
        var target = (to.TupleUnderlyingType ?? to).TypeArguments;
        var types = new string[source.Length];
        var changed = false;
        for (var i = 0; i < types.Length; i++)
        {
            var intermediate = Intermediate(source[i], target[i]);
            changed |= intermediate != null;
            types[i] =
                intermediate?.ToString()
                ?? source[i].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        }

        return changed
            ? SyntaxFactory.ParseTypeName($"global::System.ValueTuple<{string.Join(", ", types)}>")
            : null;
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

    private static InvocationExpressionSyntax Invoke(string method, ExpressionSyntax argument) =>
        SyntaxFactory
            .InvocationExpression(SyntaxFactory.ParseExpression(method))
            .AddArgumentListArguments(SyntaxFactory.Argument(argument));

    private static bool IsNullable(ITypeSymbol type) =>
        type?.OriginalDefinition.SpecialType == System_Nullable_T;

    private static ITypeSymbol Unwrap(ITypeSymbol type) =>
        IsNullable(type) ? ((INamedTypeSymbol)type).TypeArguments[0] : type;
}
