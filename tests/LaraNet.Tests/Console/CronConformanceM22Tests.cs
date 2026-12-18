using System.Globalization;
using System.Text;
using LaraNet.Core.Scheduling.Cron;
using Xunit;

namespace LaraNet.Tests.Console;

/// <summary>M22: the cron port against dragonmantank/cron-expression's own results (next and previous runs, isDue, validity).</summary>
public sealed class CronConformanceM22Tests
{
    [Fact]
    public void Run_dates_match_dragonmantank_in_every_zone()
    {
        var failures = new StringBuilder();
        var count = 0;
        foreach (var run in M22Recording.Laravel["cron"]!["runs"]!.AsArray())
        {
            var expression = CronExpression.Parse((string)run!["expression"]!);
            var zone = TimeZoneInfo.FindSystemTimeZoneById((string)run["zone"]!);
            var from = DateTimeOffset.Parse((string)run["from"]!, CultureInfo.InvariantCulture);
            void Check(string label, Func<DateTimeOffset> actual)
            {
                count++;
                var expected = (string)run[label]!;
                string got;
                try
                {
                    got = actual().ToString("yyyy-MM-dd'T'HH:mm:sszzz", CultureInfo.InvariantCulture);
                }
                catch (Exception e)
                {
                    got = "error: " + e.Message;
                }
                if (got != expected)
                    failures.AppendLine($"{run["expression"]} {run["zone"]} {run["from"]} {label}: expected {expected}, got {got}");
            }
            Check("next0", () => expression.GetNextRunDate(from, 0, false, zone));
            Check("next1", () => expression.GetNextRunDate(from, 1, false, zone));
            Check("next_current", () => expression.GetNextRunDate(from, 0, true, zone));
            Check("prev0", () => expression.GetPreviousRunDate(from, 0, false, zone));
            Check("prev_current", () => expression.GetPreviousRunDate(from, 0, true, zone));
            count++;
            if (expression.IsDue(from, zone) != (bool)run["due"]!)
                failures.AppendLine($"{run["expression"]} {run["zone"]} {run["from"]} due: expected {run["due"]}");
        }
        Assert.True(count > 9000, $"only {count} checks");
        Assert.True(failures.Length == 0, failures.ToString());
    }

    [Fact]
    public void Validity_matches_dragonmantank()
    {
        foreach (var item in M22Recording.Laravel["cron"]!["validity"]!.AsArray())
            Assert.True(CronExpression.IsValid((string)item!["expression"]!) == (bool)item["valid"]!, (string)item["expression"]!);
    }
}
