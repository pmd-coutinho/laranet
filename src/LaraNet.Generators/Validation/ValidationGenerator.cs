using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using LaraNet.Core.Validation;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace LaraNet.Generators.Validation;

/// <summary>
/// M15: for every form request that declares <c>Rules()</c>, writes the reflection-free conversion of the bound form
/// into validation data (registered in a module initializer with <c>FormValidationData.Register</c>), and checks
/// the rules it can read (a <c>new RuleSet { ["key"] = "rules" }</c> initializer) against the rule catalog and the
/// form's members: LN200-LN208 and LN210, reported at the rule string. LN209 reports a member that looks like one of
/// <c>IFormRequest</c>'s validation members but does not implement it, so validation would silently skip it.
/// </summary>
[Generator]
public sealed class ValidationGenerator : IIncrementalGenerator
{
    private const string FormRequestMeta = "LaraNet.Core.Http.IFormRequest";
    private const string Data = "global::LaraNet.Core.Validation.FormValidationData";
    private const string Category = "LaraNet.Validation";

    internal static readonly DiagnosticDescriptor UnknownRule = new("LN200", "Unknown validation rule",
        "'{0}' is not a Laravel validation rule{1}; it fails at run time unless Validator.Extend registers it", Category,
        DiagnosticSeverity.Warning, isEnabledByDefault: true);
    internal static readonly DiagnosticDescriptor TooFewParameters = new("LN201", "Too few rule parameters",
        "The '{0}' rule needs at least {1} parameter(s) but has {2}; Laravel throws when it runs", Category,
        DiagnosticSeverity.Error, isEnabledByDefault: true);
    internal static readonly DiagnosticDescriptor InvalidParameter = new("LN202", "Invalid rule parameter",
        "The '{0}' rule has an invalid parameter: {1}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);
    internal static readonly DiagnosticDescriptor UnknownKey = new("LN203", "Rule key is not a form member",
        "'{0}' has no member '{1}' (JSON name), so the value of '{2}' is always missing", Category,
        DiagnosticSeverity.Warning, isEnabledByDefault: true);
    internal static readonly DiagnosticDescriptor PathMismatch = new("LN204", "Rule key does not match the form's type",
        "The key '{0}' reads '{1}' inside '{2}', which is {3}; a wildcard or nested key needs a collection, dictionary or object",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);
    internal static readonly DiagnosticDescriptor RuleCannotApply = new("LN205", "Rule cannot apply to the member's type",
        "The '{0}' rule always fails on '{1}', which is {2}", Category, DiagnosticSeverity.Error, isEnabledByDefault: true);
    internal static readonly DiagnosticDescriptor UnknownField = new("LN206", "Rule parameter names no form member",
        "The '{0}' rule names the field '{1}', which is not a member of '{2}'", Category,
        DiagnosticSeverity.Warning, isEnabledByDefault: true);
    internal static readonly DiagnosticDescriptor Inaccessible = new("LN207", "Form with rules is not accessible",
        "'{0}' declares Rules() but is not accessible to generated code (make it and its containing types public or internal, and not generic)",
        Category, DiagnosticSeverity.Error, isEnabledByDefault: true);
    internal static readonly DiagnosticDescriptor TooManyParameters = new("LN208", "Rule parameters are ignored",
        "The '{0}' rule reads at most {1} parameter(s) but has {2}; Laravel ignores the rest", Category,
        DiagnosticSeverity.Warning, isEnabledByDefault: true);
    internal static readonly DiagnosticDescriptor UnusedFormMember = new("LN209", "Form request member is never used",
        "'{0}' does not implement IFormRequest.{1} ({2}), so validation never calls it; {3}", Category,
        DiagnosticSeverity.Error, isEnabledByDefault: true);
    internal static readonly DiagnosticDescriptor MissingConfirmation = new("LN210", "Confirmation field is not a form member",
        "The 'confirmed' rule on '{0}' reads the field '{1}', which is not a member of '{2}'; name the member with [JsonPropertyName(\"{1}\")]",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var forms = context.SyntaxProvider
            .CreateSyntaxProvider(
                predicate: static (node, _) => node is TypeDeclarationSyntax { BaseList: not null } and (ClassDeclarationSyntax or RecordDeclarationSyntax),
                transform: static (ctx, ct) => FormModel.Create(ctx, ct))
            .Where(static m => m is not null)
            .Select(static (m, _) => m!);

        context.RegisterSourceOutput(forms, static (spc, model) =>
        {
            foreach (var d in model.Diagnostics)
                spc.ReportDiagnostic(Diagnostic.Create(Descriptor(d.Id), d.Location?.ToLocation(), d.Args.AsEnumerable().Cast<object>().ToArray()));
        });

        var sources = forms.Select(static (m, _) => m.Converter).Where(static c => c.Length > 0).Collect();
        context.RegisterSourceOutput(sources, static (spc, converters) => Emit(spc, converters));
    }

    private static DiagnosticDescriptor Descriptor(string id) => id switch
    {
        "LN200" => UnknownRule,
        "LN201" => TooFewParameters,
        "LN202" => InvalidParameter,
        "LN203" => UnknownKey,
        "LN204" => PathMismatch,
        "LN205" => RuleCannotApply,
        "LN206" => UnknownField,
        "LN207" => Inaccessible,
        "LN209" => UnusedFormMember,
        "LN210" => MissingConfirmation,
        _ => TooManyParameters,
    };

    private static void Emit(SourceProductionContext spc, IReadOnlyList<string> converters)
    {
        if (converters.Count == 0)
            return;
        var source = new StringBuilder();
        source.AppendLine("// <auto-generated/>");
        source.AppendLine("#nullable enable");
        source.AppendLine("#pragma warning disable CS0618, CS8600, CS8602, CS8603, CS8604, CA2255");
        source.AppendLine("namespace LaraNet.Generated");
        source.AppendLine("{");
        source.AppendLine("    /// <summary>M15: the validation data of this assembly's form requests with rules (no reflection).</summary>");
        source.AppendLine("    [global::System.ComponentModel.EditorBrowsable(global::System.ComponentModel.EditorBrowsableState.Never)]");
        source.AppendLine("    internal static class GeneratedFormValidationData");
        source.AppendLine("    {");
        source.AppendLine("        [global::System.Runtime.CompilerServices.ModuleInitializer]");
        source.AppendLine("        internal static void Register()");
        source.AppendLine("        {");
        foreach (var converter in converters.OrderBy(static c => c, StringComparer.Ordinal))
            source.AppendLine(converter.Substring(0, converter.IndexOf('\n')));
        source.AppendLine("        }");
        foreach (var converter in converters.OrderBy(static c => c, StringComparer.Ordinal))
            source.Append(converter.Substring(converter.IndexOf('\n') + 1));
        source.AppendLine("    }");
        source.AppendLine("}");
        spc.AddSource("LaraNet.Validation.FormData.g.cs", source.ToString());
    }

    // ------------------------------------------------------------------------------------------------- models

    internal sealed record LocationInfo(string Path, TextSpan Span, LinePositionSpan Lines)
    {
        public Location ToLocation() => Location.Create(Path, Span, Lines);

        public static LocationInfo? From(Location? location)
            => location is null || location.SourceTree is null ? null
                : new LocationInfo(location.SourceTree.FilePath, location.SourceSpan, location.GetLineSpan().Span);
    }

    internal sealed record DiagnosticModel(string Id, LocationInfo? Location, EquatableArray<string> Args);

    /// <summary>One form: its converter (first line registers it, the rest are methods) and its diagnostics.</summary>
    internal sealed record FormModel(string Converter, EquatableArray<DiagnosticModel> Diagnostics)
    {
        public static FormModel? Create(GeneratorSyntaxContext ctx, CancellationToken ct)
        {
            var declaration = (TypeDeclarationSyntax)ctx.Node;
            if (ctx.SemanticModel.GetDeclaredSymbol(declaration, ct) is not INamedTypeSymbol type || type.IsStatic || type.IsValueType)
                return null;
            var formInterface = type.AllInterfaces.FirstOrDefault(static i => i.ToDisplayString() == FormRequestMeta);
            if (formInterface is null)
                return null;
            var rulesMembers = formInterface.GetMembers("Rules").OfType<IMethodSymbol>().ToList();
            if (rulesMembers.Count == 0)
                return null;
            // One model per type: a partial type is read from its first declaration.
            if (type.DeclaringSyntaxReferences.Length > 1 && type.DeclaringSyntaxReferences[0].GetSyntax(ct) != declaration)
                return null;
            var diagnostics = UnusedMembers(type, formInterface);
            IMethodSymbol? rules = null;
            foreach (var candidate in rulesMembers)
            {
                if (type.FindImplementationForInterfaceMember(candidate) is IMethodSymbol impl && impl.ContainingType.TypeKind != TypeKind.Interface)
                {
                    rules = impl;
                    if (candidate.Parameters.Length == 0)
                        break;
                }
            }
            if (rules is null)
                return diagnostics.Count == 0 ? null : new FormModel(string.Empty, new EquatableArray<DiagnosticModel>(diagnostics));

            var declaresRules = SymbolEqualityComparer.Default.Equals(rules.ContainingType, type);
            if (!IsAccessible(type))
            {
                if (declaresRules)
                    diagnostics.Add(new DiagnosticModel("LN207", LocationInfo.From(declaration.Identifier.GetLocation()), new EquatableArray<string>(new[] { type.ToDisplayString() })));
                return new FormModel(string.Empty, new EquatableArray<DiagnosticModel>(diagnostics));
            }
            if (declaresRules)
                diagnostics.AddRange(Check(ctx.SemanticModel, rules, type, ct));
            if (type.IsAbstract)
                return diagnostics.Count == 0 ? null : new FormModel(string.Empty, new EquatableArray<DiagnosticModel>(diagnostics));

            var shapes = new ShapeBuilder(ctx.SemanticModel.Compilation);
            var root = shapes.Of(type);
            var constantRules = declaresRules && HasConstantRules(ctx.SemanticModel, rules, ct);
            var converter = new ConverterWriter(type).Write(root, constantRules);
            return new FormModel(converter, new EquatableArray<DiagnosticModel>(diagnostics));
        }

        // P4: true when Rules() always returns the same rules, so the runtime may compile them once and stop calling
        // Rules(): its body is `=> new() { [...] = ... }` or a lone `return new RuleSet { ... };`, every key is a
        // constant string, and every value is a constant string or a collection expression of constant strings and
        // Rule.In / Rule.NotIn calls with constant arguments. Anything else (a field, a call, a condition) keeps the
        // per-request Rules() call, as Laravel's rules() runs on every request.
        internal static bool HasConstantRules(SemanticModel model, IMethodSymbol rules, CancellationToken ct)
        {
            if (rules.IsStatic || rules.DeclaringSyntaxReferences.Length != 1 ||
                rules.DeclaringSyntaxReferences[0].GetSyntax(ct) is not MethodDeclarationSyntax method ||
                method.SyntaxTree != model.SyntaxTree)
                return false;
            var returned = method.ExpressionBody?.Expression;
            if (returned is null && method.Body is { Statements.Count: 1 } body && body.Statements[0] is ReturnStatementSyntax { Expression: { } expression })
                returned = expression;
            if (returned is not BaseObjectCreationExpressionSyntax { Initializer: { } initializer } creation ||
                creation.ArgumentList is { Arguments.Count: > 0 } ||
                !initializer.IsKind(SyntaxKind.ObjectInitializerExpression) ||
                !IsFrameworkType(model.GetTypeInfo(creation, ct).Type, "LaraNet.Core.Validation.RuleSet"))
                return false;
            foreach (var entry in initializer.Expressions)
            {
                if (entry is not AssignmentExpressionSyntax { Left: ImplicitElementAccessSyntax { ArgumentList.Arguments.Count: 1 } access, Right: var value } ||
                    !IsConstantString(model, access.ArgumentList.Arguments[0].Expression, ct) ||
                    !IsConstantRuleList(model, value, ct))
                    return false;
            }
            return true;
        }

        // The framework's own type, not one of the same name declared in the application (which the compiler prefers
        // to the imported one, with only warning CS0436): its Rule.In could read anything.
        private static bool IsFrameworkType(ITypeSymbol? type, string name)
            => type is not null && type.ToDisplayString() == name && type.ContainingAssembly?.Name == "LaraNet.Core";

        private static bool IsConstantString(SemanticModel model, ExpressionSyntax expression, CancellationToken ct)
            => model.GetConstantValue(expression, ct) is { HasValue: true, Value: string };

        private static bool IsConstantRuleList(SemanticModel model, ExpressionSyntax value, CancellationToken ct)
        {
            if (IsConstantString(model, value, ct))
                return true;
            if (value is not CollectionExpressionSyntax collection)
                return false;
            foreach (var element in collection.Elements)
            {
                if (element is not ExpressionElementSyntax { Expression: var item } ||
                    !(IsConstantString(model, item, ct) || IsConstantInRule(model, item, ct)))
                    return false;
            }
            return true;
        }

        private static bool IsConstantInRule(SemanticModel model, ExpressionSyntax expression, CancellationToken ct)
        {
            if (expression is not InvocationExpressionSyntax invocation ||
                model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol { IsStatic: true, Name: "In" or "NotIn" } called ||
                !IsFrameworkType(called.ContainingType, "LaraNet.Core.Validation.Rule") ||
                invocation.ArgumentList.Arguments.Count == 0)
                return false;
            foreach (var argument in invocation.ArgumentList.Arguments)
            {
                if (argument.NameColon is not null || !argument.RefKindKeyword.IsKind(SyntaxKind.None) ||
                    model.GetConstantValue(argument.Expression, ct) is not { HasValue: true, Value: not null })
                    return false;
            }
            return true;
        }

        private static readonly string[] ValidationMembers =
            { "Rules", "Messages", "Attributes", "StopOnFirstFailure", "PrepareForValidation", "WithValidator", "Validate" };

        // LN209: a member this type declares with the name and arity of an IFormRequest validation member that is not
        // (an override of) its implementation: a derived type whose base already implements the interface, or a wrong
        // return or parameter type. The interface's default member would run instead, silently.
        private static List<DiagnosticModel> UnusedMembers(INamedTypeSymbol type, INamedTypeSymbol formInterface)
        {
            var diagnostics = new List<DiagnosticModel>();
            foreach (var name in ValidationMembers)
            {
                foreach (var expected in formInterface.GetMembers(name))
                {
                    var implementation = type.FindImplementationForInterfaceMember(expected);
                    var parameters = expected is IMethodSymbol m ? m.Parameters.Length : -1;
                    foreach (var declared in type.GetMembers(name))
                    {
                        if (declared.IsImplicitlyDeclared || declared.Locations.FirstOrDefault(static l => l.IsInSource) is not { } location)
                            continue;
                        var sameKind = parameters >= 0
                            ? declared is IMethodSymbol { MethodKind: MethodKind.Ordinary } method && method.Parameters.Length == parameters
                            : declared is IPropertySymbol or IFieldSymbol;
                        if (!sameKind || Implements(declared, implementation))
                            continue;
                        var signature = expected.ToDisplayString(SignatureFormat);
                        var hint = SameSignature(declared, expected)
                            ? "a base type already implements IFormRequest: list IFormRequest again in this type's base list, or override the base member"
                            : $"declare it as '{signature}'";
                        diagnostics.Add(new DiagnosticModel("LN209", LocationInfo.From(location),
                            new EquatableArray<string>(new[] { type.Name + "." + name, name, signature, hint })));
                    }
                }
            }
            return diagnostics;
        }

        private static readonly SymbolDisplayFormat SignatureFormat = new SymbolDisplayFormat(
            typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameOnly,
            genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
            memberOptions: SymbolDisplayMemberOptions.IncludeType | SymbolDisplayMemberOptions.IncludeParameters,
            parameterOptions: SymbolDisplayParameterOptions.IncludeType,
            miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

        private static bool Implements(ISymbol declared, ISymbol? implementation)
        {
            if (implementation is null)
                return false;
            for (ISymbol? current = declared; current is not null;
                 current = current switch { IMethodSymbol m => m.OverriddenMethod, IPropertySymbol p => p.OverriddenProperty, _ => null })
            {
                if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, implementation.OriginalDefinition))
                    return true;
            }
            return false;
        }

        private static bool SameSignature(ISymbol declared, ISymbol expected)
        {
            switch (declared, expected)
            {
                case (IMethodSymbol a, IMethodSymbol b):
                    return !a.IsStatic && a.DeclaredAccessibility == Accessibility.Public &&
                           SymbolEqualityComparer.Default.Equals(a.ReturnType, b.ReturnType) &&
                           a.Parameters.Select(static p => p.Type).SequenceEqual(b.Parameters.Select(static p => p.Type), SymbolEqualityComparer.Default);
                case (IPropertySymbol a, IPropertySymbol b):
                    return !a.IsStatic && a.DeclaredAccessibility == Accessibility.Public && SymbolEqualityComparer.Default.Equals(a.Type, b.Type);
                default:
                    return false;
            }
        }

        private static bool IsAccessible(INamedTypeSymbol type)
        {
            for (var t = type; t is not null; t = t.ContainingType)
            {
                if (t.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal) || t.IsGenericType)
                    return false;
            }
            return true;
        }

        private static EquatableArray<DiagnosticModel> Check(SemanticModel model, IMethodSymbol rules, INamedTypeSymbol type, CancellationToken ct)
        {
            var diagnostics = new List<DiagnosticModel>();
            var root = new ShapeBuilder(model.Compilation).Of(type);
            foreach (var reference in rules.DeclaringSyntaxReferences)
            {
                if (reference.GetSyntax(ct) is not MethodDeclarationSyntax method || method.SyntaxTree != model.SyntaxTree)
                    continue;
                var checker = new RuleChecker(model, root, type.Name, diagnostics, ct);
                foreach (var initializer in RuleSetInitializers(method))
                    checker.CheckInitializer(initializer);
            }
            return new EquatableArray<DiagnosticModel>(diagnostics);
        }

        // The initializers of the RuleSet the method returns: `=> new() { ... }` or `return new RuleSet { ... };`.
        private static IEnumerable<InitializerExpressionSyntax> RuleSetInitializers(MethodDeclarationSyntax method)
        {
            var returned = new List<ExpressionSyntax>();
            if (method.ExpressionBody is { } arrow)
                returned.Add(arrow.Expression);
            else if (method.Body is { } body)
                returned.AddRange(body.DescendantNodes().OfType<ReturnStatementSyntax>().Where(static r => r.Expression is not null).Select(static r => r.Expression!));
            foreach (var expression in returned)
            {
                if (expression is BaseObjectCreationExpressionSyntax { Initializer: { } initializer })
                    yield return initializer;
            }
        }
    }

    // ------------------------------------------------------------------------------------------------- shapes

    internal enum Kind
    {
        String,
        Number,
        Integer,
        Bool,
        Date,
        Guid,
        Enum,
        File,
        Collection,
        Map,
        Object,
        Json,
        Unknown,
    }

    internal sealed class Member
    {
        public Member(string json, string clr, ITypeSymbol type, Shape shape)
        {
            Json = json;
            Clr = clr;
            Type = type;
            Shape = shape;
        }

        public string Json { get; }
        public string Clr { get; }
        public ITypeSymbol Type { get; }
        public Shape Shape { get; }
    }

    internal sealed class Shape
    {
        public Shape(Kind kind, ITypeSymbol type)
        {
            Kind = kind;
            Type = type;
        }

        public Kind Kind { get; }
        public ITypeSymbol Type { get; }
        public ITypeSymbol? ElementType { get; set; }
        public Shape? Element { get; set; }
        public List<Member> Members { get; } = new();

        public string Describe() => Kind switch
        {
            Kind.String => "a string",
            Kind.Number => "a number",
            Kind.Integer => "an integer",
            Kind.Bool => "a boolean",
            Kind.Date => "a date or time (sent as a string)",
            Kind.Guid => "a GUID (sent as a string)",
            Kind.Enum => "an enum (sent as its number)",
            Kind.File => "a file",
            Kind.Collection => "a list",
            Kind.Map => "a dictionary",
            Kind.Object => "an object",
            _ => "of type " + Type.ToDisplayString(),
        };
    }

    internal sealed class ShapeBuilder
    {
        private readonly Dictionary<ITypeSymbol, Shape> _objects = new(SymbolEqualityComparer.Default);

        public ShapeBuilder(Compilation compilation) => _ = compilation;

        public Shape Of(ITypeSymbol type)
        {
            // Names are compared without the nullable annotation (IFormFile? is IFormFile).
            type = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
            if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
                type = nullable.TypeArguments[0];
            switch (type.SpecialType)
            {
                case SpecialType.System_String:
                case SpecialType.System_Char:
                    return new Shape(Kind.String, type);
                case SpecialType.System_Boolean:
                    return new Shape(Kind.Bool, type);
                case SpecialType.System_SByte:
                case SpecialType.System_Byte:
                case SpecialType.System_Int16:
                case SpecialType.System_UInt16:
                case SpecialType.System_Int32:
                case SpecialType.System_UInt32:
                case SpecialType.System_Int64:
                case SpecialType.System_UInt64:
                    return new Shape(Kind.Integer, type);
                case SpecialType.System_Single:
                case SpecialType.System_Double:
                case SpecialType.System_Decimal:
                    return new Shape(Kind.Number, type);
                case SpecialType.System_DateTime:
                    return new Shape(Kind.Date, type);
                case SpecialType.System_Object:
                    return new Shape(Kind.Unknown, type);
            }
            if (type.TypeKind == TypeKind.Enum)
                return new Shape(Kind.Enum, type);
            switch (type.ToDisplayString())
            {
                case "System.Guid":
                    return new Shape(Kind.Guid, type);
                case "System.DateTimeOffset":
                case "System.DateOnly":
                case "System.TimeOnly":
                case "System.TimeSpan":
                    return new Shape(Kind.Date, type);
                case "System.Text.Json.JsonElement":
                case "LaraNet.Core.Validation.ValidationArray":
                    return new Shape(Kind.Json, type);
                case "Microsoft.AspNetCore.Http.IFormFile":
                case "LaraNet.Core.Validation.ValidationFile":
                    return new Shape(Kind.File, type);
            }
            if (type is IArrayTypeSymbol array)
                return new Shape(Kind.Collection, type) { ElementType = array.ElementType, Element = Of(array.ElementType) };

            var enumerables = (type is INamedTypeSymbol named && named.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T
                    ? new[] { named } : Array.Empty<INamedTypeSymbol>())
                .Concat(type.AllInterfaces.Where(static i => i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T))
                .ToList();
            if (enumerables.Count > 0)
            {
                var pair = enumerables.Select(static e => e.TypeArguments[0]).OfType<INamedTypeSymbol>()
                    .FirstOrDefault(static t => t.OriginalDefinition.ToDisplayString() == "System.Collections.Generic.KeyValuePair<TKey, TValue>");
                if (pair is not null)
                    return new Shape(Kind.Map, type) { ElementType = pair.TypeArguments[1], Element = Of(pair.TypeArguments[1]) };
                var element = enumerables[0].TypeArguments[0];
                return new Shape(Kind.Collection, type) { ElementType = element, Element = Of(element) };
            }

            if (type is not INamedTypeSymbol objectType || type.TypeKind is not (TypeKind.Class or TypeKind.Struct) ||
                IsSystem(type) || objectType.IsGenericType && objectType.IsUnboundGenericType)
                return new Shape(Kind.Unknown, type);
            if (_objects.TryGetValue(type, out var existing))
                return existing;
            var shape = new Shape(Kind.Object, type);
            _objects[type] = shape;
            foreach (var (json, property) in Properties(objectType))
                shape.Members.Add(new Member(json, property.Name, property.Type, Of(property.Type)));
            return shape;
        }

        private static bool IsSystem(ITypeSymbol type)
        {
            var ns = type.ContainingNamespace?.ToDisplayString() ?? string.Empty;
            return ns == "System" || ns.StartsWith("System.", StringComparison.Ordinal) || ns.StartsWith("Microsoft.", StringComparison.Ordinal);
        }

        // Public readable instance properties that JSON can set (a setter or init, or a constructor parameter of the
        // same name), the most-derived declaration of each name, base type first.
        private static IEnumerable<(string Json, IPropertySymbol Property)> Properties(INamedTypeSymbol type)
        {
            var chain = new List<INamedTypeSymbol>();
            for (var t = type; t is not null && t.SpecialType != SpecialType.System_Object; t = t.BaseType)
                chain.Add(t);
            var parameterNames = new HashSet<string>(
                type.InstanceConstructors.Where(static c => c.DeclaredAccessibility == Accessibility.Public)
                    .SelectMany(static c => c.Parameters).Select(static p => p.Name),
                StringComparer.OrdinalIgnoreCase);
            var isForm = type.AllInterfaces.Any(static i => i.ToDisplayString() == FormRequestMeta);
            var deciding = new Dictionary<string, IPropertySymbol>(StringComparer.Ordinal);
            foreach (var t in chain)
            {
                foreach (var property in t.GetMembers().OfType<IPropertySymbol>())
                {
                    if (!deciding.ContainsKey(property.Name) && property.DeclaredAccessibility == Accessibility.Public)
                        deciding[property.Name] = property;
                }
            }
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var i = chain.Count - 1; i >= 0; i--)
            {
                foreach (var member in chain[i].GetMembers().OfType<IPropertySymbol>())
                {
                    if (!deciding.TryGetValue(member.Name, out var property) || !seen.Add(member.Name))
                        continue;
                    if (property.IsStatic || property.IsIndexer || property.GetMethod is not { DeclaredAccessibility: Accessibility.Public } ||
                        property.Name == "EqualityContract" || isForm && property.Name == "StopOnFirstFailure" || IsIgnored(property))
                        continue;
                    if (property.SetMethod is null && !parameterNames.Contains(property.Name))
                        continue;
                    yield return (JsonName(property, type), property);
                }
            }
        }

        private static bool IsIgnored(ISymbol symbol)
            => symbol.GetAttributes().Any(static a => a.AttributeClass?.ToDisplayString() is "System.Text.Json.Serialization.JsonIgnoreAttribute" or "System.Text.Json.Serialization.JsonExtensionDataAttribute");

        // The key the binder reads: [FromQuery(Name = ...)] on the property or its constructor parameter (query
        // forms), then [JsonPropertyName], then the camelCase name.
        private static string JsonName(IPropertySymbol property, INamedTypeSymbol type)
        {
            var parameters = type.InstanceConstructors.SelectMany(static c => c.Parameters)
                .Where(p => string.Equals(p.Name, property.Name, StringComparison.OrdinalIgnoreCase));
            foreach (var symbol in new ISymbol[] { property }.Concat(parameters))
            {
                foreach (var attribute in symbol.GetAttributes())
                {
                    if (attribute.AttributeClass?.ToDisplayString() == "LaraNet.Core.Routing.FromQueryAttribute" &&
                        attribute.NamedArguments.FirstOrDefault(static a => a.Key == "Name").Value.Value is string queryName)
                        return queryName;
                }
            }
            foreach (var attribute in property.GetAttributes())
            {
                if (attribute.AttributeClass?.ToDisplayString() == "System.Text.Json.Serialization.JsonPropertyNameAttribute" &&
                    attribute.ConstructorArguments.Length == 1 && attribute.ConstructorArguments[0].Value is string name)
                    return name;
            }
            return CamelCase(property.Name);
        }

        /// <summary>System.Text.Json's JsonNamingPolicy.CamelCase.</summary>
        internal static string CamelCase(string name)
        {
            if (string.IsNullOrEmpty(name) || !char.IsUpper(name[0]))
                return name;
            var chars = name.ToCharArray();
            for (var i = 0; i < chars.Length; i++)
            {
                if (i == 1 && !char.IsUpper(chars[i]))
                    break;
                var hasNext = i + 1 < chars.Length;
                if (i > 0 && hasNext && !char.IsUpper(chars[i + 1]))
                {
                    if (chars[i + 1] == ' ')
                        chars[i] = char.ToLowerInvariant(chars[i]);
                    break;
                }
                chars[i] = char.ToLowerInvariant(chars[i]);
            }
            return new string(chars);
        }
    }

    // ------------------------------------------------------------------------------------------------- converter

    /// <summary>Writes the conversion of a form: a registration line, then one method per object type.</summary>
    internal sealed class ConverterWriter
    {
        private static readonly SymbolDisplayFormat Fqn = SymbolDisplayFormat.FullyQualifiedFormat
            .WithMiscellaneousOptions(SymbolDisplayFormat.FullyQualifiedFormat.MiscellaneousOptions | SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
        private static readonly SymbolDisplayFormat FqnPlain = SymbolDisplayFormat.FullyQualifiedFormat;

        private readonly INamedTypeSymbol _form;
        private readonly string _prefix;
        private readonly Dictionary<ITypeSymbol, string> _methods = new(SymbolEqualityComparer.Default);
        private readonly Queue<Shape> _pending = new();
        private int _variable;

        public ConverterWriter(INamedTypeSymbol form)
        {
            _form = form;
            var name = new StringBuilder();
            foreach (var c in form.ToDisplayString())
                name.Append(char.IsLetterOrDigit(c) ? c : '_');
            _prefix = "Convert_" + name;
        }

        public string Write(Shape root, bool constantRules = false)
        {
            var text = new StringBuilder();
            var rootMethod = MethodFor(root);
            text.Append("            ").Append(Data).Append(".Register<").Append(_form.ToDisplayString(FqnPlain)).Append(">(").Append(rootMethod)
                .Append(constantRules ? ", constantRules: true);\n" : ");\n");
            while (_pending.Count > 0)
            {
                var shape = _pending.Dequeue();
                var typeName = shape.Type.ToDisplayString(FqnPlain);
                text.Append("        private static global::LaraNet.Core.Validation.ValidationArray ").Append(_methods[shape.Type])
                    .Append('(').Append(typeName).Append(" value)\n        {\n");
                text.Append("            var data = new global::LaraNet.Core.Validation.ValidationArray(").Append(shape.Members.Count.ToString(CultureInfo.InvariantCulture)).Append(");\n");
                foreach (var member in shape.Members)
                {
                    text.Append("            ").Append(Data).Append(".Set(data, ")
                        .Append(SymbolDisplay.FormatLiteral(member.Json, quote: true)).Append(", ")
                        .Append(Value("value." + Escape(member.Clr), member.Type, member.Shape)).Append(");\n");
                }
                text.Append("            return data;\n        }\n");
            }
            return text.ToString();
        }

        private string MethodFor(Shape shape)
        {
            if (!_methods.TryGetValue(shape.Type, out var name))
            {
                name = _prefix + "_" + _methods.Count.ToString(CultureInfo.InvariantCulture);
                _methods[shape.Type] = name;
                _pending.Enqueue(shape);
            }
            return name;
        }

        private static string Escape(string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

        // An expression of type object? for `expression` of `type`.
        private string Value(string expression, ITypeSymbol type, Shape shape)
        {
            if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            {
                var v = "v" + (_variable++).ToString(CultureInfo.InvariantCulture);
                return $"({expression} is {{ }} {v} ? {Value(v, nullable.TypeArguments[0], shape)} : null)";
            }
            switch (shape.Kind)
            {
                case Kind.String:
                case Kind.Bool:
                case Kind.Guid:
                case Kind.Date:
                case Kind.File:
                case Kind.Json:
                    return $"(object?){Data}.Value({expression})";
                case Kind.Integer:
                    return type.SpecialType == SpecialType.System_UInt64 ? $"(object?){Data}.Value({expression})" : $"(object?){Data}.Value((long){expression})";
                case Kind.Number:
                    return type.SpecialType == SpecialType.System_Decimal ? $"(object?){Data}.Value({expression})" : $"(object?){Data}.Value((double){expression})";
                case Kind.Enum:
                    return $"(object?){Data}.Value((long){expression})";
                case Kind.Collection:
                {
                    var item = "item" + (_variable++).ToString(CultureInfo.InvariantCulture);
                    return $"{Data}.List({expression}, static {item} => {Value(item, shape.ElementType!, shape.Element!)})";
                }
                case Kind.Map:
                {
                    var item = "item" + (_variable++).ToString(CultureInfo.InvariantCulture);
                    return $"{Data}.Map({expression}, static {item} => {Value(item, shape.ElementType!, shape.Element!)})";
                }
                case Kind.Object:
                {
                    var method = MethodFor(shape);
                    return type.IsValueType ? $"(object?){method}({expression})" : $"({expression} is null ? null : (object?){method}({expression}))";
                }
                default:
                    return type.IsValueType ? $"(object?){expression}.ToString()" : $"(object?){expression}?.ToString()";
            }
        }
    }

    // ------------------------------------------------------------------------------------------------- checks

    internal sealed class RuleChecker
    {
        private readonly SemanticModel _model;
        private readonly Shape _root;
        private readonly string _formName;
        private readonly List<DiagnosticModel> _diagnostics;
        private readonly CancellationToken _ct;

        public RuleChecker(SemanticModel model, Shape root, string formName, List<DiagnosticModel> diagnostics, CancellationToken ct)
        {
            _model = model;
            _root = root;
            _formName = formName;
            _diagnostics = diagnostics;
            _ct = ct;
        }

        public void CheckInitializer(InitializerExpressionSyntax initializer)
        {
            foreach (var expression in initializer.Expressions)
            {
                switch (expression)
                {
                    // ["key"] = rules
                    case AssignmentExpressionSyntax { Left: ImplicitElementAccessSyntax access, Right: var value } when access.ArgumentList.Arguments.Count == 1:
                        Check(access.ArgumentList.Arguments[0].Expression, value);
                        break;
                    // { "key", rules }
                    case InitializerExpressionSyntax { Expressions.Count: 2 } pair:
                        Check(pair.Expressions[0], pair.Expressions[1]);
                        break;
                }
            }
        }

        private void Check(ExpressionSyntax keyExpression, ExpressionSyntax value)
        {
            if (_model.GetConstantValue(keyExpression, _ct) is not { HasValue: true, Value: string key })
                return;
            var leaf = Resolve(key, keyExpression);
            foreach (var (rule, location) in Rules(value))
                CheckRule(rule, location, key, leaf);
        }

        // The rule strings of a value: a pipe-separated constant, or the constant strings of a list or array.
        private IEnumerable<(string Rule, Location Location)> Rules(ExpressionSyntax value)
        {
            if (_model.GetConstantValue(value, _ct) is { HasValue: true, Value: string rules })
            {
                var offset = 0;
                foreach (var part in RuleSyntax.SplitPipes(rules))
                {
                    yield return (part, Span(value, offset, part.Length));
                    offset += part.Length + 1;
                }
                yield break;
            }
            IEnumerable<SyntaxNode> elements = value switch
            {
                CollectionExpressionSyntax collection => collection.Elements.OfType<ExpressionElementSyntax>().Select(static e => e.Expression),
                ArrayCreationExpressionSyntax { Initializer: { } init } => init.Expressions,
                ImplicitArrayCreationExpressionSyntax { Initializer: { } init } => init.Expressions,
                _ => Enumerable.Empty<SyntaxNode>(),
            };
            foreach (var element in elements.OfType<ExpressionSyntax>())
            {
                if (_model.GetConstantValue(element, _ct) is { HasValue: true, Value: string rule })
                    yield return (rule, element.GetLocation());
                else if (IsFileRuleObject(element))
                    yield return ("\u0000file", element.GetLocation());
            }
        }

        private bool IsFileRuleObject(ExpressionSyntax element)
        {
            for (var t = _model.GetTypeInfo(element, _ct).Type; t is not null; t = t.BaseType)
            {
                if (t.ToDisplayString() == "LaraNet.Core.Validation.FileRule")
                    return true;
            }
            return false;
        }

        // A location inside a plain string literal, or the whole expression.
        private static Location Span(ExpressionSyntax value, int offset, int length)
        {
            if (value is LiteralExpressionSyntax literal && literal.Token.Text.Length == literal.Token.ValueText.Length + 2 && literal.Token.Text[0] == '"')
                return Location.Create(value.SyntaxTree, new TextSpan(literal.SpanStart + 1 + offset, length));
            return value.GetLocation();
        }

        private void Report(string id, Location location, params string[] args)
            => _diagnostics.Add(new DiagnosticModel(id, LocationInfo.From(location), new EquatableArray<string>(args)));

        // Walks the key's segments through the form's shape; null when nothing can be said about the leaf.
        private Shape? Resolve(string key, ExpressionSyntax keyExpression)
        {
            var segments = key.Replace("\\.", "\u0001").Split('.').Select(static s => s.Replace("\u0001", ".")).ToArray();
            Shape? shape = _root;
            var path = new List<string>();
            foreach (var segment in segments)
            {
                if (shape is null)
                    return null;
                switch (shape.Kind)
                {
                    case Kind.Json:
                    case Kind.Unknown:
                        return null;
                    case Kind.Collection:
                        if (segment != "*" && !segment.All(char.IsDigit))
                        {
                            Report("LN203", keyExpression.GetLocation(), path.Count == 0 ? _formName : string.Join(".", path), segment, key);
                            return null;
                        }
                        shape = shape.Element;
                        break;
                    case Kind.Map:
                        shape = shape.Element;
                        break;
                    case Kind.Object:
                        if (segment == "*")
                            return null;
                        var member = shape.Members.FirstOrDefault(m => m.Json == segment);
                        if (member is null)
                        {
                            Report("LN203", keyExpression.GetLocation(), path.Count == 0 ? _formName : string.Join(".", path), segment, key);
                            return null;
                        }
                        shape = member.Shape;
                        break;
                    default:
                        Report("LN204", keyExpression.GetLocation(), key, segment, string.Join(".", path), shape.Describe());
                        return null;
                }
                path.Add(segment);
            }
            return shape;
        }

        private void CheckRule(string rule, Location location, string key, Shape? leaf)
        {
            if (rule == "\u0000file")
            {
                if (leaf is not null && !Accepts(leaf, "File"))
                    Report("LN205", location, "File", key, leaf.Describe());
                return;
            }
            if (RuleSyntax.PhpTrim(rule).Length == 0)
                return;
            var name = RuleSyntax.Parse(rule, out var parameters);
            if (!RuleCatalog.TryGet(name, out var info))
            {
                var near = RuleCatalog.FindNearest(name);
                Report("LN200", location, RuleSyntax.Snake(name), near is null ? string.Empty : $" (did you mean '{near.Snake}'?)");
                return;
            }
            var count = rule.IndexOf(':') < 0 ? 0 : parameters.Length;
            if (count < info.MinParameters)
            {
                Report("LN201", location, info.Snake, info.MinParameters.ToString(CultureInfo.InvariantCulture), count.ToString(CultureInfo.InvariantCulture));
                return;
            }
            if (info.MaxParameters >= 0 && count > info.MaxParameters)
                Report("LN208", location, info.Snake, info.MaxParameters.ToString(CultureInfo.InvariantCulture), count.ToString(CultureInfo.InvariantCulture));

            if (info.Studly is "Regex" or "NotRegex" && !PcreSyntax.TryConvert(parameters[0], out _, out _, out var error))
                Report("LN202", location, info.Snake, error ?? "the pattern is not valid");
            if (info.Has(RuleFlags.NumericParameters))
            {
                foreach (var parameter in parameters)
                {
                    if (!IsNumeric(parameter))
                        Report("LN202", location, info.Snake, $"'{parameter}' is not a number");
                }
            }
            if (info.Has(RuleFlags.FieldParameters) || info.Has(RuleFlags.FirstParameterIsField))
            {
                var fields = info.Has(RuleFlags.FieldParameters) ? parameters : parameters.Take(1);
                foreach (var field in fields)
                {
                    var first = field.Split('.')[0];
                    if (_root.Kind == Kind.Object && first.Length > 0 && first != "*" && !_root.Members.Any(m => m.Json == first))
                        Report("LN206", location, info.Snake, field, _formName);
                }
            }
            if (info.Studly == "Confirmed")
                CheckConfirmation(location, key, count > 0 ? parameters[0] : key + "_confirmation");
            if (leaf is not null && !Accepts(leaf, info.Studly))
                Report("LN205", location, info.Snake, key, leaf.Describe());
        }

        // LN210: `confirmed` reads "{key}_confirmation" (or its parameter), which C#'s camelCase member names never give.
        private void CheckConfirmation(Location location, string key, string field)
        {
            if (field.Contains('*') || field.Contains("\\."))
                return;
            var segments = field.Split('.');
            var shape = _root;
            for (var i = 0; i < segments.Length; i++)
            {
                if (shape.Kind != Kind.Object)
                    return;
                var member = shape.Members.FirstOrDefault(m => m.Json == segments[i]);
                if (member is null)
                {
                    Report("LN210", location, key, field, i == 0 ? _formName : string.Join(".", segments.Take(i)));
                    return;
                }
                shape = member.Shape;
            }
        }

        private static bool IsNumeric(string text)
            => double.TryParse(RuleSyntax.PhpTrim(text), NumberStyles.Float, CultureInfo.InvariantCulture, out _);

        // False when the rule fails on every value of the leaf's kind.
        private static bool Accepts(Shape leaf, string rule)
        {
            var kind = leaf.Kind;
            if (kind is Kind.Json or Kind.Unknown)
                return true;
            var structured = kind is Kind.Collection or Kind.Map or Kind.Object;
            return rule switch
            {
                "File" or "Image" or "Mimes" or "Mimetypes" or "Extensions" or "Dimensions" => kind == Kind.File,
                "Array" or "List" => structured,
                // A date or time is sent as ISO text ("2026-12-15", "10:00:00", "2026-12-15T10:00:00+00:00") and a
                // GUID as 36 hex digits and dashes: neither is ever a number, letters only, an e-mail or a URL.
                "String" => kind is Kind.String or Kind.Date or Kind.Guid,
                "Alpha" or "Email" or "Url" => kind == Kind.String,
                "AlphaNum" => kind is not (Kind.Date or Kind.Guid),
                "Uuid" => kind is Kind.String or Kind.Guid,
                "Ulid" => kind == Kind.String,
                "Numeric" or "Decimal" => !structured && kind is not (Kind.Bool or Kind.File or Kind.Guid or Kind.Date),
                "Integer" => !structured && kind is not (Kind.File or Kind.Guid or Kind.Date),
                "Boolean" => !structured && kind is not (Kind.File or Kind.Guid or Kind.Date),
                "Date" => !structured && kind is not (Kind.Bool or Kind.File),
                _ => true,
            };
        }
    }
}
