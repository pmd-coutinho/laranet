using System.Globalization;
using BenchmarkDotNet.Attributes;
using LaraNet.Core.Localization;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Backlog.M14;

/// <summary>
/// M14: one line looked up by LaraNet's <c>Translator</c> (the publishing app's lang files) and by ASP.NET Core's
/// <c>IStringLocalizer</c> over <c>.resx</c> (Resources/Messages.resx and Messages.pt.resx, the same lines), in the
/// fallback locale (en) and in the second locale (pt): a plain line, a line with two placeholders and a plural.
/// The resx plural is a hand-written choice between two keys, which is what an IStringLocalizer app writes.
/// </summary>
[MemoryDiagnoser]
public class TranslationBenchmarks
{
    [Params("en", "pt")]
    public string Locale { get; set; } = "en";

    private Translator _translator = null!;
    private IStringLocalizer _localizer = null!;
    private CultureInfo _culture = null!;

    [GlobalSetup]
    public void Setup()
    {
        var options = new TranslatorOptions();
        options.AddPath(Path.Combine(AppContext.BaseDirectory, "lang"));
        _translator = options.Build();
        var factory = new ResourceManagerStringLocalizerFactory(Options.Create(new LocalizationOptions { ResourcesPath = "Resources" }), NullLoggerFactory.Instance);
        _localizer = factory.Create(typeof(Messages));
        _culture = CultureInfo.GetCultureInfo(Locale);
        CultureInfo.CurrentUICulture = _culture;
        if (LaraNetPlain() != ResxPlain() || LaraNetPlaceholders() != ResxPlaceholders() || LaraNetPlural() != ResxPlural())
            throw new InvalidOperationException($"Lines differ: {LaraNetPlain()}/{ResxPlain()}, {LaraNetPlaceholders()}/{ResxPlaceholders()}, {LaraNetPlural()}/{ResxPlural()}");
    }

    [Benchmark]
    public string LaraNetPlain() => _translator.Get("messages.posts.published", [], Locale);

    [Benchmark]
    public string ResxPlain()
    {
        CultureInfo.CurrentUICulture = _culture;
        return _localizer["PostsPublished"];
    }

    [Benchmark]
    public string LaraNetPlaceholders() => _translator.Get("messages.posts.by", [("title", "Hello world"), ("author", "Ada")], Locale);

    [Benchmark]
    public string ResxPlaceholders()
    {
        CultureInfo.CurrentUICulture = _culture;
        return _localizer["PostsBy", "Hello world", "Ada"];
    }

    [Benchmark]
    public string LaraNetPlural() => _translator.Choice("messages.posts.count", 12L, [], Locale);

    [Benchmark]
    public string ResxPlural()
    {
        CultureInfo.CurrentUICulture = _culture;
        const int count = 12;
        return count switch
        {
            0 => _localizer["PostsCountZero"],
            1 => _localizer["PostsCountOne"],
            _ => _localizer["PostsCountMany", count],
        };
    }
}

/// <summary>The resource marker type: Resources/Messages.resx.</summary>
public sealed class Messages;
