using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace LaraNet.Generators.Factories;

/// <summary>
/// M19: completes model factories, Laravel's <c>database/factories</c>. A partial class deriving from
/// <c>LaraNet.Data.Factories.Factory&lt;TModel, TSelf&gt;</c> gets <c>New()</c>, the model's constructor call,
/// <c>ToAttributes</c>, the <c>DbContext</c> that saves the model and typed relation methods. The relations come from
/// the EF Core entity types: the <c>DbSet&lt;T&gt;</c> properties of the <c>DbContext</c> in the model's assembly that
/// has a <c>DbSet</c> of the model. A reference navigation (<c>Author</c>) gives <c>ForAuthor(...)</c>; a collection
/// navigation, or another entity's reference navigation to the model (named after that entity's <c>DbSet</c>,
/// <c>Posts</c>), gives <c>HasPosts(...)</c>.
/// </summary>
[Generator]
public sealed class FactoryGenerator : IIncrementalGenerator
{
    private const string FactoryMetadataName = "LaraNet.Data.Factories.Factory`2";
    private const string DbContextMetadataName = "Microsoft.EntityFrameworkCore.DbContext";
    private const string DbSetMetadataName = "Microsoft.EntityFrameworkCore.DbSet`1";
    private const string FactoriesNs = "global::LaraNet.Data.Factories";

    internal static readonly DiagnosticDescriptor NotPartial = Error("LN260", "Model factory must be partial",
        "The factory '{0}' must be declared partial, so the generator can add New(), NewModel() and its relation methods");
    internal static readonly DiagnosticDescriptor WrongSelf = Error("LN261", "A factory's second type argument must be the factory itself",
        "'{0}' derives from Factory<{1}, {2}>: the second type argument must be '{0}', so states and relations return '{0}'");
    internal static readonly DiagnosticDescriptor CannotConstruct = Error("LN262", "The factory cannot create its model",
        "The factory '{0}' cannot create '{1}': {2}. Override NewModel() in '{0}' to create it.");
    internal static readonly DiagnosticDescriptor DuplicateModel = Error("LN263", "Two factories for one model",
        "'{0}' has two factories, '{1}' and '{2}': relation methods could not tell which to use. Keep one, and make variants with states.");
    internal static readonly DiagnosticDescriptor NotAnEntity = Warning("LN264", "The factory's model is not an EF Core entity",
        "'{0}' is not the type of a DbSet<{0}> property of any DbContext in assembly '{1}', so '{2}' gets no relation methods and no CreateAsync(IServiceProvider). Add the DbSet, or pass a DbContext to CreateAsync.");
    internal static readonly DiagnosticDescriptor AmbiguousInverse = Warning("LN265", "Several navigations lead back to the factory's model",
        "'{0}' has several navigations to '{1}' ({2}), so '{3}' gets no Has{4}(...) method. Use Has(factory, (child, parent) => child.Navigation = parent).");
    internal static readonly DiagnosticDescriptor MemberCollision = Warning("LN266", "A generated factory member is already declared",
        "'{0}' already declares '{1}', so the generated '{1}' is skipped");
    internal static readonly DiagnosticDescriptor SeveralContexts = Warning("LN267", "The factory's model belongs to several DbContexts",
        "'{0}' has a DbSet in several DbContexts ({1}), so '{2}' gets no CreateAsync(IServiceProvider). Pass the DbContext: CreateAsync(db).");
    internal static readonly DiagnosticDescriptor BadShape = Error("LN268", "A model factory must be a top-level class with a parameterless constructor",
        "The factory '{0}' must be a non-abstract, non-generic, top-level class with a parameterless constructor: {1}");

    private static DiagnosticDescriptor Error(string id, string title, string format)
        => new(id, title, format, "LaraNet.Factories", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static DiagnosticDescriptor Warning(string id, string title, string format)
        => new(id, title, format, "LaraNet.Factories", DiagnosticSeverity.Warning, isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var factories = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is ClassDeclarationSyntax { BaseList: { } baseList } && baseList.Types.Any(static t => IsFactoryName(t.Type)),
                static (ctx, ct) => Extract(ctx, ct))
            .Where(static m => m is not null)
            .Select(static (m, _) => m!);

        context.RegisterSourceOutput(factories.Collect(), static (spc, all) => Emit(spc, all));
    }

    private static bool IsFactoryName(TypeSyntax type) => type switch
    {
        GenericNameSyntax g => g.Identifier.ValueText == "Factory" && g.TypeArgumentList.Arguments.Count == 2,
        QualifiedNameSyntax q => IsFactoryName(q.Right),
        AliasQualifiedNameSyntax a => IsFactoryName(a.Name),
        _ => false,
    };

    // ------------------------------------------------------------------------------------------------ models

    internal sealed record LocationInfo(string Path, TextSpan Span, LinePositionSpan Lines)
    {
        public Location ToLocation() => Location.Create(Path, Span, Lines);

        public static LocationInfo? From(Location? location)
            => location?.SourceTree is null ? null : new LocationInfo(location.SourceTree.FilePath, location.SourceSpan, location.GetLineSpan().Span);
    }

    internal sealed record DiagnosticInfo(string Id, LocationInfo? Location, EquatableArray<string> Args);

    /// <summary>A parent relation: <c>model.Nav = parent</c>, and <c>model.Fk = parent.Key</c> when both are known.</summary>
    internal sealed record ParentRelation(string Nav, string ParentType, string? Fk, string? Key, string? KeyType);

    /// <summary>
    /// A child relation <c>Has{Name}</c>: each child gets <c>child.ChildNav = parent</c> (and its foreign key), or is added
    /// to <c>parent.Collection</c> when the child has no navigation back.
    /// </summary>
    internal sealed record ChildRelation(string Name, string ChildType, string? ChildNav, string? ChildFk, string? Key, string? KeyType, string? Collection);

    internal sealed record FactoryModel(
        string FullName,
        string? Namespace,
        string ClassName,
        string ModelType,
        string ModelName,
        string? Context,
        EquatableArray<string> Scalars,
        EquatableArray<ParentRelation> Parents,
        EquatableArray<ChildRelation> Children,
        EquatableArray<string> UserMembers,
        bool EmitNewModel,
        bool Valid,
        EquatableArray<DiagnosticInfo> Diagnostics,
        LocationInfo? Location);

    // ------------------------------------------------------------------------------------------------ extraction

    private static FactoryModel? Extract(GeneratorSyntaxContext ctx, CancellationToken ct)
    {
        var declaration = (ClassDeclarationSyntax)ctx.Node;
        if (ctx.SemanticModel.GetDeclaredSymbol(declaration, ct) is not INamedTypeSymbol factory)
            return null;
        if (factory.BaseType is not { IsGenericType: true } baseType || GetMetadataName(baseType.OriginalDefinition) != FactoryMetadataName)
            return null;

        var location = LocationInfo.From(declaration.Identifier.GetLocation());
        var diagnostics = new List<DiagnosticInfo>();
        var valid = true;
        var fullName = factory.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var model = baseType.TypeArguments[0];
        var self = baseType.TypeArguments[1];
        var modelType = model.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        if (!declaration.Modifiers.Any(static m => m.IsKind(SyntaxKind.PartialKeyword)))
        {
            diagnostics.Add(new DiagnosticInfo(NotPartial.Id, location, Args(factory.Name)));
            valid = false;
        }
        if (!SymbolEqualityComparer.Default.Equals(self, factory))
        {
            diagnostics.Add(new DiagnosticInfo(WrongSelf.Id, location, Args(factory.Name, model.Name, self.Name)));
            valid = false;
        }

        var shapeProblems = new List<string>();
        if (factory.ContainingType is not null)
            shapeProblems.Add($"it is nested in '{factory.ContainingType.Name}'");
        if (factory.IsGenericType)
            shapeProblems.Add("it is generic");
        if (factory.IsAbstract)
            shapeProblems.Add("it is abstract");
        if (!factory.InstanceConstructors.Any(static c => c.Parameters.Length == 0))
            shapeProblems.Add("it has no parameterless constructor");
        if (shapeProblems.Count > 0)
        {
            diagnostics.Add(new DiagnosticInfo(BadShape.Id, location, Args(factory.Name, string.Join(", ", shapeProblems))));
            valid = false;
        }

        // Methods by signature, so a user's ForAuthor() leaves the generated ForAuthor(Author) alone.
        var userMembers = factory.GetMembers().Where(static m => !m.IsImplicitlyDeclared).Select(Signature).Distinct().OrderBy(static n => n, StringComparer.Ordinal).ToArray();
        var userNewModel = factory.GetMembers("NewModel").OfType<IMethodSymbol>().Any(static m => m.Parameters.Length == 0 && !m.IsImplicitlyDeclared);

        var emitNewModel = false;
        if (!userNewModel && model is INamedTypeSymbol namedModel)
        {
            var reason = WhyNotConstructible(namedModel, ctx.SemanticModel.Compilation.Assembly);
            if (reason is null)
                emitNewModel = true;
            else
            {
                diagnostics.Add(new DiagnosticInfo(CannotConstruct.Id, location, Args(factory.Name, model.Name, reason)));
                valid = false;
            }
        }

        // The EF Core entity types: every DbSet<T> of the DbContexts (in the model's assembly) that have a DbSet of the model.
        var contexts = model.ContainingAssembly is { } assembly ? FindContexts(assembly.GlobalNamespace, model, ct) : [];
        string? contextName = null;
        var entities = new Dictionary<ITypeSymbol, string>(SymbolEqualityComparer.Default);
        if (contexts.Count == 0)
        {
            diagnostics.Add(new DiagnosticInfo(NotAnEntity.Id, location, Args(model.Name, model.ContainingAssembly?.Name ?? "?", factory.Name)));
        }
        else
        {
            if (contexts.Count == 1)
                contextName = contexts[0].Context.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            else
                diagnostics.Add(new DiagnosticInfo(SeveralContexts.Id, location, Args(model.Name, string.Join(", ", contexts.Select(static c => c.Context.Name)), factory.Name)));
            foreach (var (_, sets) in contexts)
            {
                foreach (var (entity, setName) in sets)
                {
                    if (!entities.ContainsKey(entity))
                        entities[entity] = setName;
                }
            }
        }

        var properties = AllProperties(model).ToArray();
        var scalars = properties.Where(static p => p.GetMethod is { DeclaredAccessibility: Accessibility.Public } && IsScalar(p.Type))
            .Select(static p => p.Name).ToArray();

        var parents = new List<ParentRelation>();
        var children = new List<ChildRelation>();
        if (entities.Count > 0)
        {
            foreach (var property in properties)
            {
                if (!HasPublicSetter(property) || !entities.ContainsKey(property.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated)))
                    continue;
                var parent = (INamedTypeSymbol)property.Type;
                var (fk, key, keyType) = ForeignKey(properties, property, parent);
                parents.Add(new ParentRelation(property.Name, parent.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), fk, key, keyType));
            }

            var covered = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            foreach (var property in properties)
            {
                if (property.GetMethod is not { DeclaredAccessibility: Accessibility.Public } || ElementType(property.Type) is not { } element ||
                    !entities.ContainsKey(element) || !ImplementsCollectionOf(property.Type, element))
                    continue;
                covered.Add(element);
                var back = NavigationsTo(element, model).ToArray();
                var childNav = back.Length == 1 ? back[0] : null;
                var (fk, key, keyType) = childNav is null ? (null, null, null) : ForeignKey(AllProperties(element).ToArray(), childNav, (INamedTypeSymbol)model);
                children.Add(new ChildRelation(property.Name, element.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), childNav?.Name, fk, key, keyType, property.Name));
            }

            foreach (var pair in entities.OrderBy(static e => e.Value, StringComparer.Ordinal))
            {
                var entity = pair.Key;
                if (covered.Contains(entity))
                    continue;
                var back = NavigationsTo(entity, model).ToArray();
                if (back.Length == 0)
                    continue;
                if (back.Length > 1)
                {
                    diagnostics.Add(new DiagnosticInfo(AmbiguousInverse.Id, location,
                        Args(entity.Name, model.Name, string.Join(", ", back.Select(static b => b.Name)), factory.Name, pair.Value)));
                    continue;
                }
                var (fk, key, keyType) = ForeignKey(AllProperties(entity).ToArray(), back[0], (INamedTypeSymbol)model);
                children.Add(new ChildRelation(pair.Value, entity.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), back[0].Name, fk, key, keyType, null));
            }
        }

        var ns = factory.ContainingNamespace is { IsGlobalNamespace: false } containing ? containing.ToDisplayString() : null;
        return new FactoryModel(fullName, ns, factory.Name, modelType, model.Name, contextName,
            new EquatableArray<string>(scalars), new EquatableArray<ParentRelation>(parents.ToArray()), new EquatableArray<ChildRelation>(children.ToArray()),
            new EquatableArray<string>(userMembers), emitNewModel, valid, new EquatableArray<DiagnosticInfo>(diagnostics.ToArray()), location);
    }

    private static EquatableArray<string> Args(params string[] args) => new(args);

    private static string GetMetadataName(INamedTypeSymbol type)
    {
        var name = type.MetadataName;
        for (var ns = type.ContainingNamespace; ns is { IsGlobalNamespace: false }; ns = ns.ContainingNamespace)
            name = ns.MetadataName + "." + name;
        return name;
    }

    private static string? WhyNotConstructible(INamedTypeSymbol model, IAssemblySymbol compilation)
    {
        if (model.TypeKind != TypeKind.Class)
            return "it is not a class";
        if (model.IsAbstract)
            return "it is abstract";
        var ctor = model.InstanceConstructors.FirstOrDefault(static c => c.Parameters.Length == 0);
        if (ctor is null)
            return "it has no parameterless constructor";
        var accessible = ctor.DeclaredAccessibility == Accessibility.Public ||
                         (ctor.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedOrInternal &&
                          (SymbolEqualityComparer.Default.Equals(model.ContainingAssembly, compilation) || model.ContainingAssembly.GivesAccessTo(compilation)));
        if (!accessible)
            return "its parameterless constructor is not accessible";
        for (var type = model; type is not null; type = type.BaseType)
        {
            foreach (var member in type.GetMembers())
            {
                if (member is IPropertySymbol { IsRequired: true } or IFieldSymbol { IsRequired: true })
                    return $"it has the required member '{member.Name}'";
            }
        }
        return null;
    }

    private static List<(INamedTypeSymbol Context, List<(ITypeSymbol Entity, string SetName)> Sets)> FindContexts(INamespaceSymbol root, ITypeSymbol model, CancellationToken ct)
    {
        var result = new List<(INamedTypeSymbol, List<(ITypeSymbol, string)>)>();
        var stack = new Stack<INamespaceOrTypeSymbol>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var current = stack.Pop();
            foreach (var member in current.GetMembers())
            {
                if (member is INamespaceSymbol ns)
                {
                    stack.Push(ns);
                    continue;
                }
                if (member is not INamedTypeSymbol type)
                    continue;
                if (type.GetTypeMembers().Length > 0)
                    stack.Push(type);
                if (type.TypeKind != TypeKind.Class || !DerivesFrom(type, DbContextMetadataName))
                    continue;
                var sets = new List<(ITypeSymbol, string)>();
                foreach (var property in AllProperties(type))
                {
                    if (property.Type is INamedTypeSymbol { IsGenericType: true } setType && GetMetadataName(setType.OriginalDefinition) == DbSetMetadataName)
                        sets.Add((setType.TypeArguments[0], property.Name));
                }
                if (sets.Any(s => SymbolEqualityComparer.Default.Equals(s.Item1, model)))
                    result.Add((type, sets));
            }
        }
        return result;
    }

    private static bool DerivesFrom(INamedTypeSymbol type, string metadataName)
    {
        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (GetMetadataName(current) == metadataName)
                return true;
        }
        return false;
    }

    private static IEnumerable<IPropertySymbol> AllProperties(ITypeSymbol type)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            foreach (var member in current.GetMembers())
            {
                if (member is IPropertySymbol { IsStatic: false, IsIndexer: false, DeclaredAccessibility: Accessibility.Public } property && seen.Add(property.Name))
                    yield return property;
            }
        }
    }

    private static bool HasPublicSetter(IPropertySymbol property)
        => property.SetMethod is { DeclaredAccessibility: Accessibility.Public, IsInitOnly: false };

    private static bool IsScalar(ITypeSymbol type)
    {
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            type = nullable.TypeArguments[0];
        if (type.TypeKind == TypeKind.Enum)
            return true;
        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean:
            case SpecialType.System_Char:
            case SpecialType.System_SByte:
            case SpecialType.System_Byte:
            case SpecialType.System_Int16:
            case SpecialType.System_UInt16:
            case SpecialType.System_Int32:
            case SpecialType.System_UInt32:
            case SpecialType.System_Int64:
            case SpecialType.System_UInt64:
            case SpecialType.System_Decimal:
            case SpecialType.System_Single:
            case SpecialType.System_Double:
            case SpecialType.System_String:
            case SpecialType.System_DateTime:
                return true;
        }
        if (type is IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Byte })
            return true;
        return type.ToDisplayString() is "System.DateTimeOffset" or "System.Guid" or "System.TimeSpan" or "System.DateOnly" or "System.TimeOnly";
    }

    private static ITypeSymbol? ElementType(ITypeSymbol type)
    {
        if (type.SpecialType == SpecialType.System_String)
            return null;
        IEnumerable<INamedTypeSymbol> candidates = type is INamedTypeSymbol named ? [named, .. type.AllInterfaces] : type.AllInterfaces;
        foreach (var candidate in candidates)
        {
            if (candidate.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T)
                return candidate.TypeArguments[0].WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        }
        return null;
    }

    /// <summary>True when the collection has <c>Add(T)</c> through <c>ICollection&lt;T&gt;</c>.</summary>
    private static bool ImplementsCollectionOf(ITypeSymbol type, ITypeSymbol element)
    {
        IEnumerable<INamedTypeSymbol> all = type is INamedTypeSymbol named ? [named, .. type.AllInterfaces] : type.AllInterfaces;
        return all.Any(i => i.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_ICollection_T &&
                            SymbolEqualityComparer.Default.Equals(i.TypeArguments[0].WithNullableAnnotation(NullableAnnotation.NotAnnotated), element));
    }

    private static IEnumerable<IPropertySymbol> NavigationsTo(ITypeSymbol entity, ITypeSymbol target)
        => AllProperties(entity).Where(p => HasPublicSetter(p) &&
                                            SymbolEqualityComparer.Default.Equals(p.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated), target));

    /// <summary>
    /// The foreign key of <paramref name="navigation"/> (<c>[ForeignKey]</c> on the navigation or on a property, or
    /// <c>{Navigation}Id</c>) and the parent's key (<c>[Key]</c>, <c>Id</c> or <c>{Type}Id</c>), when both are found.
    /// </summary>
    private static (string? Fk, string? Key, string? KeyType) ForeignKey(IPropertySymbol[] owner, IPropertySymbol navigation, INamedTypeSymbol parent)
    {
        string? fkName = null;
        if (AttributeArgument(navigation, "ForeignKeyAttribute") is { } named)
            fkName = named;
        fkName ??= owner.FirstOrDefault(p => AttributeArgument(p, "ForeignKeyAttribute") == navigation.Name)?.Name;
        fkName ??= navigation.Name + "Id";
        var fk = owner.FirstOrDefault(p => p.Name == fkName && HasPublicSetter(p));

        var parentProperties = AllProperties(parent).ToArray();
        var key = parentProperties.FirstOrDefault(static p => p.GetAttributes().Any(static a => a.AttributeClass?.Name == "KeyAttribute"))
                  ?? parentProperties.FirstOrDefault(static p => p.Name == "Id")
                  ?? parentProperties.FirstOrDefault(p => p.Name == parent.Name + "Id");
        if (fk is null || key is null || key.GetMethod is not { DeclaredAccessibility: Accessibility.Public })
            return (null, null, null);
        var fkType = fk.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } n ? n.TypeArguments[0] : fk.Type;
        if (!SymbolEqualityComparer.Default.Equals(fkType.WithNullableAnnotation(NullableAnnotation.NotAnnotated), key.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated)))
            return (null, null, null);
        return (fk.Name, key.Name, key.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
    }

    private static string? AttributeArgument(ISymbol symbol, string attributeName)
        => symbol.GetAttributes().FirstOrDefault(a => a.AttributeClass?.Name == attributeName) is { ConstructorArguments.Length: > 0 } attribute
            ? attribute.ConstructorArguments[0].Value as string
            : null;

    // ------------------------------------------------------------------------------------------------ emission

    private static void Emit(SourceProductionContext spc, System.Collections.Immutable.ImmutableArray<FactoryModel> all)
    {
        // A partial factory whose parts both name the base class is extracted twice: keep one.
        var factories = all.GroupBy(static f => f.FullName).Select(static g => g.First()).OrderBy(static f => f.FullName, StringComparer.Ordinal).ToList();

        var byModel = new Dictionary<string, FactoryModel>(StringComparer.Ordinal);
        var duplicates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var factory in factories)
        {
            foreach (var diagnostic in factory.Diagnostics)
                spc.ReportDiagnostic(Diagnostic.Create(Descriptor(diagnostic.Id), diagnostic.Location?.ToLocation(), diagnostic.Args.Select(static a => (object?)a).ToArray()));
            if (byModel.TryGetValue(factory.ModelType, out var first))
            {
                spc.ReportDiagnostic(Diagnostic.Create(DuplicateModel, factory.Location?.ToLocation(), factory.ModelName, first.ClassName, factory.ClassName));
                duplicates.Add(factory.FullName);
            }
            else
            {
                byModel[factory.ModelType] = factory;
            }
        }

        foreach (var factory in factories)
        {
            if (!factory.Valid || duplicates.Contains(factory.FullName))
                continue;
            spc.AddSource(HintName(factory), SourceText.From(Source(spc, factory, byModel), Encoding.UTF8));
        }
    }

    private static DiagnosticDescriptor Descriptor(string id) => id switch
    {
        "LN260" => NotPartial,
        "LN261" => WrongSelf,
        "LN262" => CannotConstruct,
        "LN263" => DuplicateModel,
        "LN264" => NotAnEntity,
        "LN265" => AmbiguousInverse,
        "LN266" => MemberCollision,
        "LN267" => SeveralContexts,
        _ => BadShape,
    };

    private static string HintName(FactoryModel factory)
        => "LaraNet.Factories." + factory.FullName.Replace("global::", string.Empty) + ".g.cs";

    private static string Source(SourceProductionContext spc, FactoryModel factory, Dictionary<string, FactoryModel> byModel)
    {
        var self = factory.FullName;
        var model = factory.ModelType;
        var declared = new HashSet<string>(factory.UserMembers, StringComparer.Ordinal);
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        var sb = new StringBuilder();
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine($"// LaraNet model factory for {factory.ModelName} (M19).");
        sb.AppendLine("#nullable enable");
        if (factory.Namespace is not null)
        {
            sb.AppendLine($"namespace {factory.Namespace}");
            sb.AppendLine("{");
        }
        sb.AppendLine("[global::System.CodeDom.Compiler.GeneratedCode(\"LaraNet.Generators\", \"0.4\")]");
        sb.AppendLine($"partial class {factory.ClassName}");
        sb.AppendLine("{");

        // False, with LN266, when the user already declared the member (same name and parameter types); false,
        // silently, when another relation took the signature.
        bool Claim(string signature)
        {
            if (declared.Remove(signature))
            {
                spc.ReportDiagnostic(Diagnostic.Create(MemberCollision, factory.Location?.ToLocation(), factory.ClassName, signature.Replace("global::", string.Empty)));
                emitted.Add(signature);
                return false;
            }
            return emitted.Add(signature);
        }

        if (Claim("New()"))
        {
            sb.AppendLine($"    /// <summary>A new factory, configured (Laravel's <c>{factory.ModelName}::factory()</c>).</summary>");
            sb.AppendLine($"    public static {self} New() => new {self}().ConfigureNew();");
            sb.AppendLine();
        }
        if (factory.EmitNewModel)
        {
            sb.AppendLine($"    protected override {model} NewModel() => new {model}();");
            sb.AppendLine();
        }
        if (factory.Context is { } context)
        {
            sb.AppendLine("    protected override global::Microsoft.EntityFrameworkCore.DbContext ResolveContext(global::System.IServiceProvider services)");
            sb.AppendLine($"        => global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<{context}>(services);");
            sb.AppendLine();
        }

        sb.AppendLine($"    public override global::System.Collections.Generic.IReadOnlyDictionary<string, object?> ToAttributes({model} model)");
        sb.AppendLine("    {");
        sb.AppendLine("        global::System.ArgumentNullException.ThrowIfNull(model);");
        sb.AppendLine($"        return new global::System.Collections.Generic.Dictionary<string, object?>({factory.Scalars.Length})");
        sb.AppendLine("        {");
        foreach (var scalar in factory.Scalars)
            sb.AppendLine($"            [\"{scalar}\"] = model.{Identifier(scalar)},");
        sb.AppendLine("        };");
        sb.AppendLine("    }");

        foreach (var parent in factory.Parents)
        {
            var method = "For" + parent.Nav;
            var withFactory = Claim($"{method}({FactoriesNs}.IFactory<{parent.ParentType}>)");
            var withParent = Claim($"{method}({parent.ParentType})");
            var attach = new StringBuilder($"static (model, parent) => {{ model.{Identifier(parent.Nav)} = parent;");
            if (parent.Fk is { } fk)
                attach.Append($" if (!global::System.Collections.Generic.EqualityComparer<{parent.KeyType}>.Default.Equals(parent.{Identifier(parent.Key!)}, default!)) model.{Identifier(fk)} = parent.{Identifier(parent.Key!)};");
            attach.Append(" }");
            sb.AppendLine();
            if (byModel.TryGetValue(parent.ParentType, out var parentFactory) && Claim($"{method}()"))
            {
                sb.AppendLine($"    /// <summary>Each model belongs to a new <c>{parent.Nav}</c> from <see cref=\"{parentFactory.FullName.Replace("global::", string.Empty)}\"/> (Laravel's <c>for{parent.Nav}()</c>).</summary>");
                sb.AppendLine($"    public {self} {method}() => {method}({parentFactory.FullName}.New());");
                sb.AppendLine();
            }
            if (withFactory)
            {
                sb.AppendLine($"    /// <summary>Each model belongs to a <c>{parent.Nav}</c> that <paramref name=\"factory\"/> makes or creates.</summary>");
                sb.AppendLine($"    public {self} {method}({FactoriesNs}.IFactory<{parent.ParentType}> factory) => For<{parent.ParentType}>(factory, {attach}, \"{parent.Nav}\");");
                sb.AppendLine();
            }
            if (withParent)
            {
                sb.AppendLine($"    /// <summary>Each model belongs to <paramref name=\"parent\"/>, an existing <c>{parent.Nav}</c>.</summary>");
                sb.AppendLine($"    public {self} {method}({parent.ParentType} parent) => For<{parent.ParentType}>(parent, {attach}, \"{parent.Nav}\");");
            }
        }

        foreach (var child in factory.Children)
        {
            var method = "Has" + child.Name;
            var withChildFactory = Claim($"{method}({FactoriesNs}.IFactory<{child.ChildType}>)");
            string attach;
            if (child.ChildNav is { } nav)
            {
                var body = new StringBuilder($"static (child, parent) => {{ child.{Identifier(nav)} = parent;");
                if (child.ChildFk is { } fk)
                    body.Append($" if (!global::System.Collections.Generic.EqualityComparer<{child.KeyType}>.Default.Equals(parent.{Identifier(child.Key!)}, default!)) child.{Identifier(fk)} = parent.{Identifier(child.Key!)};");
                body.Append(" }");
                attach = body.ToString();
            }
            else
            {
                attach = $"static (child, parent) => {{ if (parent.{Identifier(child.Collection!)} is {{ }} children) children.Add(child); }}";
            }
            sb.AppendLine();
            if (byModel.TryGetValue(child.ChildType, out var childFactory))
            {
                if (Claim($"{method}(int)"))
                {
                    sb.AppendLine($"    /// <summary>Each created model gets <paramref name=\"count\"/> new <c>{child.Name}</c> (Laravel's <c>has{child.Name}()</c>).</summary>");
                    sb.AppendLine($"    public {self} {method}(int count = 1) => {method}({childFactory.FullName}.New().Count(count));");
                    sb.AppendLine();
                }
                if (Claim($"{method}(int,global::System.Action<{child.ChildType}>)"))
                {
                    sb.AppendLine($"    /// <summary>Each created model gets <paramref name=\"count\"/> new <c>{child.Name}</c>, with <paramref name=\"state\"/> applied.</summary>");
                    sb.AppendLine($"    public {self} {method}(int count, global::System.Action<{child.ChildType}> state) => {method}({childFactory.FullName}.New().State(state).Count(count));");
                    sb.AppendLine();
                }
            }
            if (withChildFactory)
            {
                sb.AppendLine($"    /// <summary>Each created model gets the <c>{child.Name}</c> that <paramref name=\"factory\"/> creates.</summary>");
                sb.AppendLine($"    public {self} {method}({FactoriesNs}.IFactory<{child.ChildType}> factory) => Has<{child.ChildType}>(factory, {attach});");
            }
        }

        sb.AppendLine("}");
        if (factory.Namespace is not null)
            sb.AppendLine("}");
        return sb.ToString();
    }

    /// <summary>A member's name, and for a method its parameter types: <c>ForAuthor(global::Blog.Author)</c>.</summary>
    private static string Signature(ISymbol member) => member is IMethodSymbol method
        ? $"{method.Name}({string.Join(",", method.Parameters.Select(static p => p.Type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)))})"
        : member.Name;

    private static string Identifier(string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;
}
