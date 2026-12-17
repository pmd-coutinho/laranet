# M20 · File storage: parity with Laravel 12

This table maps every public method of the following Laravel 12 pieces to its LaraNet equivalent, or says why it is left out:

- The `Storage` facade (`FilesystemManager`).
- `FilesystemAdapter` (local, public, S3, scoped and read-only disks).
- `UploadedFile` storage helpers (`FileHelpers` trait) and `Illuminate\Http\Testing\FileFactory`.
- `StorageLinkCommand` (`storage:link`).
- Mail storage attachments (`Mailable`, `Attachment`, `Message`).
- Testing fakes (`Storage::fake`, `Storage::persistentFake` and assertions).
- The `config/filesystems.php` options.

The Laravel source compared is `laravel/framework` v12.77.0 (`src/Illuminate/Filesystem`, `src/Illuminate/Http/UploadedFile.php`, `src/Illuminate/Http/Testing/FileFactory.php`, `src/Illuminate/Support/Facades/Storage.php`, `src/Illuminate/Foundation/Console/StorageLinkCommand.php`, `config/filesystems.php`), `league/flysystem` 3.x and Symfony HttpFoundation 7.4. The decision record is [2026-12-16-m20-storage.md](../decisions/2026-12-16-m20-storage.md). An independent adversarial review found 7 blockers, about 20 majors and about 12 minors in the first implementation. All are fixed or listed under [documented differences](#documented-differences), and every row below names a test method that exists.

Status words:

- **Same** behaves as Laravel's. The test named in the row proves it.
- **Different** exists but differs as described; each difference is in [documented differences](#documented-differences) with the test that pins it.
- **Extension** is a LaraNet addition that Laravel 12 does not have.
- **Left out** does not exist; the reason is given.

Test names are `Class.Method`, all in `tests/LaraNet.Tests/Storage/` unless another path is given. .NET naming applies throughout: methods are PascalCase, and I/O methods are `async` and end in `Async`.

Everything lives in the `LaraNet.Storage` package (`LaraNet.Storage`, `LaraNet.Storage.S3`). Testing fakes are in `LaraNet.Testing` (`LaraNet.Testing.Fakes`), form-request upload binding in `LaraNet.Core` and `LaraNet.Generators`, mail storage attachments in `LaraNet.Mail`, and the containment primitive in `LaraNet.Core` (`LaraNet.Core.IO.SecureRoot`, internal).

---

## Configuration (`config/filesystems.php`)

```csharp
services.AddStorage(storage =>
{
    storage.Default = "local";                                        // FILESYSTEM_DISK
    storage.DefaultCloud = "s3";                                      // FILESYSTEM_CLOUD
    storage.AddLocal("local", o =>
    {
        o.Root = "storage/app/private";
        o.Serve = true;
    });
    storage.AddPublic("public", o =>
    {
        o.Root = "storage/app/public";
        o.Url = "/storage";
    });
    storage.AddS3("s3", o =>
    {
        o.Key = "...";
        o.Secret = "...";
        o.Region = "us-east-1";
        o.Bucket = "my-bucket";
        o.Endpoint = "http://127.0.0.1:19700";
        o.UsePathStyleEndpoint = true;
    });
    storage.AddScoped("avatars", "s3", prefix: "avatars");
    storage.Links["public/storage"] = "storage/app/public";
});
```

| Laravel (`config/filesystems.php`) | LaraNet | Status | Test |
|---|---|---|---|
| `default`, `cloud` | `StorageOptions.Default` (`"local"`), `DefaultCloud` (`"s3"`) | Same | `LocalDiskM20Tests.StorageManager_Disk_Drive_Cloud_Build_Set_Purge_Extend` |
| `disks.*.driver = local` | `AddLocal(name, configure)` / `LocalDiskOptions` | Same | `LocalDiskM20Tests.Put_Get_Exists_Missing_Delete_And_ReadAndDelete` |
| `disks.public` | `AddPublic(name, configure)` (public visibility, `/storage` URL) | Same | `StorageConformanceM20Tests.PublicUrls_TemporaryUrls_Checksums_And_PrependAppend_MatchLaravelByteForByte` |
| `disks.*.driver = s3` | `AddS3(name, configure)` / `S3DiskOptions` | Same | `S3DiskMinioM20Tests.Crud_Copy_Move_Prepend_Append_Listings_And_Metadata`; the native proof builds it from options |
| `disks.*.driver = scoped` | `AddScoped(name, disk, prefix, configure)` | Same | `StorageScopesAndFakesM20Tests.Finding22_ScopeOverrides_ThrowAndVisibility_ButInheritsTheRest`, `StorageContainmentM20Tests.Finding03_EmptyOrNormalizedEmptyScopePrefix_IsRejected` |
| `disks.*.driver = ftp`, `sftp` | — | Left out | Third-party Flysystem adapters; register one with `StorageOptions.Extend(driver, factory)` |
| `disks.*.root` | `LocalDiskOptions.Root`, `S3DiskOptions.Root` (key prefix) | Same | `S3DiskMinioM20Tests.RootPrefix_And_Visibility_WorkOnMinio` |
| `disks.*.url` | `DiskOptions.Url` | Different (D8) | `StorageConformanceM20Tests.PublicUrls_TemporaryUrls_Checksums_And_PrependAppend_MatchLaravelByteForByte`, `S3ReviewM20Tests.Finding21_Urls_UseTheEndpointAndEncodeKeys` |
| `disks.*.visibility` | `DiskOptions.Visibility` | Same | `LocalDiskM20Tests.Visibility_MapsToUnixPermissions_And_RetainVisibilityOnCopy` |
| `disks.*.directory_visibility`, `permissions` | `LocalDiskOptions.DirectoryVisibility`, `Permissions` | Different (D9) | `StorageBehaviourM20Tests.Finding29_LiteralModes_AndExactVisibilityMapping`, `StorageContainmentM20Tests.Finding13_NewFilesAndDirectories_GetTheConfiguredModes` |
| `disks.*.serve` | `LocalDiskOptions.Serve`, `ServeRoutePrefix`, `MaxTemporaryUrlLifetime` | Different (D2, D3) | `StorageServingM20Tests.Finding09_DiskWithServeFalse_IsNeverServed`, `StorageServingM20Tests.Finding05_OverlappingServePrefixes_AreRejected` |
| `disks.*.throw` | `DiskOptions.Throw` (default `false`) | Same | `LocalDiskM20Tests.ThrowOption_ControlsMissingFileBehavior`, `StorageBehaviourM20Tests.Finding29_MissingMetadata_ThrowsEvenWhenSilent_MimeAndChecksumReturnNull` |
| `disks.*.report` | `DiskOptions.Report` (logs to `ILogger`) | Same | `StorageBehaviourM20Tests.Finding29_MissingRead_IsReported` |
| `disks.*.read-only` | `DiskOptions.ReadOnly` | Same | `ScopedAndReadOnlyDiskM20Tests.ReadOnlyDisk_AllowsReads_AndBlocksAllWrites` |
| `disks.*.prefix` | `DiskOptions.Prefix` | Same | `ScopedAndReadOnlyDiskM20Tests.ScopedDisk_PrefixesOperations_UnscopesListings_AndBlocksEscape` |
| `disks.*.retain_visibility` | `DiskOptions.RetainVisibility` | Same | `LocalDiskM20Tests.Visibility_MapsToUnixPermissions_And_RetainVisibilityOnCopy` |
| `disks.s3.key`, `secret`, `token`, `region`, `bucket` | `S3DiskOptions.Key`, `Secret`, `Token`, `Region`, `Bucket` | Same | `S3ReviewM20Tests.Finding21_Urls_UseTheEndpointAndEncodeKeys` |
| `disks.s3.endpoint`, `use_path_style_endpoint` | `S3DiskOptions.Endpoint`, `UsePathStyleEndpoint` | Same | `S3ReviewM20Tests.Finding21_Urls_UseTheEndpointAndEncodeKeys` (path and virtual style, endpoint base path) |
| `disks.s3.temporary_url` | `S3DiskOptions.TemporaryUrl` | Different (D7) | `S3ReviewM20Tests.Finding21_TemporaryUrlBase_IsSignedForTheFinalHost` |
| `disks.s3.options` | `S3DiskOptions.DefaultHeaders` | Different | A typed dictionary of default S3 headers and metadata instead of the untyped SDK array |
| `ObjectUploader` `mup_threshold` (16 MiB, multipart when a known size is `>=` it; an unknown size decided by one 5 MiB part), `concurrency` (3) | `S3DiskOptions.MultipartThresholdBytes` (16 MiB), `MultipartConcurrency` (3), same rules (`ObjectUploader::requiresMultipart`) | Same | `S3MultipartParityTests.Threshold_MatchesObjectUploaderRequiresMultipart`, `S3MultipartUploadTests.Options_DefaultsMatchLaravelAndAwsPhpSdk_AndValidationRejectsInvalidValues`, `S3MultipartUploadTests.RoundTrips_AcrossDefaultThreshold_SeekableAndUnknownLength_VerifySha256` |
| `MultipartUploader::createPart` copies `params` onto each `UploadPart` | SSE-C, `x-amz-request-payer` and `x-amz-expected-bucket-owner` headers are sent on every part | Same | `S3MultipartParityTests.SseC_AndOtherPerRequestHeaders_ReachEveryUploadPart` |
| — | `S3DiskOptions.MultipartMaxBufferedBytes` (64 MiB): caps the pooled part buffers one upload holds | Extension | `S3MultipartParityTests.ByteBudget_GrowingParts_NeverExceedsTheBudget_AndKeepsOnePartInFlight`; PHP reads seekable parts lazily and buffers others in `php://temp` |
| canned ACLs (`visibility` on S3) | `S3DiskOptions.UseAcls` (default `false`) | Different (D6) | `S3ReviewM20Tests.Finding20_AclsAreOptIn_AndUnsupportedPublicOperationsSurface` |
| `links` | `StorageOptions.Links` | Same | `StorageIntegrationM20Tests.StorageLinkCommand_Creates_Relative_ForceReplaces_And_Unlinks` |

---

## `Storage` facade (`FilesystemManager`)

`AddStorage(...)` registers `IStorageManager`. It exposes named disks and forwards every `IStorageDisk` operation to the default disk.

| Laravel (`Storage` / `FilesystemManager`) | LaraNet (`IStorageManager`) | Status | Test |
|---|---|---|---|
| `disk($name = null)`, `drive($name = null)`, `cloud()` | `Disk(name)`, `Drive(name)`, `Cloud()` | Same | `LocalDiskM20Tests.StorageManager_Disk_Drive_Cloud_Build_Set_Purge_Extend` |
| `build($config)` | `Build(DiskOptions config)` / `Build(string root)` | Same | `LocalDiskM20Tests.StorageManager_Disk_Drive_Cloud_Build_Set_Purge_Extend` |
| `set($name, $disk)` | `Set(name, disk)`; cached scopes follow the new disk | Same | `StorageScopesAndFakesM20Tests.Finding22_35_CachedScope_FollowsTheParentThroughFakeSetAndPurge` |
| `getDefaultDriver()`, `getDefaultCloudDriver()` | `DefaultDisk`, `DefaultCloudDisk` | Same | `LocalDiskM20Tests.StorageManager_Disk_Drive_Cloud_Build_Set_Purge_Extend` |
| `forgetDisk($disk)`, `purge($name = null)` | `ForgetDisk(...)`, `Purge(name)`; disposes disks (and SDK clients) it created | Same | `StorageScopesAndFakesM20Tests.Finding22_Purge_DisposesCreatedDisks_AndWrappersAreDisposable` |
| `extend($driver, $callback)` | `StorageOptions.Extend(driver, factory)` | Different | Registered at configuration time, as in M13, M16 and M18 |
| `createLocalDriver`, `createS3Driver`, `createScopedDriver` | Internal; reached through `Disk` and `Build` | Different | `Build(LocalDiskOptions / S3DiskOptions / ScopedDiskOptions)` |
| `createScopedDriver` empty prefix | Refused, as Laravel's `FilesystemManager.php:314–320` | Same | `StorageContainmentM20Tests.Finding03_EmptyOrNormalizedEmptyScopePrefix_IsRejected` |
| `fake($disk = null, $config = [])`, `persistentFake(...)` | `Storage.Fake(app, disk, configure)`, `Storage.PersistentFake(...)` (`LaraNet.Testing`) | Different (D12) | `StorageScopesAndFakesM20Tests.Finding35_FakesUnwindOnlyTheLiveOverride`, `StorageScopesAndFakesM20Tests.Finding35_PersistentRoots_AreCollisionResistant_AndOwned` |
| `setApplication($app)` | — | Left out | Dependencies come from DI |
| `macro`, `mixin`, `hasMacro`, `flushMacros` | — | Left out | Use C# extension methods |
| `serveUsing($callback)` | — | Left out | Serving is the fixed signed handler; a custom route can call `ServeAsync` |

---

## `FilesystemAdapter` (`IStorageDisk`)

| Laravel (`FilesystemAdapter`) | LaraNet (`IStorageDisk`) | Status | Test |
|---|---|---|---|
| `exists`, `missing`, `fileExists`, `fileMissing`, `directoryExists`, `directoryMissing` | `ExistsAsync`, `MissingAsync`, `FileExistsAsync`, `FileMissingAsync`, `DirectoryExistsAsync`, `DirectoryMissingAsync` | Same | `LocalDiskM20Tests.Put_Get_Exists_Missing_Delete_And_ReadAndDelete`, `S3ReviewM20Tests.Finding31_DirectoryMarkers_AndPagination` |
| `path($path)` | `Path(path)` | Same | `LocalDiskM20Tests.Put_Get_Exists_Missing_Delete_And_ReadAndDelete` |
| `get($path)` | `GetAsync` → `byte[]?`, `GetStringAsync` → `string?` | Different | C# separates bytes from UTF-8 text; whole-object APIs (D11). `LocalDiskM20Tests.Put_Get_Exists_Missing_Delete_And_ReadAndDelete` |
| `json($path, $flags = 0)` | `JsonAsync<T>(path, JsonTypeInfo<T>)`, `JsonAsync(path)` → `JsonDocument?` | Different | AOT-safe source-generated overload; System.Text.Json depth 64, PHP 512. `LocalDiskM20Tests.JsonAsync_ReadsSourceGeneratedTypeAndJsonDocument` |
| `response($path, $name, $headers, $disposition)` | `ResponseAsync(...)` | Different (D4, D5) | `StorageResponsesAndUrlsM20Tests.Response_Download_Conditional_And_Rfc9110_Ranges`, `StorageServingM20Tests.Finding11_CallerValidators_AreTheOnesCompared` |
| `download($path, $name, $headers)` | `DownloadAsync(...)` | Same | `StorageResponsesAndUrlsM20Tests.Response_Download_Conditional_And_Rfc9110_Ranges` |
| `serve($request, $path, ...)` (`ServeFile`) | Signed handler for disks with `Serve = true`; `ServeAsync(...)` | Different (D1–D5) | `StorageServingM20Tests.Finding08_SignedResponses_AreSandboxed_Uncached_AndActiveTypesDownload`, `StorageResponsesAndUrlsM20Tests.LocalSignedTemporaryUrl_ServesSingleAndNestedPaths_AndSupportsDownloadQuery` |
| `put($path, $contents, $options)` | `PutAsync(path, byte[] / string / Stream / IFormFile / ValidationFile, options)` | Same | `LocalDiskM20Tests.Put_Get_Exists_Missing_Delete_And_ReadAndDelete`, `StorageBehaviourM20Tests.Finding28_SeekableStreams_AreRewound`, `S3ReviewM20Tests.Finding28_SeekableStreams_AreRewound` |
| `putFile($path, $file, $options)` | `PutFileAsync(path, IFormFile / ValidationFile / FileInfo, options)` | Same | `StorageBehaviourM20Tests.Finding27_HashName_IsCachedPerFile_AndUsesTheContentExtension`, `StorageStreamingStoresM20Tests.Finding16_ValidationFileStore_OnTheLocalDisk_StreamsInsteadOfBuffering` |
| `putFileAs($path, $file, $name, $options)` | `PutFileAsAsync(path, file, name, options)` | Same | `StorageStreamingStoresM20Tests.Finding16_ValidationFileStore_OnS3_UsesMultipartWithBoundedMemory`, `StorageStreamingStoresM20Tests.Finding16_FailedValidationFile_IsNeverStoredAsAnEmptyFile` |
| `getVisibility`, `setVisibility` | `GetVisibilityAsync`, `SetVisibilityAsync` | Different (D6, D9) | `StorageBehaviourM20Tests.Finding29_LiteralModes_AndExactVisibilityMapping`, `S3ReviewM20Tests.Finding20_AclsAreOptIn_AndUnsupportedPublicOperationsSurface` |
| `prepend`, `append` (`PHP_EOL` default) | `PrependAsync`, `AppendAsync` (`"\n"` default); byte for byte, atomic | Same | `StorageBehaviourM20Tests.Finding17_AppendAndPrepend_PreserveBytes`, `StorageBehaviourM20Tests.Finding17_ConcurrentAppends_LoseNoUpdates`, `S3ReviewM20Tests.Finding17_S3Append_FailsRatherThanOverwriteAConcurrentWrite` |
| `delete($paths)` | `DeleteAsync(path)`, `DeleteAsync(paths)`; S3 `DeleteErrors` surface | Same | `LocalDiskM20Tests.Prepend_Append_Copy_Move_And_DeleteMultiple` |
| `copy`, `move` | `CopyAsync`, `MoveAsync`; S3 multipart copy above 5 GiB | Same | `LocalDiskM20Tests.Prepend_Append_Copy_Move_And_DeleteMultiple`, `S3ReviewM20Tests.Finding23_LargeCopies_UseMultipartCopy` |
| `size`, `lastModified`, `mimeType` | `SizeAsync`, `LastModifiedAsync` (Unix seconds), `MimeTypeAsync` | Same | `StorageBehaviourM20Tests.Finding29_MissingMetadata_ThrowsEvenWhenSilent_MimeAndChecksumReturnNull`, `StorageConformanceM20Tests.MimeTypes_MatchLaravelRecording` |
| `checksum($path, $options)` | `ChecksumAsync(path, algorithm)`; S3 default is the ETag, as Flysystem | Same | `StorageBehaviourM20Tests.Finding30_Checksums_MatchPhpHash`, `StorageBehaviourM20Tests.Finding30_DefaultIsMd5_AndUnknownAlgorithmsAreRefused`, `S3ReviewM20Tests.Finding30_S3Checksum_DefaultsToTheETag` |
| `readStream($path)` | `ReadStreamAsync(path)` | Same | `StorageStreamingM20Tests.LocalDisk_Streams32MiB_WithoutBufferingWholeFile`, `StorageStreamingStoresM20Tests.Finding16_S3ReadPaths_StreamTheObject` |
| `writeStream($path, $resource, $options)` | `WriteStreamAsync(path, Stream, options)`; atomic on local; on S3, one `PutObject` below 16 MiB (below 5 MiB for an unknown length) and concurrent multipart from there, as `ObjectUploader` | Same | `StorageStreamingM20Tests.S3Disk_Streams12MiBMultipartUpload_AndStreamsReadBack_AgainstMinio`, `S3MultipartUploadTests.RoundTrips_AcrossDefaultThreshold_SeekableAndUnknownLength_VerifySha256`, `StorageContainmentM20Tests.Finding13_FailedWrite_LeavesNoPartialFile_AndKeepsTheOldObject` |
| `url($path)` | `Url(path)` | Different (D8) | `StorageConformanceM20Tests.PublicUrls_TemporaryUrls_Checksums_And_PrependAppend_MatchLaravelByteForByte`, `S3ReviewM20Tests.Finding21_Urls_UseTheEndpointAndEncodeKeys` |
| `providesTemporaryUrls()` | `ProvidesTemporaryUrls` | Same | `StorageServingM20Tests.Finding09_DiskWithServeFalse_IsNeverServed` |
| `temporaryUrl($path, $expiration, $options)` | `TemporaryUrl(path, expiration, options)` | Different (D2, D3) | `StorageServingM20Tests.Finding09_ExpiredOrZeroExpiry_IsRefused_AndAccessNeedsOneValidExpiry`, `S3ReviewM20Tests.Finding19_ExpiryOutsideSigV4Bounds_IsRefused` |
| `temporaryUploadUrl($path, $expiration, $options)` | `TemporaryUploadUrl(...)`; S3 binds length and type | Different (D10) | `S3ReviewM20Tests.Finding18_UploadUrl_BindsContentLengthAndType`, `StorageStreamingStoresM20Tests.Finding26_LocalUploadUrls_AreLeftOut_UnlessACallbackBuildsThem` |
| `providesTemporaryUploadUrls()` | — | Left out (D10) | Callers try `TemporaryUploadUrl` |
| `buildTemporaryUrlsUsing`, `buildTemporaryUploadUrlsUsing` | `BuildTemporaryUrlsUsing`, `BuildTemporaryUploadUrlsUsing`; a scope's callback stays on the scope | Same | `StorageScopesAndFakesM20Tests.Finding22_ScopeCallbacks_DoNotLeakIntoTheParent`, `StorageStreamingStoresM20Tests.Finding26_LocalUploadUrls_AreLeftOut_UnlessACallbackBuildsThem` |
| `files`, `allFiles`, `directories`, `allDirectories` | `FilesAsync`, `AllFilesAsync`, `DirectoriesAsync`, `AllDirectoriesAsync` | Different (D13) | `StorageBehaviourM20Tests.Finding31_Listings_IncludeDotfiles_AndAreSorted`, `S3ReviewM20Tests.Finding31_DirectoryMarkers_AndPagination` |
| `makeDirectory`, `deleteDirectory` | `MakeDirectoryAsync` (S3 writes a `dir/` marker, as Flysystem), `DeleteDirectoryAsync` | Same | `LocalDiskM20Tests.Directories_Files_AllFiles_AllDirectories_MakeAndDeleteDirectory`, `S3ReviewM20Tests.Finding31_DirectoryMarkers_AndPagination` |
| `getDriver()`, `getAdapter()`, `getClient()` | — | Left out | No Flysystem layer; an S3 disk takes an `IAmazonS3` in its constructor |
| `getConfig()` | `Options` | Different | Typed `DiskOptions` |
| `throwsExceptions()` (protected in PHP) | `ThrowsExceptions` | Extension | Public reflection of `DiskOptions.Throw` |
| — | `ReadAndDeleteAsync(path)` | Extension | Not in Laravel 12.77.0. `LocalDiskM20Tests.Put_Get_Exists_Missing_Delete_And_ReadAndDelete` |

---

## `UploadedFile` storage methods and form requests

These are extension methods on `IFormFile` and `ValidationFile` in `LaraNet.Storage`. `LaraNet.Generators` and `LaraNet.Core` bind those types as form-request members.

| Laravel (`UploadedFile` / `FileHelpers`) | LaraNet | Status | Test |
|---|---|---|---|
| `store($path, $options)`, `storeAs($path, $name, $options)` | `StoreAsync(storage, path, disk, options)`, `StoreAsAsync(storage, path, name, disk, options)` and `StoreAsAsync(storage, name)` | Same | `StorageBehaviourM20Tests.Finding27_HashName_IsCachedPerFile_AndUsesTheContentExtension` |
| `storePublicly`, `storePubliclyAs` | `StorePubliclyAsync`, `StorePubliclyAsAsync` (keep other write options) | Same | `StorageIntegrationM20Tests.FormRequest_WithIFormFile_BindsAndValidatesWithM15Rules` |
| `hashName($path = null)` | `HashName(path)`: 40 random characters cached per file, extension from content (`.bin` for unknown bytes) | Same | `StorageBehaviourM20Tests.Finding27_HashName_IsCachedPerFile_AndUsesTheContentExtension`, `StorageBehaviourM20Tests.Finding27_ExtensionComesFromContent_AsPhpGuessesIt`, `StorageConformanceM20Tests.HashNames_MatchLaravelFormatAndExtensions` |
| `$request->file('avatar')` in a `FormRequest` | `IFormFile` or `ValidationFile` member of an `IFormRequest` | Same (names parsed as PHP parses them, compared case-sensitively; a repeated `avatar` keeps the last file; `avatar[]` is "The avatar field must be a file.") | `StorageFormBindingM20Tests.Finding34_MixedValidationFileAndIFormFile_Bind`, `StorageFormBindingM20Tests.Finding34_DuplicateScalar_MissingFile_AndNonImage_Are422`, `StorageFormBindingM20Tests.Finding34_FileAboveTheConfiguredCap_Is413`, `StorageFormFileKeysM20Tests.SingleFile_FollowsPhp`, `StorageFormFileKeysM20Tests.R1_NoNextIntegerKey_Is422NamingThePart`, `StorageFormFileKeysM20Tests.R2_NestedNameForASingleFile_Is422`, `StorageFormFileKeysM20Tests.R3_WhitespaceBeforeAnIndex_IsDroppedAsPhpDoes`, `StorageFormFileKeysM20Tests.R3_MalformedNames_Are422NamingThePart` |
| `$request->file('photos')` (arrays) | `IFormFile[]`, `List<IFormFile>`, `IList<T>`, `ICollection<T>`, `IReadOnlyList<T>`, `IReadOnlyCollection<T>`, `IEnumerable<T>`, `IFormFileCollection`, and `ValidationFile` equivalents, bound from `photos[]` and `photos[k]` in PHP's array order, with PHP's keys in `photos.*` errors | Different (D18) | `StorageFormFileKeysM20Tests` (F1, F2, wildcard error keys, single files), `StorageFormBindingM20Tests.FileArrays_BindBracketKeys_PreserveOrder_AndValidateWildcards`, `StorageFormBindingM20Tests.FileLists_AndReadOnlyLists_BindAndRespectMaxFileBytesCap`; unsupported member types report LN300 (`Finding34_UnsupportedFileCollections_AreReportedAsLN300`) |
| `UploadedFile::fake()->create($name, $kb, $mime)` | `UploadedFileFake.Create(...)`: reports the size without allocating it | Same | `StorageScopesAndFakesM20Tests.Finding36_Create_ReportsTheSizeWithoutAllocatingIt` |
| `UploadedFile::fake()->createWithContent($name, $content)` | `UploadedFileFake.CreateWithContent(...)` | Same | `StorageIntegrationM20Tests.StorageFake_And_PersistentFake_AssertionsAndCleanup` |
| `UploadedFile::fake()->image($name, $w, $h)` | `UploadedFileFake.Image(...)`: PNG, JPEG, GIF, BMP, WebP or WBMP by extension | Same | `StorageScopesAndFakesM20Tests.Finding36_FakeImages_MatchTheirExtension` |

---

## `storage:link`

| Laravel (`StorageLinkCommand`) | LaraNet (`StorageLinkCommand`) | Status | Test |
|---|---|---|---|
| `storage:link`, `--relative`, `--force` | `StorageLinkCommand.Run(options, relative, force)` / `TryRunCli` | Same | `StorageIntegrationM20Tests.StorageLinkCommand_Creates_Relative_ForceReplaces_And_Unlinks` |
| Ancestors of the link | Opened by handle without following links; a link in an ancestor is refused | Different (D5) | `StorageContainmentM20Tests.Finding04_StorageLink_RefusesSymlinkedAncestors` |
| `storage:unlink` | `StorageLinkCommand.Unlink(options)` | Same | `StorageIntegrationM20Tests.StorageLinkCommand_Creates_Relative_ForceReplaces_And_Unlinks` |
| Serving `public/storage` | `AddStorage` mounts each configured link on the static handler; only that link is followed | Different (D5) | `StorageContainmentM20Tests.Finding04_StaticFiles_FollowOnlyTheStorageMount`, `PublishingCoverSampleM20Tests.Finding14_15_CoverUpload_IsAuthorOnly_ContentNamed_AndItsUrlWorksAnonymously` |

---

## Mail integration (M18)

| Laravel (`Mailable` / `Attachment` / `Message`) | LaraNet (`LaraNet.Mail`) | Status | Test |
|---|---|---|---|
| `attachFromStorage`, `attachFromStorageDisk` | `AttachFromStorage(path, name, mime)`, `AttachFromStorageDisk(disk, path, name, mime)` | Different (D11) | `StorageIntegrationM20Tests.MailIntegration_AttachFromStorage_And_AttachmentFromStorageDisk` |
| Queued fluent storage attachments | Travel as versioned storage references (`v=1`, kind, disk, path) and are read through the disk on the worker | Same | `StorageMailQueueM20Tests.Finding07_QueuedStorageAttachment_IsReadFromTheDisk_OnTheWorker`, `StorageMailQueueM20Tests.Finding07_Payload_IsAVersionedStorageReference`, `StorageMailQueueM20Tests.Finding07_ReplacedBytesAreSent_AndAMissingFileFailsTheJob`, `StorageMailQueueM20Tests.Finding07_PathRejectedByTheDisk_FailsTheJob` |
| Payloads from before the versioned kind | Fail clearly; dispatch again | Different | `StorageMailQueueM20Tests.Finding07_OldPayloadWithoutAKind_FailsClearly`, `StorageMailQueueM20Tests.Finding07_FileAndDataAttachmentsStillTravel_UnknownKindsAreRefused` |
| `hasAttachmentFromStorage`, `hasAttachmentFromStorageDisk` | Exact disk, path, effective name and MIME over the fluent list | Same | `StorageMailQueueM20Tests.Finding37_StorageAssertions_CompareExactly` |
| `hasAttachment(Attachment)` | `HasAttachment(Attachment)` | Same | `StorageIntegrationM20Tests.MailIntegration_AttachFromStorage_And_AttachmentFromStorageDisk` |
| `Attachment::fromStorage`, `fromStorageDisk` | `Attachment.FromStorage(path)`, `FromStorageDisk(disk, path)` | Same | `StorageIntegrationM20Tests.MailIntegration_AttachFromStorage_And_AttachmentFromStorageDisk` |
| — | `Message.AttachFromStorage`, `Message.AttachFromStorageDisk` | Extension | Laravel 12's `Message` has no storage helpers. `StorageMailQueueM20Tests.Finding37_MessageStorageHelpers_ReadThroughTheDisk` |

---

## Testing fakes (M19)

| Laravel | LaraNet (`LaraNet.Testing`) | Status | Test |
|---|---|---|---|
| `Storage::fake` | `Storage.Fake(app, disk, configure)`: owned root, keeps `throw`, URL builders | Different (D12) | `StorageScopesAndFakesM20Tests.Finding36_Fake_HasUrlBuilders_AndKeepsThrow`, `StorageScopesAndFakesM20Tests.Finding35_FakesUnwindOnlyTheLiveOverride` |
| `Storage::persistentFake` | `Storage.PersistentFake(...)` | Same | `StorageScopesAndFakesM20Tests.Finding35_PersistentRoots_AreCollisionResistant_AndOwned` |
| `assertExists`, `assertMissing`, `assertCount` | `AssertExists`, `AssertMissing`, `AssertCount` | Same | `StorageIntegrationM20Tests.StorageFake_And_PersistentFake_AssertionsAndCleanup` |
| `assertDirectoryEmpty` | `AssertDirectoryEmpty`: files only, as Laravel's `allFiles` check | Same | `StorageScopesAndFakesM20Tests.Finding36_AssertDirectoryEmpty_IgnoresEmptySubdirectories` |

---

## Documented differences

Each difference has a reason and a test that pins the behaviour.

| # | Difference | Reason | Test |
|---|---|---|---|
| D1 | **Links inside a disk are never followed.** Every local operation opens relative to a root handle (`openat2` with `RESOLVE_BENEATH \| RESOLVE_NO_SYMLINKS`, or an `O_NOFOLLOW` walk). A path that reaches a link throws `StoragePathTraversalException`, listings skip links, and deleting a link fails. Laravel follows links that stay inside the root. The static mount (`public/storage`) is bound to its configured directory when first used; a link that is removed or re-pointed gets 404 until restart. Responses reopen the file when written and fail if it is no longer the same file. The native bindings are 64-bit only; Windows, 32-bit processes and other architectures use a path-based fallback that fails closed on links but is not race-free. | Lexical checks cannot stop link chains, swapped roots or sibling scopes (blockers 1–3). One rule is simpler to audit than "links inside are fine". | `SecureRootM20Tests.LinksAreNeverFollowed_OnEitherResolutionPath`, `SecureRootM20Tests.TheDiskFailsClosed_OnEitherResolutionPath`, `StorageContainmentM20Tests.Finding01_InternalSymlinks_AreNotFollowed_AndListingSkipsThem`, `StorageContainmentM20Tests.Finding03_ScopedDisk_CannotReachSiblingsThroughLinks`, `StorageVerificationM20Tests.N1_StaticMount_StaysBoundToItsConfiguredDirectory`, `StorageVerificationM20Tests.N5_FileReplacedBeforeTheResponseIsWritten_FailsInsteadOfSendingOtherBytes`, `StorageVerificationM20Tests.N6_NativeBindings_AreUsedOnlyInA64BitProcess` |
| D2 | **Local signed URLs are bound to unique prefixes, only registered disks sign, and only signed requests are answered.** URLs are `/storage/{key}?expires=…&signature=…`, byte-identical to Laravel's `temporarySignedRoute(..., absolute: false)` output (the conformance test compares the whole URL, signature included). `AddStorage` freezes the served disks: each disk name with `Serve = true`, its prefix (computed once, there) and its exact `LocalDiskOptions` instance. Overlapping served prefixes are a configuration error. Only a disk resolved through the storage manager from that frozen entry can sign, always under the frozen prefix. A disk added to `StorageOptions` after `AddStorage`, built with the `LocalDisk` constructor or a custom driver, rebuilt from replaced options, or passed to `Set()`, throws `NotSupportedException` from `TemporaryUrl` (as `Serve = false` does) unless `BuildTemporaryUrlsUsing` is set, and the handler does not serve it. Changing `ServeRoutePrefix` after startup changes neither the prefix the disk signs under nor what is served; setting `Serve = false` later stops new URLs but does not unregister the disk, so URLs already issued are served until they expire. Unsigned requests under a served prefix fall through (404), so only a signed URL reaches a disk. `upload` is refused. URLs issued before `disk=` was dropped stay valid until they expire: `disk=` is covered by their signature but no longer routed on, so the disk that owns the prefix serves them, whatever `disk=` names. | The format is now Laravel's, byte for byte. With no `disk=` in the URL, the prefix alone names the disk, so the right to sign under a prefix must belong to the registered disk alone: otherwise any served disk created outside `AddStorage` signed URLs that another disk answered (blocker 5, follow-up finding 1). Laravel answers unsigned requests with 403 from `ServeFile`; here they fall through to static files and then 404. | `StorageServingM20Tests.Finding05_SignedUrl_ServesOnlyItsOwnDisk_ForGetAndHead`, `StorageServingM20Tests.Finding05_OverlappingServePrefixes_AreRejected`, `StorageServeRegistrationM20Tests` (S1–S5: disks added at runtime, replaced options, the constructor, `Set()`, custom drivers, a changed `ServeRoutePrefix`, URLs from before the upgrade), `StorageSecurityM20Tests.SignedTemporaryUrls_CannotBeForged_Tampered_OrReusedPastExpiry`, `StorageConformanceM20Tests.PublicUrls_TemporaryUrls_Checksums_And_PrependAppend_MatchLaravelByteForByte` |
| D3 | **Local temporary URLs need a valid, bounded expiry.** Expiry in the past or 0 cannot be generated. Access needs exactly one expiry of 1–12 digits, in the future and within `MaxTemporaryUrlLifetime` (7 days by default). Option names `path`, `expires`, `signature` and `upload` are reserved, in any letter case. | M17 treats 0 as "never expires" (finding 9). Options could replace the signed key (blocker 6). | `StorageServingM20Tests.Finding09_ExpiredOrZeroExpiry_IsRefused_AndAccessNeedsOneValidExpiry`, `StorageServingM20Tests.Finding06_ReservedOptions_AreRefused` |
| D4 | **Ranges: single range, GET only.** Multi-range, malformed and HEAD requests get the full 200. A huge suffix selects the whole file. 304 carries no Content-Length. | RFC 9110 lets servers ignore Range; multi-range work was unbounded (findings 10, 12). Symfony also serves one range. | `StorageServingM20Tests.Finding10_12_Ranges_FollowRfc9110_WithASingleRange`, `StorageServingM20Tests.Finding10_ThousandsOfRanges_GetOneFullResponse`, `StorageServingM20Tests.Finding12_HeadIgnoresRange_And304HasNoLength` |
| D5 | **Validators and active content.** Local ETags are weak (size and mtime), so `If-Range` with them gets 200. A date validator counts only when it matches exactly and is at least a second old. S3 ETags are strong, and every range GET is bound with `If-Match`. Signed responses carry the CSP sandbox, `no-store` and `nosniff`; HTML, XHTML, SVG, any `+xml`, XML, script, WebAssembly and Flash types are sent as attachments. Caller-supplied validators are the ones compared. | Equal-length rewrites within a second reused a "strong" ETag (finding 11). Signed files ran on the app origin (finding 8). | `StorageServingM20Tests.Finding11_EqualLengthRewriteInTheSameSecond_IsNotServedAsTheOldVersion`, `StorageServingM20Tests.Finding11_IfRangeDate_MatchesOnlyTheExactLastModified`, `S3ReviewM20Tests.Finding11_S3Response_IsBoundToOneObjectVersion`, `StorageServingM20Tests.Finding08_SignedResponses_AreSandboxed_Uncached_AndActiveTypesDownload` |
| D6 | **S3 ACLs are opt-in.** No canned ACL is sent unless `UseAcls = true`. With ACLs off, `Public` visibility on a write or `SetVisibility` fails (or throws when `Throw`); public objects come from a bucket policy. | AWS buckets with "bucket owner enforced" reject every ACL (finding 20). | `S3ReviewM20Tests.Finding20_AclsAreOptIn_AndUnsupportedPublicOperationsSurface`, `PublishingCoverSampleM20Tests.Finding15_OnMinio_TheAdvertisedUrlAnswersAnAnonymousGet` |
| D7 | **S3 `temporary_url` base.** Path style: a separate presign client signs for the alias host, so the URL works as given. Virtual style: the authority is replaced after signing, so a proxy must restore the original `Host`. | Laravel swaps the host after signing, which breaks SigV4 (finding 21). | `S3ReviewM20Tests.Finding21_TemporaryUrlBase_IsSignedForTheFinalHost` |
| D8 | **Local `Url` concatenates names literally, as Laravel does.** S3 `Url` encodes each segment and keeps the endpoint base path. Avoid URL-unsafe names on public local disks. | Laravel parity on local; S3 keys with `#` or `?` produced wrong objects (finding 21). | `StorageConformanceM20Tests.PublicUrls_TemporaryUrls_Checksums_And_PrependAppend_MatchLaravelByteForByte`, `S3ReviewM20Tests.Finding21_Urls_UseTheEndpointAndEncodeKeys` |
| D9 | **Private files default to 0600.** Laravel's unconfigured default is 0644 for files and 0700 for directories. Visibility is read from the configured mode table, never from "any group or other bit". Missing metadata throws even when silent, as PHP's `UnableToRetrieveMetadata`. As in Flysystem, rewriting an existing file (`Put`, `Append`, `Prepend`) keeps its mode unless the write or the disk's configuration gives a visibility. | Safer private default (finding 29). | `StorageBehaviourM20Tests.Finding29_LiteralModes_AndExactVisibilityMapping`, `StorageVerificationM20Tests.N7_Rewrites_KeepTheExistingVisibility_UnlessOneIsGiven`, `StorageBehaviourM20Tests.Finding29_MissingMetadata_ThrowsEvenWhenSilent_MimeAndChecksumReturnNull` |
| D10 | **Local temporary upload URLs are left out.** Laravel 12 serves a signed local PUT route. LaraNet throws `NotSupportedException` unless `BuildTemporaryUploadUrlsUsing` builds them, and signed reads never accept `upload`. | Read and write authority stay separate (finding 26); a write route needs its own size and type policy. | `StorageStreamingStoresM20Tests.Finding26_LocalUploadUrls_AreLeftOut_UnlessACallbackBuildsThem`, `StorageServingM20Tests.Finding09_ExpiredOrZeroExpiry_IsRefused_AndAccessNeedsOneValidExpiry` |
| D11 | **Mail storage attachments are buffered when sent.** `ToPart` reads the whole file into the MIME part, as Laravel's eager attachments. The bound is the mailer's message size; use links for large files. `Get`, `GetString`, `Json` and `ReadAndDelete` are whole-object APIs too; use `ReadStreamAsync` to stream. | Parity with Laravel (finding 25); MIME parts are memory-backed. | `StorageMailQueueM20Tests.Finding07_ReplacedBytesAreSent_AndAMissingFileFailsTheJob` |
| D12 | **Fakes own their root.** A `configure` callback that moves `Root` throws. Persistent roots live under the test output directory with a hash of the disk name. Disposing a fake unwinds only the live override. | Lossy names collided and nested disposal exposed the real disk (finding 35). | `StorageScopesAndFakesM20Tests.Finding35_PersistentRoots_AreCollisionResistant_AndOwned`, `StorageScopesAndFakesM20Tests.Finding35_FakesUnwindOnlyTheLiveOverride` |
| D13 | **Listings are sorted ordinally.** Laravel sorts only files; directories come in backend order. Dotfiles are included, as on both PHP drivers. | Deterministic output (finding 31). | `StorageBehaviourM20Tests.Finding31_Listings_IncludeDotfiles_AndAreSorted` |
| D14 | **Keys are bytes, never normalized.** NFC and NFD names are distinct keys on Linux (one file on APFS). Compatibility dots and slashes (U+2024, U+2025, full-width `.` and `/`) are rejected by a fixed table, so Native AOT invariant globalization behaves the same. | Normalization depended on ICU and differed under AOT (finding 33). | `StorageBehaviourM20Tests.Finding33_UnicodeForms_AreKeptAsGiven`, `StorageBehaviourM20Tests.Finding33_CompatibilityTable_CoversEveryNfkcDotAndSlash`, `StorageSecurityM20Tests.UnicodeNormalization_NfcAndNfd_ResolveConsistentlyInsideRoot` |
| D15 | **Fallback `Content-Disposition` names** use a table generated from `Str::ascii`'s portable-ascii data (see `THIRD-PARTY-NOTICES.md`) for Latin letters (`ß`, `ø`, `Æ`, `Ł`, `Œ`, `þ`), Cyrillic and common symbols (`€`, `™`). Characters with no transliteration are dropped, as `Str::ascii` drops them. `filename*` always carries the UTF-8 name. | Only Latin, Greek, Cyrillic, punctuation, currency and letterlike blocks are generated; other scripts outside those blocks may differ from PHP. A table keeps the result the same under Native AOT (findings 32, 33). | `StorageBehaviourM20Tests.Finding32_FallbackNames_MatchStrAscii`, `StorageConformanceM20Tests.ContentDispositions_MatchLaravelByteForByte` |
| D16 | **Disks whose locations differ only in letter case are refused.** A disk's location is its root, then its own `Prefix`, then the prefixes of any scopes over it. Two disks such as a `Prefix = "Tenant"` disk and a `tenant` scope on the same root, two scopes `Tenant` and `tenant/a`, or two roots `Media` and `media`, are a configuration error. Keys themselves are not folded: on a case-insensitive volume (macOS and Windows by default) `a.txt` and `A.txt` are one file. | On a case-insensitive volume those scopes are one directory, so one tenant would reach another's files (verification N12). Laravel has no check. | `StorageVerificationM20Tests.N12_ScopesDifferingOnlyInCase_AreRefused`, `StorageVerificationM20Tests.N12_DiskPrefixesAndRoots_AreComparedToo` |
| D17 | **Keys are bounded.** At most 1,024 UTF-8 bytes, with segments of at most 255 bytes. A longer key throws `StorageKeyTooLongException` under the disk's `Throw` setting; `Exists` and friends answer false, and listings skip deeper trees made outside the disk. | Unbounded keys made `Exists` and `AllFiles` throw on a 6 KB key (verification N3). 1,024 is S3's limit; 255 is `NAME_MAX`. Laravel has no bound. | `StorageVerificationM20Tests.N3_OverlongKeys_FailCleanly_AndExistenceChecksAnswerFalse`, `StorageVerificationM20Tests.N3_TreeDeeperThanAnyKey_IsSkippedByListings` |
| D18 | **Uploaded file arrays bind under PHP's keys, as a flat collection.** A collection member `photos` binds every file part whose PHP base name is `photos` and that has one bracket segment, `photos[]` or `photos[k]`, in the order PHP builds `$_FILES['photos']`: `[]` appends after the largest integer key, a repeated `photos[k]` replaces the earlier file in place, and a plain `photos` replaces the whole array (a later `photos[]` starts a new one). Names are parsed by the same code as `FormValidationData.FromForm`, as PHP's multipart reader parses an upload's name: spaces and dots in the base name become `_`, whitespace before an index is dropped (`photos[ 1]` is `photos[1]`, `photos[ ]` appends), and names are compared case-sensitively, so `PHOTOS[]` is another field. `photos.*` rules and error keys use PHP's keys (`photos.0`, `photos.5`, `photos.a`), as Laravel's validator reports them. Accepted shapes: `photos[]`, `photos[k]`, and a plain `photos`. Four differences remain. **(1)** A name nested deeper (`photos[][x]`, `photos[a][b]`) is a 422 that names the part; Laravel binds a nested array, which `photos.*` file rules then reject. The flat files beside it still bind. **(4)** Where PHP silently skips an upload, LaraNet answers 422 naming the part, so no file is dropped unseen: a malformed name (unbalanced brackets or text after a `]`: `photos[a]x`, `photos[a]]`, `photos[[a]`, an unclosed `photos[`), and a `photos[]` that has no integer key left after the largest one (`photos[9223372036854775807]` then `photos[]`). **(2)** When a plain `photos` is the last word, Laravel's `file('photos')` is one file and the `array` rule fails ("The photos field must be an array."); LaraNet binds a one-element collection and validates it as `photos.0`, so the member never holds a file that `photos.*` did not check. **(3)** A file input left empty (`filename=""`) takes an index in PHP (`photos[]` empty then `a.txt` gives `photos.1`); ASP.NET Core reads such a part as a text field, so here it takes none (`photos.0`). The bound files are the same; only the error key can differ. A single-file member follows PHP too: a repeated `avatar` keeps the last file, and `avatar[]`, `avatar[k]` or a nested `avatar[x][y]` is a 422 with Laravel's "The avatar field must be a file." (never a silent drop, even when the member is nullable); the parts of (4) are 422s there too. An `IFormFileCollection` member keeps each part's raw name (`photos[]`, `photos[a]`), so its `GetFile("photos")` and `GetFiles("photos")` find only parts sent as a plain `photos`; index or enumerate it instead. | Parity with `$_FILES` and `$request->file()`, recorded from PHP 8.4 and Laravel 12 with the same multipart bodies by `conformance/m20-laravel/record-form-files.sh` (`recorded/form-files.txt`; follow-up finding 2). The binder before this accepted only `photos` and `photos[]`, case-insensitively, and dropped indexed keys silently. A flat collection cannot hold nested arrays, so they are refused, never dropped; the same goes for the parts PHP skips, and an exhausted integer key is a 422, never a 500 (recheck R1–R3). | `StorageFormFileKeysM20Tests.F1_PlainKeyReplacesTheArray_AndNamesAreCaseSensitive`, `StorageFormFileKeysM20Tests.F2_IndexedAndAssociativeKeys_BindAsPhpBuildsTheArray`, `StorageFormFileKeysM20Tests.F2_DeeperNames_Are422NamingThePart`, `StorageFormFileKeysM20Tests.WildcardErrors_UsePhpKeys`, `StorageFormFileKeysM20Tests.SingleFile_FollowsPhp`, `StorageFormFileKeysM20Tests.R1_NoNextIntegerKey_Is422NamingThePart`, `StorageFormFileKeysM20Tests.R2_NestedNameForASingleFile_Is422`, `StorageFormFileKeysM20Tests.R3_WhitespaceBeforeAnIndex_IsDroppedAsPhpDoes`, `StorageFormFileKeysM20Tests.R3_MalformedNames_Are422NamingThePart` |

---

## Security and streaming guarantees

- **Containment:** described in D1 and D14. Traversal, NUL bytes, Windows roots and compatibility characters are rejected before any I/O (`StorageSecurityM20Tests.PathTraversal_NulBytes_WindowsRoots_And_UnicodeTricks_AreRejected`, `StorageStreamingStoresM20Tests.ParentSegments_AreRejectedByTheNormalizerItself`). Deferred responses hold no descriptor; they reopen the file when written and never send another file (`StorageContainmentM20Tests.Finding02_DeferredResponse_NeverServesAnotherFile`, `StorageVerificationM20Tests.N5_UnwrittenResponses_HoldNoFileOpen`).
- **Writes:** a temporary sibling with the final mode is written, then renamed over the target. A failure leaves the old file. Cancellation propagates (`StorageContainmentM20Tests.Finding13_FailedWrite_LeavesNoPartialFile_AndKeepsTheOldObject`, `StorageContainmentM20Tests.Finding13_Cancellation_PropagatesAsOperationCanceled`, `S3ReviewM20Tests.Finding24_CancellationPropagates_AndFailedUploadsAreAborted`).
- **Signed URLs and serving:** described in D2–D5.
- **Header injection:** `Content-Disposition` drops CR, LF, NUL and path separators and encodes non-ASCII names per RFC 5987 (`StorageSecurityM20Tests.ContentDisposition_PreventsHeaderInjectionAndPathLeaks`).
- **Streaming:** reads, writes, responses, `IFormFile` and `ValidationFile` stores stream in bounded buffers. Storing a 64 MiB `ValidationFile` allocates under 4 MiB locally. On S3 it stays under half the file size and goes multipart (`StorageStreamingStoresM20Tests`). S3 uploads go multipart from `MultipartThresholdBytes` (16 MiB) for known lengths and from one full 5 MiB part for unknown lengths, with 3 parts in flight. A 5 MiB part takes an 8 MiB pooled array, so an upload holds at most 4 arrays, 32 MiB, at the defaults (`S3MultipartBoundedMemoryTests.BoundedMemory_256MiBUnknownLengthUpload_StaysWithinConcurrencyPlusOnePartBuffers`; apart from those arrays, its 256 MiB upload allocates about 20 MiB for SDK requests, HTTP and part streams). `MultipartMaxBufferedBytes` (64 MiB) caps the arrays as parts grow; the worst case is one 1 GiB part, as before concurrent parts. Part size doubles every 1,000 parts for unknown lengths. `SendFileAsync` is not claimed to be a kernel zero-copy path.

## Native AOT

`tests/aot/LaraNet.Storage.AotProof` runs 30 checks under Native AOT with invariant globalization:

- NFC/NFD keys, compatibility dots and slashes, and the `café` fallback name;
- link containment;
- S3 presigned GET and PUT, the 8-day refusal, adaptive multipart, append and directory markers;
- the signed local URL with CSP, `nosniff`, a single range, multi-range 200 and a tampered signature;
- an S3 range.
