using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace LaraNet.Core.Configuration;

/// <summary>A warning or an error about the configuration that does not stop the application (<see cref="Error"/> only says how serious it is).</summary>
public sealed record StartupNotice(bool Error, string Message);

/// <summary>A package's check for <see cref="StartupNotice"/>s, reported when the server or a console command starts and shown by <c>about</c>.</summary>
public sealed record StartupNoticeSource(string Section, Func<IServiceProvider, IEnumerable<StartupNotice>> Check);

/// <summary>Reports the registered <see cref="StartupNoticeSource"/>s.</summary>
public static class StartupNotices
{
    /// <summary>Every current notice.</summary>
    public static IReadOnlyList<StartupNotice> All(IServiceProvider services)
    {
        var all = new List<StartupNotice>();
        foreach (var source in services.GetServices<StartupNoticeSource>())
            all.AddRange(source.Check(services));
        return all;
    }

    /// <summary>Logs the notices (to the logger when there is one, else to standard error).</summary>
    public static void Report(IServiceProvider services, bool console)
    {
        var logger = console ? null : services.GetService<ILoggerFactory>()?.CreateLogger("LaraNet.Startup");
        foreach (var notice in All(services))
        {
            if (logger is not null)
                logger.Log(notice.Error ? LogLevel.Error : LogLevel.Warning, "{Message}", notice.Message);
            else
                System.Console.Error.WriteLine((notice.Error ? "ERROR " : "WARN  ") + notice.Message);
        }
    }
}
