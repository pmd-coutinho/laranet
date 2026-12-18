using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using System.Threading;
using LaraNet.Generators.Console.Signatures;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace LaraNet.Generators.Console;

/// <summary>
/// M22: Artisan commands and config files, registered without reflection. Every class with <c>[Signature("...")]</c> has its
/// signature parsed here with the runtime's parser (Laravel's rules and Symfony's checks), and is registered from a module
/// initializer with its parsed definition and a factory that resolves its constructor from the container. Reads of
/// arguments and options the signature does not declare are reported. Classes implementing <c>IConfigFile</c> are
/// registered as config files.
/// </summary>
[Generator]
public sealed class CommandGenerator : IIncrementalGenerator
{
    private const string SignatureAttribute = "LaraNet.Core.Cli.SignatureAttribute";
    private const string CommandBase = "LaraNet.Core.Cli.Command";
    private const string ConfigFileInterface = "LaraNet.Core.Configuration.IConfigFile";
    private const string Category = "LaraNet.Console";

    internal static readonly DiagnosticDescriptor InvalidSignature = new(
        "LN340", "Invalid command signature",
        "The signature of '{0}' is invalid: {1}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor DefaultOptionClash = new(
        "LN341", "Command option clashes with a default option",
        "'{0}' declares an option every command already has: {1}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor NotACommand = new(
        "LN342", "Signature on a class that cannot be a command",
        "'{0}' has [Signature] but {1}",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor DuplicateName = new(
        "LN343", "Two commands with the same name",
        "'{0}' and '{1}' are both named '{2}'",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor NoConstructor = new(
        "LN344", "Command has no single public constructor",
        "'{0}' needs exactly one public constructor so the container can create it",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor UnknownInput = new(
        "LN345", "Command reads an argument or option it does not declare",
        "'{0}' reads the {1} '{2}', which its signature '{3}' does not declare",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor[] All = [InvalidSignature, DefaultOptionClash, NotACommand, DuplicateName, NoConstructor, UnknownInput];

    private static readonly string[] DefaultOptionNames = ["help", "silent", "quiet", "version", "ansi", "no-ansi", "no-interaction", "env", "verbose"];

    private sealed record LocationInfo(string Path, TextSpan Span, LinePositionSpan Lines)
    {
        public Location ToLocation() => Location.Create(Path, Span, Lines);

        public static LocationInfo? From(Location? location)
            => location?.SourceTree is null ? null : new LocationInfo(location.SourceTree.FilePath, location.SourceSpan, location.GetLineSpan().Span);
    }

    private sealed record Problem(string Id, LocationInfo? Location, EquatableArray<string> Args);

    private sealed record CommandModel(string Fqn, string? Name, string? Registration, LocationInfo? Location, EquatableArray<Problem> Problems);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var commands = context.SyntaxProvider.ForAttributeWithMetadataName(
                SignatureAttribute,
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, ct) => BuildCommand(ctx, ct))
            .Where(static m => m is not null)
            .Select(static (m, _) => m!)
            .Collect();

        var configFiles = context.SyntaxProvider.CreateSyntaxProvider(
                // Syntax only, so the IDE does no semantic work for most classes: the base list must name IConfigFile
                // (the class implements it itself, as the guide shows); the transform then checks the symbol.
                static (node, _) => node is TypeDeclarationSyntax { BaseList: { } baseList } and (ClassDeclarationSyntax or RecordDeclarationSyntax)
                    && baseList.Types.Any(static t => RightmostName(t.Type) == "IConfigFile"),
                static (ctx, ct) => BuildConfigFile(ctx, ct))
            .Where(static m => m is not null)
            .Select(static (m, _) => m!)
            .Collect();

        context.RegisterSourceOutput(commands.Combine(configFiles), static (spc, pair) => Emit(spc, pair.Left, pair.Right));
    }

    private static string? RightmostName(TypeSyntax type) => type switch
    {
        QualifiedNameSyntax qualified => qualified.Right.Identifier.ValueText,
        AliasQualifiedNameSyntax alias => alias.Name.Identifier.ValueText,
        SimpleNameSyntax simple => simple.Identifier.ValueText,
        _ => null,
    };

    private static string? BuildConfigFile(GeneratorSyntaxContext ctx, CancellationToken ct)
    {
        if (ctx.SemanticModel.GetDeclaredSymbol(ctx.Node, ct) is not INamedTypeSymbol symbol || symbol.IsAbstract || symbol.IsStatic || symbol.IsGenericType)
            return null;
        if (symbol.DeclaringSyntaxReferences.Length > 1 && symbol.DeclaringSyntaxReferences[0].GetSyntax(ct) != ctx.Node)
            return null;
        if (!Reachable(symbol) || !symbol.AllInterfaces.Any(static i => i.ToDisplayString() == ConfigFileInterface))
            return null;
        return "global::LaraNet.Core.Configuration.ConfigFiles.Register<" + symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ">();";
    }

    private static CommandModel? BuildCommand(GeneratorAttributeSyntaxContext ctx, CancellationToken ct)
    {
        if (ctx.TargetSymbol is not INamedTypeSymbol symbol)
            return null;
        if (symbol.DeclaringSyntaxReferences.Length > 1 && symbol.DeclaringSyntaxReferences[0].GetSyntax(ct) != ctx.TargetNode)
            return null;
        var fqn = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var location = LocationInfo.From(symbol.Locations.FirstOrDefault());
        var problems = new List<Problem>();
        var attribute = ctx.Attributes[0];
        var attributeLocation = LocationInfo.From(attribute.ApplicationSyntaxReference?.GetSyntax(ct).GetLocation()) ?? location;

        string? reason = null;
        if (!InheritsFrom(symbol, CommandBase))
            reason = "does not derive from LaraNet.Core.Cli.Command";
        else if (symbol.IsAbstract)
            reason = "is abstract";
        else if (symbol.IsGenericType)
            reason = "is generic";
        else if (!Reachable(symbol))
            reason = "is not accessible from its assembly (make it internal or public)";
        if (reason is not null)
        {
            problems.Add(new Problem(NotACommand.Id, attributeLocation, new[] { symbol.Name, reason }.ToEquatableArray()));
            return new CommandModel(fqn, null, null, location, problems.ToEquatableArray());
        }

        var text = attribute.ConstructorArguments.Length == 1 ? attribute.ConstructorArguments[0].Value as string : null;
        CommandSignature signature;
        try
        {
            signature = SignatureParser.Parse(text ?? "");
        }
        catch (SignatureException e)
        {
            problems.Add(new Problem(InvalidSignature.Id, attributeLocation, new[] { symbol.Name, e.Message }.ToEquatableArray()));
            return new CommandModel(fqn, null, null, location, problems.ToEquatableArray());
        }
        if (SignatureParser.DefaultOptionConflict(signature) is { } clash)
            problems.Add(new Problem(DefaultOptionClash.Id, attributeLocation, new[] { symbol.Name, clash }.ToEquatableArray()));

        var ctors = symbol.InstanceConstructors.Where(static c => c.DeclaredAccessibility == Accessibility.Public).ToList();
        if (ctors.Count != 1)
        {
            problems.Add(new Problem(NoConstructor.Id, location, new[] { symbol.Name }.ToEquatableArray()));
            return new CommandModel(fqn, signature.Name, null, location, problems.ToEquatableArray());
        }

        CheckInputReads(ctx.SemanticModel.Compilation, symbol, signature, text!, problems, ct);

        string description = "", help = "", aliases = "";
        var hidden = false;
        foreach (var named in attribute.NamedArguments)
        {
            switch (named.Key)
            {
                case "Description": description = named.Value.Value as string ?? ""; break;
                case "Help": help = named.Value.Value as string ?? ""; break;
                case "Aliases": aliases = named.Value.Value as string ?? ""; break;
                case "Hidden": hidden = named.Value.Value is true; break;
            }
        }

        var args = ctors[0].Parameters.Select(Resolve);
        var b = new StringBuilder();
        b.Append("global::LaraNet.Core.Cli.CommandRegistry.Add(new global::LaraNet.Core.Cli.CommandDescriptor(\n");
        b.Append("                ").Append(SignatureCode(signature)).Append(",\n");
        b.Append("                static sp => new ").Append(fqn).Append('(').Append(string.Join(", ", args)).Append("),\n");
        b.Append("                description: ").Append(Literal(description))
            .Append(", help: ").Append(Literal(help))
            .Append(", hidden: ").Append(hidden ? "true" : "false")
            .Append(", aliases: ").Append(AliasesCode(aliases))
            .Append(", type: typeof(").Append(fqn).Append(")));");
        return new CommandModel(fqn, signature.Name, b.ToString(), location, problems.ToEquatableArray());
    }

    private static string Resolve(IParameterSymbol p)
    {
        var type = p.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (type == "global::System.IServiceProvider")
            return "sp";
        if (p.HasExplicitDefaultValue || p.NullableAnnotation == NullableAnnotation.Annotated)
            return "global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<" + type + ">(sp)";
        return "global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<" + type + ">(sp)";
    }

    /// <summary>LN345: a constant name passed to Argument/Option/Flag/... that the signature does not declare.</summary>
    private static void CheckInputReads(Compilation compilation, INamedTypeSymbol symbol, CommandSignature signature, string text, List<Problem> problems, CancellationToken ct)
    {
        var arguments = new HashSet<string>(signature.Arguments.Select(static a => a.Name), StringComparer.Ordinal);
        var options = new HashSet<string>(signature.Options.Select(static o => o.Name).Concat(DefaultOptionNames), StringComparer.Ordinal);
        foreach (var reference in symbol.DeclaringSyntaxReferences)
        {
            var node = reference.GetSyntax(ct);
            var model = compilation.GetSemanticModel(reference.SyntaxTree);
            // Not into nested types: a command nested in this one is checked against its own signature.
            foreach (var invocation in node.DescendantNodes(n => n == node || n is not TypeDeclarationSyntax).OfType<InvocationExpressionSyntax>())
            {
                if (invocation.ArgumentList.Arguments.Count == 0)
                    continue;
                var name = invocation.Expression switch
                {
                    IdentifierNameSyntax id => id.Identifier.ValueText,
                    MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } m => m.Name.Identifier.ValueText,
                    _ => null,
                };
                var kind = name switch
                {
                    "Argument" or "ArgumentValues" => "argument",
                    "Option" or "OptionValues" or "Flag" or "OptionGiven" => "option",
                    _ => null,
                };
                if (kind is null)
                    continue;
                if (model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol method || method.ContainingType.ToDisplayString() != CommandBase)
                    continue;
                var first = invocation.ArgumentList.Arguments[0].Expression;
                if (model.GetConstantValue(first, ct) is not { HasValue: true, Value: string value })
                    continue;
                var known = kind == "argument" ? arguments.Contains(value) : options.Contains(value);
                if (!known)
                    problems.Add(new Problem(UnknownInput.Id, LocationInfo.From(first.GetLocation()), new[] { symbol.Name, kind, value, text }.ToEquatableArray()));
            }
        }
    }

    private static string SignatureCode(CommandSignature signature)
    {
        const string Q = "global::LaraNet.Core.Cli.";
        var b = new StringBuilder();
        b.Append("new ").Append(Q).Append("CommandSignature(").Append(Literal(signature.Name)).Append(", new ").Append(Q).Append("CommandArgument[] { ");
        b.Append(string.Join(", ", signature.Arguments.Select(a =>
            "new " + Q + "CommandArgument(" + Literal(a.Name) + ", " + Bool(a.Required) + ", " + Bool(a.IsArray) + ", " + Nullable(a.Default) + ", "
            + List(a.Defaults) + ", " + Literal(a.Description) + ")")));
        b.Append(" }, new ").Append(Q).Append("CommandOption[] { ");
        b.Append(string.Join(", ", signature.Options.Select(o =>
            "new " + Q + "CommandOption(" + Literal(o.Name) + ", " + Nullable(o.Shortcut) + ", " + Bool(o.AcceptsValue) + ", " + Bool(o.ValueRequired) + ", "
            + Bool(o.IsArray) + ", " + Nullable(o.Default) + ", " + List(o.Defaults) + ", " + Literal(o.Description) + ")")));
        b.Append(" })");
        return b.ToString();
    }

    private static string AliasesCode(string aliases)
    {
        var list = aliases.Split('|').Select(static a => a.Trim()).Where(static a => a.Length > 0).ToList();
        return list.Count == 0 ? "null" : "new string[] { " + string.Join(", ", list.Select(Literal)) + " }";
    }

    private static string Bool(bool value) => value ? "true" : "false";

    private static string Nullable(string? value) => value is null ? "null" : Literal(value);

    private static string List(IReadOnlyList<string>? values) => values is null ? "null" : "new string[] { " + string.Join(", ", values.Select(Literal)) + " }";

    private static string Literal(string value) => SymbolDisplay.FormatLiteral(value, quote: true);

    private static void Emit(SourceProductionContext spc, ImmutableArray<CommandModel> commands, ImmutableArray<string> configFiles)
    {
        var byName = new Dictionary<string, CommandModel>(StringComparer.Ordinal);
        var registrations = new List<(string Name, string Code)>();
        foreach (var model in commands.OrderBy(static m => m.Fqn, StringComparer.Ordinal))
        {
            foreach (var problem in model.Problems)
                spc.ReportDiagnostic(Diagnostic.Create(All.First(d => d.Id == problem.Id), problem.Location?.ToLocation(), problem.Args.ToArray()));
            if (model.Name is null)
                continue;
            if (byName.TryGetValue(model.Name, out var first))
            {
                spc.ReportDiagnostic(Diagnostic.Create(DuplicateName, model.Location?.ToLocation(), Short(first.Fqn), Short(model.Fqn), model.Name));
                continue;
            }
            byName[model.Name] = model;
            if (model.Registration is not null && model.Problems.IsEmpty)
                registrations.Add((model.Name, model.Registration));
        }

        var files = configFiles.Distinct().OrderBy(static f => f, StringComparer.Ordinal).ToList();
        if (registrations.Count == 0 && files.Count == 0)
            return;

        var source = new StringBuilder();
        source.AppendLine("// <auto-generated/>");
        source.AppendLine("namespace LaraNet.Generated");
        source.AppendLine("{");
        source.AppendLine("    /// <summary>This assembly's Artisan commands and config files (LaraNet M22).</summary>");
        source.AppendLine("    internal static class ConsoleRegistrations");
        source.AppendLine("    {");
        source.AppendLine("#pragma warning disable CA2255");
        source.AppendLine("        [global::System.Runtime.CompilerServices.ModuleInitializer]");
        source.AppendLine("#pragma warning restore CA2255");
        source.AppendLine("        internal static void Register()");
        source.AppendLine("        {");
        foreach (var file in files)
            source.Append("            ").AppendLine(file);
        foreach (var (_, code) in registrations.OrderBy(static r => r.Name, StringComparer.Ordinal))
            source.Append("            ").AppendLine(code);
        source.AppendLine("        }");
        source.AppendLine("    }");
        source.AppendLine("}");
        spc.AddSource("LaraNet.Console.Registrations.g.cs", source.ToString());
    }

    private static string Short(string fqn) => fqn.StartsWith("global::", StringComparison.Ordinal) ? fqn.Substring(8) : fqn;

    private static bool InheritsFrom(INamedTypeSymbol symbol, string full)
    {
        for (var t = symbol.BaseType; t is not null; t = t.BaseType)
            if (t.ToDisplayString() == full)
                return true;
        return false;
    }

    private static bool Reachable(INamedTypeSymbol symbol)
    {
        for (var t = symbol; t is not null; t = t.ContainingType)
        {
            if (t.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal) || t.IsFileLocal)
                return false;
        }
        return true;
    }
}
