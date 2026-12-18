using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace LaraNet.Generators;

[Generator]
public sealed partial class RouteDispatcherGenerator : IIncrementalGenerator
{
    private const string RouteAttributeFqn = "LaraNet.Core.Routing.RouteAttribute";
    private const string MiddlewareAttributeFqn = "LaraNet.Core.Routing.MiddlewareAttribute`1";
    private const string FromBodyAttributeFqn = "LaraNet.Core.Routing.FromBodyAttribute";
    private const string FormRequestFqn = "LaraNet.Core.Http.IFormRequest";
    private const string JsonSerializableAttributeFqn = "System.Text.Json.Serialization.JsonSerializableAttribute";
    private const string JsonSerializerContextFqn = "System.Text.Json.Serialization.JsonSerializerContext";
    private const string RequestFqn = "global::LaraNet.Core.Http.Request";
    private const string ResponseFqn = "global::LaraNet.Core.Http.Response";
    private const string CancellationTokenFqn = "global::System.Threading.CancellationToken";
    private const string BinderInterfaceFqn = "global::LaraNet.Core.Routing.IRouteModelBinder<TModel, TKey>";
    private const string PolicyInterfaceFqn = "global::LaraNet.Core.Auth.IResourcePolicy<TUser, TResource>";
    // Matched by name, not GetTypeByMetadataName, so a [Can] is never ignored because the type was ambiguous.
    private const string CurrentUserAttributeName = "global::LaraNet.Core.Auth.CurrentUserAttribute";
    private const string CanAttributeName = "global::LaraNet.Core.Auth.CanAttribute<TUser>";
    private const string RegisterExplicitlyAttributeName = "global::LaraNet.Core.DependencyInjection.RegisterExplicitlyAttribute";

    private static readonly DiagnosticDescriptor InvalidRouteTemplateDiagnostic = new(
        id: "LN001",
        title: "Invalid route template",
        messageFormat: "Route template '{0}' on '{1}.{2}' is invalid: {3}",
        category: "LaraNet.Routing",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor InvalidReturnTypeDiagnostic = new(
        id: "LN002",
        title: "Invalid controller action return type",
        messageFormat: "Action '{0}.{1}' must return Response, Task<Response>, or ValueTask<Response> (found '{2}')",
        category: "LaraNet.Routing",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor RouteParamTypeMismatchDiagnostic = new(
        id: "LN003",
        title: "Route parameter type mismatch",
        messageFormat: "Parameter '{0}' of type '{1}' on '{2}.{3}' does not match route constraint ':{4}'",
        category: "LaraNet.Routing",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor UnboundScalarParameterDiagnostic = new(
        id: "LN004",
        title: "Action parameter does not match a route parameter",
        messageFormat: "Parameter '{0}' of type '{1}' on '{2}.{3}' does not match any route parameter in '{4}' ({5}). Rename the parameter or the template segment so they match, or mark it [FromBody].",
        category: "LaraNet.Routing",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor UnusedRouteParameterDiagnostic = new(
        id: "LN005",
        title: "Route model parameter was probably renamed",
        messageFormat: "Route parameter '{{{0}}}' in '{1}' is not bound by any parameter of '{2}.{3}'. {4}.",
        category: "LaraNet.Routing",
        // Reported only when a DI parameter's type has a route model binder: a renamed route model.
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor UnreadRouteParameterDiagnostic = new(
        id: "LN007",
        title: "Route parameter is not read by the action",
        messageFormat: "Route parameter '{{{0}}}' in '{1}' is not bound by any parameter of '{2}.{3}'. Add a parameter named '{0}', take a Request parameter and read request.RouteParam(\"{0}\"), or suppress LN007 if middleware reads it.",
        category: "LaraNet.Routing",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor InconsistentRouteAttributesDiagnostic = new(
        id: "LN008",
        title: "Route attributes bind the action differently",
        messageFormat: "The route attributes on '{0}.{1}' bind its parameters differently ('{2}' and '{3}'). One action has one dispatcher; give every template the same parameter names and constraints, or split the action.",
        category: "LaraNet.Routing",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor DuplicateDispatcherDiagnostic = new(
        id: "LN006",
        title: "Duplicate generated dispatcher name",
        messageFormat: "Action '{0}' would generate dispatcher 'GeneratedDispatchers.{1}', which already belongs to '{2}'. Rename the controller class or the action; overloaded actions and same-named controllers are not supported.",
        category: "LaraNet.Routing",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor InvalidCurrentUserDiagnostic = new(
        id: "LN009",
        title: "Invalid [CurrentUser] parameter",
        messageFormat: "Parameter '{0}' of type '{1}' on '{2}.{3}' is marked [CurrentUser]. {4}.",
        category: "LaraNet.Routing",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor UnknownPolicyResourceDiagnostic = new(
        id: "LN010",
        title: "[Can] names a parameter the action does not have",
        messageFormat: "[Can] on '{0}.{1}' authorizes '{2}', but the action has no parameter with that name ({3}). Use nameof(parameter) so a rename keeps them in step.",
        category: "LaraNet.Routing",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor InvalidPolicyResourceDiagnostic = new(
        id: "LN011",
        title: "[Can] cannot authorize this parameter",
        messageFormat: "[Can] on '{0}.{1}' authorizes '{2}', which {3}. Authorize a non-nullable parameter: a route model or value, the body or a service.",
        category: "LaraNet.Routing",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor UnsupportedFormFileMemberDiagnostic = new(
        id: "LN300",
        title: "Form request uploaded-file member type is not supported",
        messageFormat: "Member '{0}' of type '{1}' in '{2}', the body of '{3}.{4}', has a type the form binder cannot fill with uploaded files. Form requests bind IFormFile, ValidationFile, IFormFileCollection, and arrays or lists (T[], List<T>, IList<T>, ICollection<T>, IReadOnlyList<T>, IReadOnlyCollection<T>, IEnumerable<T>) of non-nullable IFormFile or ValidationFile from multipart/form-data. Use one of those types, or read Request.Form.Files yourself.",
        category: "LaraNet.Routing",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor InvalidPolicyArgumentsDiagnostic = new(
        id: "LN013",
        title: "[Can] needs a non-null ability and resource",
        messageFormat: "[Can] on '{0}.{1}' has a null {2}. Pass a non-null constant, for example [Can<User>(\"update\", nameof(issue))]; the route is not generated without it.",
        category: "LaraNet.Routing",
        defaultSeverity: DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor AmbiguousConventionDiagnostic = new(
        id: "LN012",
        title: "Several classes implement a binder or policy that a route needs",
        messageFormat: "'{0}' is implemented by {1}, so GeneratedRouteRegistry.RegisterControllers registers none of them. Mark all but one [RegisterExplicitly] so the convention registers the remaining one, or register one yourself, for example services.AddTransient<{0}, {2}>().",
        category: "LaraNet.Routing",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true);

    // Identifies one method: namespace, containing types, name and parameter types.
    private static readonly SymbolDisplayFormat MethodKeyFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        memberOptions: SymbolDisplayMemberOptions.IncludeContainingType | SymbolDisplayMemberOptions.IncludeParameters,
        parameterOptions: SymbolDisplayParameterOptions.IncludeType,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    /// <summary>Step names for tests that check incremental caching (GeneratorDriverOptions.TrackIncrementalGeneratorSteps).</summary>
    public static class TrackingNames
    {
        public const string Endpoints = nameof(Endpoints);
        public const string JsonContexts = nameof(JsonContexts);
        public const string ConventionServices = nameof(ConventionServices);
        /// <summary>The position-free models the generated source is built from.</summary>
        public const string Combined = nameof(Combined);
        /// <summary>The models with positions that diagnostics are reported from.</summary>
        public const string Diagnostics = nameof(Diagnostics);
    }

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {

        var methodCandidates = context.SyntaxProvider
            .CreateSyntaxProvider(
                predicate: static (node, _) => node is MethodDeclarationSyntax { AttributeLists.Count: > 0 }
                    or ClassDeclarationSyntax { AttributeLists.Count: > 0 },
                transform: static (ctx, _) => ExtractRoutes(ctx))
            .SelectMany(static (results, _) => results)
            .WithTrackingName(TrackingNames.Endpoints);

        var jsonContextCandidates = context.SyntaxProvider
            .CreateSyntaxProvider(
                predicate: static (node, _) => node is ClassDeclarationSyntax c && c.AttributeLists.Count > 0,
                transform: static (ctx, _) => ExtractJsonContextEntries(ctx))
            .Where(static entries => !entries.IsEmpty)
            .WithTrackingName(TrackingNames.JsonContexts);

        // Route model binders and resource policies declared in this compilation: they feed LN005
        // (a model type with a binder) and the registrations RegisterControllers adds by convention.
        var conventionServices = context.SyntaxProvider
            .CreateSyntaxProvider(
                predicate: static (node, _) => node is TypeDeclarationSyntax { BaseList: not null },
                transform: static (ctx, _) => ExtractConventionServices(ctx))
            .Where(static services => !services.IsEmpty)
            .WithTrackingName(TrackingNames.ConventionServices);

        // Two outputs over the same models. The source comes from models without positions, so an edit that only
        // moves code (typing in an action body) leaves it Cached. Diagnostics come from the models with positions,
        // so they always point at the current code; that output reports diagnostics and adds no source.
        var emitInputs = methodCandidates.Select(static (r, _) => r.WithoutPositions()).Collect()
            .Combine(jsonContextCandidates.Collect())
            .Combine(conventionServices.Select(static (c, _) => ConventionsWithoutPositions(c)).Collect())
            .WithTrackingName(TrackingNames.Combined);
        context.RegisterSourceOutput(emitInputs, static (spc, pair) =>
            EmitAll(spc, pair.Left.Left, pair.Left.Right, pair.Right, EmitMode.Source));

        var diagnosticInputs = methodCandidates.Collect()
            .Combine(jsonContextCandidates.Collect())
            .Combine(conventionServices.Collect())
            .WithTrackingName(TrackingNames.Diagnostics);
        context.RegisterSourceOutput(diagnosticInputs, static (spc, pair) =>
            EmitAll(spc, pair.Left.Left, pair.Left.Right, pair.Right, EmitMode.Diagnostics));
    }

    private static EquatableArray<ConventionService> ExtractConventionServices(GeneratorSyntaxContext ctx)
    {
        if (ctx.SemanticModel.GetDeclaredSymbol(ctx.Node) is not INamedTypeSymbol type || type.IsAbstract)
            return EquatableArray<ConventionService>.Empty;

        // Only a concrete, non-generic class the generated registry can name and DI can construct is registered.
        var registrable = type.TypeKind == TypeKind.Class &&
            !type.IsStatic &&
            !IsInGenericOrFileLocalType(type) &&
            IsAccessibleFromAssembly(type) &&
            type.InstanceConstructors.Any(static c => c.DeclaredAccessibility == Accessibility.Public) &&
            !HasAttribute(type, RegisterExplicitlyAttributeName);
        var implementationFqn = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var skipReason = registrable ? string.Empty : ConventionSkipReason(type);

        var builder = ImmutableArray.CreateBuilder<ConventionService>();
        foreach (var iface in type.AllInterfaces)
        {
            if (iface.TypeArguments.Length is not (2 or 3))
                continue;

            var definition = iface.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var kind = definition switch
            {
                BinderInterfaceFqn or "global::LaraNet.Core.Routing.IKeyedRouteModelBinder<TModel, TKey>"
                    or "global::LaraNet.Core.Routing.IScopedRouteModelBinder<TParent, TChild, TKey>" => ConventionKind.Binder,
                PolicyInterfaceFqn => ConventionKind.Policy,
                _ => (ConventionKind?)null
            };
            if (kind is null)
                continue;

            builder.Add(new ConventionService(
                kind.Value,
                iface.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                implementationFqn,
                iface.TypeArguments[kind == ConventionKind.Binder && iface.TypeArguments.Length == 2 ? 0 : 1].WithNullableAnnotation(NullableAnnotation.NotAnnotated)
                    .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                registrable,
                LocationInfo.From(type.Locations.FirstOrDefault() ?? Location.None),
                skipReason,
                ShortTypeName(type)));
        }
        return builder.ToImmutable();
    }

    private static bool IsInGenericOrFileLocalType(INamedTypeSymbol type)
    {
        for (var current = type; current is not null; current = current.ContainingType)
        {
            if (current.IsGenericType || current.IsFileLocal)
                return true;
        }
        return false;
    }

    private static EquatableArray<JsonTypeInfoEntry> ExtractJsonContextEntries(GeneratorSyntaxContext ctx)
    {
        if (ctx.Node is not ClassDeclarationSyntax classSyntax)
            return EquatableArray<JsonTypeInfoEntry>.Empty;

        if (ctx.SemanticModel.GetDeclaredSymbol(classSyntax) is not INamedTypeSymbol classSymbol)
            return EquatableArray<JsonTypeInfoEntry>.Empty;

        if (!IsAccessibleFromAssembly(classSymbol))
            return EquatableArray<JsonTypeInfoEntry>.Empty;

        var jsonContextBase = ctx.SemanticModel.Compilation.GetTypeByMetadataName(JsonSerializerContextFqn);
        var jsonSerializableAttr = ctx.SemanticModel.Compilation.GetTypeByMetadataName(JsonSerializableAttributeFqn);
        if (jsonContextBase is null || jsonSerializableAttr is null)
            return EquatableArray<JsonTypeInfoEntry>.Empty;

        if (!InheritsFromOrEquals(classSymbol, jsonContextBase))
            return EquatableArray<JsonTypeInfoEntry>.Empty;

        var contextFqn = classSymbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var builder = ImmutableArray.CreateBuilder<JsonTypeInfoEntry>();

        foreach (var attr in classSymbol.GetAttributes())
        {
            if (!SymbolEqualityComparer.Default.Equals(attr.AttributeClass, jsonSerializableAttr))
                continue;

            if (attr.ConstructorArguments.Length < 1 || attr.ConstructorArguments[0].Value is not ITypeSymbol targetType)
                continue;

            string? explicitPropName = null;
            foreach (var named in attr.NamedArguments)
            {
                if (named.Key == "TypeInfoPropertyName" && named.Value.Value is string s && !string.IsNullOrWhiteSpace(s))
                {
                    explicitPropName = s;
                    break;
                }
            }

            string propName;
            if (explicitPropName is not null)
            {
                propName = explicitPropName;
            }
            else if (targetType is INamedTypeSymbol { IsGenericType: false } namedTarget)
            {
                propName = namedTarget.Name;
            }
            else
            {
                continue;
            }

            var targetFqn = targetType.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
                .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

            builder.Add(new JsonTypeInfoEntry(targetFqn, $"{contextFqn}.Default.{propName}"));
        }

        return builder.ToImmutable();
    }

    private static bool IsAccessibleFromAssembly(INamedTypeSymbol type)
    {
        var current = type;
        while (current is not null)
        {
            if (current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal))
                return false;
            current = current.ContainingType;
        }
        return true;
    }

    private static ExtractionResult ExtractEndpoints(GeneratorSyntaxContext ctx, MethodDeclarationSyntax methodSyntax,
        IMethodSymbol methodSymbol, INamedTypeSymbol controllerType, List<Mapping> mappings)
    {
        var diagnostics = new List<DiagnosticInfo>();
        var endpoints = new List<EndpointModel>();
        // Endpoints that are not generated (an invalid [Can]) but still report LN005/LN007, so one rename is fixed in one pass.
        var diagnosticOnlyEndpoints = new List<EndpointModel>();

        var controllerFqn = controllerType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var controllerShortName = controllerType.Name;
        var methodName = methodSymbol.Name;

        // Validate return type
        var returnKind = ClassifyReturnType(methodSymbol.ReturnType);
        if (returnKind == ReturnKind.Invalid)
        {
            diagnostics.Add(new DiagnosticInfo(
                DiagnosticKind.InvalidReturnType,
                methodSyntax.Identifier.GetLocation(),
                controllerShortName,
                methodName,
                methodSymbol.ReturnType.ToDisplayString(),
                string.Empty,
                string.Empty));
            return new ExtractionResult(endpoints.ToImmutableArray(), diagnostics.ToImmutableArray(), diagnosticOnlyEndpoints.ToImmutableArray());
        }

        // Collect [Middleware<T>] from class first, then method
        var middlewareAttrDef = ctx.SemanticModel.Compilation.GetTypeByMetadataName(MiddlewareAttributeFqn);
        var middlewares = new List<string>();
        if (middlewareAttrDef is not null)
        {
            CollectMiddlewares(controllerType.GetAttributes().Where(a => Includes(a, ActionOf(methodName))).ToImmutableArray(), middlewareAttrDef, middlewares);
            CollectMiddlewares(methodSymbol.GetAttributes().Where(a => Includes(a, ActionOf(methodName))).ToImmutableArray(), middlewareAttrDef, middlewares);
        }

        var fromBodyAttrDef = ctx.SemanticModel.Compilation.GetTypeByMetadataName(FromBodyAttributeFqn);
        var formRequest = ctx.SemanticModel.Compilation.GetTypeByMetadataName(FormRequestFqn);
        var policyChecks = ExtractPolicyChecks(methodSymbol, methodSyntax, controllerShortName, methodName, diagnostics);
        var queryObjects = ExtractQueryObjects(methodSymbol, methodSyntax, controllerShortName, methodName, fromBodyAttrDef, formRequest, diagnostics);

        foreach (var mapping in mappings)
        {
            var httpMethod = mapping.Verb;
            var template = mapping.Path;
            if (!TryParseTemplateParams(template, out var routeParams, out var templateError))
            {
                diagnostics.Add(new DiagnosticInfo(
                    DiagnosticKind.InvalidRouteTemplate,
                    methodSyntax.Identifier.GetLocation(),
                    template,
                    controllerShortName,
                    methodName,
                    templateError ?? "Malformed template",
                    string.Empty));
                continue;
            }

            var paramBindings = new List<ParamBinding>();
            var hasParamError = false;

            foreach (var param in methodSymbol.Parameters)
            {
                var nonNullType = param.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
                var paramTypeFqn = nonNullType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                var isNullable = param.NullableAnnotation == NullableAnnotation.Annotated;

                if (queryObjects.TryGetValue(param.Ordinal, out var queryObject))
                {
                    if (queryObject is null)
                        hasParamError = true;
                    else
                        paramBindings.Add(new ParamBinding(param.Name, paramTypeFqn, ParamSource.Query, string.Empty, isNullable, Query: queryObject));
                    continue;
                }

                if (HasAttribute(param, CurrentUserAttributeName))
                {
                    string? problem = null;
                    if (paramTypeFqn is RequestFqn or CancellationTokenFqn)
                        problem = $"It is the {DisplayType(paramTypeFqn)}, which is bound already. Remove [CurrentUser]";
                    else if (nonNullType.IsValueType)
                        problem = "The current user is stored as an object. Use the class or interface that the authentication middleware passes to request.SetUser";
                    else if (fromBodyAttrDef is not null &&
                             param.GetAttributes().Any(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, fromBodyAttrDef)))
                        problem = "It is also [FromBody]. A parameter has one source; remove one of the attributes";

                    if (problem is not null)
                    {
                        diagnostics.Add(new DiagnosticInfo(
                            DiagnosticKind.InvalidCurrentUser,
                            param.Locations.FirstOrDefault() ?? methodSyntax.Identifier.GetLocation(),
                            param.Name,
                            param.Type.ToDisplayString(),
                            controllerShortName,
                            methodName,
                            problem));
                        hasParamError = true;
                        continue;
                    }

                    paramBindings.Add(new ParamBinding(param.Name, paramTypeFqn, ParamSource.CurrentUser, string.Empty, isNullable));
                    continue;
                }

                if (paramTypeFqn == RequestFqn)
                {
                    paramBindings.Add(new ParamBinding(param.Name, paramTypeFqn, ParamSource.Request, string.Empty, isNullable));
                    continue;
                }

                if (paramTypeFqn == CancellationTokenFqn)
                {
                    paramBindings.Add(new ParamBinding(param.Name, paramTypeFqn, ParamSource.CancellationToken, string.Empty, isNullable));
                    continue;
                }

                if (fromBodyAttrDef is not null &&
                    param.GetAttributes().Any(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, fromBodyAttrDef)))
                {
                    var isForm = nonNullType.IsReferenceType && formRequest is not null &&
                        nonNullType.AllInterfaces.Contains(formRequest, SymbolEqualityComparer.Default);
                    var requiredMembers = isForm ? FormRequiredMembers.Collect(nonNullType, ctx.SemanticModel.Compilation.Assembly) : default;
                    // M9: an IFormRequest the query binder can build is also bound from an HTML form on web routes.
                    // A type it cannot build (nested objects, collections) stays JSON-only, without a diagnostic.
                    QueryObject? formObject = null;
                    if (isForm && nonNullType is INamedTypeSymbol { TypeKind: TypeKind.Class, IsAbstract: false, IsStatic: false } formType)
                    {
                        var formDiagnostics = new List<DiagnosticInfo>();
                        formObject = ExtractQueryObject(formType, param, param.Locations.FirstOrDefault() ?? methodSyntax.Identifier.GetLocation(),
                            $"{controllerShortName}.{methodName}", controllerShortName, methodName, formRequest, formDiagnostics, allowFiles: true);
                        if (formDiagnostics.Any(static d => d.Kind != DiagnosticKind.OverwrittenQueryInitializer))
                            formObject = null;
                        // M20: an IFormRequest with uploaded file members cannot be bound from JSON. If form binding
                        // failed, report LN300 for unsupported file collections or surface the blocking form diagnostic
                        // instead of silently falling back to a JSON-only dispatcher (415).
                        if (formObject is null)
                        {
                            // One LN300 per member, even when several constructors take it; matched without case, as
                            // a constructor parameter and its property are one member.
                            var unsupportedFileMembers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                            foreach (var (member, memberType) in BindableFileMembers(formType))
                            {
                                if (!IsUnsupportedFileCollection(memberType) || !unsupportedFileMembers.Add(member.Name))
                                    continue;
                                diagnostics.Add(new DiagnosticInfo(
                                    DiagnosticKind.UnsupportedFormFileMember,
                                    member.Locations.FirstOrDefault(static l => l.IsInSource) ?? methodSyntax.Identifier.GetLocation(),
                                    member.Name,
                                    memberType.ToDisplayString(),
                                    formType.ToDisplayString(),
                                    controllerShortName,
                                    methodName));
                                hasParamError = true;
                            }
                            if (unsupportedFileMembers.Count > 0 || BindableFileMembers(formType).Any())
                            {
                                // The other blocking diagnostics too (a sibling's LN016, LN015), but not the LN016
                                // that repeats an LN300 for the same member.
                                foreach (var d in formDiagnostics)
                                {
                                    if (d.Kind == DiagnosticKind.OverwrittenQueryInitializer ||
                                        (d.Kind == DiagnosticKind.UnsupportedQueryMember && unsupportedFileMembers.Contains(d.Arg0)))
                                        continue;
                                    diagnostics.Add(d);
                                }
                                hasParamError = true;
                            }
                        }
                    }
                    paramBindings.Add(new ParamBinding(param.Name, paramTypeFqn, ParamSource.Body, string.Empty, isNullable, isForm, requiredMembers, formObject));
                    continue;
                }

                if (routeParams.TryGetValue(param.Name, out var constraint))
                {
                    if (nonNullType is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
                    {
                        nonNullType = nullable.TypeArguments[0];
                        paramTypeFqn = nonNullType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                    }
                    var routeBindingKind = nonNullType.TypeKind == TypeKind.Enum ? ParamSource.RouteEnum : ClassifyRouteParam(nonNullType, constraint);
                    if (routeBindingKind == ParamSource.Invalid)
                    {
                        diagnostics.Add(new DiagnosticInfo(
                            DiagnosticKind.RouteParamTypeMismatch,
                            methodSyntax.Identifier.GetLocation(),
                            param.Name,
                            param.Type.ToDisplayString(),
                            controllerShortName,
                            methodName,
                            constraint));
                        hasParamError = true;
                        continue;
                    }

                    paramBindings.Add(new ParamBinding(param.Name, paramTypeFqn, routeBindingKind, param.Name, isNullable,
                        DefaultValue: param.HasExplicitDefaultValue && param.ExplicitDefaultValue != null
                            ? SymbolDisplay.FormatPrimitive(param.ExplicitDefaultValue, true, false) : null,
                        Field: constraint == "field"));
                    continue;
                }

                // A scalar can never come from DI. It is almost always a renamed route parameter.
                if (nonNullType.IsValueType || nonNullType.SpecialType == SpecialType.System_String)
                {
                    diagnostics.Add(new DiagnosticInfo(
                        DiagnosticKind.UnboundScalarParameter,
                        param.Locations.FirstOrDefault() ?? methodSyntax.Identifier.GetLocation(),
                        param.Name,
                        param.Type.ToDisplayString(),
                        controllerShortName,
                        methodName,
                        template,
                        routeParams.Count == 0
                            ? "it has no route parameters"
                            : "route parameters: " + string.Join(", ", routeParams.Keys.Select(static k => "{" + k + "}"))));
                    hasParamError = true;
                    continue;
                }

                // Default: resolve from scoped DI container
                paramBindings.Add(new ParamBinding(param.Name, paramTypeFqn, ParamSource.Service, string.Empty, isNullable));
            }

            if (hasParamError)
                continue;
            if (routeParams.Any(pair => pair.Value == "field" && !paramBindings.Any(b => b.Field &&
                IsModel(b.Source) && string.Equals(b.RouteKey, pair.Key, StringComparison.OrdinalIgnoreCase))))
            {
                diagnostics.Add(new DiagnosticInfo(DiagnosticKind.InvalidRouteTemplate, methodSyntax.Identifier.GetLocation(),
                    template, controllerShortName, methodName, "Custom fields require a route model parameter.", ""));
                continue;
            }

            // A scoped member may never fall back to an unscoped lookup just because
            // the action omitted its parent or declared the models in reverse order.
            if (mapping.Scoped && paramBindings.Where(p => IsModel(p.Source)).Any(p =>
                routeParams.Keys.TakeWhile(k => !string.Equals(k, p.RouteKey, StringComparison.OrdinalIgnoreCase))
                    .Any(k => !paramBindings.TakeWhile(b => b.Name != p.Name).Any(b => IsModel(b.Source)
                        && string.Equals(b.RouteKey, k, StringComparison.OrdinalIgnoreCase)))))
            {
                diagnostics.Add(new DiagnosticInfo(DiagnosticKind.InvalidRouteTemplate, methodSyntax.Identifier.GetLocation(),
                    template, controllerShortName, methodName, "Bind scoped parent models before their children.", ""));
                continue;
            }

            // A template value nothing reads usually means a parameter was renamed on one side only.
            // EmitAll decides between LN005 (a DI parameter has a route model binder) and LN007.
            var unboundRouteParams = routeParams.Keys
                .Where(k => !paramBindings.Any(b => string.Equals(b.RouteKey, k, StringComparison.OrdinalIgnoreCase)))
                .ToImmutableArray();

            (policyChecks is null ? diagnosticOnlyEndpoints : endpoints).Add(new EndpointModel(
                httpMethod,
                template,
                controllerFqn,
                controllerShortName,
                methodName,
                returnKind,
                paramBindings.ToImmutableArray(),
                middlewares.ToImmutableArray(),
                methodSymbol.ToDisplayString(MethodKeyFormat),
                LocationInfo.From(methodSyntax.Identifier.GetLocation()),
                unboundRouteParams,
                policyChecks ?? ImmutableArray<PolicyCheck>.Empty, mapping, HasAttribute(controllerType, "global::LaraNet.Core.Routing.ExplicitRoutesAttribute")));
        }

        // All route attributes of a method share one dispatcher, built from the first template.
        for (var i = 1; i < endpoints.Count; i++)
        {
            if (endpoints[i].Parameters.SequenceEqual(endpoints[0].Parameters))
                continue;
            diagnostics.Add(new DiagnosticInfo(
                DiagnosticKind.InconsistentRouteAttributes,
                methodSyntax.Identifier.GetLocation(),
                controllerShortName,
                methodName,
                endpoints[0].Template,
                endpoints[i].Template,
                string.Empty));
            endpoints.RemoveRange(1, endpoints.Count - 1);
            break;
        }

        return new ExtractionResult(endpoints.ToImmutableArray(), diagnostics.ToImmutableArray(), diagnosticOnlyEndpoints.ToImmutableArray());
    }

    private static bool HasAttribute(ISymbol symbol, string attributeName)
        => symbol.GetAttributes().Any(a => a.AttributeClass is { } cls &&
            cls.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == attributeName);

    /// <summary>
    /// Reads the action's [Can&lt;TUser&gt;] attributes in declaration order. Returns null, after reporting
    /// LN010/LN011, when one of them names a parameter that cannot be authorized.
    /// </summary>
    private static ImmutableArray<PolicyCheck>? ExtractPolicyChecks(
        IMethodSymbol method,
        MethodDeclarationSyntax methodSyntax,
        string controllerShortName,
        string methodName,
        List<DiagnosticInfo> diagnostics)
    {
        var checks = ImmutableArray.CreateBuilder<PolicyCheck>();
        var valid = true;
        foreach (var attr in method.GetAttributes())
        {
            if (attr.AttributeClass is not { IsGenericType: true } cls ||
                cls.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) != CanAttributeName)
            {
                continue;
            }

            // Every [Can] becomes a check or an error. Skipping one would remove authorization from the route.
            var location = attr.ApplicationSyntaxReference?.GetSyntax().GetLocation() ?? methodSyntax.Identifier.GetLocation();
            var ability = attr.ConstructorArguments.Length == 2 ? attr.ConstructorArguments[0].Value as string : null;
            var resource = attr.ConstructorArguments.Length == 2 ? attr.ConstructorArguments[1].Value as string : null;
            if (ability is null || resource is null)
            {
                diagnostics.Add(new DiagnosticInfo(
                    DiagnosticKind.InvalidPolicyArguments,
                    location,
                    controllerShortName,
                    methodName,
                    ability is null ? "ability" : "resource",
                    string.Empty,
                    string.Empty));
                valid = false;
                continue;
            }

            var index = -1;
            for (var i = 0; i < method.Parameters.Length; i++)
            {
                if (string.Equals(method.Parameters[i].Name, resource, StringComparison.Ordinal))
                {
                    index = i;
                    break;
                }
            }

            if (index < 0)
            {
                diagnostics.Add(new DiagnosticInfo(
                    DiagnosticKind.UnknownPolicyResource,
                    location,
                    controllerShortName,
                    methodName,
                    resource,
                    method.Parameters.Length == 0
                        ? "it has no parameters"
                        : "parameters: " + string.Join(", ", method.Parameters.Select(static p => p.Name)),
                    string.Empty));
                valid = false;
                continue;
            }

            var param = method.Parameters[index];
            var typeFqn = param.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated)
                .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            string? problem = null;
            if (typeFqn == RequestFqn)
                problem = "is the Request";
            else if (typeFqn == CancellationTokenFqn)
                problem = "is the CancellationToken";
            else if (HasAttribute(param, CurrentUserAttributeName))
                problem = "is the current user";
            else if (param.Type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
                problem = $"is nullable ({param.Type.ToDisplayString()}), so the policy could receive null. Make it non-nullable";
            else if (param.NullableAnnotation == NullableAnnotation.Annotated)
                problem = $"is nullable ({param.Type.ToDisplayString()}), so the policy could receive null. Make it non-nullable; a missing route model then returns its 404 before the policy runs";

            if (problem is not null)
            {
                diagnostics.Add(new DiagnosticInfo(
                    DiagnosticKind.InvalidPolicyResource,
                    location,
                    controllerShortName,
                    methodName,
                    resource,
                    problem,
                    string.Empty));
                valid = false;
                continue;
            }

            checks.Add(new PolicyCheck(
                cls.TypeArguments[0].WithNullableAnnotation(NullableAnnotation.NotAnnotated)
                    .ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat),
                ability,
                index,
                typeFqn));
        }

        return valid ? checks.ToImmutable() : null;
    }

    private static (string HttpMethod, string Template) ExtractMethodAndTemplate(AttributeData attr)
    {
        var attrName = attr.AttributeClass?.Name;
        if (attr.ConstructorArguments.Length == 2)
        {
            return (
                attr.ConstructorArguments[0].Value?.ToString() ?? "GET",
                attr.ConstructorArguments[1].Value?.ToString() ?? "/");
        }

        var template = attr.ConstructorArguments.Length == 1
            ? attr.ConstructorArguments[0].Value?.ToString() ?? "/"
            : "/";

        var method = attrName switch
        {
            "GetAttribute" => "GET",
            "PostAttribute" => "POST",
            "PutAttribute" => "PUT",
            "PatchAttribute" => "PATCH",
            "DeleteAttribute" => "DELETE",
            _ => "GET"
        };

        return (method, template);
    }

    private static void CollectMiddlewares(
        ImmutableArray<AttributeData> attrs,
        INamedTypeSymbol middlewareAttrDef,
        List<string> target)
    {
        foreach (var attr in attrs)
        {
            if (attr.AttributeClass is { IsGenericType: true } cls &&
                SymbolEqualityComparer.Default.Equals(cls.OriginalDefinition, middlewareAttrDef))
            {
                var mwFqn = cls.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                target.Add(mwFqn);
            }
        }
    }

    private static bool InheritsFromOrEquals(INamedTypeSymbol type, INamedTypeSymbol baseType)
    {
        var current = type;
        while (current is not null)
        {
            if (SymbolEqualityComparer.Default.Equals(current, baseType))
                return true;
            current = current.BaseType;
        }
        return false;
    }

    private static ReturnKind ClassifyReturnType(ITypeSymbol returnType)
    {
        var fqn = returnType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (fqn == ResponseFqn)
            return ReturnKind.Response;

        if (returnType is INamedTypeSymbol named && named.IsGenericType && named.TypeArguments.Length == 1)
        {
            var argFqn = named.TypeArguments[0].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            if (argFqn == ResponseFqn)
            {
                var orig = named.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
                if (orig == "global::System.Threading.Tasks.Task<TResult>")
                    return ReturnKind.TaskOfResponse;
                if (orig == "global::System.Threading.Tasks.ValueTask<TResult>")
                    return ReturnKind.ValueTaskOfResponse;
            }
        }

        return ReturnKind.Invalid;
    }

    private static ParamSource ClassifyRouteParam(ITypeSymbol paramType, string constraint)
    {
        var special = paramType.SpecialType;
        var fqn = paramType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

        if (special == SpecialType.System_Int32)
            return constraint is "" or "int" ? ParamSource.RouteInt : ParamSource.Invalid;

        if (special == SpecialType.System_Int64)
            return constraint is "" or "long" or "int" ? ParamSource.RouteLong : ParamSource.Invalid;

        if (fqn == "global::System.Guid")
            return constraint is "" or "guid" ? ParamSource.RouteGuid : ParamSource.Invalid;

        if (special == SpecialType.System_String)
            return constraint is "" or "string" ? ParamSource.RouteString : ParamSource.Invalid;

        // Compile-time Route Model Binding for reference types (domain models)
        if (paramType.IsReferenceType)
        {
            return constraint switch
            {
                "int" => ParamSource.RouteModelInt,
                "long" => ParamSource.RouteModelLong,
                "guid" => ParamSource.RouteModelGuid,
                "" or "string" or "field" => ParamSource.RouteModelString,
                _ => ParamSource.Invalid
            };
        }

        return ParamSource.Invalid;
    }

    private static bool TryParseTemplateParams(
        string template,
        out Dictionary<string, string> routeParams,
        out string? error)
    {
        routeParams = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        error = null;

        var i = 0;
        while (i < template.Length)
        {
            var open = template.IndexOf('{', i);
            if (open < 0) break;

            var close = template.IndexOf('}', open + 1);
            if (close < 0)
            {
                error = "Unclosed '{' in route template.";
                return false;
            }

            var inner = template.Substring(open + 1, close - open - 1).TrimEnd('?');
            if (string.IsNullOrWhiteSpace(inner))
            {
                error = "Empty route parameter '{}'.";
                return false;
            }

            var colon = inner.IndexOf(':');
            string name;
            string constraint;
            if (colon >= 0)
            {
                name = inner.Substring(0, colon);
                constraint = inner.Substring(colon + 1).ToLowerInvariant();
                if (constraint is not ("int" or "long" or "guid" or "string"))
                {
                    if (constraint.Length == 0) { error = "Empty binding field"; return false; }
                    constraint = "field";
                }
            }
            else
            {
                name = inner;
                constraint = string.Empty;
            }

            routeParams[name] = constraint;
            i = close + 1;
        }

        return true;
    }

    private static void EmitAll(
        SourceProductionContext spc,
        ImmutableArray<ExtractionResult> results,
        ImmutableArray<EquatableArray<JsonTypeInfoEntry>> jsonEntries,
        ImmutableArray<EquatableArray<ConventionService>> conventionBatches,
        EmitMode mode)
    {
        var reporting = mode == EmitMode.Diagnostics;
        var conventionServices = conventionBatches.SelectMany(static b => b).Distinct().ToList();
        var binderModels = new HashSet<string>(
            conventionServices.Where(static c => c.Kind == ConventionKind.Binder).Select(static c => c.ModelFqn),
            StringComparer.Ordinal);
        var jsonTypeInfoMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var batch in jsonEntries)
        {
            foreach (var entry in batch)
            {
                if (!jsonTypeInfoMap.ContainsKey(entry.TargetTypeFqn))
                    jsonTypeInfoMap[entry.TargetTypeFqn] = entry.JsonTypeInfoExpression;
            }
        }

        var allEndpoints = new List<EndpointModel>();
        var reportedQueryDiagnostics = new HashSet<string>(StringComparer.Ordinal);
        foreach (var r in results)
        {
            foreach (var d in r.Diagnostics)
            {
                if (!reporting || ReportQueryDiagnostic(spc, d, reportedQueryDiagnostics))
                    continue;

                var descriptor = d.Kind switch
                {
                    DiagnosticKind.AbsentAction => AbsentAction,
                    DiagnosticKind.InvalidMissing => InvalidMissing,
                    DiagnosticKind.InvalidRouteTemplate => InvalidRouteTemplateDiagnostic,
                    DiagnosticKind.InvalidReturnType => InvalidReturnTypeDiagnostic,
                    DiagnosticKind.RouteParamTypeMismatch => RouteParamTypeMismatchDiagnostic,
                    DiagnosticKind.UnboundScalarParameter => UnboundScalarParameterDiagnostic,
                    DiagnosticKind.InconsistentRouteAttributes => InconsistentRouteAttributesDiagnostic,
                    DiagnosticKind.InvalidCurrentUser => InvalidCurrentUserDiagnostic,
                    DiagnosticKind.UnknownPolicyResource => UnknownPolicyResourceDiagnostic,
                    DiagnosticKind.InvalidPolicyResource => InvalidPolicyResourceDiagnostic,
                    DiagnosticKind.InvalidPolicyArguments => InvalidPolicyArgumentsDiagnostic,
                    DiagnosticKind.UnsupportedFormFileMember => UnsupportedFormFileMemberDiagnostic,
                    _ => InvalidRouteTemplateDiagnostic
                };

                object[] args = d.Kind switch
                {
                    DiagnosticKind.AbsentAction or DiagnosticKind.InvalidMissing => [d.Arg0, d.Arg1, d.Arg2],
                    DiagnosticKind.InvalidRouteTemplate => [d.Arg0, d.Arg1, d.Arg2, d.Arg3],
                    DiagnosticKind.InvalidReturnType => [d.Arg0, d.Arg1, d.Arg2],
                    DiagnosticKind.RouteParamTypeMismatch => [d.Arg0, d.Arg1, d.Arg2, d.Arg3, d.Arg4],
                    DiagnosticKind.UnboundScalarParameter => [d.Arg0, d.Arg1, d.Arg2, d.Arg3, d.Arg4, d.Arg5],
                    DiagnosticKind.InconsistentRouteAttributes => [d.Arg0, d.Arg1, d.Arg2, d.Arg3],
                    DiagnosticKind.InvalidCurrentUser => [d.Arg0, d.Arg1, d.Arg2, d.Arg3, d.Arg4],
                    DiagnosticKind.UnknownPolicyResource => [d.Arg0, d.Arg1, d.Arg2, d.Arg3],
                    DiagnosticKind.InvalidPolicyResource => [d.Arg0, d.Arg1, d.Arg2, d.Arg3],
                    DiagnosticKind.InvalidPolicyArguments => [d.Arg0, d.Arg1, d.Arg2],
                    DiagnosticKind.UnsupportedFormFileMember => [d.Arg0, d.Arg1, d.Arg2, d.Arg3, d.Arg4],
                    _ => [d.Arg0]
                };

                spc.ReportDiagnostic(Diagnostic.Create(descriptor, d.Location, args));
            }

            allEndpoints.AddRange(r.Endpoints);
        }

        foreach (var ep in allEndpoints.Concat(results.SelectMany(static r => r.DiagnosticOnlyEndpoints)))
        {
            foreach (var routeParam in ep.UnboundRouteParams)
            {
                var suspects = ep.Parameters
                    .Where(p => p.Source == ParamSource.Service && binderModels.Contains(p.TypeFqn))
                    .Select(static p => $"'{p.Name}' ({DisplayType(p.TypeFqn)})")
                    .ToList();
                if (suspects.Count > 0)
                {
                    if (reporting) spc.ReportDiagnostic(Diagnostic.Create(UnusedRouteParameterDiagnostic, ep.Location.ToLocation(), routeParam, ep.Template,
                        ep.ControllerShortName, ep.MethodName,
                        $"{string.Join(", ", suspects)} has a route model binder but would be resolved from DI instead. " +
                        $"Rename the parameter to '{routeParam}' to bind it from the route, or rename the template segment"));
                }
                else if (!ep.Parameters.Any(static p => p.Source == ParamSource.Request))
                {
                    if (reporting) spc.ReportDiagnostic(Diagnostic.Create(UnreadRouteParameterDiagnostic, ep.Location.ToLocation(), routeParam, ep.Template,
                        ep.ControllerShortName, ep.MethodName));
                }
            }
        }

        if (reporting)
        {
            var seen = new Dictionary<string, EndpointModel>(StringComparer.Ordinal);
            foreach (var e in allEndpoints)
            {
                if (e.ExplicitOnly) continue;
                foreach (var key in MatchKeys(e.HttpMethod, e.Template))
                {
                    if (seen.TryGetValue(key, out var other))
                    {
                        spc.ReportDiagnostic(Diagnostic.Create(RouteClash, e.Location.ToLocation(), e.HttpMethod, e.Template, other.MethodKey));
                        break;
                    }
                    seen.Add(key, e);
                }
            }
        }

        // A dispatcher shared with an explicit verb must never downgrade a scoped declaration.
        var scopedMethods = new HashSet<string>(allEndpoints.Where(e => e.Mapping.Scoped).Select(e => e.MethodKey));
        for (var i = 0; i < allEndpoints.Count; i++)
            if (scopedMethods.Contains(allEndpoints[i].MethodKey))
                allEndpoints[i] = allEndpoints[i] with { Mapping = allEndpoints[i].Mapping with { Scoped = true } };

        // Every dispatcher name must belong to one method. Drop the endpoints of a colliding
        // method instead of silently routing them to another action's dispatcher.
        var dispatcherOwners = new Dictionary<string, string>(StringComparer.Ordinal);
        var reportedCollisions = new HashSet<string>(StringComparer.Ordinal);
        allEndpoints.RemoveAll(ep =>
        {
            var name = $"{ep.ControllerShortName}_{ep.MethodName}";
            if (!dispatcherOwners.TryGetValue(name, out var owner))
            {
                dispatcherOwners[name] = ep.MethodKey;
                return false;
            }

            if (owner == ep.MethodKey)
                return false;

            if (reportedCollisions.Add(ep.MethodKey))
                if (reporting) spc.ReportDiagnostic(Diagnostic.Create(DuplicateDispatcherDiagnostic, ep.Location.ToLocation(), ep.MethodKey, name, owner));
            return true;
        });

        // A project without endpoints (a test project, a class library) emits nothing, so it can
        // never shadow the application's registry with an empty one.
        if (allEndpoints.Count == 0)
            return;

        // Convention registrations: one registrable implementation per service. When several classes
        // implement the same binder or policy, register none and warn if a route needs that service.
        var conventionRegistrations = new List<ConventionService>();
        foreach (var group in conventionServices.Where(static c => c.Registrable).GroupBy(static c => c.ServiceFqn))
        {
            var implementations = group.GroupBy(static c => c.ImplementationFqn).Select(static g => g.First()).ToList();
            if (implementations.Count == 1)
            {
                conventionRegistrations.Add(implementations[0]);
                continue;
            }

            var service = group.Key;
            var needed = allEndpoints.Any(ep =>
                ep.Parameters.Any(p => BinderServiceFqn(p) == service || (p.Source == ParamSource.Service && p.TypeFqn == service)) ||
                ep.Policies.Any(c => PolicyServiceFqn(c) == service));
            if (!needed)
                continue;

            var names = string.Join(" and ", implementations.Select(static c => DisplayType(c.ImplementationFqn)));
            foreach (var implementation in implementations)
            {
                if (reporting) spc.ReportDiagnostic(Diagnostic.Create(AmbiguousConventionDiagnostic, implementation.Location.ToLocation(),
                    DisplayType(service), names, DisplayType(implementation.ImplementationFqn)));
            }
        }

        // The diagnostics output stops here: the source output builds the registry.
        if (mode == EmitMode.Diagnostics)
            return;

        var sb = new StringBuilder(2048);
        sb.AppendLine("// <auto-generated/>");
        sb.AppendLine("#nullable enable");
        sb.AppendLine("using System;");
        sb.AppendLine("using System.Threading.Tasks;");
        sb.AppendLine("using Microsoft.Extensions.DependencyInjection;");
        sb.AppendLine("using LaraNet.Core.Http;");
        sb.AppendLine("using LaraNet.Core.Routing;");
        sb.AppendLine();
        sb.AppendLine("namespace LaraNet.Generated;");
        sb.AppendLine();

        // 1. Emit static zero-allocation dispatcher methods per action
        // Internal: each assembly owns its dispatchers. Expose routes through your own public types.
        AppendConventionCandidates(sb, allEndpoints, conventionServices, conventionRegistrations);
        sb.AppendLine("internal static class GeneratedDispatchers");
        sb.AppendLine("{");
        sb.AppendLine("    private static readonly Response MissingModel = Response.NotFound().Freeze();");

        var emittedDispatchers = new HashSet<string>(StringComparer.Ordinal);
        var requiredMemberFields = new StringBuilder();
        var requiredMemberFieldCount = 0;
        var webFormDispatchers = new List<string>();
        foreach (var ep in allEndpoints)
        {
            // The web variant reuses its JSON twin's field index, so later JSON dispatchers keep their pre-M9 names.
            var baseDispatcherName = $"{ep.ControllerShortName}_{ep.MethodName}";
            if (!emittedDispatchers.Add(baseDispatcherName))
                continue;

            // M9: an action whose [FromBody] form request can bind from form fields gets a second dispatcher,
            // {name}__WebForm, that also accepts form bodies. The plain dispatcher stays JSON-only, exactly as before M9;
            // the router uses the web variant only for routes mapped inside router.Web() (WebFormDispatchers).
            var hasWebForm = ep.Parameters.Any(static p => p.Source == ParamSource.Body && p.Query is not null);
            if (hasWebForm)
                webFormDispatchers.Add(baseDispatcherName);
            for (var variant = 0; variant < (hasWebForm ? 2 : 1); variant++)
            {
                var webForm = variant == 1;
                var dispatcherName = webForm ? baseDispatcherName + "__WebForm" : baseDispatcherName;
                var needsAsync = ep.Parameters.Any(static p =>
                                     p.Source is ParamSource.Body
                                         or ParamSource.RouteModelInt
                                         or ParamSource.RouteModelLong
                                         or ParamSource.RouteModelGuid
                                         or ParamSource.RouteModelString);

                var asyncModifier = needsAsync ? "async " : string.Empty;
                string Return(string response) => needsAsync ? $"return {response};" : $"return new ValueTask<Response>({response});";
                var missing = needsAsync ? "MissingModel" : "new ValueTask<Response>(MissingModel)";
                var actionName = SymbolDisplay.FormatLiteral($"{ep.ControllerShortName}.{ep.MethodName}", true);
                var sourceTemplate = SymbolDisplay.FormatLiteral(ep.Template, true);
                var bindingAttributes = ep.Parameters
                    .Where(static p => !string.IsNullOrEmpty(p.RouteKey))
                    .Select(p => $"    [global::LaraNet.Core.Routing.RouteValueBinding({SymbolDisplay.FormatLiteral(p.RouteKey, true)}, {actionName}, {sourceTemplate}{(IsModel(p.Source) ? $", ModelType = typeof({p.TypeFqn})" : "")})]")
                    .ToList();
                // Everything the dispatcher resolves from DI, checked once when the application is built.
                for (var position = 0; position < ep.Parameters.Length; position++)
                {
                    var p = ep.Parameters[position];
                    var required = RequiredService(ep, position);
                    if (required is null) continue;
                    var alternatives = "";
                    if (IsModel(p.Source) && !ep.Mapping.Scoped)
                    {
                        var scoped = RequiredService(ep, position, true);
                        var unscoped = RequiredService(ep, position, false);
                        if (scoped != unscoped)
                            alternatives = $", ScopedBinder = typeof({scoped}), UnscopedBinder = typeof({unscoped})";
                    }
                    bindingAttributes.Add($"    [global::LaraNet.Core.Routing.RequiresService(typeof({required}), {SymbolDisplay.FormatLiteral(p.Name, true)}, {actionName}{alternatives})]");
                }
                foreach (var check in ep.Policies)
                {
                    var resourceName = ep.Parameters[check.ParameterIndex].Name;
                    bindingAttributes.Add($"    [global::LaraNet.Core.Routing.RequiresService(typeof({PolicyServiceFqn(check)}), {SymbolDisplay.FormatLiteral("[Can] " + resourceName, true)}, {actionName})]");
                }
                bindingAttributes.Add($"    [global::LaraNet.Core.Routing.RequiresService(typeof({ep.ControllerFqn}), \"(controller)\", {actionName})]");
                foreach (var mw in ep.Middlewares)
                    bindingAttributes.Add($"    [global::LaraNet.Core.Routing.RequiresService(typeof({mw}), \"(middleware)\", {actionName})]");
                // Build() rejects such a route when no group or global middleware could call SetUser either.
                var needsUser = ep.Policies.Length > 0 || ep.Parameters.Any(static p => p.Source == ParamSource.CurrentUser && !p.IsNullable);
                if (needsUser && ep.Middlewares.Length == 0)
                    bindingAttributes.Add($"    [global::LaraNet.Core.Auth.RequiresAuthenticatedUser({actionName})]");
                AppendRouteMetadataAttributes(bindingAttributes, ep);

                // [Middleware<T>] runs inside the dispatcher, so it applies however the route is mapped
                // (MapRoutes or an explicit router.Put(...)). An explicit map cannot drop an action's auth.
                // The pipeline is cached in a static field, so the middleware and the action resolve from
                // request.Services; the kernel always passes request.Services as the services argument.
                var bodyName = dispatcherName;
                if (ep.Middlewares.Length > 0)
                {
                    bodyName = $"{dispatcherName}_Action";
                    // M19: the typed factory, so WithoutMiddleware<T>() in tests (and the route listing) can tell which middleware it is.
                    var factories = string.Join(", ", ep.Middlewares.Select(static m => $"global::LaraNet.Core.Http.MiddlewareChain.Factory<{m}>()"));
                    sb.AppendLine($"    private static readonly NextMiddleware {dispatcherName}_Pipeline = global::LaraNet.Core.Http.MiddlewareChain.Build(");
                    sb.AppendLine($"        new Func<IServiceProvider, IMiddleware>[] {{ {factories} }},");
                    sb.AppendLine($"        static request => {bodyName}(request.Services, request));");
                    sb.AppendLine();
                    foreach (var attribute in bindingAttributes)
                        sb.AppendLine(attribute);
                    sb.AppendLine($"    public static ValueTask<Response> {dispatcherName}(IServiceProvider services, Request request) => {dispatcherName}_Pipeline(request);");
                    sb.AppendLine();
                    sb.AppendLine($"    private static {asyncModifier}ValueTask<Response> {bodyName}(IServiceProvider services, Request request)");
                }
                else
                {
                    foreach (var attribute in bindingAttributes)
                        sb.AppendLine(attribute);
                    sb.AppendLine($"    public static {asyncModifier}ValueTask<Response> {dispatcherName}(IServiceProvider services, Request request)");
                }
                sb.AppendLine("    {");

                // The current user is read before anything else, so an action that needs one answers 401
                // before it reads the body or resolves a service, whatever the parameter order.
                var userVars = new Dictionary<string, string>(StringComparer.Ordinal);
                var requiredUsers = new HashSet<string>(
                    ep.Parameters.Where(static p => p.Source == ParamSource.CurrentUser && !p.IsNullable).Select(static p => p.TypeFqn)
                        .Concat(ep.Policies.Select(static c => c.UserTypeFqn)),
                    StringComparer.Ordinal);
                var userTypes = ep.Parameters.Where(static p => p.Source == ParamSource.CurrentUser).Select(static p => p.TypeFqn)
                    .Concat(ep.Policies.Select(static c => c.UserTypeFqn))
                    .Distinct(StringComparer.Ordinal);
                foreach (var userType in userTypes)
                {
                    var userVar = $"user{userVars.Count}";
                    userVars[userType] = userVar;
                    if (requiredUsers.Contains(userType))
                    {
                        sb.AppendLine($"        if (!global::LaraNet.Core.Auth.RouteAuthorization.TryGetUser<{userType}>(request, {actionName}, out var {userVar})) " +
                            Return("global::LaraNet.Core.Auth.RouteAuthorization.Unauthenticated(services, request)"));
                    }
                    else
                    {
                        sb.AppendLine($"        var {userVar} = global::LaraNet.Core.Auth.RouteAuthorization.FindUser<{userType}>(request, {actionName});");
                    }
                }

                var argNames = new List<string>(ep.Parameters.Length);
                for (var idx = 0; idx < ep.Parameters.Length; idx++)
                {
                    var p = ep.Parameters[idx];
                    var localVar = $"p{idx}";
                    switch (p.Source)
                    {
                        case ParamSource.Request:
                            argNames.Add("request");
                            break;
                        case ParamSource.CancellationToken:
                            argNames.Add("request.Aborted");
                            break;
                        // A value that does not parse (an unconstrained {id} receiving "abc") is a miss: 404, not 500.
                        case ParamSource.RouteInt:
                        case ParamSource.RouteLong:
                        case ParamSource.RouteGuid:
                        case ParamSource.RouteEnum:
                        case ParamSource.RouteString:
                            var key = SymbolDisplay.FormatLiteral(p.RouteKey, true);
                            var raw = $"request.RouteParam({key})";
                            var optional = p.IsNullable || p.DefaultValue != null;
                            if (p.Source == ParamSource.RouteString)
                            {
                                sb.AppendLine($"        var {localVar} = {raw};");
                                if (!optional) sb.AppendLine($"        if ({localVar} is null) return {missing};");
                                argNames.Add(p.DefaultValue == null ? localVar : $"{localVar} ?? {p.DefaultValue}");
                            }
                            else
                            {
                                var parse = p.Source == ParamSource.RouteEnum
                                    ? $"RouteBinding.TryBindEnum<{p.TypeFqn}>({raw}, out var {localVar})"
                                    : $"request.RouteValues.TryGet{p.Source.ToString().Substring(5)}({key}, out var {localVar})";
                                sb.AppendLine($"        if (!{parse}{(optional ? $" && {raw} != null" : "")}) return {missing};");
                                argNames.Add(optional ? $"{raw} == null ? {p.DefaultValue ?? "null"} : {localVar}" : localVar);
                            }
                            break;
                        case ParamSource.RouteModelInt:
                            EmitRouteModelBinding(sb, localVar, p, ep, idx, $"if (!request.RouteValues.TryGetInt({SymbolDisplay.FormatLiteral(p.RouteKey, true)}, out var {localVar}Key)) return {missing};");
                            argNames.Add(localVar);
                            break;
                        case ParamSource.RouteModelLong:
                            EmitRouteModelBinding(sb, localVar, p, ep, idx, $"if (!request.RouteValues.TryGetLong({SymbolDisplay.FormatLiteral(p.RouteKey, true)}, out var {localVar}Key)) return {missing};");
                            argNames.Add(localVar);
                            break;
                        case ParamSource.RouteModelGuid:
                            EmitRouteModelBinding(sb, localVar, p, ep, idx, $"if (!request.RouteValues.TryGetGuid({SymbolDisplay.FormatLiteral(p.RouteKey, true)}, out var {localVar}Key)) return {missing};");
                            argNames.Add(localVar);
                            break;
                        case ParamSource.RouteModelString:
                            EmitRouteModelBinding(sb, localVar, p, ep, idx, $"if (request.RouteValues.GetString({SymbolDisplay.FormatLiteral(p.RouteKey, true)}) is not {{ }} {localVar}Key) return {missing};");
                            argNames.Add(localVar);
                            break;
                        case ParamSource.Body:
                            // M20: an IFormRequest with an IFormFile/ValidationFile member binds from multipart/form-data
                            // on both web and API routes (JSON cannot carry uploaded files).
                            if (p.Query is { HasFileMember: true })
                            {
                                sb.AppendLine("        if (!global::LaraNet.Core.Web.FormBinding.HasFormContentType(request)) return global::LaraNet.Core.Web.FormBinding.UnsupportedMediaType;");
                                sb.AppendLine($"        var {localVar}Form = await global::LaraNet.Core.Web.FormBinding.ReadAsync(request).ConfigureAwait(false);");
                                sb.AppendLine($"        if ({localVar}Form.Error is {{ }} {localVar}FormError) return {localVar}FormError;");
                                EmitQueryBinding(sb, localVar, p.Query, Return, $"{localVar}Form.Form!");
                                argNames.Add(localVar);
                                break;
                            }
                            // M9: on a web route, a form body binds with the query binder's rules (same Validate(), same 422).
                            var formBound = webForm && p.Query is not null;
                            var indent = formBound ? "    " : string.Empty;
                            if (formBound)
                            {
                                sb.AppendLine($"        {p.TypeFqn} {localVar};");
                                sb.AppendLine("        if (global::LaraNet.Core.Web.FormBinding.IsWebForm(request))");
                                sb.AppendLine("        {");
                                sb.AppendLine($"            var {localVar}Form = await global::LaraNet.Core.Web.FormBinding.ReadAsync(request).ConfigureAwait(false);");
                                sb.AppendLine($"            if ({localVar}Form.Error is {{ }} {localVar}FormError) return {localVar}FormError;");
                                var formCode = new StringBuilder();
                                EmitQueryBinding(formCode, localVar + "f", p.Query!, Return, $"{localVar}Form.Form!");
                                foreach (var line in formCode.ToString().Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                                    sb.AppendLine("    " + line);
                                sb.AppendLine($"            {localVar} = {localVar}f;");
                                sb.AppendLine("        }");
                                sb.AppendLine("        else");
                                sb.AppendLine("        {");
                            }
                            var bodyCode = new StringBuilder();
                            var read = !jsonTypeInfoMap.TryGetValue(p.TypeFqn, out var jsonTypeInfoExpr)
                                ? $"request.JsonAsync<{p.TypeFqn}>(request.Aborted)"
                                : p.IsForm
                                    ? $"FormRequest.ReadJsonAsync(request, {jsonTypeInfoExpr})"
                                    : $"request.JsonAsync({jsonTypeInfoExpr}, request.Aborted)";
                            // Limit the catch to input decoding. A JsonException in a validator
                            // or controller is a server failure, not malformed client input.
                            bodyCode.AppendLine($"        if (FormRequest.CheckContentType(request) is {{ }} {localVar}MediaError) return {localVar}MediaError;");
                            if (!formBound) bodyCode.AppendLine($"        {p.TypeFqn} {localVar};");
                            bodyCode.AppendLine("        try");
                            bodyCode.AppendLine("        {");
                            bodyCode.AppendLine($"            {localVar} = (await {read}.ConfigureAwait(false))!;");
                            bodyCode.AppendLine("        }");
                            bodyCode.AppendLine("        catch (global::System.Text.Json.JsonException)");
                            bodyCode.AppendLine("        {");
                            bodyCode.AppendLine("            return FormRequest.InvalidJson;");
                            bodyCode.AppendLine("        }");
                            bodyCode.AppendLine("        catch (global::Microsoft.AspNetCore.Http.BadHttpRequestException ex) when (ex.StatusCode is >= 400 and < 500)");
                            bodyCode.AppendLine("        {");
                            bodyCode.AppendLine("            return FormRequest.BodyReadFailure(ex.StatusCode);");
                            bodyCode.AppendLine("        }");
                            if (p.RequiredMembers.Length > 0)
                                EmitRequiredMemberCheck(bodyCode, requiredMemberFields, webForm ? requiredMemberFieldCount - 1 : requiredMemberFieldCount++, dispatcherName, localVar, p, jsonTypeInfoExpr);
                            else
                                bodyCode.AppendLine($"        if ({LocalizedValidationFqn}.Validate({localVar}, request) is {{ }} {localVar}Error) return {localVar}Error;");
                            foreach (var line in bodyCode.ToString().Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries))
                                sb.AppendLine(indent + line);
                            if (formBound)
                                sb.AppendLine("        }");
                            argNames.Add(localVar);
                            break;
                        case ParamSource.Service:
                            sb.AppendLine($"        var {localVar} = services.GetRequiredService<{p.TypeFqn}>();");
                            argNames.Add(localVar);
                            break;
                        case ParamSource.CurrentUser:
                            argNames.Add(userVars[p.TypeFqn]);
                            break;
                        case ParamSource.Query:
                            EmitQueryBinding(sb, localVar, p.Query!, Return);
                            argNames.Add(localVar);
                            break;
                    }
                }

                // [Can<TUser>] runs after every parameter is bound: authentication, then the body (415/400/422),
                // then the route model (404), then the policy (403 or the policy's status), then the action.
                for (var c = 0; c < ep.Policies.Length; c++)
                {
                    var check = ep.Policies[c];
                    // M24: through the gate when one is registered, so Gate::before and after apply to policies too.
                    sb.AppendLine($"        var authz{c} = global::LaraNet.Core.Auth.RouteAuthorization.Authorize(services, services.GetRequiredService<{PolicyServiceFqn(check)}>(), " +
                        $"{userVars[check.UserTypeFqn]}, {argNames[check.ParameterIndex]}, {SymbolDisplay.FormatLiteral(check.Ability, true)});");
                    sb.AppendLine($"        if (!authz{c}.IsAllowed) " +
                        Return($"global::LaraNet.Core.Auth.RouteAuthorization.Denied(services, request, authz{c})"));
                }

                // M11/M15: a precognitive request stops here, after binding, validation and policies, without the
                // action, on every route type: Laravel 12.77's PrecognitionControllerDispatcher::dispatch() runs
                // ensureMethodExists and resolveParameters, then abort(204, headers: ['Precognition-Success' => 'true']).
                sb.AppendLine("        if (global::LaraNet.Core.Web.Precognition.Intercept(request) is { } precognition) " + Return("precognition"));

                sb.AppendLine($"        var controller = services.GetRequiredService<{ep.ControllerFqn}>();");
                var call = $"controller.{ep.MethodName}({string.Join(", ", argNames)})";
                if (needsAsync)
                {
                    if (ep.ReturnKind == ReturnKind.Response)
                        sb.AppendLine($"        return {call};");
                    else
                        sb.AppendLine($"        return await {call}.ConfigureAwait(false);");
                }
                else
                {
                    // Both Response and Task<Response> can be wrapped without creating a task.
                    if (ep.ReturnKind == ReturnKind.ValueTaskOfResponse)
                        sb.AppendLine($"        return {call};");
                    else
                        sb.AppendLine($"        return new ValueTask<Response>({call});");
                }

                sb.AppendLine("    }");
                sb.AppendLine();
            }
        }

        if (requiredMemberFields.Length > 0)
        {
            // Nested, so a field can never collide with a dispatcher method name.
            sb.AppendLine("    private static class FormRequiredMembers");
            sb.AppendLine("    {");
            sb.Append(requiredMemberFields);
            sb.AppendLine("    }");
        }
        sb.AppendLine("}");
        sb.AppendLine();

        if (emittedDispatchers.Count > 0)
        {
            // Tells the router that these dispatchers stop a precognitive request themselves, after validation.
            sb.AppendLine("internal static class GeneratedPrecognitionDispatchers");
            sb.AppendLine("{");
            sb.AppendLine("#pragma warning disable CA2255 // registers this assembly's dispatchers with LaraNet.Core, which is what a module initializer is for");
            sb.AppendLine("    [global::System.Runtime.CompilerServices.ModuleInitializer]");
            sb.AppendLine("#pragma warning restore CA2255");
            sb.AppendLine("    internal static void Register()");
            sb.AppendLine("    {");
            foreach (var name in emittedDispatchers.OrderBy(static n => n, StringComparer.Ordinal))
            {
                sb.AppendLine($"        global::LaraNet.Core.Web.Precognition.RegisterDispatcher(GeneratedDispatchers.{name});");
                if (webFormDispatchers.Contains(name))
                    sb.AppendLine($"        global::LaraNet.Core.Web.Precognition.RegisterDispatcher(GeneratedDispatchers.{name}__WebForm);");
            }
            sb.AppendLine("    }");
            sb.AppendLine("}");
            sb.AppendLine();
        }

        if (webFormDispatchers.Count > 0)
        {
            // Pairs each JSON-only dispatcher with its form-capable variant before any route is mapped. Delegate
            // instances, not reflection: trim- and AOT-safe.
            sb.AppendLine("internal static class GeneratedWebFormDispatchers");
            sb.AppendLine("{");
            sb.AppendLine("#pragma warning disable CA2255 // registers this assembly's dispatchers with LaraNet.Core, which is what a module initializer is for");
            sb.AppendLine("    [global::System.Runtime.CompilerServices.ModuleInitializer]");
            sb.AppendLine("#pragma warning restore CA2255");
            sb.AppendLine("    internal static void Register()");
            sb.AppendLine("    {");
            foreach (var name in webFormDispatchers)
                sb.AppendLine($"        global::LaraNet.Core.Web.WebFormDispatchers.Register(GeneratedDispatchers.{name}, GeneratedDispatchers.{name}__WebForm);");
            sb.AppendLine("    }");
            sb.AppendLine("}");
            sb.AppendLine();
        }

        // 2. Emit GeneratedRouteRegistry
        sb.AppendLine("internal static class GeneratedRouteRegistry");
        sb.AppendLine("{");
        sb.AppendLine("    public static void RegisterControllers(IServiceCollection services)");
        sb.AppendLine("    {");

        foreach (var controller in allEndpoints.Select(e => e.ControllerFqn).Distinct())
        {
            sb.AppendLine($"        services.AddScoped<{controller}>();");
        }

        foreach (var mw in allEndpoints.SelectMany(e => e.Middlewares).Distinct())
        {
            sb.AppendLine($"        services.AddScoped<{mw}>();");
        }

        if (conventionRegistrations.Count > 0)
        {
            // Binders and policies declared in this project. TryAdd keeps a registration made before this call,
            // and one made after it wins because the container resolves the last registration.
            // Transient: each is resolved once per use from the request scope, so a scoped dependency (a DbContext)
            // is the request's own, and the scope's service cache does not grow.
            foreach (var registration in conventionRegistrations.OrderBy(static r => r.ServiceFqn, StringComparer.Ordinal))
            {
                sb.AppendLine($"        global::Microsoft.Extensions.DependencyInjection.Extensions.ServiceCollectionDescriptorExtensions.TryAddTransient<{registration.ServiceFqn}, {registration.ImplementationFqn}>(services);");
            }
        }

        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public static void MapRoutes(IRouter router)");
        sb.AppendLine("    {");

        foreach (var ep in allEndpoints.Where(e => !e.ExplicitOnly))
        {
            var httpMethodLiteral = SymbolDisplay.FormatLiteral(ep.HttpMethod, quote: true);
            var templateLiteral = SymbolDisplay.FormatLiteral(ep.Template, quote: true);
            var dispatcherRef = $"GeneratedDispatchers.{ep.ControllerShortName}_{ep.MethodName}";

            // Attribute middleware is part of the dispatcher itself.
            sb.AppendLine($"        router.Map({httpMethodLiteral}, {templateLiteral}, {dispatcherRef});");
            if (ep.Mapping.Name is { } name)
            {
                var map = ep.Mapping;
                var callback = map.Missing == null || !SyntaxFacts.IsValidIdentifier(map.Missing)
                    ? "null" : ep.ControllerFqn + "." + map.Missing;
                sb.AppendLine($"        router.ConfigureResource({SymbolDisplay.FormatLiteral(name, true)}, {SymbolDisplay.FormatLiteral(map.Action!, true)}, {map.Scoped.ToString().ToLowerInvariant()}, {map.Trashed.ToString().ToLowerInvariant()}, {callback});");
            }
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");

        spc.AddSource("GeneratedRouteRegistry.g.cs", sb.ToString());
    }

    /// <summary>
    /// Route listing metadata (Application.DescribeRoutes, --routes): the action, its parameters and its [Can] checks.
    /// Read only by the listing, never per request or by Build(). A new ParamSource is listed under its enum name
    /// until it gets an entry in <see cref="ListingSource"/>.
    /// </summary>
    private static void AppendRouteMetadataAttributes(List<string> attributes, EndpointModel ep)
    {
        var middleware = string.Concat(ep.Middlewares.Select(static m => $", typeof({m})"));
        attributes.Add($"    [global::LaraNet.Core.Routing.RouteAction(typeof({ep.ControllerFqn}), {SymbolDisplay.FormatLiteral(ep.MethodName, true)}{middleware})]");

        for (var i = 0; i < ep.Parameters.Length; i++)
        {
            var p = ep.Parameters[i];
            var named = new List<string>();
            if (!string.IsNullOrEmpty(p.RouteKey))
                named.Add($"RouteKey = {SymbolDisplay.FormatLiteral(p.RouteKey, true)}");
            if (RequiredService(ep, i) is { } service)
                named.Add($"Service = typeof({service})");
            if (p.IsNullable)
                named.Add("IsNullable = true");
            if (p.IsForm || p.Query is { IsForm: true })
                named.Add("IsFormRequest = true");
            var namedText = named.Count == 0 ? string.Empty : ", " + string.Join(", ", named);
            attributes.Add($"    [global::LaraNet.Core.Routing.RouteParameter({i}, {SymbolDisplay.FormatLiteral(p.Name, true)}, typeof({p.TypeFqn}), " +
                $"{SymbolDisplay.FormatLiteral(ListingSource(p.Source), true)}{namedText})]");
        }

        for (var c = 0; c < ep.Policies.Length; c++)
        {
            var check = ep.Policies[c];
            attributes.Add($"    [global::LaraNet.Core.Routing.RoutePolicy({c}, {SymbolDisplay.FormatLiteral(check.Ability, true)}, " +
                $"{SymbolDisplay.FormatLiteral(ep.Parameters[check.ParameterIndex].Name, true)}, typeof({PolicyServiceFqn(check)}))]");
        }
    }

    /// <summary>The source name the route listing shows for a parameter. Add one entry per new parameter source.</summary>
    private static string ListingSource(ParamSource source) => source switch
    {
        ParamSource.Request => "request",
        ParamSource.CancellationToken => "cancellation token",
        ParamSource.RouteInt or ParamSource.RouteLong or ParamSource.RouteGuid or ParamSource.RouteString => "route",
        ParamSource.RouteModelInt or ParamSource.RouteModelLong or ParamSource.RouteModelGuid or ParamSource.RouteModelString => "route model",
        ParamSource.Body => "body",
        ParamSource.Service => "service",
        ParamSource.CurrentUser => "current user",
        ParamSource.Query => "query",
        _ => source.ToString().ToLowerInvariant(),
    };

    /// <summary>
    /// Why the convention does not register a binder or policy class: the reason a startup error names
    /// (ConventionCandidateAttribute.Reason). Checked in the order a developer would fix them.
    /// </summary>
    private static string ConventionSkipReason(INamedTypeSymbol type)
    {
        if (HasAttribute(type, RegisterExplicitlyAttributeName))
            return "RegisterExplicitly";
        if (IsInGenericOrFileLocalType(type))
            return type.IsFileLocal || ContainingTypes(type).Any(static t => t.IsFileLocal) ? "NotAccessible" : "Generic";
        if (!IsAccessibleFromAssembly(type))
            return "NotAccessible";
        if (!type.InstanceConstructors.Any(static c => c.DeclaredAccessibility == Accessibility.Public))
            return "NoPublicConstructor";
        return "NotAClass";
    }

    private static IEnumerable<INamedTypeSymbol> ContainingTypes(INamedTypeSymbol type)
    {
        for (var current = type.ContainingType; current is not null; current = current.ContainingType)
            yield return current;
    }

    /// <summary>The class name with its containing types and type parameters, as a developer writes it: Outer.IssuePolicy.</summary>
    private static string ShortTypeName(INamedTypeSymbol type)
        => string.Join(".", ContainingTypes(type).Reverse().Append(type)
            .Select(static t => t.TypeParameters.Length == 0 ? t.Name : $"{t.Name}<{string.Join(", ", t.TypeParameters.Select(static p => p.Name))}>"));

    /// <summary>
    /// Startup metadata: binder and policy classes that implement a service a route needs, when the convention registers
    /// none for that service (marked [RegisterExplicitly], several implementations (LN012), no public constructor, ...).
    /// Read only when the service is missing, so the startup error and --routes can name the class that exists.
    /// </summary>
    private static void AppendConventionCandidates(
        StringBuilder sb,
        List<EndpointModel> endpoints,
        List<ConventionService> conventionServices,
        List<ConventionService> conventionRegistrations)
    {
        var registered = new HashSet<string>(conventionRegistrations.Select(static r => r.ServiceFqn), StringComparer.Ordinal);
        var needed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ep in endpoints)
        {
            foreach (var p in ep.Parameters)
            {
                if (BinderServiceFqn(p) is { } binder)
                    needed.Add(binder);
                else if (p.Source == ParamSource.Service)
                    needed.Add(p.TypeFqn);
            }
            foreach (var check in ep.Policies)
                needed.Add(PolicyServiceFqn(check));
        }

        foreach (var group in conventionServices
                     .Where(c => needed.Contains(c.ServiceFqn) && !registered.Contains(c.ServiceFqn))
                     .GroupBy(static c => c.ServiceFqn)
                     .OrderBy(static g => g.Key, StringComparer.Ordinal))
        {
            // Registrable classes of a service with no registration are the LN012 duplicates.
            foreach (var candidate in group.GroupBy(static c => c.ImplementationFqn).Select(static g => g.First())
                         .OrderBy(static c => c.ImplementationName, StringComparer.Ordinal))
            {
                var reason = candidate.Registrable ? "Ambiguous" : candidate.SkipReason;
                sb.AppendLine($"[global::LaraNet.Core.Routing.ConventionCandidate(typeof({group.Key}), " +
                    $"{SymbolDisplay.FormatLiteral(candidate.ImplementationName, true)}, {SymbolDisplay.FormatLiteral(reason, true)})]");
            }
        }
    }

    private static string? RequiredService(EndpointModel ep, int index, bool? scope = null)
    {
        var p = ep.Parameters[index];
        if (p.Source == ParamSource.Service) return p.TypeFqn;
        if (!IsModel(p.Source)) return null;
        var parent = index - 1;
        while (parent >= 0 && !IsModel(ep.Parameters[parent].Source)) parent--;
        if (parent >= 0 && (scope ?? (ep.Mapping.Scoped || p.Field)))
            return $"global::LaraNet.Core.Routing.IScopedRouteModelBinder<{ep.Parameters[parent].TypeFqn}, {p.TypeFqn}, {KeyType(p)}>";
        return p.Field ? $"global::LaraNet.Core.Routing.IKeyedRouteModelBinder<{p.TypeFqn}, string>" : BinderServiceFqn(p);
    }

    private static bool IsModel(ParamSource source) => source is ParamSource.RouteModelInt or ParamSource.RouteModelLong
        or ParamSource.RouteModelGuid or ParamSource.RouteModelString;

    private static string KeyType(ParamBinding p) => p.Source switch
        {
            ParamSource.RouteModelInt => "int",
            ParamSource.RouteModelLong => "long",
            ParamSource.RouteModelGuid => "global::System.Guid",
            _ => "string"
        };

    private static void EmitRouteModelBinding(
        StringBuilder sb,
        string localVar,
        ParamBinding p,
        EndpointModel ep, int index, string keyStatement)
    {
        var keyTypeFqn = KeyType(p);
        sb.AppendLine($"        {keyStatement}");
        var parent = index - 1;
        while (parent >= 0 && !IsModel(ep.Parameters[parent].Source)) parent--;
        var hasParent = parent >= 0;
        var resolver = hasParent ? $"RouteBinding.ResolveChildAsync<{ep.Parameters[parent].TypeFqn}, {p.TypeFqn}, {keyTypeFqn}>(p{parent}, "
            : $"RouteBinding.BindAsync<{p.TypeFqn}, {keyTypeFqn}>(";
        var forceScope = hasParent && ep.Mapping.Scoped ? ", forceScope: true" : "";
        var keyLiteral = SymbolDisplay.FormatLiteral(p.RouteKey, true);
        sb.AppendLine($"        var ({localVar}, {localVar}Missing) = await {resolver}request, {localVar}Key, {keyLiteral}{forceScope}).ConfigureAwait(false);");
        if (!p.IsNullable)
            sb.AppendLine($"        if ({localVar} is null) return await RouteBinding.MissingResponseAsync(request, {localVar}Missing ?? MissingModel).ConfigureAwait(false);");
        sb.AppendLine($"        if (RouteBinding.AuthorizeBound(request, {keyLiteral}, {localVar}) is {{ }} {localVar}Denied) return {localVar}Denied;");
    }

    private enum ReturnKind : byte { Invalid, Response, TaskOfResponse, ValueTaskOfResponse }

    private enum ParamSource : byte
    {
        Invalid,
        Request,
        CancellationToken,
        RouteInt,
        RouteLong,
        RouteGuid,
        RouteString,
        RouteEnum,
        RouteModelInt,
        RouteModelLong,
        RouteModelGuid,
        RouteModelString,
        Body,
        Service,
        CurrentUser,
        Query
    }

    private enum DiagnosticKind : byte
    {
        AbsentAction, InvalidMissing,
        InvalidRouteTemplate,
        InvalidReturnType,
        RouteParamTypeMismatch,
        UnboundScalarParameter,
        InconsistentRouteAttributes,
        InvalidCurrentUser,
        UnknownPolicyResource,
        InvalidPolicyResource,
        InvalidPolicyArguments,
        InvalidFromQueryParameter,
        NoQueryConstructor,
        UnsupportedQueryMember,
        DuplicateQueryKey,
        InvalidQueryMemberAttribute,
        OverwrittenQueryInitializer,
        UnsupportedFormFileMember
    }

    /// <summary>Bindable constructor parameters and settable public properties whose type is a file or collection of files.</summary>
    private static IEnumerable<(ISymbol Symbol, ITypeSymbol Type)> BindableFileMembers(INamedTypeSymbol type)
    {
        var constructors = type.InstanceConstructors
            .Where(c => c.DeclaredAccessibility == Accessibility.Public)
            .Where(c => !(type.IsRecord && c.Parameters.Length == 1 && SymbolEqualityComparer.Default.Equals(c.Parameters[0].Type, type)))
            .ToList();
        var ctorParamNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ctor in constructors)
        {
            foreach (var p in ctor.Parameters)
            {
                if (constructors.Count == 1)
                    ctorParamNames.Add(p.Name);
                if (IsFile(p.Type) || IsFileCollection(p.Type))
                    yield return (p, p.Type);
            }
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var current = type; current is not null && current.SpecialType != SpecialType.System_Object; current = current.BaseType)
        {
            foreach (var member in current.GetMembers())
            {
                if (!seen.Add(member.Name) || member is not IPropertySymbol
                    { IsStatic: false, IsIndexer: false, DeclaredAccessibility: Accessibility.Public } property)
                    continue;
                if (property.SetMethod is not { DeclaredAccessibility: Accessibility.Public })
                    continue;
                if (ctorParamNames.Contains(property.Name))
                    continue;
                if (IsFile(property.Type) || IsFileCollection(property.Type))
                    yield return (property, property.Type);
            }
        }
    }

    private static bool IsFile(ITypeSymbol type)
        => type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
            is "global::Microsoft.AspNetCore.Http.IFormFile" or "global::LaraNet.Core.Validation.ValidationFile";

    private static bool IsUnsupportedFileCollection(ITypeSymbol type)
        => IsFileCollection(type) && ClassifyQueryKind(type, out _, out _, allowFiles: true) is null;

    private static bool IsFileCollection(ITypeSymbol type)
    {
        if (type is IArrayTypeSymbol array)
            return IsFile(array.ElementType) || IsFileCollection(array.ElementType);
        if (type is not INamedTypeSymbol named)
            return false;
        if (named.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::Microsoft.AspNetCore.Http.IFormFileCollection")
            return true;
        if (named.IsGenericType && named.TypeArguments.Any(static a => IsFile(a) || IsFileCollection(a)))
            return true;
        foreach (var iface in named.AllInterfaces)
        {
            if (iface.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) == "global::Microsoft.AspNetCore.Http.IFormFileCollection")
                return true;
            if (iface.OriginalDefinition.SpecialType == SpecialType.System_Collections_Generic_IEnumerable_T &&
                (IsFile(iface.TypeArguments[0]) || IsFileCollection(iface.TypeArguments[0])))
                return true;
        }
        return false;
    }

    /// <summary>
    /// A null non-nullable member of an IFormRequest body is a 422 with the framework's "The {name} field is
    /// required." message, so the action never receives it. It shares one response with Validate()'s errors: those
    /// first, then the members whose key Validate() did not report. The success path is one null test per member. The JSON names are resolved from the body's serializer options on the first failure and cached
    /// in a static field, because the naming policy is a runtime value.
    /// </summary>
    private static void EmitRequiredMemberCheck(StringBuilder sb, StringBuilder fields, int index, string dispatcherName, string localVar, ParamBinding p, string? jsonTypeInfoExpr)
    {
        // "F{n}_" makes every name unique: n is digits only and ends at the first underscore.
        var fieldName = $"F{index}_{dispatcherName}_{p.Name}";
        var field = $"FormRequiredMembers.{fieldName}";
        var options = jsonTypeInfoExpr is null ? "null" : $"static () => {jsonTypeInfoExpr}.Options";
        var clrNames = string.Join(", ", p.RequiredMembers.AsEnumerable().Select(static m => SymbolDisplay.FormatLiteral(m.ClrName, true)));
        var jsonNames = string.Join(", ", p.RequiredMembers.AsEnumerable().Select(static m => m.JsonName is null ? "null" : SymbolDisplay.FormatLiteral(m.JsonName, true)));
        fields.AppendLine($"        internal static readonly global::LaraNet.Core.Http.FormRequiredMembers {fieldName} = new(");
        fields.AppendLine($"            {options},");
        fields.AppendLine($"            new string[] {{ {clrNames} }},");
        fields.AppendLine($"            new string?[] {{ {jsonNames} }});");

        // One 422 with everything: Validate()'s errors first, then the required members it did not report.
        var tests = p.RequiredMembers.AsEnumerable().Select(m =>
        {
            // A field ignored by JSON can still hide a base property in C#.
            var target = m.DeclaringType is null ? localVar : $"(({m.DeclaringType}){localVar})";
            return $"{target}.{FormRequiredMembers.Identifier(m.ClrName)} is null";
        }).ToList();
        sb.AppendLine($"        if ({LocalizedValidationFqn}.Validate({localVar}, request, out var {localVar}Errors) is {{ }} {localVar}Error) return {localVar}Error;");
        // Copy Validate()'s errors only when a required entry has to be added; otherwise send them as they are.
        sb.AppendLine($"        if ({string.Join(" || ", tests)})");
        sb.AppendLine("        {");
        sb.AppendLine($"            var {localVar}Missing = {field}.CreateErrors({localVar}Errors);");
        for (var i = 0; i < tests.Count; i++)
            sb.AppendLine($"            if ({tests[i]}) {LocalizedValidationFqn}.AddRequired({field}, {localVar}Missing, {i}, request);");
        sb.AppendLine($"            return global::LaraNet.Core.Http.Response.ValidationFailed({localVar}Missing);");
        sb.AppendLine("        }");
        sb.AppendLine($"        if ({localVar}Errors is not null) return global::LaraNet.Core.Http.Response.ValidationFailed({localVar}Errors);");
    }

    private static string DisplayType(string fqn) => fqn.Replace("global::", string.Empty);

    private static string? BinderServiceFqn(ParamBinding p) => p.Source switch
    {
        ParamSource.RouteModelInt => $"global::LaraNet.Core.Routing.IRouteModelBinder<{p.TypeFqn}, int>",
        ParamSource.RouteModelLong => $"global::LaraNet.Core.Routing.IRouteModelBinder<{p.TypeFqn}, long>",
        ParamSource.RouteModelGuid => $"global::LaraNet.Core.Routing.IRouteModelBinder<{p.TypeFqn}, global::System.Guid>",
        ParamSource.RouteModelString => $"global::LaraNet.Core.Routing.IRouteModelBinder<{p.TypeFqn}, string>",
        _ => null
    };

    private static string PolicyServiceFqn(PolicyCheck check)
        => $"global::LaraNet.Core.Auth.IResourcePolicy<{check.UserTypeFqn}, {check.ResourceTypeFqn}>";

    private readonly record struct JsonTypeInfoEntry(string TargetTypeFqn, string JsonTypeInfoExpression);

    private readonly record struct ParamBinding(string Name, string TypeFqn, ParamSource Source, string RouteKey, bool IsNullable, bool IsForm = false,
        EquatableArray<FormRequiredMember> RequiredMembers = default, QueryObject? Query = null, string? DefaultValue = null, bool Field = false);

    private readonly record struct EndpointModel(
        string HttpMethod,
        string Template,
        string ControllerFqn,
        string ControllerShortName,
        string MethodName,
        ReturnKind ReturnKind,
        EquatableArray<ParamBinding> Parameters,
        EquatableArray<string> Middlewares,
        string MethodKey,
        LocationInfo Location,
        EquatableArray<string> UnboundRouteParams,
        EquatableArray<PolicyCheck> Policies, Mapping Mapping, bool ExplicitOnly);

    /// <summary>One [Can&lt;TUser&gt;] check: the policy is IResourcePolicy&lt;UserTypeFqn, ResourceTypeFqn&gt;.</summary>
    private readonly record struct PolicyCheck(string UserTypeFqn, string Ability, int ParameterIndex, string ResourceTypeFqn);

    private enum ConventionKind : byte { Binder, Policy }

    /// <summary>A binder or policy class found in the compilation, keyed by the service it implements.</summary>
    private readonly record struct ConventionService(
        ConventionKind Kind,
        string ServiceFqn,
        string ImplementationFqn,
        string ModelFqn,
        bool Registrable,
        LocationInfo Location,
        string SkipReason = "",
        string ImplementationName = "");

    /// <summary>
    /// A Location without its SyntaxTree, so cached incremental models do not keep old syntax trees alive.
    /// </summary>
    private readonly record struct LocationInfo(string FilePath, TextSpan Span, LinePositionSpan Lines)
    {
        public static LocationInfo From(Location location)
            => new(location.SourceTree?.FilePath ?? string.Empty, location.SourceSpan, location.GetLineSpan().Span);

        public Location ToLocation() => Location.Create(FilePath, Span, Lines);
    }

    // Location (not LocationInfo) so the diagnostic stays in source: #pragma and the IDE apply to it. A
    // SourceLocation compares equal while its file is unchanged, because the driver reuses the syntax tree.
    private readonly record struct DiagnosticInfo(
        DiagnosticKind Kind,
        Location Location,
        string Arg0,
        string Arg1,
        string Arg2,
        string Arg3,
        string Arg4,
        string Arg5 = "");

    private enum EmitMode : byte { Source, Diagnostics }

    private static EquatableArray<ConventionService> ConventionsWithoutPositions(EquatableArray<ConventionService> services)
        => services.Select(static c => c with { Location = default }).ToEquatableArray();

    private readonly record struct ExtractionResult(
        EquatableArray<EndpointModel> Endpoints,
        EquatableArray<DiagnosticInfo> Diagnostics,
        EquatableArray<EndpointModel> DiagnosticOnlyEndpoints)
    {
        /// <summary>What the source is built from: the endpoints without locations, and no diagnostics.</summary>
        public ExtractionResult WithoutPositions() => new(
            Endpoints.Select(static e => e with { Location = default }).ToEquatableArray(),
            EquatableArray<DiagnosticInfo>.Empty,
            EquatableArray<EndpointModel>.Empty);
    }
}
