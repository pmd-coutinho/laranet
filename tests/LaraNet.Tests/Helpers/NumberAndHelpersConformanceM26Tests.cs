using System.Text.Json.Nodes;
using LaraNet.Core.Hosting;
using LaraNet.Core.Localization;
using LaraNet.Core.Support;
using LaraNet.Testing;
using LaraNet.Testing.Fakes;
using Xunit;

namespace LaraNet.Tests.Helpers;

[Collection("M26GlobalFakes")]
public sealed class NumberAndHelpersConformanceM26Tests
{
    private static readonly JsonObject Recorded = JsonNode.Parse(
        File.ReadAllText(Path.Combine(StrConformanceM26Tests.FindRepoRoot(), "conformance", "m26-laravel", "recorded", "laravel.json")))!.AsObject();

    [Fact]
    public void NumberMatchesEveryRecordedLocaleAndMethod()
    {
        var num = Recorded["number"]!.AsObject();
        var locales = num["locales"]!.AsObject();
        Assert.Contains("it", locales.Select(kv => kv.Key));
        Assert.Contains("nl", locales.Select(kv => kv.Key));

        foreach (var (loc, node) in locales)
        {
            var exp = node!.AsObject();
            Number.WithLocale(loc, () =>
            {
                Assert.Equal(exp["format_1000"]!.GetValue<string>(), Number.Format(1000));
                Assert.Equal(exp["format_dec"]!.GetValue<string>(), Number.Format(1234.5678, precision: 2));
                Assert.Equal(exp["format_max"]!.GetValue<string>(), Number.Format(1234.5, maxPrecision: 2));
                Assert.Equal(exp["format_neg_zero"]!.GetValue<string>(), Number.Format(-0.4, precision: 0));
                Assert.Equal(exp["percentage"]!.GetValue<string>(), Number.Percentage(12.5, precision: 1));
                Assert.Equal(exp["currency_usd"]!.GetValue<string>(), Number.Currency(1234.5, "USD"));
                Assert.Equal(exp["currency_eur"]!.GetValue<string>(), Number.Currency(1234.5, "EUR"));
                Assert.Equal(exp["currency_jpy"]!.GetValue<string>(), Number.Currency(1234, "JPY"));
                Assert.Equal(exp["fileSize_1024"]!.GetValue<string>(), Number.FileSize(1024, precision: 1));
                Assert.Equal(exp["forHumans_1000"]!.GetValue<string>(), Number.ForHumans(1000));
                Assert.Equal(exp["forHumans_1234567"]!.GetValue<string>(), Number.ForHumans(1234567, precision: 2));
                Assert.Equal(exp["abbreviate_1000"]!.GetValue<string>(), Number.Abbreviate(1000));
                Assert.Equal(exp["abbreviate_1234567"]!.GetValue<string>(), Number.Abbreviate(1234567, precision: 2));
                Assert.Equal(exp["ordinal_1"]!.GetValue<string>(), Number.Ordinal(1));
                Assert.Equal(exp["ordinal_2"]!.GetValue<string>(), Number.Ordinal(2));
                Assert.Equal(exp["ordinal_3"]!.GetValue<string>(), Number.Ordinal(3));
                Assert.Equal(exp["ordinal_11"]!.GetValue<string>(), Number.Ordinal(11));
                Assert.Equal(exp["spell_after"]!.GetValue<string>(), Number.Spell(10, after: 10));
                if (loc.StartsWith("en", StringComparison.Ordinal))
                {
                    Assert.Equal(exp["spell_42"]!.GetValue<string>(), Number.Spell(42));
                    Assert.Equal(exp["spellOrdinal_1"]!.GetValue<string>(), Number.SpellOrdinal(1));
                }
                return true;
            });
        }

        // Diff recorded clamp, pairs, trim
        var clampExp = num["clamp"]!.AsArray().Select(n => n!.GetValue<long>()).ToArray();
        Assert.Equal(clampExp, new[] { Number.Clamp(105L, 10L, 100L), Number.Clamp(5L, 10L, 100L), Number.Clamp(50L, 10L, 100L) });

        // Regression for m3: Pairs(to, by, start = 0, offset = 1) and negative by
        var pairsDefaultExp = num["pairs"]![0]!.AsArray().Select(a => (a![0]!.GetValue<long>(), a[1]!.GetValue<long>())).ToList();
        var pairsOffset0Exp = num["pairs"]![1]!.AsArray().Select(a => (a![0]!.GetValue<long>(), a[1]!.GetValue<long>())).ToList();
        Assert.Equal(pairsDefaultExp, Number.Pairs(25L, 10L));
        Assert.Equal(pairsDefaultExp, Number.Pairs(25L, 10L, 0L));
        Assert.Equal(pairsDefaultExp, Number.Pairs(25L, -10L));
        Assert.Equal(pairsOffset0Exp, Number.Pairs(25L, 10L, start: 0L, offset: 0L));
        Assert.Equal([(5L, 14L), (15L, 24L)], Number.Pairs(25L, 10L, start: 5L));

        var trimExp = num["trim"]!.AsArray().Select(n => n!.GetValue<double>()).ToArray();
        Assert.Equal(trimExp, new[] { Number.Trim(12.0), Number.Trim(12.340), Number.Trim(12.345) });
        Assert.Equal(42, Number.ParseInt("42", "en"));
        Assert.Equal(3.14, Number.ParseFloat("3.14", "en"));

        // Regression for m8: async-flow UseLocale/UseCurrency + app-wide SetDefaultLocale/SetDefaultCurrency
        Assert.Equal("en", Number.DefaultLocale());
        Assert.Equal("USD", Number.DefaultCurrency());
        Number.SetDefaultLocale("de");
        Number.SetDefaultCurrency("EUR");
        try
        {
            Assert.Equal("de", Number.DefaultLocale());
            Assert.Equal("EUR", Number.DefaultCurrency());
            Assert.Equal("fr", Number.WithLocale("fr", Number.DefaultLocale));
            Assert.Equal("JPY", Number.WithCurrency("JPY", Number.DefaultCurrency));
            Number.UseLocale("es");
            Number.UseCurrency("GBP");
            Assert.Equal("es", Number.DefaultLocale());
            Assert.Equal("GBP", Number.DefaultCurrency());
        }
        finally
        {
            Number.SetDefaultLocale("en");
            Number.SetDefaultCurrency("USD");
            Number.UseLocale("en");
            Number.UseCurrency("USD");
        }
    }

    [Fact]
    public async Task BenchmarkMeasuresSyncAsyncValuesAndFormattingDeterministically()
    {
        // Regression for M9: Benchmark helper with deterministic TimeProvider
        var clock = new SteppingTimeProvider(TimeSpan.FromMilliseconds(12.5));

        var single = Benchmark.Measure(() => clock.Advance(), iterations: 3, clock: clock);
        Assert.Equal(12.5, single, 6);

        var named = Benchmark.Measure(new Dictionary<string, Action>
        {
            ["fast"] = () => clock.Advance(TimeSpan.FromMilliseconds(2)),
            ["slow"] = () => clock.Advance(TimeSpan.FromMilliseconds(10)),
        }, iterations: 2, clock: clock);
        Assert.Equal(2.0, named["fast"], 6);
        Assert.Equal(10.0, named["slow"], 6);

        var list = Benchmark.Measure([() => clock.Advance(TimeSpan.FromMilliseconds(4))], iterations: 1, clock: clock);
        Assert.Single(list);
        Assert.Equal(4.0, list[0], 6);

        var (val, elapsed) = Benchmark.Value(() =>
        {
            clock.Advance(TimeSpan.FromMilliseconds(7.25));
            return "ok";
        }, clock: clock);
        Assert.Equal("ok", val);
        Assert.Equal(7.25, elapsed, 6);

        var asyncMs = await Benchmark.MeasureAsync(async () =>
        {
            await Task.Yield();
            clock.Advance(TimeSpan.FromMilliseconds(5));
        }, iterations: 2, clock: clock);
        Assert.Equal(5.0, asyncMs, 6);

        var (asyncVal, asyncValMs) = await Benchmark.ValueAsync(async () =>
        {
            await Task.Yield();
            clock.Advance(TimeSpan.FromMilliseconds(3.5));
            return 99;
        }, clock: clock);
        Assert.Equal(99, asyncVal);
        Assert.Equal(3.5, asyncValMs, 6);

        // Regression for N8: Laravel Benchmark::dd uses number_format($ms, 3).'ms'
        Assert.Equal("12.300ms", Benchmark.Format(12.3));
        Assert.Equal("1,234.568ms", Benchmark.Format(1234.5678));
        Assert.Equal("0.000ms", Benchmark.Format(0.0004));
    }

    [Fact]
    public void LotteryMatchesLaravelRecordingAndTestingSeams()
    {
        var lot = Recorded["lottery"]!.AsObject();
        Lottery.ForceResultWithSequence([true, false, true, false]);
        try
        {
            var actual = Enumerable.Range(0, 4)
                .Select(_ => Lottery.Odds(1, 2).Winner(() => "win").Loser(() => "lose").Choose())
                .ToArray();
            Assert.Equal(lot["seq"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray(), actual);
        }
        finally
        {
            Lottery.DetermineResultsNormally();
        }

        Lottery.AlwaysWin();
        try
        {
            Assert.Equal(lot["alwaysWin"]!.GetValue<string>(), Lottery.Odds(1, 1000).Winner(() => "W").Loser(() => "L").Choose());
        }
        finally
        {
            Lottery.DetermineResultsNormally();
        }

        Lottery.AlwaysLose();
        try
        {
            Assert.Equal(lot["alwaysLose"]!.GetValue<string>(), Lottery.Odds(1, 1).Winner(() => "W").Loser(() => "L").Choose());
        }
        finally
        {
            Lottery.DetermineResultsNormally();
        }

        Lottery.Fix([false, true]);
        try
        {
            Assert.Equal("L", Lottery.Odds(1, 2).Winner(() => "W").Loser(() => "L").Choose());
            Assert.Equal("W", Lottery.Odds(1, 2).Winner(() => "W").Loser(() => "L").Choose());
        }
        finally
        {
            Lottery.DetermineResultsNormally();
        }

        Lottery.SetResultFactory((_, _) => true);
        try
        {
            Assert.Equal("W", Lottery.Odds(1, 9999).Winner(() => "W").Loser(() => "L").Choose());
        }
        finally
        {
            Lottery.DetermineResultsNormally();
        }
    }

    [Fact]
    public async Task PipelineMatchesLaravelRecordingAndSupportsFluentAndAsyncBranches()
    {
        var pipe = Recorded["pipeline"]!.AsObject();
        var events = new List<string>();
        var result = Pipeline.Send(10)
            .Through(
                (passable, next) =>
                {
                    events.Add($"before1:{passable}");
                    var res = next(passable + 5);
                    events.Add($"after1:{res}");
                    return res;
                },
                (passable, next) =>
                {
                    events.Add($"before2:{passable}");
                    var res = next(passable * 2);
                    events.Add($"after2:{res}");
                    return res;
                })
            .Finally(passable => events.Add($"finally:{passable}"))
            .Then(passable =>
            {
                events.Add($"dest:{passable}");
                return passable + 1;
            });

        Assert.Equal(pipe["result"]!.GetValue<int>(), result);
        Assert.Equal(pipe["events"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray(), events);

        // ThenReturn, Pipe, When, Unless, and async pipeline
        var ret = Pipeline.Send(2)
            .Pipe((v, next) => next(v + 3))
            .When(true, p => p.Pipe((v, next) => next(v * 2)))
            .Unless(true, p => p.Pipe((v, next) => next(v + 100)))
            .ThenReturn();
        Assert.Equal(10, ret);

        var asyncResult = await Pipeline.SendAsync(3)
            .Through(async (v, next) => await next(v * 4))
            .ThenAsync(async v =>
            {
                await Task.Yield();
                return v + 1;
            });
        Assert.Equal(13, asyncResult);
    }

    [Fact]
    public async Task SleepFakeMatchesLaravelRecordingAndReachesAcrossAsyncHelpersAndTestApp()
    {
        var expectedUs = Recorded["sleep"]!["slept_microseconds"]!.AsArray().Select(n => n!.GetValue<long>()).ToArray();
        var recordedUs = new List<long>();
        using (var fake = SleepFake.Start())
        {
            fake.AssertNeverSlept();
            fake.AssertInsomniac();
            fake.WhenFakingSleep(d => recordedUs.Add((long)Math.Round(d.TotalMicroseconds)));

            Sleep.For(2).Seconds().And(500).Milliseconds().Run();
            Sleep.For(1).Minute().Run();
            Sleep.For(3).Milliseconds().And(250).Microseconds().Run();

            Assert.Equal(expectedUs, recordedUs);
            fake.AssertSleptTimes(3);
            fake.AssertSlept(TimeSpan.FromMinutes(1), times: 1);
            fake.AssertSequence(TimeSpan.FromMilliseconds(2500), TimeSpan.FromMinutes(1), TimeSpan.FromTicks(32_500));

            // Usleep, While, Then
            Sleep.Usleep(500);
            var loop = 0;
            Sleep.For(10).Milliseconds().While(() => ++loop <= 2);
            var thenVal = Sleep.For(5).Milliseconds().Then(() => "done");
            Assert.Equal("done", thenVal);
            fake.AssertSleptTimes(7);
        }

        // SleepFake.Fake(TestApplication) tracks and disposes with the app
        await using (var app = TestApplication.Create(new ApplicationBuilder()))
        {
            var appFake = SleepFake.Fake(app);
            Sleep.Seconds(5);
            appFake.AssertSlept(TimeSpan.FromSeconds(5), times: 1);
        }

        // Regression for N5: out-of-order disposal (A, B, dispose A, dispose B) must restore real Sleep
        var fakeA = SleepFake.Start();
        var fakeB = SleepFake.Start();
        fakeA.Dispose();
        fakeB.Dispose();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        Sleep.For(50).Milliseconds().Run();
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds >= 35, $"SleepFake stayed installed after out-of-order disposal (took {sw.ElapsedMilliseconds} ms)");
    }

    private sealed class SteppingTimeProvider(TimeSpan step) : TimeProvider
    {
        private long _ticks = TimeSpan.FromSeconds(1).Ticks;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _ticks;
        public void Advance() => _ticks += step.Ticks;
        public void Advance(TimeSpan delta) => _ticks += delta.Ticks;
    }
}
