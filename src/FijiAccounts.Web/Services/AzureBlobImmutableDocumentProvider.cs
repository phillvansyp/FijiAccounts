using System.Security.Cryptography;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.Options;

namespace FijiAccounts.Web.Services;

/// <summary>
/// Azure Blob version-level immutable storage adapter. The account/container must
/// have immutable storage with versioning enabled; every object is uploaded with a
/// locked policy that expires no earlier than the requested retention date.
/// </summary>
public sealed class AzureBlobImmutableDocumentProvider(
    IOptions<ImmutableDocumentStorageOptions> options)
    : IExternalImmutableDocumentProvider
{
    private const string OrganisationMetadata = "accountisland_org";
    private const string ObjectKeyMetadata = "accountisland_objectkey";
    private const string HashMetadata = "accountisland_sha256";
    private const string RetainUntilMetadata = "accountisland_retainuntil";

    private AzureBlobImmutableDocumentOptions Settings => options.Value.Azure;

    public string ProviderName => "azure-blob";

    public async Task<ImmutableDocumentProviderHealth> ProbeAsync(
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(Settings.ConnectionString))
        {
            return Unavailable("DocumentStorage:Azure:ConnectionString is not configured.");
        }

        try
        {
            var properties = await Container().GetPropertiesAsync(null, cancellationToken);
            var nativeEnabled = properties.Value.HasImmutableStorageWithVersioning == true;
            return new(
                ProviderName,
                "Azure Blob immutable storage",
                true,
                nativeEnabled
                    ? "Azure Blob version-level immutable storage is enabled for the configured container."
                    : "The container is reachable, but immutable storage with versioning is not enabled.",
                new(
                    ApplicationAppendOnly: true,
                    IntegrityVerification: true,
                    TenantIsolation: true,
                    NativeRetentionLock: nativeEnabled,
                    ConfiguredRetentionYears: nativeEnabled
                        ? options.Value.RequiredRetentionYears
                        : null));
        }
        catch (Exception ex) when (ex is RequestFailedException or InvalidOperationException)
        {
            return Unavailable($"Azure Blob probe failed: {ex.Message}");
        }
    }

    public async Task<ExternalImmutableDocumentReceipt> WriteOnceAsync(
        ExternalImmutableDocumentWriteRequest request,
        CancellationToken cancellationToken = default)
    {
        ValidateRequest(request);
        var blob = Blob(request.OrganisationId, request.ObjectKey);
        var retainUntil = EndOfDayUtc(request.RetainUntil);

        try
        {
            var existing = await blob.GetPropertiesAsync(null, cancellationToken);
            return ExistingReceipt(request, existing.Value);
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            // The create below is still protected by If-None-Match so concurrent
            // writers cannot replace an immutable object.
        }

        var upload = new BlobUploadOptions
        {
            Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
            Metadata = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                [OrganisationMetadata] = request.OrganisationId.ToString("N"),
                [ObjectKeyMetadata] = request.ObjectKey,
                [HashMetadata] = request.Sha256,
                [RetainUntilMetadata] = request.RetainUntil.ToString("yyyy-MM-dd")
            },
            HttpHeaders = new BlobHttpHeaders { ContentType = "application/octet-stream" },
            ImmutabilityPolicy = new BlobImmutabilityPolicy
            {
                ExpiresOn = retainUntil,
                PolicyMode = BlobImmutabilityPolicyMode.Locked
            }
        };

        try
        {
            await blob.UploadAsync(new BinaryData(request.Content.ToArray()), upload, cancellationToken);
            var properties = await blob.GetPropertiesAsync(null, cancellationToken);
            return ExistingReceipt(request, properties.Value);
        }
        catch (RequestFailedException ex) when (ex.Status is 409 or 412)
        {
            throw new ImmutableObjectAlreadyExistsException(
                $"The immutable object '{request.ObjectKey}' already exists.");
        }
    }

    public async Task<ExternalImmutableDocumentReadResult> ReadAsync(
        Guid organisationId,
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        if (organisationId == Guid.Empty || string.IsNullOrWhiteSpace(objectKey))
        {
            throw new ArgumentException("Organisation and object key are required.");
        }

        var blob = Blob(organisationId, objectKey);
        BlobProperties properties;
        try
        {
            properties = (await blob.GetPropertiesAsync(null, cancellationToken)).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            throw new FileNotFoundException("The retained Azure Blob was not found.", ex);
        }

        ValidateOwnership(organisationId, objectKey, properties);
        var content = (await blob.DownloadContentAsync((BlobRequestConditions?)null, cancellationToken)).Value.Content.ToArray();
        var hash = Convert.ToHexString(SHA256.HashData(content));
        var expected = properties.Metadata.TryGetValue(HashMetadata, out var metadataHash)
            ? metadataHash
            : "";
        if (!hash.Equals(expected, StringComparison.Ordinal) || content.LongLength != properties.ContentLength)
        {
            throw new InvalidDataException("The retained Azure Blob failed its integrity check.");
        }

        return new(
            ProviderName,
            objectKey,
            content,
            hash,
            ParseRetainUntil(properties),
            HasNativeLock(properties),
            properties.VersionId);
    }

    public async Task<bool> TryDeleteForConformanceAsync(
        Guid organisationId,
        string objectKey,
        CancellationToken cancellationToken = default)
    {
        var blob = Blob(organisationId, objectKey);
        BlobProperties properties;
        try
        {
            properties = (await blob.GetPropertiesAsync(null, cancellationToken)).Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return false;
        }

        ValidateOwnership(organisationId, objectKey, properties);
        if (HasNativeLock(properties) && properties.ImmutabilityPolicy?.ExpiresOn > DateTimeOffset.UtcNow)
        {
            throw new ImmutableObjectRetentionException(
                "Azure Blob Storage rejected deletion because the immutable retention policy is active.");
        }

        return (await blob.DeleteIfExistsAsync(DeleteSnapshotsOption.IncludeSnapshots, null, cancellationToken)).Value;
    }

    private BlobContainerClient Container()
    {
        if (string.IsNullOrWhiteSpace(Settings.ConnectionString))
        {
            throw new InvalidOperationException("Azure Blob connection string is not configured.");
        }
        if (string.IsNullOrWhiteSpace(Settings.ContainerName))
        {
            throw new InvalidOperationException("DocumentStorage:Azure:ContainerName is required.");
        }

        return new BlobServiceClient(Settings.ConnectionString)
            .GetBlobContainerClient(Settings.ContainerName);
    }

    private BlobClient Blob(Guid organisationId, string objectKey) =>
        Container().GetBlobClient(ScopedKey(organisationId, objectKey));

    private string ScopedKey(Guid organisationId, string objectKey)
    {
        var clean = objectKey.Trim('/');
        if (clean.Length == 0 || clean.Contains("..", StringComparison.Ordinal) || clean.Contains('\\'))
        {
            throw new ArgumentException("The immutable object key is invalid.", nameof(objectKey));
        }
        var prefix = Settings.KeyPrefix.Trim('/');
        return string.IsNullOrWhiteSpace(prefix)
            ? $"{organisationId:N}/{clean}"
            : $"{prefix}/{organisationId:N}/{clean}";
    }

    private static ExternalImmutableDocumentReceipt ExistingReceipt(
        ExternalImmutableDocumentWriteRequest request,
        BlobProperties properties)
    {
        ValidateOwnership(request.OrganisationId, request.ObjectKey, properties);
        var hash = properties.Metadata.TryGetValue(HashMetadata, out var metadataHash)
            ? metadataHash
            : "";
        if (!hash.Equals(request.Sha256, StringComparison.Ordinal) || properties.ContentLength != request.Content.Length)
        {
            throw new ImmutableObjectAlreadyExistsException(
                $"The immutable object '{request.ObjectKey}' exists with different content.");
        }

        return new(
            "azure-blob",
            request.ObjectKey,
            request.Sha256,
            properties.ContentLength,
            ParseRetainUntil(properties),
            HasNativeLock(properties),
            properties.VersionId);
    }

    private static void ValidateOwnership(Guid organisationId, string objectKey, BlobProperties properties)
    {
        if (!properties.Metadata.TryGetValue(OrganisationMetadata, out var owner) ||
            !owner.Equals(organisationId.ToString("N"), StringComparison.OrdinalIgnoreCase))
        {
            throw new UnauthorizedAccessException($"The immutable object '{objectKey}' belongs to another organisation.");
        }
    }

    private static void ValidateRequest(ExternalImmutableDocumentWriteRequest request)
    {
        if (request.OrganisationId == Guid.Empty || string.IsNullOrWhiteSpace(request.ObjectKey) || request.Content.IsEmpty)
        {
            throw new InvalidOperationException("Organisation, object key and content are required.");
        }
        var actualHash = Convert.ToHexString(SHA256.HashData(request.Content.Span));
        if (!actualHash.Equals(request.Sha256, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The immutable object SHA-256 does not match its content.");
        }
    }

    private static bool HasNativeLock(BlobProperties properties) =>
        properties.ImmutabilityPolicy?.PolicyMode == BlobImmutabilityPolicyMode.Locked &&
        properties.ImmutabilityPolicy.ExpiresOn > DateTimeOffset.UtcNow;

    private static DateOnly ParseRetainUntil(BlobProperties properties) =>
        properties.Metadata.TryGetValue(RetainUntilMetadata, out var value) &&
        DateOnly.TryParse(value, out var date)
            ? date
            : DateOnly.FromDateTime((properties.ImmutabilityPolicy?.ExpiresOn ?? DateTimeOffset.UtcNow).UtcDateTime);

    private static DateTimeOffset EndOfDayUtc(DateOnly date) =>
        new(date.ToDateTime(TimeOnly.MaxValue), TimeSpan.Zero);

    private static ImmutableDocumentProviderHealth Unavailable(string detail) => new(
        "azure-blob",
        "Azure Blob immutable storage",
        false,
        detail,
        new(true, true, true, false, null));
}
