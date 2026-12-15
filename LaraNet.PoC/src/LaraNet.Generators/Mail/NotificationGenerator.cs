using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace LaraNet.Generators.Mail;

/// <summary>
/// M18: registers the app's notifiable models for queued notifications (<c>NotifiableTypes.Register&lt;T, TKey&gt;()</c>
/// from a module initializer, no reflection), and checks that the channels a notification's <c>Via</c> names as
/// constants have the interface the channel reads (LN287). The payload serializers of mailables and notifications come
/// from the queue generator (LN280–LN286).
/// </summary>
[Generator]
public sealed class NotificationGenerator : IIncrementalGenerator
{
    private const string NotifiableInterface = "LaraNet.Notifications.INotifiable";
    private const string NotificationType = "LaraNet.Notifications.Notification";
    private const string EntityInterface = "LaraNet.Core.Queue.IQueueableEntity<TKey>";

    internal static readonly DiagnosticDescriptor MissingChannelInterface = new(
        "LN287", "Notification channel has no data method",
        "'{0}' is sent on the '{1}' channel but does not implement {2}, so the channel has nothing to send",
        "LaraNet.Mail", DiagnosticSeverity.Error, isEnabledByDefault: true);

    internal static readonly DiagnosticDescriptor UnsupportedNotifiableKey = new(
        "LN288", "Notifiable key cannot be queued",
        "'{0}' is a notifiable model with a key of type '{1}'; queued notifications need an int, long, string or Guid key, so '{0}' can only receive notifications sent now",
        "LaraNet.Mail", DiagnosticSeverity.Warning, isEnabledByDefault: true);

    private sealed record LocationInfo(string Path, TextSpan Span, LinePositionSpan Lines)
    {
        public Location ToLocation() => Location.Create(Path, Span, Lines);

        public static LocationInfo? From(Location? location)
            => location?.SourceTree is null ? null : new LocationInfo(location.SourceTree.FilePath, location.SourceSpan, location.GetLineSpan().Span);
    }

    private sealed record Problem(string Id, LocationInfo? Location, EquatableArray<string> Args);

    private sealed record Model(string? Registration, EquatableArray<Problem> Problems);

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        var models = context.SyntaxProvider.CreateSyntaxProvider(
                static (node, _) => node is ClassDeclarationSyntax { BaseList: not null },
                static (ctx, ct) => Build(ctx, ct))
            .Where(static m => m is not null)
            .Select(static (m, _) => m!)
            .Collect();
        context.RegisterSourceOutput(models, static (spc, all) => Emit(spc, all));
    }

    private static Model? Build(GeneratorSyntaxContext ctx, CancellationToken ct)
    {
        if (ctx.SemanticModel.GetDeclaredSymbol(ctx.Node, ct) is not INamedTypeSymbol symbol || symbol.IsStatic)
            return null;
        if (symbol.DeclaringSyntaxReferences.Length > 1 && symbol.DeclaringSyntaxReferences[0].GetSyntax(ct) != ctx.Node)
            return null;
        string? registration = null;
        var problems = new List<Problem>();
        if (!symbol.IsAbstract && !symbol.IsGenericType && Reachable(symbol) && symbol.AllInterfaces.Any(static i => i.ToDisplayString() == NotifiableInterface))
        {
            var entity = symbol.AllInterfaces.FirstOrDefault(static i => i.OriginalDefinition.ToDisplayString() == EntityInterface);
            if (entity is not null)
            {
                var key = entity.TypeArguments[0];
                var supported = key.SpecialType is SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_String
                    || key.ToDisplayString() == "System.Guid";
                if (supported)
                    registration = "global::LaraNet.Notifications.NotifiableTypes.Register<" + symbol.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                        + ", " + key.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ">();";
                else
                    problems.Add(new Problem(UnsupportedNotifiableKey.Id, LocationInfo.From(symbol.Locations.FirstOrDefault()),
                        new[] { symbol.Name, key.ToDisplayString() }.ToEquatableArray()));
            }
        }
        if (InheritsFrom(symbol, NotificationType))
            CheckVia(ctx.SemanticModel, symbol, problems, ct);
        return registration is null && problems.Count == 0 ? null : new Model(registration, problems.ToEquatableArray());
    }

    /// <summary>Every constant string the class's own <c>Via</c> returns must have its channel's interface.</summary>
    private static void CheckVia(SemanticModel model, INamedTypeSymbol symbol, List<Problem> problems, CancellationToken ct)
    {
        var via = symbol.GetMembers("Via").OfType<IMethodSymbol>().FirstOrDefault(static m => m.IsOverride && m.Parameters.Length == 1);
        if (via is null)
            return;
        foreach (var reference in via.DeclaringSyntaxReferences)
        {
            if (reference.GetSyntax(ct) is not MethodDeclarationSyntax method || reference.SyntaxTree != model.SyntaxTree)
                continue;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var expression in method.DescendantNodes().OfType<ExpressionSyntax>())
            {
                if (expression is not (LiteralExpressionSyntax or MemberAccessExpressionSyntax or IdentifierNameSyntax))
                    continue;
                // Only the values the method returns: elements of collection expressions, arrays and returned constants.
                if (!IsReturnedElement(expression))
                    continue;
                var constant = model.GetConstantValue(expression, ct);
                if (!constant.HasValue || constant.Value is not string channel || !seen.Add(channel))
                    continue;
                var required = channel switch
                {
                    "mail" => new[] { "LaraNet.Notifications.IMailNotification", "LaraNet.Notifications.IMailableNotification" },
                    "database" => new[] { "LaraNet.Notifications.IDatabaseNotification", "LaraNet.Notifications.IArrayNotification" },
                    "broadcast" => new[] { "LaraNet.Notifications.IBroadcastableNotification", "LaraNet.Notifications.IArrayNotification" },
                    _ => null,
                };
                if (required is null || symbol.AllInterfaces.Any(i => required.Contains(i.ToDisplayString())))
                    continue;
                problems.Add(new Problem(MissingChannelInterface.Id, LocationInfo.From(expression.GetLocation()),
                    new[] { symbol.Name, channel, string.Join(" or ", required.Select(static r => r.Substring(r.LastIndexOf('.') + 1))) }.ToEquatableArray()));
            }
        }
    }

    private static bool IsReturnedElement(ExpressionSyntax expression)
    {
        var parent = expression.Parent;
        return parent is ExpressionElementSyntax or ArrowExpressionClauseSyntax or ReturnStatementSyntax
            || (parent is InitializerExpressionSyntax initializer && initializer.IsKind(SyntaxKind.ArrayInitializerExpression))
            || parent is ConditionalExpressionSyntax { Parent: ArrowExpressionClauseSyntax or ReturnStatementSyntax or ExpressionElementSyntax };
    }

    private static void Emit(SourceProductionContext spc, System.Collections.Immutable.ImmutableArray<Model> models)
    {
        var registrations = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var model in models)
        {
            foreach (var problem in model.Problems)
            {
                var descriptor = problem.Id == MissingChannelInterface.Id ? MissingChannelInterface : UnsupportedNotifiableKey;
                spc.ReportDiagnostic(Diagnostic.Create(descriptor, problem.Location?.ToLocation(), problem.Args.ToArray()));
            }
            if (model.Registration is { } registration)
                registrations.Add(registration);
        }
        if (registrations.Count == 0)
            return;
        var source = new StringBuilder();
        source.AppendLine("// <auto-generated/>");
        source.AppendLine("namespace LaraNet.Generated");
        source.AppendLine("{");
        source.AppendLine("    /// <summary>The notifiable models of this assembly, for queued notifications (LaraNet M18).</summary>");
        source.AppendLine("    internal static class NotifiableRegistrations");
        source.AppendLine("    {");
        source.AppendLine("#pragma warning disable CA2255");
        source.AppendLine("        [global::System.Runtime.CompilerServices.ModuleInitializer]");
        source.AppendLine("#pragma warning restore CA2255");
        source.AppendLine("        internal static void Register()");
        source.AppendLine("        {");
        foreach (var registration in registrations)
            source.Append("            ").AppendLine(registration);
        source.AppendLine("        }");
        source.AppendLine("    }");
        source.AppendLine("}");
        spc.AddSource("LaraNet.Notifications.Notifiables.g.cs", source.ToString());
    }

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
