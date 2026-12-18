using System.Globalization;
using LaraNet.Core.Http;
using LaraNet.Core.Web;
using Microsoft.Extensions.DependencyInjection;

namespace LaraNet.Storage;

/// <summary>DI registration for <c>LaraNet.Storage</c>.</summary>
public static class StorageServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="StorageOptions"/>, <see cref="StorageManager"/> and <see cref="IStorageManager"/>, the one
    /// handler that serves signed temporary URLs for every local disk with <see cref="LocalDiskOptions.Serve"/>
    /// (GET and HEAD, ahead of static files), and a static-file mount for each <see cref="StorageOptions.Links"/> entry. Served disks must
    /// have distinct, non-nested URL prefixes; overlapping prefixes throw here, when the application is configured.
    /// The served disks, their prefixes and their options instances are frozen here: a disk added to the options
    /// later, built by a custom driver or with the <see cref="LocalDisk"/> constructor, or a disk whose options were
    /// replaced, is not served and cannot sign storage URLs. Call it once: a second call throws.
    /// </summary>
    public static IServiceCollection AddStorage(this IServiceCollection services, Action<StorageOptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        // A second call would leave the first call's serve handler and registry live beside the second's options,
        // with prefixes never checked against each other: refuse it rather than serve from two configurations.
        foreach (var descriptor in services)
        {
            if (descriptor.ServiceType == typeof(StorageServeRegistry))
            {
                throw new InvalidOperationException(
                    "AddStorage(...) was already called on this service collection. Configure every disk in a single " +
                    "AddStorage(...) call; served disks and their URL prefixes are fixed by that call.");
            }
        }
        var options = new StorageOptions();
        configure?.Invoke(options);

        if (options.Disks.Count == 0)
            options.AddLocal("local");

        var served = StorageServing.ServedDisks(options);
        StorageServing.RejectCaseAliasedScopes(options);

        services.AddSingleton(options);
        // M22: storage:link and storage:unlink on the console.
        services.AddSingleton(StorageConsoleCommands.Link());
        services.AddSingleton(StorageConsoleCommands.Unlink());
        // Frozen here: only these disks, with these exact options instances, may sign URLs under these prefixes.
        services.AddSingleton(new StorageServeRegistry(served));
        services.AddSingleton<StorageManager>();
        services.AddSingleton<IStorageManager>(sp => sp.GetRequiredService<StorageManager>());
        if (served.Count > 0)
        {
            // Signed requests are answered before static files: a signed /storage URL names a served disk even when
            // public/storage (the public disk's link) has a file at the same path. Unsigned requests fall through.
            var handler = ServiceDescriptor.Singleton<IUnmatchedRequestHandler>(sp =>
                new StorageServeHandler(served, sp.GetService<TimeProvider>() ?? TimeProvider.System));
            var first = -1;
            for (var i = 0; i < services.Count && first < 0; i++)
            {
                if (services[i].ServiceType == typeof(IUnmatchedRequestHandler))
                    first = i;
            }
            if (first < 0)
                services.Add(handler);
            else
                services.Insert(first, handler);
        }
        foreach (var (link, target) in options.Links)
            services.AddSingleton(new StaticFileMount(link, target));
        return services;
    }
}

/// <summary>URL prefixes of served disks (Laravel's <c>serveFiles</c>: the path of the disk's URL, or <c>/storage</c>).</summary>
internal static class StorageServing
{
    /// <summary>The prefix a served disk answers under: ServeRoutePrefix, else the path of Url, else <c>/storage</c>.</summary>
    public static string PrefixFor(string disk, LocalDiskOptions options)
    {
        var prefix = options.ServeRoutePrefix;
        if (string.IsNullOrEmpty(prefix) && !string.IsNullOrEmpty(options.Url))
            prefix = Uri.TryCreate(options.Url, UriKind.Absolute, out var absolute) && absolute.Scheme is "http" or "https"
                ? absolute.AbsolutePath
                : options.Url;
        if (string.IsNullOrEmpty(prefix))
            prefix = "/storage";
        var trimmed = prefix.AsSpan().Trim('/');
        if (trimmed.Length == 0)
            throw new InvalidOperationException($"Storage disk [{disk}] cannot be served at the site root; set ServeRoutePrefix.");
        foreach (var range in trimmed.Split('/'))
        {
            var segment = trimmed[range];
            if (segment.Length == 0 || segment is "." or "..")
                throw new InvalidOperationException($"Storage disk [{disk}] serve prefix '{prefix}' may not contain empty, '.' or '..' segments.");
        }
        prefix = prefix.Length == trimmed.Length + 1 && prefix[0] == '/' ? prefix : string.Concat("/", trimmed);
        foreach (var c in prefix)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '/' or '-' or '_' or '.' or '~'))
                throw new InvalidOperationException($"Storage disk [{disk}] serve prefix '{prefix}' may contain only letters, digits, '-', '_', '.', '~' and '/'.");
        }
        return prefix;
    }

    /// <summary>
    /// Throws when two disks reach locations that differ only in letter case, or one reaches a case variant of the
    /// other's ancestor (<c>Tenant</c> and <c>tenant/a</c>). Each disk's location is its root (a local directory, or an
    /// S3 bucket and root) followed by its own <c>Prefix</c> and, for a scoped disk, its parent's location and its
    /// prefix. On a case-insensitive volume (macOS and Windows by default) such locations are one directory, so one
    /// tenant's disk would reach the other's files.
    /// </summary>
    public static void RejectCaseAliasedScopes(StorageOptions options)
    {
        var locations = new List<(string Name, string[] Segments)>();
        foreach (var name in options.Disks.Keys)
        {
            if (Location(options, name, 0) is { } segments)
                locations.Add((name, segments));
        }
        for (var i = 0; i < locations.Count; i++)
        {
            for (var j = i + 1; j < locations.Count; j++)
            {
                var (a, b) = (locations[i], locations[j]);
                var shared = Math.Min(a.Segments.Length, b.Segments.Length);
                var ignoringCase = a.Segments.AsSpan(0, shared).SequenceEqual(b.Segments.AsSpan(0, shared), StringComparer.OrdinalIgnoreCase);
                var exactly = a.Segments.AsSpan(0, shared).SequenceEqual(b.Segments.AsSpan(0, shared), StringComparer.Ordinal);
                if (ignoringCase && !exactly)
                {
                    throw new InvalidOperationException(
                        $"Storage disks [{a.Name}] ({string.Join('/', a.Segments)}) and [{b.Name}] ({string.Join('/', b.Segments)}) " +
                        "reach locations that differ only in letter case; on a case-insensitive volume they are the same directory.");
                }
            }
        }
    }

    /// <summary>A disk's location as segments: its root, then every prefix applied to it. Null for custom drivers and unknown or cyclic parents.</summary>
    private static string[]? Location(StorageOptions options, string name, int depth)
    {
        if (depth > 32 || !options.Disks.TryGetValue(name, out var disk))
            return null;
        string[]? root = disk switch
        {
            LocalDiskOptions local => Path.GetFullPath(local.Root).Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries),
            S3DiskOptions s3 => [$"s3:{s3.Endpoint}/{s3.Bucket}", .. Segments(s3.Root)],
            ScopedDiskOptions scoped => Location(options, scoped.Disk, depth + 1),
            _ => null,
        };
        return root is null ? null : [.. root, .. Segments(disk.Prefix)];
    }

    private static string[] Segments(string? prefix)
        => PathNormalizer.Normalize(prefix, allowEmpty: true) is { Length: > 0 } clean ? clean.Split('/') : [];

    /// <summary>The served disks and their prefixes; throws when two prefixes are equal or nested.</summary>
    public static IReadOnlyList<ServedDisk> ServedDisks(StorageOptions options)
    {
        var served = new List<ServedDisk>();
        foreach (var (name, disk) in options.Disks)
        {
            if (disk is LocalDiskOptions { Serve: true } local)
                served.Add(new ServedDisk(PrefixFor(name, local), name, local));
        }
        for (var i = 0; i < served.Count; i++)
        {
            for (var j = i + 1; j < served.Count; j++)
            {
                var (a, b) = (served[i].Prefix, served[j].Prefix);
                if (a == b || a.StartsWith(b + "/", StringComparison.Ordinal) || b.StartsWith(a + "/", StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"Served storage disks [{served[i].Disk}] ({a}) and [{served[j].Disk}] ({b}) have overlapping URL prefixes. " +
                        "Give each served disk its own ServeRoutePrefix.");
                }
            }
        }
        return served;
    }
}

/// <summary>
/// A disk registered as served in <c>AddStorage</c>: its prefix, computed once there, and the exact options instance it
/// was registered with. Only a disk holding this entry may sign storage URLs, and only under this prefix.
/// </summary>
internal sealed record ServedDisk(string Prefix, string Disk, LocalDiskOptions Options);

/// <summary>The served disks frozen by <c>AddStorage</c>; the handler routes by them and the manager hands them to disks.</summary>
internal sealed class StorageServeRegistry(IReadOnlyList<ServedDisk> served)
{
    public IReadOnlyList<ServedDisk> Served { get; } = served;

    /// <summary>The entry for <paramref name="name"/> when it was registered with exactly <paramref name="options"/>.</summary>
    public ServedDisk? Find(string name, LocalDiskOptions options)
    {
        foreach (var entry in Served)
        {
            if (entry.Disk == name && ReferenceEquals(entry.Options, options))
                return entry;
        }
        return null;
    }
}

/// <summary>
/// Laravel's <c>ServeFile</c> for every served local disk, on GET and HEAD. Each disk registered as served in
/// <c>AddStorage</c> owns a unique, non-overlapping URL prefix, and only that disk can sign under it, so the signed
/// prefix identifies the disk. A URL from before the signed <c>disk</c> parameter was dropped still verifies (its
/// <c>disk</c> value is covered by the signature) and is served by the prefix owner, whatever it names. A request under a served prefix that
/// carries a <c>signature</c> must carry exactly one future <c>expires</c> within the disk's maximum lifetime,
/// no <c>upload</c> flag, and a valid relative signature over the URL as sent; otherwise 403. The key is decoded
/// exactly once from the raw request target. Responses carry Laravel's sandbox CSP and no-store headers plus
/// nosniff, and active formats (HTML, SVG, XML, script) are sent as attachments. A request without a signature
/// is left to the next handler (static files, then 404), like Laravel in production.
/// </summary>
internal sealed class StorageServeHandler(IReadOnlyList<ServedDisk> served, TimeProvider time)
    : IUnmatchedRequestHandler
{
    private static readonly Response InvalidSignature = StorageResponseBuilder.Refusal("Invalid signature.", 403).Freeze();

    public async ValueTask<Response?> TryHandleAsync(Request request)
    {
        if (request.Method is not ("GET" or "HEAD"))
            return null;

        var target = WebRequests.PathInfoAndQuery(request);
        var question = target.IndexOf('?');
        var rawPath = question >= 0 ? target[..question] : target;

        ServedDisk? servedDisk = null;
        foreach (var entry in served)
        {
            if (rawPath.Length > entry.Prefix.Length && rawPath[entry.Prefix.Length] == '/' &&
                rawPath.StartsWith(entry.Prefix, StringComparison.Ordinal))
            {
                servedDisk = entry;
                break;
            }
        }
        if (servedDisk is null || request.QueryValues("signature").Count == 0)
            return null;

        var signer = request.Services.GetService<UrlSigner>();
        if (signer is null || !signer.HasCorrectSignature(request, absolute: false))
            return InvalidSignature;

        if (!ExpiresIsValid(request.QueryValues("expires"), servedDisk.Options.MaxTemporaryUrlLifetime))
            return InvalidSignature;
        if (request.QueryValues("upload").Count > 0)
            return InvalidSignature;

        string key;
        try
        {
            key = PathNormalizer.Normalize(Uri.UnescapeDataString(rawPath[(servedDisk.Prefix.Length + 1)..]));
        }
        catch (Exception ex) when (ex is StoragePathTraversalException or StorageKeyTooLongException)
        {
            return InvalidSignature;
        }

        var storage = request.Services.GetRequiredService<IStorageManager>();
        // Serve only the disk the prefix was registered for: one rebuilt from replaced options, or set over the name
        // with Set(), does not answer for the registered prefix.
        if (StorageManager.Unwrap(storage.Disk(servedDisk.Disk)) is not LocalDisk disk || !ReferenceEquals(disk.Serving.Registration, servedDisk))
            return StorageResponseBuilder.Refusal("File not found.", 404);

        var disposition = request.Query("download") is not null ? "attachment" : "inline";
        try
        {
            return await disk.BuildResponseAsync(key, null, null, disposition, sandboxed: true, request.Aborted).ConfigureAwait(false);
        }
        catch (StoragePathTraversalException)
        {
            return StorageResponseBuilder.Refusal("File not found.", 404);
        }
    }

    /// <summary>Exactly one value of 1–12 ASCII digits, in the future, and no further away than the lifetime allows.</summary>
    private bool ExpiresIsValid(Microsoft.Extensions.Primitives.StringValues values, TimeSpan maxLifetime)
    {
        if (values.Count != 1 || values[0] is not { Length: >= 1 and <= 12 } text)
            return false;
        foreach (var c in text)
        {
            if (!char.IsAsciiDigit(c))
                return false;
        }
        var expires = long.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
        var now = time.GetUtcNow().ToUnixTimeSeconds();
        return expires > now && expires - now <= (long)maxLifetime.TotalSeconds + 60;
    }
}
