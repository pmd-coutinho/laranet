using IssueTracker.Domain;
using IssueTracker.MinimalApi;
using Microsoft.AspNetCore.Authentication;

var builder = WebApplication.CreateBuilder(args);

var port = builder.Configuration.GetValue("port", 5080);
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Logging.SetMinimumLevel(LogLevel.Warning);

builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonContext.Default));

// Binding failures (wrong content type, bad JSON) throw so JsonBodyExceptionHandler can write the contract's body.
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
builder.Services.AddExceptionHandler<JsonBodyExceptionHandler>();
builder.Services.AddProblemDetails(); // UseExceptionHandler() refuses to start without it (or an explicit handler path).

builder.Services.AddAuthentication(DemoBearerHandler.SchemeName)
    .AddScheme<AuthenticationSchemeOptions, DemoBearerHandler>(DemoBearerHandler.SchemeName, null);
builder.Services.AddAuthorization();

builder.Services.AddSingleton<IIssueStore>(InMemoryIssueStore.CreateSeeded());

var app = builder.Build();

app.UseExceptionHandler();
app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", () => "OK");
if (BenchmarkDiagnostics.Enabled)
    app.MapGet(BenchmarkDiagnostics.Path, () => Results.Text(BenchmarkDiagnostics.GcSnapshotJson(), "application/json"));
app.MapIssues();

app.Run();
