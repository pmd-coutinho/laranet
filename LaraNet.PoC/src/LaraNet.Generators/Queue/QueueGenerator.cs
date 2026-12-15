using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace LaraNet.Generators.Queue;

/// <summary>
/// M16: finds jobs (<c>LaraNet.Core.Queue.Job</c>), queue callbacks (<c>QueueCallback</c>) and event listeners
/// (<c>LaraNet.Core.Events.IListener</c>) and writes, for each, a <c>QueueableDescriptor</c>: a JSON writer and reader
/// for its properties (typed, no reflection), an invoker for its <c>Handle</c> method with parameters from DI, its
/// <c>Failed</c> method and, for listeners, a factory and one handler per event. The events of queued listeners get a
/// serializer too. Everything is registered from a module initializer. Diagnostics LN220–LN239.
/// </summary>
[Generator]
public sealed partial class QueueGenerator : IIncrementalGenerator
{
    private const string Category = "LaraNet.Queue";
    private const string JobType = "LaraNet.Core.Queue.Job";
    private const string CallbackType = "LaraNet.Core.Queue.QueueCallback";
    private const string ListenerInterface = "LaraNet.Core.Events.IListener";
    private const string ShouldQueue = "LaraNet.Core.Queue.IShouldQueue";
    private const string Q = "global::LaraNet.Core.Queue.";
    private const string J = "global::LaraNet.Core.Queue.QueueJson.";

    internal static readonly DiagnosticDescriptor NotAccessible = Error("LN220", "Queued type is not accessible",
        "'{0}' must be public or internal, and not nested in a private type, so the generated serializer can reach it");
    internal static readonly DiagnosticDescriptor NoHandle = Error("LN221", "Job has no Handle method",
        "'{0}' must declare one public Handle or HandleAsync method");
    internal static readonly DiagnosticDescriptor TwoHandles = Error("LN222", "Job has more than one Handle method",
        "'{0}' declares more than one Handle/HandleAsync method; keep one");
    internal static readonly DiagnosticDescriptor BadReturn = Error("LN223", "Unsupported Handle return type",
        "'{0}.{1}' must return void, Task, Task<T>, ValueTask or ValueTask<T>");
    internal static readonly DiagnosticDescriptor UnsupportedProperty = Error("LN224", "Payload property cannot be serialized",
        "The property '{0}.{1}' of type '{2}' cannot be queued: use a primitive, an enum, a model (IQueueableEntity<TKey>), or add [JsonSerializable(typeof({2}))] to a JsonSerializerContext in this project");
    internal static readonly DiagnosticDescriptor NoConstructor = Error("LN225", "No usable constructor",
        "'{0}' needs one public constructor (or a parameterless one, or one marked [JsonConstructor]) to be rebuilt from its payload");
    internal static readonly DiagnosticDescriptor UnmatchedParameter = Error("LN226", "Constructor parameter has no property",
        "The constructor parameter '{1}' of '{0}' has no public property of the same name, so it cannot be restored from the payload");
    internal static readonly DiagnosticDescriptor Generic = Error("LN227", "Generic queued types are not supported",
        "'{0}' is generic; jobs, callbacks, listeners and queued events must be closed, non-generic classes");
    internal static readonly DiagnosticDescriptor NoListenerHandle = Error("LN228", "Listener has no Handle method",
        "'{0}' implements IListener but has no public Handle… method whose first parameter is the event");
    internal static readonly DiagnosticDescriptor EventNotSerializable = Error("LN229", "Queued listener's event cannot be serialized",
        "'{0}' is queued, so its event '{1}' is serialized; {2}");
    internal static readonly DiagnosticDescriptor BadModelKey = Error("LN230", "Unsupported model key",
        "The model '{0}' has a key of type '{1}'; queued models need an int, long, string or Guid key");
    internal static readonly DiagnosticDescriptor LostProperty = new("LN231", "Get-only property is not queued",
        "'{0}.{1}' is a get-only auto-property with no constructor parameter, so its value is lost when the job is queued; add a setter or init accessor, or a constructor parameter named '{1}'",
        Category, DiagnosticSeverity.Warning, isEnabledByDefault: true);
    internal static readonly DiagnosticDescriptor BadParameter = Error("LN232", "Handle parameter cannot be supplied",
        "The parameter '{1}' of '{0}' cannot be supplied here: {2}");

    private static DiagnosticDescriptor Error(string id, string title, string format)
        => new(id, title, format, Category, DiagnosticSeverity.Error, isEnabledByDefault: true);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var types = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is ClassDeclarationSyntax { BaseList: not null } or RecordDeclarationSyntax { BaseList: not null },
                static (ctx, ct) => Build(ctx, ct))
            .Where(static m => m is not null)
            .Select(static (m, _) => m!)
            .Collect();

        var contexts = context.SyntaxProvider.ForAttributeWithMetadataName(
                "System.Text.Json.Serialization.JsonSerializableAttribute",
                static (node, _) => node is ClassDeclarationSyntax,
                static (ctx, _) => JsonContextModel.Create(ctx))
            .Where(static m => m is not null)
            .Select(static (m, _) => m!)
            .Collect();

        context.RegisterSourceOutput(types.Combine(contexts), static (spc, pair) => Emit(spc, pair.Left, pair.Right));
    }

    // ------------------------------------------------------------------------------------------------ models

    internal sealed record LocationInfo(string Path, TextSpan Span, LinePositionSpan Lines)
    {
        public Location ToLocation() => Location.Create(Path, Span, Lines);

        public static LocationInfo? From(Location? location)
            => location is null || location.SourceTree is null ? null
                : new LocationInfo(location.SourceTree.FilePath, location.SourceSpan, location.GetLineSpan().Span);
    }

    internal sealed record DiagInfo(string Id, LocationInfo? Location, EquatableArray<string> Args);

    /// <summary>
    /// A serialized property. Kind: string, bool, int (Cast = the C# type), uint64, double (Cast), decimal, guid,
    /// datetime, datetimeoffset, timespan, char, enum, model (KeyKind), json.
    /// </summary>
    internal sealed record PropModel(string Name, string Kind, string Type, bool Nullable, string Cast, string? KeyKind, string? KeyType, bool CtorBound, bool Settable, LocationInfo? Location);

    /// <summary>A method parameter. Kind: ct, job, batch, batchOptional, exception, exceptionAs, event, services, service, optional.</summary>
    internal sealed record ParamModel(string Name, string Kind, string Type);

    internal sealed record MethodModel(string Name, string Return, EquatableArray<ParamModel> Params);

    internal sealed record HandlerModel(string EventType, MethodModel Method);

    internal sealed record CtorArg(string Parameter, string Property);

    internal sealed record TypeModel(
        string Kind,
        string FullName,
        string Display,
        EquatableArray<PropModel> Props,
        EquatableArray<CtorArg> CtorArgs,
        bool HasCtor,
        MethodModel? Handle,
        MethodModel? Failed,
        EquatableArray<HandlerModel> Handlers,
        EquatableArray<HandlerModel> FailedHandlers,
        EquatableArray<ParamModel> ListenerCtor,
        bool Queued,
        bool DeleteWhenMissingModels,
        EquatableArray<TypeModel> Events,
        EquatableArray<DiagInfo> Diagnostics);

    internal sealed record JsonContextModel(string Context, EquatableArray<string> Types)
    {
        public static JsonContextModel? Create(GeneratorAttributeSyntaxContext ctx)
        {
            if (ctx.TargetSymbol is not INamedTypeSymbol symbol || !Reachable(symbol))
                return null;
            var types = new List<string>();
            foreach (var attribute in ctx.Attributes)
            {
                if (attribute.ConstructorArguments.Length > 0 && attribute.ConstructorArguments[0].Value is ITypeSymbol type)
                    types.Add(type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
            }
            return new JsonContextModel(symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), types.ToEquatableArray());
        }
    }

    /// <summary>The collections LaraNet.Core's own QueueJsonContext covers.</summary>
    private static readonly HashSet<string> BuiltInJson = new(StringComparer.Ordinal)
    {
        "string[]", "global::System.Collections.Generic.List<string>", "global::System.Collections.Generic.IReadOnlyList<string>",
        "int[]", "global::System.Collections.Generic.List<int>", "global::System.Collections.Generic.IReadOnlyList<int>",
        "long[]", "global::System.Collections.Generic.List<long>", "global::System.Collections.Generic.IReadOnlyList<long>",
        "global::System.Guid[]", "global::System.Collections.Generic.List<global::System.Guid>",
        "global::System.Collections.Generic.Dictionary<string, string>", "global::System.Collections.Generic.Dictionary<string, int>",
        "global::System.Collections.Generic.Dictionary<string, long>",
        "global::System.Text.Json.JsonElement", "global::System.Text.Json.Nodes.JsonObject", "global::System.Text.Json.Nodes.JsonNode",
        "global::System.Text.Json.Nodes.JsonArray",
    };

    // ------------------------------------------------------------------------------------------------ analysis

    private static TypeModel? Build(GeneratorSyntaxContext ctx, CancellationToken ct)
    {
        if (ctx.SemanticModel.GetDeclaredSymbol(ctx.Node, ct) is not INamedTypeSymbol symbol || symbol.TypeKind != TypeKind.Class || symbol.IsStatic)
            return null;
        // A partial class is analysed once, from its first declaration.
        if (symbol.DeclaringSyntaxReferences.Length > 1 && symbol.DeclaringSyntaxReferences[0].GetSyntax(ct) != ctx.Node)
            return null;
        string? kind = null;
        if (InheritsFrom(symbol, JobType))
            kind = "job";
        else if (InheritsFrom(symbol, CallbackType))
            kind = "callback";
        else if (Implements(symbol, ListenerInterface))
            kind = "listener";
        else
            kind = MailKind(symbol); // M18: mailables and notifications, QueueGenerator.Mail.cs
        if (kind is null || symbol.IsAbstract)
            return null;
        return Analyse(symbol, kind, ct);
    }

    private static TypeModel Analyse(INamedTypeSymbol symbol, string kind, CancellationToken ct)
    {
        var diags = new List<DiagInfo>();
        var location = LocationInfo.From(symbol.Locations.FirstOrDefault());
        var display = symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var name = MetadataName(symbol);
        void Report(DiagnosticDescriptor d, LocationInfo? at, params string[] args) => diags.Add(new DiagInfo(d.Id, at ?? location, args.ToEquatableArray()));

        if (symbol.IsGenericType)
        {
            Report(Generic, location, symbol.Name);
            return Empty(kind, name, display, MailDiagnostics(kind, diags)) with { Queued = MailQueued(symbol, kind) };
        }
        if (!Reachable(symbol))
        {
            Report(NotAccessible, location, symbol.Name);
            return Empty(kind, name, display, MailDiagnostics(kind, diags)) with { Queued = MailQueued(symbol, kind) };
        }

        var props = EquatableArray<PropModel>.Empty;
        var ctorArgs = EquatableArray<CtorArg>.Empty;
        var hasCtor = true;
        MethodModel? handle = null;
        MethodModel? failed = null;
        var handlers = new List<HandlerModel>();
        var failedHandlers = new List<HandlerModel>();
        var listenerCtor = new List<ParamModel>();
        var events = new List<TypeModel>();
        var queued = false;

        if (kind is MailableKind or NotificationKind)
        {
            (props, ctorArgs, hasCtor) = Payload(symbol, kind == MailableKind ? MailableType : NotificationType, diags, location, ct);
            queued = Implements(symbol, ShouldQueue);
        }
        else if (kind is "job" or "callback")
        {
            (props, ctorArgs, hasCtor) = Payload(symbol, kind == "job" ? JobType : CallbackType, diags, location, ct);
            var stop = kind == "job" ? JobType : CallbackType;
            var handles = Methods(symbol, stop).Where(static m => m.Name is "Handle" or "HandleAsync").ToList();
            if (handles.Count == 0)
                Report(NoHandle, location, symbol.Name);
            else if (handles.Count > 1)
                Report(TwoHandles, LocationInfo.From(handles[1].Locations.FirstOrDefault()), symbol.Name);
            else
                handle = Method(symbol, handles[0], kind, null, diags);
            var failures = Methods(symbol, stop).Where(static m => m.Name is "Failed" or "FailedAsync").ToList();
            if (failures.Count > 0)
                failed = Method(symbol, failures[0], kind + "-failed", null, diags);
        }
        else
        {
            queued = Implements(symbol, ShouldQueue);
            var ctor = symbol.InstanceConstructors.Where(static c => c.DeclaredAccessibility == Accessibility.Public)
                .OrderByDescending(static c => c.Parameters.Length).FirstOrDefault();
            if (ctor is null)
                Report(NoConstructor, location, symbol.Name);
            else
                foreach (var p in ctor.Parameters)
                    listenerCtor.Add(Service(p));
            foreach (var method in Methods(symbol, "System.Object"))
            {
                if (method.Parameters.Length == 0 || method.Parameters[0].Type is not INamedTypeSymbol eventType
                    || eventType.TypeKind is not (TypeKind.Class or TypeKind.Interface) || eventType.SpecialType == SpecialType.System_String)
                    continue;
                if (method.Name.StartsWith("Handle", StringComparison.Ordinal))
                {
                    var model = Method(symbol, method, "listener", eventType, diags);
                    if (model is null)
                        continue;
                    handlers.Add(new HandlerModel(eventType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), model));
                    if (queued && events.All(e => e.FullName != MetadataName(eventType)))
                        events.Add(EventModel(symbol, eventType, diags, location, ct));
                }
                else if (method.Name is "Failed" or "FailedAsync")
                {
                    var model = Method(symbol, method, "listener-failed", eventType, diags);
                    if (model is not null)
                        failedHandlers.Add(new HandlerModel(eventType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat), model));
                }
            }
            if (handlers.Count == 0)
                Report(NoListenerHandle, location, symbol.Name);
        }

        var deleteWhenMissing = kind == "job" && DeletesWhenMissingModels(symbol, ct);
        return new TypeModel(kind, name, display, props, ctorArgs, hasCtor, handle, failed, handlers.ToEquatableArray(), failedHandlers.ToEquatableArray(),
            listenerCtor.ToEquatableArray(), queued, deleteWhenMissing, events.ToEquatableArray(), MailDiagnostics(kind, diags).ToEquatableArray());
    }

    private static TypeModel Empty(string kind, string name, string display, List<DiagInfo> diags)
        => new(kind, name, display, EquatableArray<PropModel>.Empty, EquatableArray<CtorArg>.Empty, false, null, null, EquatableArray<HandlerModel>.Empty,
            EquatableArray<HandlerModel>.Empty, EquatableArray<ParamModel>.Empty, false, false, EquatableArray<TypeModel>.Empty, diags.ToEquatableArray());

    private static TypeModel EventModel(INamedTypeSymbol listener, INamedTypeSymbol eventType, List<DiagInfo> diags, LocationInfo? location, CancellationToken ct)
    {
        var name = MetadataName(eventType);
        var display = eventType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        string? problem = null;
        if (eventType.TypeKind != TypeKind.Class || eventType.IsAbstract)
            problem = "it must be a non-abstract class";
        else if (eventType.IsGenericType)
            problem = "it must not be generic";
        else if (!Reachable(eventType))
            problem = "it must be public or internal";
        if (problem is not null)
        {
            diags.Add(new DiagInfo(EventNotSerializable.Id, location, new[] { listener.Name, eventType.Name, problem }.ToEquatableArray()));
            return Empty("data", name, display, []);
        }
        var inner = new List<DiagInfo>();
        var (props, ctorArgs, hasCtor) = Payload(eventType, "System.Object", inner, location, ct);
        // Report the event's own problems where the listener is, since the event may live elsewhere.
        foreach (var d in inner)
            diags.Add(d with { Location = d.Location ?? location });
        return new TypeModel("data", name, display, props, ctorArgs, hasCtor, null, null, EquatableArray<HandlerModel>.Empty, EquatableArray<HandlerModel>.Empty,
            EquatableArray<ParamModel>.Empty, false, false, EquatableArray<TypeModel>.Empty, EquatableArray<DiagInfo>.Empty);
    }

    private static (EquatableArray<PropModel>, EquatableArray<CtorArg>, bool) Payload(INamedTypeSymbol symbol, string stop, List<DiagInfo> diags, LocationInfo? location, CancellationToken ct)
    {
        var ctors = symbol.InstanceConstructors.Where(static c => c.DeclaredAccessibility == Accessibility.Public).ToList();
        IMethodSymbol? ctor = null;
        if (ctors.Count == 1)
            ctor = ctors[0];
        else if (ctors.FirstOrDefault(static c => c.GetAttributes().Any(static a => a.AttributeClass?.Name == "JsonConstructorAttribute")) is { } marked)
            ctor = marked;
        else if (ctors.FirstOrDefault(static c => c.Parameters.Length == 0) is { } empty)
            ctor = empty;
        if (ctor is null)
        {
            diags.Add(new DiagInfo(NoConstructor.Id, location, new[] { symbol.Name }.ToEquatableArray()));
            return (EquatableArray<PropModel>.Empty, EquatableArray<CtorArg>.Empty, false);
        }

        var stopType = stop;
        var reserved = new HashSet<string>(StringComparer.Ordinal);
        for (var t = symbol.BaseType; t is not null; t = t.BaseType)
        {
            if (Full(t) == stopType)
            {
                for (var s = t; s is not null; s = s.BaseType)
                    foreach (var member in s.GetMembers())
                        reserved.Add(member.Name);
                break;
            }
        }

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var props = new List<PropModel>();
        for (var t = symbol; t is not null && Full(t) != stopType && t.SpecialType != SpecialType.System_Object; t = t.BaseType)
        {
            foreach (var member in t.GetMembers())
            {
                ct.ThrowIfCancellationRequested();
                if (member is not IPropertySymbol p || p.IsStatic || p.IsIndexer || p.DeclaredAccessibility != Accessibility.Public
                    || p.GetMethod is null || p.GetMethod.DeclaredAccessibility != Accessibility.Public || reserved.Contains(p.Name) || !seen.Add(p.Name))
                    continue;
                if (p.GetAttributes().Any(static a => a.AttributeClass?.Name == "JsonIgnoreAttribute"))
                    continue;
                var ctorBound = ctor.Parameters.Any(x => string.Equals(x.Name, p.Name, StringComparison.OrdinalIgnoreCase));
                var settable = p.SetMethod is { DeclaredAccessibility: Accessibility.Public };
                var at = LocationInfo.From(p.Locations.FirstOrDefault());
                if (!ctorBound && !settable)
                {
                    if (IsAutoProperty(p, ct))
                        diags.Add(new DiagInfo(LostProperty.Id, at, new[] { symbol.Name, p.Name }.ToEquatableArray()));
                    continue;
                }
                var model = Classify(symbol, p, ctorBound, settable, at, diags);
                if (model is not null)
                    props.Add(model);
            }
        }

        var args = new List<CtorArg>();
        foreach (var parameter in ctor.Parameters)
        {
            var match = props.FirstOrDefault(p => string.Equals(p.Name, parameter.Name, StringComparison.OrdinalIgnoreCase));
            if (match is null)
            {
                if (!parameter.HasExplicitDefaultValue)
                    diags.Add(new DiagInfo(UnmatchedParameter.Id, LocationInfo.From(parameter.Locations.FirstOrDefault()) ?? location, new[] { symbol.Name, parameter.Name }.ToEquatableArray()));
                continue;
            }
            args.Add(new CtorArg(parameter.Name, match.Name));
        }
        return (props.ToEquatableArray(), args.ToEquatableArray(), true);
    }

    private static bool IsAutoProperty(IPropertySymbol p, CancellationToken ct)
    {
        foreach (var reference in p.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax(ct) is PropertyDeclarationSyntax { ExpressionBody: null, AccessorList: { } accessors }
                && accessors.Accessors.All(static a => a.Body is null && a.ExpressionBody is null))
                return true;
        }
        return false;
    }

    private static PropModel? Classify(INamedTypeSymbol owner, IPropertySymbol p, bool ctorBound, bool settable, LocationInfo? at, List<DiagInfo> diags)
    {
        var type = p.Type;
        var nullable = false;
        if (type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } wrapper)
        {
            nullable = true;
            type = wrapper.TypeArguments[0];
        }
        var display = type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        PropModel Make(string kind, string cast = "", string? keyKind = null, string? keyType = null)
            => new(p.Name, kind, display, nullable, cast, keyKind, keyType, ctorBound, settable, at);

        switch (type.SpecialType)
        {
            case SpecialType.System_String: return Make("string");
            case SpecialType.System_Boolean: return Make("bool");
            case SpecialType.System_Char: return Make("char");
            case SpecialType.System_Byte:
            case SpecialType.System_SByte:
            case SpecialType.System_Int16:
            case SpecialType.System_UInt16:
            case SpecialType.System_Int32:
            case SpecialType.System_UInt32:
            case SpecialType.System_Int64:
                return Make("int", display);
            case SpecialType.System_UInt64: return Make("uint64");
            case SpecialType.System_Single:
            case SpecialType.System_Double:
                return Make("double", display);
            case SpecialType.System_Decimal: return Make("decimal");
            case SpecialType.System_DateTime: return Make("datetime");
        }
        if (type.TypeKind == TypeKind.Enum)
            return Make("enum", display);
        var full = Full(type);
        switch (full)
        {
            case "System.Guid": return Make("guid");
            case "System.DateTimeOffset": return Make("datetimeoffset");
            case "System.TimeSpan": return Make("timespan");
        }
        if (type is INamedTypeSymbol named && named.AllInterfaces.FirstOrDefault(static i => i.OriginalDefinition.ToDisplayString() == "LaraNet.Core.Queue.IQueueableEntity<TKey>") is { } entity)
        {
            var key = entity.TypeArguments[0];
            var keyKind = key.SpecialType switch
            {
                SpecialType.System_Int32 => "KeyInt32",
                SpecialType.System_Int64 => "KeyInt64",
                SpecialType.System_String => "KeyString",
                _ => Full(key) == "System.Guid" ? "KeyGuid" : null,
            };
            if (keyKind is null)
            {
                diags.Add(new DiagInfo(BadModelKey.Id, at, new[] { type.Name, key.ToDisplayString() }.ToEquatableArray()));
                return null;
            }
            return Make("model", "", keyKind, key.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat));
        }
        // Anything else needs a JsonSerializerContext entry; checked when emitting.
        var jsonDisplay = p.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        return new PropModel(p.Name, "json", jsonDisplay, false, "", null, null, ctorBound, settable, at);
    }

    private static MethodModel? Method(INamedTypeSymbol owner, IMethodSymbol method, string kind, INamedTypeSymbol? eventType, List<DiagInfo> diags)
    {
        var at = LocationInfo.From(method.Locations.FirstOrDefault());
        var returnKind = ReturnKind(method.ReturnType);
        if (returnKind is null)
        {
            diags.Add(new DiagInfo(BadReturn.Id, at, new[] { owner.Name, method.Name }.ToEquatableArray()));
            return null;
        }
        var parameters = new List<ParamModel>();
        for (var i = 0; i < method.Parameters.Length; i++)
        {
            var p = method.Parameters[i];
            var type = p.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
            var full = Full(p.Type);
            var optional = p.HasExplicitDefaultValue || p.NullableAnnotation == NullableAnnotation.Annotated
                || p.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T };
            string? kindOf = null;
            string? problem = null;
            if (i == 0 && eventType is not null)
                kindOf = "event";
            else if (full == "System.Threading.CancellationToken")
                kindOf = "ct";
            else if (full == "LaraNet.Core.Queue.QueuedJob")
                kindOf = "job";
            else if (full == "System.IServiceProvider")
                kindOf = "services";
            else if (full == "LaraNet.Core.Queue.Batch")
            {
                kindOf = optional ? "batchOptional" : "batch";
                if (kind != "callback")
                    problem = "a Batch is passed only to queue callbacks (then, catch, finally, progress)";
            }
            else if (IsException(p.Type))
            {
                kindOf = full == "System.Exception" ? "exception" : "exceptionAs";
                if (kind is "job" or "listener")
                    problem = "an exception is passed only to Failed methods and catch callbacks";
            }
            else
                kindOf = optional ? "optional" : "service";
            if (problem is not null)
            {
                diags.Add(new DiagInfo(BadParameter.Id, LocationInfo.From(p.Locations.FirstOrDefault()) ?? at, new[] { owner.Name + "." + method.Name, p.Name, problem }.ToEquatableArray()));
                return null;
            }
            parameters.Add(new ParamModel(p.Name, kindOf!, type));
        }
        return new MethodModel(method.Name, returnKind, parameters.ToEquatableArray());
    }

    private static ParamModel Service(IParameterSymbol p)
    {
        var type = p.Type.WithNullableAnnotation(NullableAnnotation.NotAnnotated).ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (Full(p.Type) == "System.IServiceProvider")
            return new ParamModel(p.Name, "services", type);
        var optional = p.HasExplicitDefaultValue || p.NullableAnnotation == NullableAnnotation.Annotated;
        return new ParamModel(p.Name, optional ? "optional" : "service", type);
    }

    private static string? ReturnKind(ITypeSymbol type)
    {
        if (type.SpecialType == SpecialType.System_Void)
            return "void";
        var full = Full(type.OriginalDefinition);
        return full switch
        {
            "System.Threading.Tasks.Task" or "System.Threading.Tasks.Task<TResult>" => "task",
            "System.Threading.Tasks.ValueTask" => "valuetask",
            "System.Threading.Tasks.ValueTask<TResult>" => "valuetaskT",
            _ => null,
        };
    }

    private static bool IsException(ITypeSymbol type)
    {
        for (var t = type; t is not null; t = t.BaseType)
            if (Full(t) == "System.Exception")
                return true;
        return false;
    }

    private static IEnumerable<IMethodSymbol> Methods(INamedTypeSymbol symbol, string stop)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var t = symbol; t is not null && Full(t) != stop && t.SpecialType != SpecialType.System_Object; t = t.BaseType)
        {
            foreach (var member in t.GetMembers())
            {
                if (member is IMethodSymbol { MethodKind: MethodKind.Ordinary, IsStatic: false, DeclaredAccessibility: Accessibility.Public, IsGenericMethod: false } m
                    && seen.Add(m.Name + "(" + string.Join(",", m.Parameters.Select(static x => x.Type.ToDisplayString())) + ")"))
                    yield return m;
            }
        }
    }

    private static bool DeletesWhenMissingModels(INamedTypeSymbol symbol, CancellationToken ct)
    {
        for (var t = symbol; t is not null && Full(t) != JobType; t = t.BaseType)
        {
            if (t.GetAttributes().Any(static a => a.AttributeClass?.Name == "DeleteWhenMissingModelsAttribute"))
                return true;
            if (t.GetMembers("DeleteWhenMissingModels").OfType<IPropertySymbol>().FirstOrDefault() is { } property)
            {
                foreach (var reference in property.DeclaringSyntaxReferences)
                {
                    var syntax = reference.GetSyntax(ct) as PropertyDeclarationSyntax;
                    var expression = syntax?.ExpressionBody?.Expression
                        ?? (syntax?.AccessorList?.Accessors.FirstOrDefault()?.ExpressionBody?.Expression);
                    if (expression is LiteralExpressionSyntax literal)
                        return literal.IsKind(SyntaxKind.TrueLiteralExpression);
                }
                return false;
            }
        }
        return false;
    }

    private static bool InheritsFrom(INamedTypeSymbol symbol, string full)
    {
        for (var t = symbol.BaseType; t is not null; t = t.BaseType)
            if (Full(t) == full)
                return true;
        return false;
    }

    private static bool Implements(INamedTypeSymbol symbol, string full) => symbol.AllInterfaces.Any(i => Full(i) == full);

    private static string Full(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat.WithMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.None)) is var s
        ? (type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() + "." : string.Empty) + NestedName(type)
        : s;

    private static string NestedName(ITypeSymbol type)
    {
        var name = type.MetadataName;
        if (type is INamedTypeSymbol { IsGenericType: true } generic)
            name = generic.Name + "<" + string.Join(", ", generic.TypeParameters.Select(static p => p.Name)) + ">";
        return type.ContainingType is { } outer ? NestedName(outer) + "." + name : name;
    }

    /// <summary>The runtime <c>Type.FullName</c>: namespace, then nested types joined with <c>+</c>.</summary>
    private static string MetadataName(INamedTypeSymbol type)
    {
        var name = type.MetadataName;
        for (var outer = type.ContainingType; outer is not null; outer = outer.ContainingType)
            name = outer.MetadataName + "+" + name;
        return type.ContainingNamespace is { IsGlobalNamespace: false } ns ? ns.ToDisplayString() + "." + name : name;
    }

    private static bool Reachable(INamedTypeSymbol symbol)
    {
        for (var t = symbol; t is not null; t = t.ContainingType)
        {
            if (t.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal or Accessibility.ProtectedOrInternal))
                return false;
            if (t.IsFileLocal)
                return false;
        }
        return true;
    }

    // ------------------------------------------------------------------------------------------------ output

    private static readonly Dictionary<string, DiagnosticDescriptor> Descriptors = new[]
    {
        NotAccessible, NoHandle, TwoHandles, BadReturn, UnsupportedProperty, NoConstructor, UnmatchedParameter, Generic,
        NoListenerHandle, EventNotSerializable, BadModelKey, LostProperty, BadParameter,
    }.Concat(MailDescriptors).ToDictionary(static d => d.Id);

    private static void Emit(SourceProductionContext spc, System.Collections.Immutable.ImmutableArray<TypeModel> types, System.Collections.Immutable.ImmutableArray<JsonContextModel> contexts)
    {
        if (types.IsDefaultOrEmpty)
            return;
        var json = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var context in contexts)
            foreach (var type in context.Types)
                if (!json.ContainsKey(type))
                    json[type] = context.Context;

        var registrations = new List<string>();
        var listeners = new List<string>();
        var emitted = new HashSet<string>(StringComparer.Ordinal);
        var deleteWhenMissing = new List<string>();
        foreach (var model in types.OrderBy(static t => t.FullName, StringComparer.Ordinal))
        {
            var failed = false;
            foreach (var d in model.Diagnostics)
            {
                var descriptor = Descriptors[d.Id];
                if (!QuietMail(model))
                    spc.ReportDiagnostic(Diagnostic.Create(descriptor, d.Location?.ToLocation(), d.Args.ToArray()));
                failed |= descriptor.DefaultSeverity == DiagnosticSeverity.Error;
            }
            if (failed || !emitted.Add(model.FullName))
                continue;
            var expression = Descriptor(model, json, spc, ref failed);
            if (failed)
                continue;
            if (model.Kind == "listener")
            {
                var eventsOk = true;
                var eventExpressions = new List<string>();
                foreach (var e in model.Events)
                {
                    var eventFailed = false;
                    var eventExpression = Descriptor(e, json, spc, ref eventFailed);
                    if (eventFailed)
                    {
                        eventsOk = false;
                        continue;
                    }
                    if (emitted.Add(e.FullName))
                        eventExpressions.Add(eventExpression);
                }
                if (!eventsOk)
                    continue;
                registrations.AddRange(eventExpressions);
                listeners.Add(model.Display);
            }
            registrations.Add(expression);
            if (model.DeleteWhenMissingModels)
                deleteWhenMissing.Add(model.Display);
        }
        if (registrations.Count == 0)
            return;

        var source = new StringBuilder();
        source.AppendLine("// <auto-generated/>");
        source.AppendLine("#nullable disable");
        source.AppendLine("#pragma warning disable CS0612, CS0618");
        source.AppendLine("namespace LaraNet.Generated");
        source.AppendLine("{");
        source.AppendLine("    /// <summary>The queue descriptors of this assembly's jobs, queue callbacks, listeners and queued events (LaraNet M16).</summary>");
        source.AppendLine("    internal static class QueueRegistrations");
        source.AppendLine("    {");
        source.AppendLine("        [global::System.Runtime.CompilerServices.ModuleInitializer]");
        source.AppendLine("        internal static void Register()");
        source.AppendLine("        {");
        foreach (var registration in registrations)
            source.Append("            ").Append(Q).Append("QueueRegistry.Register(").Append(registration).AppendLine(");");
        foreach (var type in deleteWhenMissing)
            source.Append("            ").Append(Q).Append("CallQueuedHandler.DeleteWhenMissingModelsDefaults[typeof(").Append(type).AppendLine(")] = true;");
        source.AppendLine("        }");
        source.AppendLine("    }");
        source.AppendLine();
        source.AppendLine("    /// <summary>Laravel's event discovery: every listener class in this assembly.</summary>");
        source.AppendLine("    internal static class DiscoveredListeners");
        source.AppendLine("    {");
        source.Append("        public static readonly global::System.Type[] Types = new global::System.Type[] { ");
        source.Append(string.Join(", ", listeners.Select(static l => "typeof(" + l + ")")));
        source.AppendLine(" };");
        source.AppendLine();
        source.AppendLine("        /// <summary>Registers every discovered listener for the events its Handle methods take.</summary>");
        source.AppendLine("        public static global::LaraNet.Core.Events.EventDispatcher AddDiscoveredListeners(this global::LaraNet.Core.Events.EventDispatcher events)");
        source.AppendLine("        {");
        source.AppendLine("            foreach (var type in Types)");
        source.AppendLine("                events.Listen(type);");
        source.AppendLine("            return events;");
        source.AppendLine("        }");
        source.AppendLine("    }");
        source.AppendLine("}");
        spc.AddSource("LaraNet.Queue.Registrations.g.cs", source.ToString());
    }

    private static string Descriptor(TypeModel model, Dictionary<string, string> json, SourceProductionContext spc, ref bool failed)
    {
        var kind = model.Kind switch
        {
            "job" => "Job",
            "callback" => "Callback",
            "listener" => "Listener",
            _ => "Data",
        };
        var b = new StringBuilder();
        b.Append("new ").Append(Q).Append("QueueableDescriptor(typeof(").Append(model.Display).Append("), ").Append(Literal(model.FullName))
            .Append(", ").Append(Q).Append("QueueableKind.").Append(kind);
        if (model.Kind != "listener")
        {
            var write = Writer(model, json, spc, ref failed);
            var read = Reader(model, json);
            b.Append(",\n                write: ").Append(write);
            b.Append(",\n                read: ").Append(read);
        }
        if (model.Handle is { } handle)
            b.Append(",\n                handle: static (o, c) => ").Append(Invoke("((" + model.Display + ")o)", handle, null));
        if (model.Failed is { } failedMethod)
            b.Append(",\n                failed: static (o, c) => ").Append(Invoke("((" + model.Display + ")o)", failedMethod, null));
        if (model.Kind == "listener")
        {
            b.Append(",\n                create: static sp => new ").Append(model.Display).Append('(')
                .Append(string.Join(", ", model.ListenerCtor.Select(Resolve))).Append(')');
            b.Append(",\n                handlers: new ").Append(Q).Append("ListenerHandler[] { ")
                .Append(string.Join(", ", model.Handlers.Select(h => Handler(model, h)))).Append(" }");
            if (model.FailedHandlers.Length > 0)
                b.Append(",\n                failedHandlers: new ").Append(Q).Append("ListenerHandler[] { ")
                    .Append(string.Join(", ", model.FailedHandlers.Select(h => Handler(model, h)))).Append(" }");
        }
        b.Append(')');
        return b.ToString();
    }

    private static string Resolve(ParamModel p) => p.Kind switch
    {
        "services" => "sp",
        "optional" => "global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetService<" + p.Type + ">(sp)",
        _ => "global::Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<" + p.Type + ">(sp)",
    };

    private static string Handler(TypeModel model, HandlerModel handler)
        => "new " + Q + "ListenerHandler(typeof(" + handler.EventType + "), static (l, ev, c) => "
           + Invoke("((" + model.Display + ")l)", handler.Method, "((" + handler.EventType + ")ev)") + ")";

    private static string Argument(ParamModel p, string? eventExpression) => p.Kind switch
    {
        "event" => eventExpression ?? "null",
        "ct" => "c.CancellationToken",
        "job" => "c.Job",
        "services" => "c.Services",
        "batch" => "c.RequiredBatch",
        "batchOptional" => "c.Batch",
        "exception" => "c.Exception",
        "exceptionAs" => "c.ExceptionAs<" + p.Type + ">()",
        "optional" => "c.OptionalService<" + p.Type + ">()",
        _ => "c.Service<" + p.Type + ">()",
    };

    private static string Invoke(string target, MethodModel method, string? eventExpression)
    {
        var call = target + "." + method.Name + "(" + string.Join(", ", method.Params.Select(p => Argument(p, eventExpression))) + ")";
        return method.Return switch
        {
            "void" => "{ " + call + "; return default; }",
            "task" => "new global::System.Threading.Tasks.ValueTask(" + call + ")",
            "valuetask" => call,
            _ => "new global::System.Threading.Tasks.ValueTask(" + call + ".AsTask())",
        };
    }

    private static string Writer(TypeModel model, Dictionary<string, string> json, SourceProductionContext spc, ref bool failed)
    {
        var b = new StringBuilder("static (w, o) => { var v = (").Append(model.Display).Append(")o; ");
        foreach (var p in model.Props)
        {
            var value = "v." + Escape(p.Name);
            var name = Literal(p.Name);
            switch (p.Kind)
            {
                case "string": b.Append(J).Append("WriteString(w, ").Append(name).Append(", ").Append(value).Append("); "); break;
                case "bool": b.Append(J).Append("WriteBoolean(w, ").Append(name).Append(", ").Append(value).Append("); "); break;
                case "int": b.Append(J).Append("WriteNumber(w, ").Append(name).Append(", (long").Append(p.Nullable ? "?" : "").Append(')').Append(value).Append("); "); break;
                case "uint64":
                case "decimal": b.Append(J).Append("WriteNumber(w, ").Append(name).Append(", ").Append(value).Append("); "); break;
                case "double": b.Append(J).Append("WriteNumber(w, ").Append(name).Append(", (double").Append(p.Nullable ? "?" : "").Append(')').Append(value).Append("); "); break;
                case "enum": b.Append(J).Append("WriteNumber(w, ").Append(name).Append(", (long").Append(p.Nullable ? "?" : "").Append(')').Append(value).Append("); "); break;
                case "guid": b.Append(J).Append("WriteGuid(w, ").Append(name).Append(", ").Append(value).Append("); "); break;
                case "datetime": b.Append(J).Append("WriteDateTime(w, ").Append(name).Append(", ").Append(value).Append("); "); break;
                case "datetimeoffset": b.Append(J).Append("WriteDateTimeOffset(w, ").Append(name).Append(", ").Append(value).Append("); "); break;
                case "timespan": b.Append(J).Append("WriteTimeSpan(w, ").Append(name).Append(", ").Append(value).Append("); "); break;
                case "char": b.Append(J).Append("WriteChar(w, ").Append(name).Append(", ").Append(value).Append("); "); break;
                case "model":
                    b.Append(J).Append("WriteModel<").Append(p.Type).Append(", ").Append(p.KeyType).Append(">(w, ").Append(name).Append(", ").Append(value)
                        .Append(", static (kw, k) => kw.").Append(p.KeyKind is "KeyString" or "KeyGuid" ? "WriteStringValue" : "WriteNumberValue").Append("(k)); ");
                    break;
                default:
                    if (TypeInfo(p.Type, json) is not { } info)
                    {
                        if (!QuietMail(model))
                            spc.ReportDiagnostic(Diagnostic.Create(UnsupportedPropertyFor(model), p.Location?.ToLocation(), model.Display.Replace("global::", string.Empty), p.Name, p.Type.Replace("global::", string.Empty)));
                        failed = true;
                        break;
                    }
                    b.Append(J).Append("WriteJson<").Append(p.Type).Append(">(w, ").Append(name).Append(", ").Append(value).Append(", ").Append(info).Append("); ");
                    break;
            }
        }
        b.Append('}');
        return b.ToString();
    }

    private static string? TypeInfo(string type, Dictionary<string, string> json)
    {
        string? context = null;
        if (json.TryGetValue(type, out var found))
            context = found;
        else if (BuiltInJson.Contains(type))
            context = Q + "QueueJsonContext";
        return context is null ? null
            : "(global::System.Text.Json.Serialization.Metadata.JsonTypeInfo<" + type + ">)" + context + ".Default.GetTypeInfo(typeof(" + type + "))";
    }

    private static string Reader(TypeModel model, Dictionary<string, string> json)
    {
        var async = model.Props.Any(static p => p.Kind == "model");
        var b = new StringBuilder(async ? "static async (e, c) => { " : "static (e, c) => { ");
        var locals = new Dictionary<string, string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var p in model.Props)
        {
            var local = "p" + index++;
            locals[p.Name] = local;
            var name = Literal(p.Name);
            var q = p.Nullable ? "Nullable" : string.Empty;
            string expression = p.Kind switch
            {
                "string" => J + "ReadString(e, " + name + ")",
                "bool" => J + "Read" + q + "Boolean(e, " + name + ")",
                "int" => "(" + p.Cast + (p.Nullable ? "?" : "") + ")" + J + "Read" + q + "Int64(e, " + name + ")",
                "uint64" => J + "Read" + q + "UInt64(e, " + name + ")",
                "double" => "(" + p.Cast + (p.Nullable ? "?" : "") + ")" + J + "Read" + q + "Double(e, " + name + ")",
                "decimal" => J + "Read" + q + "Decimal(e, " + name + ")",
                "enum" => p.Nullable
                    ? "(" + J + "ReadNullableInt64(e, " + name + ") is long t" + local + " ? (" + p.Type + "?)(" + p.Type + ")t" + local + " : null)"
                    : "(" + p.Type + ")" + J + "ReadInt64(e, " + name + ")",
                "guid" => J + "Read" + q + "Guid(e, " + name + ")",
                "datetime" => J + "Read" + q + "DateTime(e, " + name + ")",
                "datetimeoffset" => J + "Read" + q + "DateTimeOffset(e, " + name + ")",
                "timespan" => J + "Read" + q + "TimeSpan(e, " + name + ")",
                "char" => J + "Read" + q + "Char(e, " + name + ")",
                "model" => "await " + J + "ReadModelAsync<" + p.Type + ", " + p.KeyType + ">(e, " + name + ", c, " + J + p.KeyKind + ").ConfigureAwait(false)",
                _ => J + "ReadJson<" + p.Type + ">(e, " + name + ", " + (TypeInfo(p.Type, json) ?? "null") + ")",
            };
            b.Append("var ").Append(local).Append(" = ").Append(expression).Append("; ");
        }
        b.Append("var v = new ").Append(model.Display).Append('(')
            .Append(string.Join(", ", model.CtorArgs.Select(a => Escape(a.Parameter) + ": " + locals[a.Property]))).Append(')');
        var initialized = model.Props.Where(p => p.Settable && model.CtorArgs.All(a => a.Property != p.Name)).ToList();
        if (initialized.Count > 0)
            b.Append(" { ").Append(string.Join(", ", initialized.Select(p => Escape(p.Name) + " = " + locals[p.Name]))).Append(" }");
        b.Append("; ");
        b.Append(async ? "return (object)v; }" : "return new global::System.Threading.Tasks.ValueTask<object>(v); }");
        return b.ToString();
    }

    private static string Escape(string name) => SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None ? "@" + name : name;

    private static string Literal(string value) => SymbolDisplay.FormatLiteral(value, quote: true);
}
