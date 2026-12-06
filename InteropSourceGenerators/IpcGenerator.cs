using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using System.CodeDom.Compiler;

namespace InteropSourceGenerators;

[Generator]
internal sealed class IpcGenerator : IIncrementalGenerator {
    private const string AttributeName = "ComplexTweaks.Attributes.IpcAttribute";

    private static readonly SymbolDisplayFormat TypeFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    private static readonly DiagnosticDescriptor InvalidMember = new("IPC001", "Invalid [Ipc] member", "[Ipc] on '{0}': {1}", "IpcGenerator", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private sealed record IpcMember(string Namespace, string[] Hierarchy, string[] Lines, Diagnostic? Error);

    public void Initialize(IncrementalGeneratorInitializationContext context) {
        var members = context.SyntaxProvider.ForAttributeWithMetadataName(
            AttributeName,
            static (node, _) => node is MethodDeclarationSyntax or PropertyDeclarationSyntax,
            Parse);

        context.RegisterSourceOutput(members.Collect(), static (spc, items) => {
            foreach (var item in items)
                if (item.Error is { } error)
                    spc.ReportDiagnostic(error);

            foreach (var group in items.Where(i => i.Error == null).GroupBy(i => (i.Namespace, Type: string.Join(".", i.Hierarchy))))
                spc.AddSource($"{group.Key.Type}.Ipc.g.cs", Render([.. group]));
        });
    }

    private static IpcMember Parse(GeneratorAttributeSyntaxContext ctx, CancellationToken ct) {
        var member = ctx.TargetSymbol;
        var type = member.ContainingType;
        var ns = type.ContainingNamespace.IsGlobalNamespace ? "" : type.ContainingNamespace.ToDisplayString();
        var hierarchy = new List<string>();
        for (var t = type; t != null; t = t.ContainingType)
            hierarchy.Insert(0, t.Name);

        IpcMember Fail(string reason)
            => new(ns, [.. hierarchy], [], Diagnostic.Create(InvalidMember, ctx.TargetNode.GetLocation(), member.Name, reason));

        if (member.IsStatic)
            return Fail("must be an instance member");
        if (ResolvePrefix(type, ctx.SemanticModel, ct) is not { } prefix)
            return Fail($"couldn't resolve a channel prefix; pass a constant name to the BaseIPC ctor or add [Ipc(\"Prefix\")] to {type.Name}");

        var name = ctx.Attributes[0].ConstructorArguments is [{ Value: string n }] ? n.Replace("*", member.Name) : member.Name;
        var field = $"_{char.ToLowerInvariant(member.Name[0])}{member.Name.Substring(1)}";

        ITypeSymbol returnType;
        IParameterSymbol[] parameters;
        string signature;
        switch (member, ctx.TargetNode) {
            case (IMethodSymbol { IsPartialDefinition: true } m, MethodDeclarationSyntax syntax):
                if (m.IsGenericMethod)
                    return Fail("can't be generic");
                if (m.Parameters.Any(p => p.RefKind != RefKind.None))
                    return Fail("ref/out/in parameters aren't supported");
                returnType = m.ReturnType;
                parameters = [.. m.Parameters];
                signature = $"{syntax.Modifiers} {returnType.ToDisplayString(TypeFormat)} {m.Name}({string.Join(", ", parameters.Select(p => $"{p.Type.ToDisplayString(TypeFormat)} @{p.Name}"))})";
                break;
            case (IPropertySymbol { IsReadOnly: true } p, PropertyDeclarationSyntax syntax) when syntax.Modifiers.Any(SyntaxKind.PartialKeyword) && syntax.ExpressionBody == null:
                returnType = p.Type;
                parameters = [];
                signature = $"{syntax.Modifiers} {returnType.ToDisplayString(TypeFormat)} {p.Name}";
                break;
            default:
                return Fail("must be a partial method or a get-only partial property without a body");
        }

        if (parameters.Length > 8)
            return Fail("call gates support at most 8 parameters");

        var isVoid = returnType.SpecialType == SpecialType.System_Void;
        var typeArgs = string.Join(", ", parameters.Select(p => p.Type.ToDisplayString(TypeFormat)).Append(isVoid ? "object" : returnType.ToDisplayString(TypeFormat)));
        var args = string.Join(", ", parameters.Select(p => $"@{p.Name}"));
        var fieldLine = $"private readonly global::Dalamud.Plugin.Ipc.ICallGateSubscriber<{typeArgs}> {field} = global::clib.Services.Svc.Interface.GetIpcSubscriber<{typeArgs}>(\"{prefix}.{name}\");";

        if (isVoid)
            return new(ns, [.. hierarchy], [fieldLine, $"{signature} {{", $"    if ({field}.HasAction)", $"        {field}.InvokeAction({args});", "}"], null);

        var fallback = ctx.Attributes[0].NamedArguments.FirstOrDefault(a => a.Key == "Fallback").Value is { IsNull: false, Value: { } v }
            ? $"({returnType.ToDisplayString(TypeFormat)})({SymbolDisplay.FormatPrimitive(v, quoteStrings: true, useHexadecimalNumbers: false)})"
            : Fallback(returnType);
        var coalesce = fallback is "\"\"" or "[]" ? $" ?? {fallback}" : "";
        return new(ns, [.. hierarchy], [fieldLine, $"{signature} => {field}.HasFunction ? {field}.InvokeFunc({args}){coalesce} : {fallback};"], null);
    }

    // value when the plugin isn't loaded (unless Fallback is set): empty for strings/collections, default otherwise
    private static string Fallback(ITypeSymbol type) {
        if (type.IsValueType)
            return "default";
        if (type.NullableAnnotation == NullableAnnotation.Annotated)
            return "null";
        if (type.SpecialType == SpecialType.System_String)
            return "\"\"";
        if (type is IArrayTypeSymbol || type.SpecialType == SpecialType.System_Collections_IEnumerable || type.AllInterfaces.Any(i => i.SpecialType == SpecialType.System_Collections_IEnumerable))
            return "[]";
        return "default!";
    }

    private static string? ResolvePrefix(INamedTypeSymbol type, SemanticModel model, CancellationToken ct) {
        foreach (var attr in type.GetAttributes())
            if (attr.AttributeClass?.ToDisplayString() == AttributeName && attr.ConstructorArguments is [{ Value: string prefix }])
                return prefix;

        foreach (var reference in type.DeclaringSyntaxReferences) {
            if (reference.SyntaxTree != model.SyntaxTree || reference.GetSyntax(ct) is not TypeDeclarationSyntax decl)
                continue;
            var baseArgs = decl.BaseList?.Types.OfType<PrimaryConstructorBaseTypeSyntax>().FirstOrDefault()?.ArgumentList
                ?? decl.Members.OfType<ConstructorDeclarationSyntax>()
                    .Select(c => c.Initializer)
                    .FirstOrDefault(i => i != null && i.IsKind(SyntaxKind.BaseConstructorInitializer))?.ArgumentList;
            if (baseArgs is { Arguments.Count: > 0 } && model.GetConstantValue(baseArgs.Arguments[0].Expression, ct) is { HasValue: true, Value: string name })
                return name;
        }
        return null;
    }

    private static string Render(IpcMember[] members) {
        using var sw = new StringWriter();
        using var w = new IndentedTextWriter(sw, "    ");
        w.WriteLine("// <auto-generated/>");
        w.WriteLine("#nullable enable");
        if (members[0].Namespace.Length > 0)
            w.WriteLine($"namespace {members[0].Namespace};");
        w.WriteLine();

        foreach (var name in members[0].Hierarchy) {
            w.WriteLine($"partial class {name} {{");
            w.Indent++;
        }
        for (var i = 0; i < members.Length; i++) {
            if (i > 0)
                w.WriteLine();
            foreach (var line in members[i].Lines)
                w.WriteLine(line);
        }
        foreach (var _ in members[0].Hierarchy) {
            w.Indent--;
            w.WriteLine("}");
        }
        w.Flush();
        return sw.ToString();
    }
}
