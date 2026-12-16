namespace LaraNet.Storage;

/// <summary>
/// Laravel's <c>Storage</c> facade / <c>FilesystemManager</c>. Manages named disks and forwards default-disk operations.
/// </summary>
public interface IStorageManager : IStorageDisk
{
    string DefaultDisk { get; set; }

    string DefaultCloudDisk { get; set; }

    /// <summary>Returns the named disk, or the default disk when <paramref name="name"/> is null.</summary>
    IStorageDisk Disk(string? name = null);

    /// <summary>Alias for <see cref="Disk"/>.</summary>
    IStorageDisk Drive(string? name = null) => Disk(name);

    /// <summary>Returns the default cloud disk (<see cref="DefaultCloudDisk"/>).</summary>
    IStorageDisk Cloud() => Disk(DefaultCloudDisk);

    /// <summary>Builds an on-demand disk from configuration without registering it.</summary>
    IStorageDisk Build(DiskOptions config);

    /// <summary>Builds an on-demand local disk rooted at <paramref name="root"/>.</summary>
    IStorageDisk Build(string root) => Build(new LocalDiskOptions { Root = root });

    /// <summary>Replaces or registers a resolved disk instance by name.</summary>
    IStorageManager Set(string name, IStorageDisk disk);

    /// <summary>Removes a cached disk instance so it will be rebuilt on next access.</summary>
    IStorageManager ForgetDisk(string name);

    /// <summary>Removes multiple cached disk instances.</summary>
    IStorageManager ForgetDisk(IEnumerable<string> names);

    /// <summary>Purges a cached disk instance (or the default disk when null).</summary>
    void Purge(string? name = null);
}
