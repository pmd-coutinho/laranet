extern alias Sample;

using System.Net;
using System.Text.Json;
using LaraNet.Core.Auth;
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using LaraNet.Core.Localization;
using LaraNet.Core.Routing;
using LaraNet.Core.Web;
using LaraNet.Generated;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests;

/// <summary>A web form with typed members, for the localized binding messages (M14).</summary>
public sealed record M14SignupForm(string Name, int Age, M14Plan Plan = M14Plan.Free) : ILocalizedFormRequest
{
    public Dictionary<string, string[]>? Validate(ValidationMessages messages)
        => Name.Length > 5 ? new() { ["name"] = [messages.Get("max", "name", ("max", 5))] } : null;
}

public enum M14Plan { Free, Pro }

public sealed class M14SignupController
{
    [Post("/m14/signup")]
    public Response Store([FromBody] M14SignupForm form, Request request)
        => Response.Text($"{request.CurrentLocale()}|{form.Name}|{form.Age}|{form.Plan}");

    [Get("/m14/locale")]
    public async Task<Response> Locale(Request request)
    {
        // An await between reading the locale twice: another request on the same thread must not change it.
        var before = request.CurrentLocale();
        await Task.Yield();
        await Task.Delay(Random.Shared.Next(0, 3));
        var lang = request.Lang();
        return Response.Text($"{before}|{request.CurrentLocale()}|{lang.Get("messages.nav.posts")}|{lang.Choice("messages.posts.count", 2)}");
    }
}

/// <summary>
/// M14: Laravel's Number helper (cases from <c>SupportNumberTest</c>) and its Portuguese output, Carbon-style dates,
/// the per-request locale (SetLocale, Accept-Language), the absence of leaks between concurrent requests, and the
/// publishing app in Portuguese over HTTP.
/// </summary>
public sealed class LocalizationRuntimeM14Tests
{
    // ------------------------------------------------------------------------------------------ Number

    [Theory]
    [InlineData(0d, null, null, "0")]
    [InlineData(1d, null, null, "1")]
    [InlineData(100000d, null, null, "100,000")]
    [InlineData(100000d, 2, null, "100,000.00")]
    [InlineData(100000.123, 2, null, "100,000.12")]
    [InlineData(100000.1234, null, 3, "100,000.123")]
    [InlineData(100000.1236, null, 3, "100,000.124")]
    [InlineData(123456789d, null, null, "123,456,789")]
    [InlineData(-25d, null, null, "-25")]
    [InlineData(0.125, 2, null, "0.12")] // half to even, as ICU
    [InlineData(0.135, 2, null, "0.14")]
    [InlineData(0.2, null, null, "0.2")]
    [InlineData(0.2, 2, null, "0.20")]
    [InlineData(0.1234, null, 3, "0.123")]
    [InlineData(-1.23, null, null, "-1.23")]
    [InlineData(123.456, null, null, "123.456")]
    public void Format(double number, int? precision, int? maxPrecision, string expected)
        => Assert.Equal(expected, Number.Format(number, precision, maxPrecision));

    [Theory]
    [InlineData("en", "123,456,789")]
    [InlineData("de", "123.456.789")]
    [InlineData("pt", "123.456.789")]
    public void FormatWithDifferentLocale(string locale, string expected)
        => Assert.Equal(expected, Number.Format(123456789d, locale: locale));

    [Theory]
    [InlineData(0d, 0, null, "0%")]
    [InlineData(1d, 0, null, "1%")]
    [InlineData(10d, 2, null, "10.00%")]
    [InlineData(100.1234, 0, 3, "100.123%")]
    [InlineData(1000d, 0, null, "1,000%")]
    [InlineData(1.75, 0, null, "2%")]
    [InlineData(1.75, 3, null, "1.750%")]
    [InlineData(0.12345, 4, null, "0.1235%")]
    public void ToPercent(double number, int precision, int? maxPrecision, string expected)
        => Assert.Equal(expected, Number.Percentage(number, precision, maxPrecision));

    [Theory]
    [InlineData(0d, "USD", null, "$0.00")]
    [InlineData(10d, "USD", null, "$10.00")]
    [InlineData(1d, "EUR", null, "€1.00")]
    [InlineData(-5d, "USD", null, "-$5.00")]
    [InlineData(5.325, "USD", null, "$5.32")]
    [InlineData(10.252, "USD", 0, "$10")]
    public void ToCurrency(double number, string currency, int? precision, string expected)
        => Assert.Equal(expected, Number.Currency(number, currency, precision: precision));

    [Theory]
    [InlineData(1d, "EUR", "de", "1,00 €")]
    [InlineData(123456789.12345, "EUR", "de", "123.456.789,12 €")]
    // ICU's "pt" is Brazilian Portuguese: the symbol comes first, as PHP's intl writes it.
    [InlineData(1234.5, "EUR", "pt", "€ 1.234,50")]
    public void ToCurrencyWithDifferentLocale(double number, string currency, string locale, string expected)
        => Assert.Equal(expected, Number.Currency(number, currency, locale).Replace('\u00A0', ' '));

    [Theory]
    [InlineData(0d, 0, null, "0 B")]
    [InlineData(0d, 2, null, "0.00 B")]
    [InlineData(1024d, 0, null, "1 KB")]
    [InlineData(2048d, 2, null, "2.00 KB")]
    [InlineData(1264d, 2, null, "1.23 KB")]
    [InlineData(1264.12345, 0, 3, "1.234 KB")]
    [InlineData(5368709120d, 0, null, "5 GB")]
    [InlineData(-2048d, 0, null, "-2 KB")]
    public void BytesToHuman(double bytes, int precision, int? maxPrecision, string expected)
        => Assert.Equal(expected, Number.FileSize(bytes, precision, maxPrecision));

    [Theory]
    [InlineData(1d, 0, null, "1")]
    [InlineData(1000d, 0, null, "1 thousand")]
    [InlineData(1000d, 2, null, "1.00 thousand")]
    [InlineData(1230d, 0, 1, "1.2 thousand")]
    [InlineData(1000000d, 0, null, "1 million")]
    [InlineData(1234567890123d, 2, null, "1.23 trillion")]
    [InlineData(1e18, 0, null, "1 thousand quadrillion")]
    [InlineData(489939d, 0, null, "490 thousand")]
    [InlineData(-1234d, 2, null, "-1.23 thousand")]
    public void ToHuman(double number, int precision, int? maxPrecision, string expected)
        => Assert.Equal(expected, Number.ForHumans(number, precision, maxPrecision));

    [Theory]
    [InlineData(1000d, "1K")]
    [InlineData(1234567d, "1M")]
    [InlineData(1230d, "1K")]
    public void Abbreviate(double number, string expected)
        => Assert.Equal(expected, Number.Abbreviate(number));

    [Theory]
    [InlineData(1, "1st")]
    [InlineData(2, "2nd")]
    [InlineData(3, "3rd")]
    [InlineData(11, "11th")]
    [InlineData(22, "22nd")]
    public void Ordinal(long number, string expected) => Assert.Equal(expected, Number.Ordinal(number));

    [Fact]
    public void SpellIsEnglish()
    {
        Assert.Equal("one hundred twenty-three", Number.Spell(123));
        Assert.Equal("twenty-first", Number.SpellOrdinal(21));
    }

    private static Lang PortugueseLang()
        => new(new TranslatorOptions { Locale = "pt" }.Build(), "pt", new TranslatorOptions { Currency = "EUR" });

    [Fact]
    public void PortugueseNumbersUseTheLocaleAndTheTranslatedUnits()
    {
        var number = PortugueseLang().Number;
        Assert.Equal("1.234.567,89", number.Format(1234567.89));
        Assert.Equal("1,5 KB", number.FileSize(1536, 1));
        Assert.Equal("1 milhão", number.ForHumans(1000000));
        Assert.Equal("2 milhões", number.ForHumans(2000000));
        Assert.Equal("12 mil", number.ForHumans(12345));
        Assert.Equal("1 mi", number.Abbreviate(1000000));
        Assert.Equal("3º", number.Ordinal(3));
        Assert.Equal("€ 1.234,50", number.Currency(1234.5m).Replace('\u00A0', ' '));
    }

    // ------------------------------------------------------------------------------------------ dates

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private static readonly DateTimeOffset Now = new(2026, 12, 15, 10, 30, 0, TimeSpan.Zero);

    private static Lang LangAt(string locale)
        => new(new TranslatorOptions { Locale = locale }.Build(), locale, new TranslatorOptions { TimeProvider = new FixedTime(Now) });

    [Theory]
    [InlineData("en", -5 * 60, "5 minutes ago")]
    [InlineData("en", -60 * 60 * 24, "1 day ago")]
    [InlineData("en", 2 * 60 * 60, "2 hours from now")]
    [InlineData("en", -1, "1 second ago")]
    [InlineData("pt", -5 * 60, "há 5 minutos")]
    [InlineData("pt", -60 * 60 * 24 * 3, "há 3 dias")]
    [InlineData("pt", 60 * 60, "em 1 hora")]
    public void DiffForHumans(string locale, int seconds, string expected)
        => Assert.Equal(expected, LangAt(locale).Date(Now.AddSeconds(seconds)).DiffForHumans());

    [Fact]
    public void DiffForHumansAgainstAnotherDateAndShortForm()
    {
        var lang = LangAt("en");
        Assert.Equal("2 weeks before", lang.Date(Now.AddDays(-14)).DiffForHumans(Now));
        Assert.Equal("1 year after", lang.Date(Now.AddYears(1).AddDays(3)).DiffForHumans(Now));
        Assert.Equal("5m ago", lang.Date(Now.AddMinutes(-5)).DiffForHumans(shortForm: true));
        Assert.Equal("1 day 2 hours ago", lang.Date(Now.AddHours(-26)).DiffForHumans(parts: 2));
    }

    [Fact]
    public void TranslatedFormatUsesTheLocalesNames()
    {
        Assert.Equal("Tuesday, 15 December 2026", LangAt("en").Date(Now).TranslatedFormat("l, j F Y"));
        Assert.Equal("terça-feira, 15 dezembro 2026", LangAt("pt").Date(Now).TranslatedFormat("l, j F Y"));
        Assert.Equal("15th Dec, 10:30", LangAt("en").Date(Now).TranslatedFormat("jS M, H:i"));
        Assert.Equal("Y-m-d 2026", LangAt("en").Date(Now).TranslatedFormat("\\Y-\\m-\\d Y"));
    }

    // ------------------------------------------------------------------------------------------ SetLocale

    [Theory]
    [InlineData("pt-BR,pt;q=0.9,en;q=0.8", "pt")]
    [InlineData("pt-PT", "pt")]
    [InlineData("fr, en;q=0.5", "en")]
    [InlineData("en;q=0, pt;q=0.1", "pt")]
    [InlineData("de, fr", null)]
    [InlineData("EN-us", "en")]
    [InlineData("*", null)]
    [InlineData("", null)]
    public void PreferredLanguage(string header, string? expected)
        => Assert.Equal(expected, SetLocale.PreferredLanguage(header, ["en", "pt"]));

    [Fact]
    public void LanguagesAreSortedByQualityAndStable()
        => Assert.Equal(["pt_BR", "en", "fr", "de"], SetLocale.Languages("de;q=0.3, en;q=0.8, pt-BR, fr;q=0.8, es;q=0"));

    private sealed record PreferringUser(string Locale) : IHasLocalePreference
    {
        public string? PreferredLocale() => Locale;
    }

    [Fact]
    public void TheUserComesBeforeTheHeaderAndUnsupportedLocalesAreIgnored()
    {
        var options = new TranslatorOptions();
        options.SupportedLocales.Add("en");
        options.SupportedLocales.Add("pt");
        var translator = options.Build();
        var middleware = new SetLocale(translator, options);

        var request = Request.Create("GET", "/", null, new Dictionary<string, string> { ["Accept-Language"] = "en" });
        Assert.Equal("en", middleware.Resolve(request));
        request.SetItem(AuthRequestExtensions.UserItemKey, new PreferringUser("pt"));
        Assert.Equal("pt", middleware.Resolve(request));
        request.SetItem(AuthRequestExtensions.UserItemKey, new PreferringUser("xx"));
        Assert.Equal("en", middleware.Resolve(request));

        var none = Request.Create("GET", "/", null, new Dictionary<string, string> { ["Accept-Language"] = "de" });
        Assert.Equal("en", middleware.Resolve(none));
    }

    [Fact]
    public void TheLocaleLivesOnTheRequest()
    {
        var a = Request.Create("GET", "/", null, new Dictionary<string, string>());
        var b = Request.Create("GET", "/", null, new Dictionary<string, string>());
        a.SetLocale("pt");
        Assert.Equal("pt", a.CurrentLocale());
        Assert.Equal("en", b.CurrentLocale());
        Assert.True(a.IsLocale("pt"));
        Assert.Throws<ArgumentException>(() => a.SetLocale("../en"));
    }

    // ------------------------------------------------------------------------------------------ over HTTP

    private static Application BuildApp(TimeProvider? time = null)
        => BrowserM9Tests.BuildSampleApp(
            services: s =>
            {
                s.AddSingleton<M14SignupController>();
                if (time is not null)
                    s.AddSingleton(time);
            },
            routes: r => r.Web().Middleware<SetLocale>().Group(web =>
            {
                web.Post("/m14/signup", GeneratedDispatchers.M14SignupController_Store);
                web.Get("/m14/locale", GeneratedDispatchers.M14SignupController_Locale);
            }));

    /// <summary>Replaces the browser's HTML Accept header: the web group then answers a failed form with the 422 JSON.</summary>
    private static void WantsJson(HttpRequestMessage message)
    {
        message.Headers.Remove("Accept");
        message.Headers.TryAddWithoutValidation("Accept", "application/json");
    }

    private static Action<HttpRequestMessage> AcceptLanguage(string value) => m => m.Headers.TryAddWithoutValidation("Accept-Language", value);

    [Fact]
    public async Task PagesFollowAcceptLanguageAndEnglishStaysTheSame()
    {
        await using var app = BuildApp();
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);

        var english = new Browser(client);
        await english.GetAsync("/login");
        Assert.Contains("<html lang=\"en\">", english.LastBody);
        Assert.Contains("<title>Sign in · LaraNet Publishing</title>", english.LastBody);
        Assert.Contains("<label>Password <input type=\"password\"", english.LastBody);

        var portuguese = new Browser(client);
        await portuguese.GetAsync("/login", AcceptLanguage("pt-PT,pt;q=0.9,en;q=0.5"));
        Assert.Contains("<html lang=\"pt\">", portuguese.LastBody);
        Assert.Contains("<title>Entrar · LaraNet Publicações</title>", portuguese.LastBody);
        Assert.Contains("<label>Palavra-passe <input type=\"password\"", portuguese.LastBody);
        Assert.Contains("<option value=\"pt\" selected>Português</option>", portuguese.LastBody);
    }

    [Fact]
    public async Task TheLanguageSwitchIsStoredInTheSessionAndValidationIsTranslated()
    {
        await using var app = BuildApp();
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);

        await browser.GetAsync("/login");
        using (var switched = await browser.PostFormAsync("/locale", [new("locale", "pt")], configure: m => m.Headers.Referrer = new Uri(host.BaseAddress, "/login")))
        {
            Assert.Equal(HttpStatusCode.Redirect, switched.StatusCode);
            await browser.FollowAsync(switched);
        }
        Assert.Contains("<html lang=\"pt\">", browser.LastBody);
        Assert.Contains("O idioma é agora português.", browser.LastBody);

        // Without Accept-Language, the session decides.
        await browser.GetAsync("/");
        Assert.Contains("<html lang=\"pt\">", browser.LastBody);

        // The sign-in form's messages: Laravel's required line in Portuguese, with the attribute name translated.
        await browser.GetAsync("/login");
        using (var failed = await browser.PostFormAsync("/login", [new("email", ""), new("password", "")]))
            await browser.FollowAsync(failed);
        Assert.Contains("O campo email é obrigatório.", browser.LastBody);
        Assert.Contains("O campo palavra-passe é obrigatório.", browser.LastBody);

        // Wrong credentials: auth.failed.
        await browser.GetAsync("/login");
        using (var wrong = await browser.PostFormAsync("/login", [new("email", "ada@laranet.dev"), new("password", "nope")]))
            await browser.FollowAsync(wrong);
        Assert.Contains("Estas credenciais não correspondem aos nossos registos.", browser.LastBody);

        // A locale the app does not have is rejected with Laravel's "in" message.
        await browser.GetAsync("/login");
        using var rejected = await browser.PostFormAsync("/locale", [new("locale", "xx")], configure: WantsJson);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, rejected.StatusCode);
        // The JSON escapes non-ASCII characters (System.Text.Json's default; PHP's json_encode does too, in lowercase hex).
        using var json = JsonDocument.Parse(browser.LastBody!);
        Assert.Equal("O locale selecionado é inválido.", json.RootElement.GetProperty("errors").GetProperty("locale")[0].GetString());
    }

    [Fact]
    public async Task EnglishValidationMessagesAreByteIdentical()
    {
        await using var app = BuildApp();
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);

        await browser.GetAsync("/login");
        using var failed = await browser.PostFormAsync("/login", [new("email", "nope"), new("password", "")], configure: WantsJson);
        Assert.Equal("""{"errors":{"email":["The email field must be a valid email address."],"password":["The password field is required."]}}""", browser.LastBody);

        await browser.GetAsync("/login");
        using var binding = await browser.PostFormAsync("/m14/signup", [new("name", "Ana"), new("age", "x"), new("plan", "gold"), new("plan", "pro")],
            configure: WantsJson);
        Assert.Equal("""{"errors":{"age":["The age field must be a whole number."],"plan":["The plan field may only be given once."]}}""", browser.LastBody);
    }

    [Fact]
    public async Task BindingMessagesAreTranslated()
    {
        await using var app = BuildApp();
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);

        await browser.GetAsync("/login", AcceptLanguage("pt"));
        using var response = await browser.PostFormAsync("/m14/signup", [new("name", "Ana Maria"), new("age", "x"), new("plan", "gold")],
            configure: m =>
            {
                WantsJson(m);
                m.Headers.TryAddWithoutValidation("Accept-Language", "pt");
            });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        using var json = JsonDocument.Parse(browser.LastBody!);
        var errors = json.RootElement.GetProperty("errors");
        Assert.Equal("O campo name não pode ter mais de 5 caracteres.", errors.GetProperty("name")[0].GetString());
        Assert.Equal("O campo age tem de ser um número inteiro.", errors.GetProperty("age")[0].GetString());
        Assert.Equal("O campo plan tem de ser um destes: free, pro.", errors.GetProperty("plan")[0].GetString());
    }

    [Fact]
    public async Task ErrorPagesAreTranslatedEvenBeforeSetLocaleRuns()
    {
        await using var app = BuildApp();
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);

        using (var missing = await browser.GetAsync("/no/such/page", AcceptLanguage("pt")))
        {
            Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
            Assert.Contains("<h1>404 | Não encontrado</h1>", browser.LastBody);
            Assert.Contains("Não foi possível encontrar a página que procura.", browser.LastBody);
        }

        await browser.GetAsync("/login", AcceptLanguage("pt"));
        using (var expired = await browser.PostFormAsync("/login", [new("email", "a@b.c"), new("password", "x")], withToken: false, configure: AcceptLanguage("pt")))
        {
            Assert.Equal((HttpStatusCode)419, expired.StatusCode);
            Assert.Contains("<h1>419 | Página expirada</h1>", browser.LastBody);
        }

        using (var english = await browser.GetAsync("/no/such/page"))
            Assert.Contains("<h1>404 | Not Found</h1>", browser.LastBody);
    }

    [Fact]
    public async Task UploadPageFormatsNumbersAndDatesInTheLocale()
    {
        var time = new FixedTime(Now);
        await using var app = BuildApp(time);
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress);
        var browser = new Browser(client);

        await browser.GetAsync("/uploads", AcceptLanguage("pt"));
        using var upload = Uploads.File(1536 * 1024, browser.Token);
        using var response = await browser.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/uploads") { Content = upload }, AcceptLanguage("pt"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("<dd class=\"file-size\">1572864</dd>", browser.LastBody);
        Assert.Contains("<dd class=\"file-size-human\">1,5 MB (1.572.864 B)</dd>", browser.LastBody);
        Assert.Contains(">terça-feira, 15 dezembro 2026, 10:30</time>", browser.LastBody);

        await browser.GetAsync("/uploads");
        using var englishUpload = Uploads.File(1536 * 1024, browser.Token);
        await browser.SendAsync(new HttpRequestMessage(HttpMethod.Post, "/uploads") { Content = englishUpload });
        Assert.Contains("<dd class=\"file-size-human\">1.5 MB (1,572,864 B)</dd>", browser.LastBody);
        Assert.Contains(">Tuesday, 15 December 2026, 10:30</time>", browser.LastBody);
    }

    /// <summary>
    /// Concurrent requests in different locales, on one server and a few connections, each reading its locale before
    /// and after awaits: none sees another's locale. The locale is a request item, never static or async-local state.
    /// </summary>
    [Fact]
    public async Task ConcurrentRequestsInDifferentLocalesDoNotLeak()
    {
        await using var app = BuildApp();
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress, maxConnections: 4);

        var expected = new Dictionary<string, string>
        {
            ["pt"] = "pt|pt|Publicações|2 publicações.",
            ["en"] = "en|en|Posts|2 published posts.",
        };
        var tasks = Enumerable.Range(0, 400).Select(async i =>
        {
            var locale = i % 2 == 0 ? "pt" : "en";
            using var message = new HttpRequestMessage(HttpMethod.Get, "/m14/locale");
            message.Headers.TryAddWithoutValidation("Accept-Language", locale);
            using var response = await client.SendAsync(message);
            return (locale, await response.Content.ReadAsStringAsync());
        });
        var results = await Task.WhenAll(tasks);
        Assert.Equal(400, results.Length);
        Assert.All(results, r => Assert.Equal(expected[r.locale], r.Item2));
    }

    [Fact]
    public async Task ViewsRenderedConcurrentlyKeepTheirLocale()
    {
        await using var app = BuildApp();
        await using var host = await BrowserHost.StartAsync(app, TestPorts.Free());
        using var client = Browser.CreateClient(host.BaseAddress, maxConnections: 4);

        var results = await Task.WhenAll(Enumerable.Range(0, 200).Select(async i =>
        {
            var pt = i % 2 == 0;
            using var message = new HttpRequestMessage(HttpMethod.Get, "/login");
            message.Headers.TryAddWithoutValidation("Accept-Language", pt ? "pt" : "en");
            message.Headers.TryAddWithoutValidation("Accept", "text/html");
            using var response = await client.SendAsync(message);
            var body = await response.Content.ReadAsStringAsync();
            return pt
                ? body.Contains("<html lang=\"pt\">") && body.Contains("Palavra-passe") && !body.Contains("Password")
                : body.Contains("<html lang=\"en\">") && body.Contains("Password") && !body.Contains("Palavra-passe");
        }));
        Assert.All(results, Assert.True);
    }
}
