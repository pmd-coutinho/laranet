using System.Security.Cryptography;
using System.Text;

namespace LaraNet.Core.Web;

/// <summary>
/// M25: a store that can delete expired sessions, as Laravel's handlers do in <c>gc()</c>. <see cref="StartSession"/>
/// calls it on a share of requests (<see cref="WebOptions.SessionLotteryChances"/>, 2 in 100 by default).
/// </summary>
public interface ISessionGarbageCollector
{
    /// <summary>Deletes the sessions idle for longer than <paramref name="lifetime"/>; returns how many it deleted.</summary>
    ValueTask<int> CollectGarbageAsync(TimeSpan lifetime, CancellationToken ct);
}

/// <summary>
/// Laravel's <c>file</c> session driver (<c>FileSessionHandler</c>): one file per session, named by its ID, in a
/// directory (Laravel's <c>storage/framework/sessions</c>). The cookie carries only the encrypted ID.
/// </summary>
/// <remarks>
/// <para>Security: only an ID the framework issued (43 base64url characters) is ever turned into a path, and the path
/// is checked to be directly inside the directory, so a tampered ID cannot read or write another file. Files are
/// written to a temporary file and renamed over the old one (atomic on one file system; Laravel writes in place
/// under a lock), and created readable by the owner only on Unix.</para>
/// <para>As Laravel's, a session file older than the lifetime is not read, and garbage collection deletes files
/// whose last write is older than the lifetime. An update after another request deleted the session (logout,
/// regeneration) is refused, but the check and the rename are two steps, as with the cache store.</para>
/// </remarks>
public sealed class FileSessionStore : ISessionStore, ISessionGarbageCollector
{
    private const string TempPrefix = ".tmp-";
    private readonly TimeProvider _time;

    /// <param name="directory">Where session files live; created when missing.</param>
    /// <param name="lifetime">Laravel's <c>session.lifetime</c>: older files are not read and are collected.</param>
    /// <param name="time">The clock, for tests.</param>
    public FileSessionStore(string directory, TimeSpan lifetime, TimeProvider? time = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        if (lifetime <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(lifetime), "The session lifetime must be positive.");
        Directory = Path.GetFullPath(directory);
        Lifetime = lifetime;
        _time = time ?? TimeProvider.System;
        // A directory this creates is the owner's alone on Unix (0700), as the files in it are (0600). An existing
        // directory keeps its mode: the application may share it with a group on purpose.
        if (OperatingSystem.IsWindows())
            System.IO.Directory.CreateDirectory(Directory);
        else
            System.IO.Directory.CreateDirectory(Directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    /// <summary>The directory, as a full path.</summary>
    public string Directory { get; }

    /// <summary>How long an unchanged session file is kept.</summary>
    public TimeSpan Lifetime { get; }

    /// <summary>The file for <paramref name="id"/>, or null when the ID is not one the framework could have issued.</summary>
    internal string? PathOf(string id)
    {
        if (!Session.IsWellFormedId(id))
            return null;
        var path = Path.GetFullPath(Path.Combine(Directory, id));
        // Defence in depth: the ID's alphabet has no separator or dot, so this always holds.
        return string.Equals(Path.GetDirectoryName(path), Directory.TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal) ? path : null;
    }

    public async ValueTask<SessionState?> LoadAsync(string cookieValue, CancellationToken ct)
    {
        if (PathOf(cookieValue) is not { } path)
            return null;
        string json;
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.LastWriteTimeUtc < (_time.GetUtcNow() - Lifetime).UtcDateTime)
                return null;
            json = await File.ReadAllTextAsync(path, Encoding.UTF8, ct).ConfigureAwait(false);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
        // The file name is the ID; a payload naming another ID is corrupt, never a way to switch sessions.
        return SessionSerializer.Deserialize(json) is { } state && state.Id == cookieValue ? state : null;
    }

    public async ValueTask<string?> SaveAsync(SessionState state, DateTimeOffset expiresAt, bool exists, CancellationToken ct)
    {
        if (PathOf(state.Id) is not { } path)
            throw new InvalidOperationException("The session ID is not one the framework issued.");
        var present = File.Exists(path);
        if (exists && !present)
            return null;
        if (!exists && present)
            throw new InvalidOperationException("Session ID collision.");

        var temp = Path.Combine(Directory, TempPrefix + Session.NewId());
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Options = FileOptions.Asynchronous };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            await using (var stream = new FileStream(temp, options))
            {
                var bytes = Encoding.UTF8.GetBytes(SessionSerializer.Serialize(state));
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
                await stream.FlushAsync(ct).ConfigureAwait(false);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
        return state.Id;
    }

    public ValueTask DestroyAsync(string id, CancellationToken ct)
    {
        if (PathOf(id) is { } path)
            TryDelete(path);
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Laravel's <c>FileSessionHandler::gc</c>: deletes session files last written more than
    /// <paramref name="lifetime"/> ago, and abandoned temporary files. Other files in the directory are left alone.
    /// </summary>
    public ValueTask<int> CollectGarbageAsync(TimeSpan lifetime, CancellationToken ct)
    {
        var cutoff = (_time.GetUtcNow() - lifetime).UtcDateTime;
        var deleted = 0;
        foreach (var file in new DirectoryInfo(Directory).EnumerateFiles())
        {
            ct.ThrowIfCancellationRequested();
            var ours = Session.IsWellFormedId(file.Name) ||
                       (file.Name.StartsWith(TempPrefix, StringComparison.Ordinal) && Session.IsWellFormedId(file.Name[TempPrefix.Length..]));
            if (!ours)
                continue;
            try
            {
                if (file.LastWriteTimeUtc <= cutoff)
                {
                    file.Delete();
                    deleted++;
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
        return new(deleted);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Laravel's lottery: true for <paramref name="chances"/> in <paramref name="outOf"/> calls.</summary>
    internal static bool HitsLottery(int chances, int outOf)
        => outOf > 0 && chances > 0 && RandomNumberGenerator.GetInt32(1, outOf + 1) <= chances;
}

/// <summary>
/// M25: the shape of a session ID the framework issues (256 random bits, 43 base64url characters), for session
/// stores outside this assembly: a store looks up only IDs of this shape, so a tampered cookie never names another key
/// or path.
/// </summary>
public static class SessionIdFormat
{
    /// <summary>True for an ID of the framework's shape.</summary>
    public static bool IsWellFormed(string? id) => Session.IsWellFormedId(id);
}
