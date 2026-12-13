# M3 allocation check after review

The 16-worker HTTP publish measurement exceeded the 512 B/request profiling threshold by 10 B at the median. Two individual page runs also exceeded the threshold. This check compares the same generated routes inside the LaraNet kernel against the same local PostgreSQL setup. It includes a fresh scope per call, query execution and response construction. It excludes Kestrel, response serialization and concurrent traffic.

A .NET 10 Release console program with Server GC referenced the sample application. It alternated helper-first and direct-first for four pairs. Each measured loop used `GC.GetTotalAllocatedBytes(precise: true)` around 2,000 sequential page calls or 1,000 sequential publishes with a full collection before each loop. Each publish batch used freshly seeded drafts. Every call returned 200. Values are bytes per call. Deltas use the original totals before display rounding.

## Initial run

After 500 warmup calls per mode, the first pair differed substantially from later pairs. The four-pair medians were +138.35 B on pagination and +329.4 B on publish. The first pair is retained.

```text
Page 1 direct 37091.5 helper 40530.7 delta 3439.2
Page 2 direct 36602.7 helper 36740.8 delta 138.1
Page 3 direct 36600.7 helper 36738.0 delta 137.3
Page 4 direct 36601.8 helper 36740.4 delta 138.6
Publish 1 direct 43665.9 helper 44415.0 delta 749.1
Publish 2 direct 43515.9 helper 43844.6 delta 328.7
Publish 3 direct 43518.2 helper 43844.8 delta 326.6
Publish 4 direct 43516.1 helper 43846.3 delta 330.1
```

## Extended warmup

With two rounds of 2,000 warmup calls per mode, median overhead was **+135.4 B per page** and **+337.5 B per publish**. The kernel comparison measures process-wide allocations. It cannot attribute a precise count to an individual method or rule out higher overhead during concurrent HTTP requests.

```text
Page 1 direct 36807.6 helper 36940.3 delta 132.7
Page 2 direct 36806.1 helper 36941.9 delta 135.7
Page 3 direct 36807.0 helper 36943.0 delta 136.0
Page 4 direct 36804.7 helper 36939.7 delta 135.1
Publish 1 direct 43477.6 helper 43812.5 delta 334.9
Publish 2 direct 43469.5 helper 43812.0 delta 342.5
Publish 3 direct 43474.9 helper 43814.6 delta 339.7
Publish 4 direct 43478.2 helper 43813.5 delta 335.3
```

## Reproduce the extended run

Run in Bash from `LaraNet.PoC` on a machine configured for the local test database. The probe creates a temporary console project and an isolated schema.

```bash
set -e
tmp=$(cd "$(mktemp -d)" && pwd -P)
cat > "$tmp/Probe.csproj" <<EOF
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <ServerGarbageCollection>true</ServerGarbageCollection>
  </PropertyGroup>
  <ItemGroup><ProjectReference Include="$PWD/src/PoC.App/PoC.App.csproj" /></ItemGroup>
</Project>
EOF
cat > "$tmp/Program.cs" <<'CS'
using LaraNet.Core.Hosting;
using LaraNet.Core.Http;
using PoC.App.App.Providers;
using PoC.App.Routes;
using PoC.Data;

const string cs = "Host=127.0.0.1;Port=5432;Database=laranet_test";
await using var schema = await PostTestSchema.CreateAsync(cs);
await PostDatabaseInitializer.ResetAndSeedAsync(schema.ConnectionString);
Application Build(bool helpers) => Application.Configure()
    .WithProviders(p => p.Add(new AppServiceProvider(schema.ConnectionString, 32)))
    .WithRoutes(r => r.Map(router => ApiRoutes.Define(router, helpers))).Build();
await using var direct = Build(false);
await using var helper = Build(true);
var query = new Dictionary<string, string> { ["page"] = "2", ["pageSize"] = "20" };

async Task<double> Measure(Application app, bool publish, int count)
{
    if (publish)
    {
        await PostDatabaseInitializer.ResetAndSeedAsync(schema.ConnectionString);
        await PostDatabaseInitializer.SeedBenchmarkDraftsAsync(schema.ConnectionString, count);
    }
    GC.Collect();
    GC.WaitForPendingFinalizers();
    GC.Collect();
    var before = GC.GetTotalAllocatedBytes(true);
    for (var i = 1; i <= count; i++)
    {
        var req = publish
            ? Request.Create("POST", $"/api/v1/posts/bench-draft-{i:D6}/publish")
            : Request.Create("GET", "/api/v1/posts", query: query);
        var res = await app.Kernel.HandleAsync(req, default);
        if (res.StatusCode != 200) throw new Exception($"HTTP {res.StatusCode}");
    }
    return (double)(GC.GetTotalAllocatedBytes(true) - before) / count;
}
foreach (var publish in new[] {false,true})
{
    for (var round = 0; round < 2; round++)
        foreach (var app in new[] { direct, helper }) await Measure(app, publish, 2000);
    for (int n=1; n<=4; n++)
    {
        var count = publish ? 1000 : 2000;
        var first = await Measure(n%2 == 1 ? helper : direct, publish, count);
        var second = await Measure(n%2 == 1 ? direct : helper, publish, count);
        var (h,d) = n%2 == 1 ? (first,second) : (second,first);
        Console.WriteLine($"{(publish ? "Publish" : "Page")} {n} direct {d:F1} helper {h:F1} delta {h-d:F1}");
    }
}
CS
echo "$tmp"
dotnet run -c Release --project "$tmp/Probe.csproj"
```
