using LaraNet.Core.Cli;
using LaraNet.Data.Cli;
using LaraNet.Data.Seeding;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace LaraNet.Tests.Console;

public sealed class NoticeSeeder : Seeder
{
    public override Task RunAsync(CancellationToken ct)
    {
        Notice("The Test User was not created in production.");
        return Task.CompletedTask;
    }
}

/// <summary>A seeder that skips work on purpose says so in <c>db:seed</c>'s own output, after its task line (a logger may reach no console).</summary>
public sealed class SeederNoticeTests
{
    [Fact]
    public async Task A_seeder_notice_is_printed_as_a_warning_after_the_task_line_and_not_repeated_by_the_next_run()
    {
        var services = new ServiceCollection();
        services.AddSeeder<NoticeSeeder>();
        services.AddSingleton(sp => new Artisan(sp, sp.GetServices<CommandDescriptor>()));
        await using var provider = services.BuildServiceProvider();
        var artisan = provider.GetRequiredService<Artisan>();

        for (var run = 0; run < 2; run++)
        {
            var output = ConsoleOutput.Buffered(width: 80);
            var code = await artisan.RunAsync(["db:seed", "NoticeSeeder", "--force"], output, new StringReader(""));
            var text = output.Fetch();
            Assert.True(code == 0, text);
            Assert.Contains("NoticeSeeder", text, StringComparison.Ordinal);
            Assert.True(text.IndexOf("DONE", StringComparison.Ordinal) < text.IndexOf("The Test User was not created in production.", StringComparison.Ordinal), text);
            Assert.Equal(1, text.Split("was not created in production").Length - 1);
        }
    }
}
