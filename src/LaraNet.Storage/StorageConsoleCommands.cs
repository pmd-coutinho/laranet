using LaraNet.Core.Cli;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Storage;

/// <summary>
/// M22: <c>storage:link</c> and <c>storage:unlink</c> on the console. <c>AddStorage</c> registers them; they run
/// <see cref="StorageLinkCommand"/> with the configured links and report as Laravel's commands do.
/// </summary>
public static class StorageConsoleCommands
{
    /// <summary><c>storage:link {--relative} {--force}</c>.</summary>
    public static CommandDescriptor Link() => CommandDescriptor.Parse(
        "storage:link {--relative : Create the symbolic link using relative paths} {--force : Recreate existing symbolic links}",
        static _ => new LinkCommand(), "Create the symbolic links configured for the application");

    /// <summary><c>storage:unlink</c>.</summary>
    public static CommandDescriptor Unlink() => CommandDescriptor.Parse(
        "storage:unlink", static _ => new UnlinkCommand(), "Delete existing symbolic links configured for the application");

    private static void Report(Command command, IEnumerable<StorageLinkResult> results)
    {
        foreach (var result in results)
        {
            if (result.Message is null)
                continue;
            if (result.Created || result.Replaced)
                command.Components.Info(result.Message);
            else
                command.Components.Error(result.Message);
        }
    }

    private sealed class LinkCommand : Command
    {
        public override Task<int> HandleAsync()
        {
            Report(this, StorageLinkCommand.Run(Services.GetRequiredService<StorageOptions>(), Flag("relative"), Flag("force")));
            return Task.FromResult(Success);
        }
    }

    private sealed class UnlinkCommand : Command
    {
        public override Task<int> HandleAsync()
        {
            Report(this, StorageLinkCommand.Unlink(Services.GetRequiredService<StorageOptions>()));
            return Task.FromResult(Success);
        }
    }
}
