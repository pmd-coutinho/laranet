using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace LaraNet.Generators;

[Generator]
public sealed class RouteDispatcherGenerator : IIncrementalGenerator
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

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var methodCandidates = context.SyntaxProvider
            .CreateSyntaxProvider(
                predicate: static (node, _) => node is MethodDeclarationSyntax m && m.AttributeLists.Count > 0,
                transform: static (ctx, _) => ExtractEndpoints(ctx))
            .Where(static res => res is not null)
            .Select(static (res, _) => res!.Value);

        var jsonContextCandidates = context.SyntaxProvider
            .CreateSyntaxProvider(
                predicate: static (node, _) => node is ClassDeclarationSyntax c && c.AttributeLists.Count > 0,
                transform: static (ctx, _) => ExtractJsonContextEntries(ctx))
            .Where(static entries => !entries.IsDefaultOrEmpty);

        var combined = methodCandidates.Collect().Combine(jsonContextCandidates.Collect());

        context.RegisterSourceOutput(combined, static (spc, pair) => EmitAll(spc, pair.Left, pair.Right));
    }

    private static ImmutableArray<JsonTypeInfoEntry> ExtractJsonContextEntries(GeneratorSyntaxContext ctx)
    {
        if (ctx.Node is not ClassDeclarationSyntax classSyntax)
            return ImmutableArray<JsonTypeInfoEntry>.Empty;

        if (ctx.SemanticModel.GetDeclaredSymbol(classSyntax) is not INamedTypeSymbol classSymbol)
            return ImmutableArray<JsonTypeInfoEntry>.Empty;

        if (!IsAccessibleFromAssembly(classSymbol))
            return ImmutableArray<JsonTypeInfoEntry>.Empty;

        var jsonContextBase = ctx.SemanticModel.Compilation.GetTypeByMetadataName(JsonSerializerContextFqn);
        var jsonSerializableAttr = ctx.SemanticModel.Compilation.GetTypeByMetadataName(JsonSerializableAttributeFqn);
        if (jsonContextBase is null || jsonSerializableAttr is null)
            return ImmutableArray<JsonTypeInfoEntry>.Empty;

        if (!InheritsFromOrEquals(classSymbol, jsonContextBase))
            return ImmutableArray<JsonTypeInfoEntry>.Empty;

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
            if (current.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
                return false;
            current = current.ContainingType;
        }
        return true;
    }

    private static ExtractionResult? ExtractEndpoints(GeneratorSyntaxContext ctx)
    {
        if (ctx.Node is not MethodDeclarationSyntax methodSyntax)
            return null;

        if (ctx.SemanticModel.GetDeclaredSymbol(methodSyntax) is not IMethodSymbol methodSymbol)
            return null;

        var routeAttrBase = ctx.SemanticModel.Compilation.GetTypeByMetadataName(RouteAttributeFqn);
        if (routeAttrBase is null)
            return null;

        var routeAttrs = methodSymbol.GetAttributes()
            .Where(a => a.AttributeClass is not null && InheritsFromOrEquals(a.AttributeClass, routeAttrBase))
            .ToList();

        if (routeAttrs.Count == 0)
            return null;

        var diagnostics = new List<DiagnosticInfo>();
        var endpoints = new List<EndpointModel>();

        var controllerType = methodSymbol.ContainingType;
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
            return new ExtractionResult(endpoints.ToImmutableArray(), diagnostics.ToImmutableArray());
        }

        // Collect [Middleware<T>] from class first, then method
        var middlewareAttrDef = ctx.SemanticModel.Compilation.GetTypeByMetadataName(MiddlewareAttributeFqn);
        var middlewares = new List<string>();
        if (middlewareAttrDef is not null)
        {
            CollectMiddlewares(controllerType.GetAttributes(), middlewareAttrDef, middlewares);
            CollectMiddlewares(methodSymbol.GetAttributes(), middlewareAttrDef, middlewares);
        }

        var fromBodyAttrDef = ctx.SemanticModel.Compilation.GetTypeByMetadataName(FromBodyAttributeFqn);
        var formRequest = ctx.SemanticModel.Compilation.GetTypeByMetadataName(FormRequestFqn);

        foreach (var attr in routeAttrs)
        {
            var (httpMethod, template) = ExtractMethodAndTemplate(attr);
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
                    paramBindings.Add(new ParamBinding(param.Name, paramTypeFqn, ParamSource.Body, string.Empty, isNullable, isForm));
                    continue;
                }

                if (routeParams.TryGetValue(param.Name, out var constraint))
                {
                    var routeBindingKind = ClassifyRouteParam(nonNullType, constraint);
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

                    paramBindings.Add(new ParamBinding(param.Name, paramTypeFqn, routeBindingKind, param.Name, isNullable));
                    continue;
                }

                // Default: resolve from scoped DI container
                paramBindings.Add(new ParamBinding(param.Name, paramTypeFqn, ParamSource.Service, string.Empty, isNullable));
            }

            if (hasParamError)
                continue;

            endpoints.Add(new EndpointModel(
                httpMethod,
                template,
                controllerFqn,
                controllerShortName,
                methodName,
                returnKind,
                paramBindings.ToImmutableArray(),
                middlewares.ToImmutableArray()));
        }

        return new ExtractionResult(endpoints.ToImmutableArray(), diagnostics.ToImmutableArray());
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
                "" or "string" => ParamSource.RouteModelString,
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

            var inner = template.Substring(open + 1, close - open - 1);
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
                    error = $"Unsupported constraint ':{constraint}'. Supported: int, long, guid, string.";
                    return false;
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
        ImmutableArray<ImmutableArray<JsonTypeInfoEntry>> jsonEntries)
    {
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
        foreach (var r in results)
        {
            foreach (var d in r.Diagnostics)
            {
                var descriptor = d.Kind switch
                {
                    DiagnosticKind.InvalidRouteTemplate => InvalidRouteTemplateDiagnostic,
                    DiagnosticKind.InvalidReturnType => InvalidReturnTypeDiagnostic,
                    DiagnosticKind.RouteParamTypeMismatch => RouteParamTypeMismatchDiagnostic,
                    _ => InvalidRouteTemplateDiagnostic
                };

                object[] args = d.Kind switch
                {
                    DiagnosticKind.InvalidRouteTemplate => [d.Arg0, d.Arg1, d.Arg2, d.Arg3],
                    DiagnosticKind.InvalidReturnType => [d.Arg0, d.Arg1, d.Arg2],
                    DiagnosticKind.RouteParamTypeMismatch => [d.Arg0, d.Arg1, d.Arg2, d.Arg3, d.Arg4],
                    _ => [d.Arg0]
                };

                spc.ReportDiagnostic(Diagnostic.Create(descriptor, d.Location, args));
            }

            allEndpoints.AddRange(r.Endpoints);
        }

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
        sb.AppendLine("public static class GeneratedDispatchers");
        sb.AppendLine("{");
        sb.AppendLine("    private static readonly Response MissingModel = Response.NotFound().Freeze();");

        var emittedDispatchers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ep in allEndpoints)
        {
            var dispatcherName = $"{ep.ControllerShortName}_{ep.MethodName}";
            if (!emittedDispatchers.Add(dispatcherName))
                continue;

            var needsAsync = ep.Parameters.Any(static p =>
                                 p.Source is ParamSource.Body
                                     or ParamSource.RouteModelInt
                                     or ParamSource.RouteModelLong
                                     or ParamSource.RouteModelGuid
                                     or ParamSource.RouteModelString);

            var asyncModifier = needsAsync ? "async " : string.Empty;
            sb.AppendLine($"    public static {asyncModifier}ValueTask<Response> {dispatcherName}(IServiceProvider services, Request request)");
            sb.AppendLine("    {");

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
                    case ParamSource.RouteInt:
                        sb.AppendLine($"        var {localVar} = request.RouteValues.GetInt({SymbolDisplay.FormatLiteral(p.RouteKey, true)});");
                        argNames.Add(localVar);
                        break;
                    case ParamSource.RouteLong:
                        sb.AppendLine($"        var {localVar} = request.RouteValues.GetLong({SymbolDisplay.FormatLiteral(p.RouteKey, true)});");
                        argNames.Add(localVar);
                        break;
                    case ParamSource.RouteGuid:
                        sb.AppendLine($"        var {localVar} = request.RouteValues.GetGuid({SymbolDisplay.FormatLiteral(p.RouteKey, true)});");
                        argNames.Add(localVar);
                        break;
                    case ParamSource.RouteString:
                        sb.AppendLine($"        var {localVar} = request.RouteValues.GetString({SymbolDisplay.FormatLiteral(p.RouteKey, true)})!;");
                        argNames.Add(localVar);
                        break;
                    case ParamSource.RouteModelInt:
                        EmitRouteModelBinding(sb, localVar, p, "int", $"request.RouteValues.GetInt({SymbolDisplay.FormatLiteral(p.RouteKey, true)})");
                        argNames.Add(localVar);
                        break;
                    case ParamSource.RouteModelLong:
                        EmitRouteModelBinding(sb, localVar, p, "long", $"request.RouteValues.GetLong({SymbolDisplay.FormatLiteral(p.RouteKey, true)})");
                        argNames.Add(localVar);
                        break;
                    case ParamSource.RouteModelGuid:
                        EmitRouteModelBinding(sb, localVar, p, "global::System.Guid", $"request.RouteValues.GetGuid({SymbolDisplay.FormatLiteral(p.RouteKey, true)})");
                        argNames.Add(localVar);
                        break;
                    case ParamSource.RouteModelString:
                        EmitRouteModelBinding(sb, localVar, p, "string", $"request.RouteValues.GetString({SymbolDisplay.FormatLiteral(p.RouteKey, true)})!");
                        argNames.Add(localVar);
                        break;
                    case ParamSource.Body:
                        var read = !jsonTypeInfoMap.TryGetValue(p.TypeFqn, out var jsonTypeInfoExpr)
                            ? $"request.JsonAsync<{p.TypeFqn}>(request.Aborted)"
                            : p.IsForm
                                ? $"FormRequest.ReadJsonAsync(request, {jsonTypeInfoExpr})"
                                : $"request.JsonAsync({jsonTypeInfoExpr}, request.Aborted)";
                        // Limit the catch to input decoding. A JsonException in a validator
                        // or controller is a server failure, not malformed client input.
                        sb.AppendLine($"        if (FormRequest.CheckContentType(request) is {{ }} {localVar}MediaError) return {localVar}MediaError;");
                        sb.AppendLine($"        {p.TypeFqn} {localVar};");
                        sb.AppendLine("        try");
                        sb.AppendLine("        {");
                        sb.AppendLine($"            {localVar} = (await {read}.ConfigureAwait(false))!;");
                        sb.AppendLine("        }");
                        sb.AppendLine("        catch (global::System.Text.Json.JsonException)");
                        sb.AppendLine("        {");
                        sb.AppendLine("            return FormRequest.InvalidJson;");
                        sb.AppendLine("        }");
                        sb.AppendLine("        catch (global::Microsoft.AspNetCore.Http.BadHttpRequestException ex) when (ex.StatusCode is >= 400 and < 500)");
                        sb.AppendLine("        {");
                        sb.AppendLine("            return FormRequest.BodyReadFailure(ex.StatusCode);");
                        sb.AppendLine("        }");
                        sb.AppendLine($"        if (FormRequest.Validate({localVar}) is {{ }} {localVar}Error) return {localVar}Error;");
                        argNames.Add(localVar);
                        break;
                    case ParamSource.Service:
                        sb.AppendLine($"        var {localVar} = services.GetRequiredService<{p.TypeFqn}>();");
                        argNames.Add(localVar);
                        break;
                }
            }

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

        sb.AppendLine("}");
        sb.AppendLine();

        // 2. Emit GeneratedRouteRegistry
        sb.AppendLine("public static class GeneratedRouteRegistry");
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

        sb.AppendLine("    }");
        sb.AppendLine();
        sb.AppendLine("    public static void MapRoutes(IRouter router)");
        sb.AppendLine("    {");

        foreach (var ep in allEndpoints)
        {
            var httpMethodLiteral = SymbolDisplay.FormatLiteral(ep.HttpMethod, quote: true);
            var templateLiteral = SymbolDisplay.FormatLiteral(ep.Template, quote: true);
            var dispatcherRef = $"GeneratedDispatchers.{ep.ControllerShortName}_{ep.MethodName}";

            if (ep.Middlewares.Length == 0)
            {
                sb.AppendLine($"        router.Map({httpMethodLiteral}, {templateLiteral}, {dispatcherRef});");
            }
            else
            {
                var mwArgs = string.Join(", ", ep.Middlewares.Select(m => $"static sp => sp.GetRequiredService<{m}>()"));
                sb.AppendLine($"        router.Map({httpMethodLiteral}, {templateLiteral}, {dispatcherRef}, {mwArgs});");
            }
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");

        spc.AddSource("GeneratedRouteRegistry.g.cs", sb.ToString());
    }

    private static void EmitRouteModelBinding(
        StringBuilder sb,
        string localVar,
        ParamBinding p,
        string keyTypeFqn,
        string keyExpr)
    {
        sb.AppendLine($"        var {localVar}Key = {keyExpr};");
        sb.AppendLine($"        var {localVar}Binder = services.GetRequiredService<global::LaraNet.Core.Routing.IRouteModelBinder<{p.TypeFqn}, {keyTypeFqn}>>();");
        sb.AppendLine($"        var {localVar} = await {localVar}Binder.BindAsync({localVar}Key, request.Aborted).ConfigureAwait(false);");
        if (!p.IsNullable)
        {
            sb.AppendLine($"        if ({localVar} is null) return MissingModel;");
        }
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
        RouteModelInt,
        RouteModelLong,
        RouteModelGuid,
        RouteModelString,
        Body,
        Service
    }

    private enum DiagnosticKind : byte { InvalidRouteTemplate, InvalidReturnType, RouteParamTypeMismatch }

    private readonly record struct JsonTypeInfoEntry(string TargetTypeFqn, string JsonTypeInfoExpression);

    private readonly record struct ParamBinding(string Name, string TypeFqn, ParamSource Source, string RouteKey, bool IsNullable, bool IsForm = false);

    private readonly record struct EndpointModel(
        string HttpMethod,
        string Template,
        string ControllerFqn,
        string ControllerShortName,
        string MethodName,
        ReturnKind ReturnKind,
        ImmutableArray<ParamBinding> Parameters,
        ImmutableArray<string> Middlewares);

    private readonly record struct DiagnosticInfo(
        DiagnosticKind Kind,
        Location Location,
        string Arg0,
        string Arg1,
        string Arg2,
        string Arg3,
        string Arg4);

    private readonly record struct ExtractionResult(
        ImmutableArray<EndpointModel> Endpoints,
        ImmutableArray<DiagnosticInfo> Diagnostics);
}
