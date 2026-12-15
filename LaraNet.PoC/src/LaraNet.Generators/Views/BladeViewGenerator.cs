using System;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;

namespace LaraNet.Generators.Views;

/// <summary>
/// Compiles <c>.blade.html</c> templates (MSBuild <c>AdditionalFiles</c>) into one C# class each. See
/// <c>docs/views/blade-dialect.md</c> for the dialect.
/// </summary>
/// <remarks>
/// Pipeline, each step compared by value so unchanged inputs stay cached:
/// <list type="number">
/// <item>Templates: one <see cref="ParsedTemplate"/> per file (text, view name, props). Depends only on the file and two MSBuild properties.</item>
/// <item>Signatures: every template's name, model flag and props, collected. Editing a template's body does not change it.</item>
/// <item>Generated: the C# for one template, from its file and the signatures. Editing another template's body leaves it cached.</item>
/// <item>SemanticCheck: binds all generated classes against the compilation for LN104/LN108/LN110, and checks literal translation keys against the lang files (LN111-LN113). Re-runs on every C# edit; its result is usually unchanged.</item>
/// <item>Output: one template's source and its diagnostics.</item>
/// </list>
/// </remarks>
[Generator]
public sealed class BladeViewGenerator : IIncrementalGenerator
{
    /// <summary>Step names for tests that check incremental caching.</summary>
    public static class TrackingNames
    {
        public const string Templates = nameof(Templates);
        public const string Signatures = nameof(Signatures);
        public const string Generated = nameof(Generated);
        public const string SemanticCheck = nameof(SemanticCheck);
        public const string Output = nameof(Output);
    }

    private const string Category = "LaraNet.Views";

    private static readonly DiagnosticDescriptor SyntaxDiagnostic = Descriptor("LN100", "Malformed template syntax");
    private static readonly DiagnosticDescriptor UnknownDirectiveDiagnostic = Descriptor("LN101", "Unknown or unsupported template directive");
    private static readonly DiagnosticDescriptor UnknownViewDiagnostic = Descriptor("LN102", "Unknown view");
    private static readonly DiagnosticDescriptor UnknownComponentDiagnostic = Descriptor("LN103", "Unknown component");
    private static readonly DiagnosticDescriptor UnknownMemberDiagnostic = Descriptor("LN104", "Unknown member in a template expression");
    private static readonly DiagnosticDescriptor ComponentUsageDiagnostic = Descriptor("LN105", "Invalid component props or slots");
    private static readonly DiagnosticDescriptor PlacementDiagnostic = Descriptor("LN106", "Template directive in the wrong place");
    private static readonly DiagnosticDescriptor NameCollisionDiagnostic = Descriptor("LN107", "Two templates generate the same class");
    private static readonly DiagnosticDescriptor UnknownModelTypeDiagnostic = Descriptor("LN108", "Unknown view model type");
    private static readonly DiagnosticDescriptor UnsafeContextDiagnostic = Descriptor("LN109", "Output in an unsafe HTML context");
    private static readonly DiagnosticDescriptor UnknownRouteDiagnostic = Descriptor("LN110", "Unknown route name");
    private static readonly DiagnosticDescriptor UnknownTranslationDiagnostic = Descriptor("LN111", "Unknown translation key");
    private static readonly DiagnosticDescriptor TranslationPlaceholdersDiagnostic = Descriptor("LN112", "Translation placeholders do not match");
    private static readonly DiagnosticDescriptor TranslationMissingInLocaleDiagnostic = Descriptor("LN113", "Translation missing or different in a locale", DiagnosticSeverity.Warning);
    private static readonly DiagnosticDescriptor InvalidTranslationFileDiagnostic = Descriptor("LN114", "Invalid translation file");

    private static DiagnosticDescriptor Descriptor(string id, string title, DiagnosticSeverity severity = DiagnosticSeverity.Error) => new(
        id: id,
        title: title,
        messageFormat: "{0}",
        category: Category,
        defaultSeverity: severity,
        isEnabledByDefault: true);

    /// <summary>Findings that are warnings: the template is still emitted.</summary>
    private static bool IsWarning(ViewDiagnosticKind kind) => kind == ViewDiagnosticKind.TranslationMissingInLocale;

    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // A bool, so a new compilation with the same optimization level keeps every template cached.
        var debug = context.CompilationProvider.Select(static (compilation, _) => compilation.Options.OptimizationLevel == OptimizationLevel.Debug);
        var options = context.AnalyzerConfigOptionsProvider.Combine(debug).Select(static (pair, _) =>
        {
            pair.Left.GlobalOptions.TryGetValue("build_property.RootNamespace", out var ns);
            pair.Left.GlobalOptions.TryGetValue("build_property.LaraNetViewsRoot", out var root);
            return new ViewOptions(
                string.IsNullOrWhiteSpace(ns) ? ViewOptions.DefaultNamespace : ns!.Trim(),
                root?.Trim() ?? string.Empty,
                HotReloadLiterals: pair.Right);
        });

        // M14: the translation files (lang/**/*.json) and the fallback locale, for LN111-LN114.
        var langOptions = context.AnalyzerConfigOptionsProvider.Select(static (provider, _) =>
        {
            provider.GlobalOptions.TryGetValue("build_property.LaraNetLangRoot", out var langRoot);
            provider.GlobalOptions.TryGetValue("build_property.LaraNetFallbackLocale", out var fallback);
            return (Root: langRoot?.Trim() ?? string.Empty, Fallback: string.IsNullOrWhiteSpace(fallback) ? "en" : fallback!.Trim());
        });
        var langFiles = context.AdditionalTextsProvider
            .Where(static file => file.Path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            .Combine(langOptions)
            .Select(static (pair, ct) => TranslationFile.Create(pair.Left.Path, pair.Left.GetText(ct)?.ToString() ?? string.Empty, pair.Right.Root))
            .Where(static file => file is not null)
            .Select(static (file, _) => file!);
        var translations = langFiles
            .Collect()
            .Combine(langOptions)
            .Select(static (pair, _) => new TranslationSet(pair.Right.Fallback, pair.Left.OrderBy(static f => f.Path, StringComparer.Ordinal).ToEquatableArray()));
        context.RegisterSourceOutput(langFiles, static (spc, file) =>
        {
            if (file.Error is { } error)
                spc.ReportDiagnostic(Diagnostic.Create(InvalidTranslationFileDiagnostic,
                    Location.Create(file.Path, new TextSpan(file.ErrorStart, 0), file.ErrorLines),
                    $"The translation file is not valid: {error}"));
        });

        var templates = context.AdditionalTextsProvider
            .Where(static file => file.Path.EndsWith(ViewNames.Extension, StringComparison.OrdinalIgnoreCase))
            .Combine(options)
            .Select(static (pair, ct) => ParsedTemplate.Create(
                pair.Left.Path,
                pair.Left.GetText(ct)?.ToString() ?? string.Empty,
                pair.Right))
            .WithTrackingName(TrackingNames.Templates);

        var signatures = templates
            .Select(static (t, _) => t.Signature)
            .Collect()
            .Select(static (all, _) => all.OrderBy(static s => s.ViewName, StringComparer.Ordinal).ToEquatableArray())
            .WithTrackingName(TrackingNames.Signatures);

        var generated = templates
            .Combine(signatures)
            .Select(static (pair, _) => BladeEmitter.Emit(pair.Left, pair.Right))
            .WithTrackingName(TrackingNames.Generated);

        var findings = generated
            .Collect()
            .Combine(context.CompilationProvider)
            .Combine(translations)
            .Select(static (pair, ct) => BladeSemanticCheck.Run(pair.Left.Left, pair.Left.Right, pair.Right, ct))
            .WithTrackingName(TrackingNames.SemanticCheck);

        var outputs = generated
            .Combine(findings)
            .Select(static (pair, _) => new TemplateOutput(
                pair.Left,
                pair.Right.Where(f => f.Path == pair.Left.Path).ToEquatableArray()))
            .WithTrackingName(TrackingNames.Output);

        context.RegisterSourceOutput(outputs, static (spc, output) => Emit(spc, output));
    }

    private static void Emit(SourceProductionContext context, TemplateOutput output)
    {
        var template = output.Template;
        foreach (var diagnostic in template.Diagnostics)
            context.ReportDiagnostic(ToDiagnostic(diagnostic));
        foreach (var diagnostic in output.Findings)
            context.ReportDiagnostic(ToDiagnostic(diagnostic));
        if (template.Collides)
            return;
        var source = template.HasErrors || template.Source is null
            ? template.Stub
            : output.Findings.Any(static f => f.Kind == ViewDiagnosticKind.UnknownModelType)
                ? template.UntypedStub
                : output.Findings.All(static f => IsWarning(f.Kind)) ? template.Source : template.Stub;
        context.AddSource(template.HintName, SourceText.From(source, System.Text.Encoding.UTF8));
    }

    private static Diagnostic ToDiagnostic(TemplateDiagnostic diagnostic)
    {
        var descriptor = diagnostic.Kind switch
        {
            ViewDiagnosticKind.UnknownDirective => UnknownDirectiveDiagnostic,
            ViewDiagnosticKind.UnknownView => UnknownViewDiagnostic,
            ViewDiagnosticKind.UnknownComponent => UnknownComponentDiagnostic,
            ViewDiagnosticKind.UnknownMember => UnknownMemberDiagnostic,
            ViewDiagnosticKind.ComponentUsage => ComponentUsageDiagnostic,
            ViewDiagnosticKind.Placement => PlacementDiagnostic,
            ViewDiagnosticKind.NameCollision => NameCollisionDiagnostic,
            ViewDiagnosticKind.UnknownModelType => UnknownModelTypeDiagnostic,
            ViewDiagnosticKind.UnsafeContext => UnsafeContextDiagnostic,
            ViewDiagnosticKind.UnknownRoute => UnknownRouteDiagnostic,
            ViewDiagnosticKind.UnknownTranslation => UnknownTranslationDiagnostic,
            ViewDiagnosticKind.TranslationPlaceholders => TranslationPlaceholdersDiagnostic,
            ViewDiagnosticKind.TranslationMissingInLocale => TranslationMissingInLocaleDiagnostic,
            ViewDiagnosticKind.InvalidTranslationFile => InvalidTranslationFileDiagnostic,
            _ => SyntaxDiagnostic,
        };
        var location = Location.Create(diagnostic.Path, new TextSpan(diagnostic.Start, diagnostic.Length), diagnostic.Lines);
        return Diagnostic.Create(descriptor, location, diagnostic.Message);
    }
}
