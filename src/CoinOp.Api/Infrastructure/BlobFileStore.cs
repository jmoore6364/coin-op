using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using CoinOp.SharedKernel.Files;
using CoinOp.SharedKernel.Tenancy;

namespace CoinOp.Api.Infrastructure;

/// <summary>IFileStore on Azure Blob Storage (Azurite locally). Keys are tenant/entity scoped.</summary>
public sealed class BlobFileStore(BlobServiceClient client) : IFileStore
{
    private const string ContainerName = "coinop-files";

    public async Task<StoredFile> SaveAsync(TenantId tenant, EntityId entity, string fileName, string contentType, Stream content, CancellationToken ct = default)
    {
        var container = client.GetBlobContainerClient(ContainerName);
        await container.CreateIfNotExistsAsync(cancellationToken: ct);

        var key = $"{tenant.Value}/{entity.Value}/{Guid.NewGuid():N}/{Path.GetFileName(fileName)}";
        var blob = container.GetBlobClient(key);
        await blob.UploadAsync(content, new BlobUploadOptions { HttpHeaders = new BlobHttpHeaders { ContentType = contentType } }, ct);
        var props = await blob.GetPropertiesAsync(cancellationToken: ct);
        return new StoredFile(key, fileName, contentType, props.Value.ContentLength);
    }

    public async Task<Stream> OpenReadAsync(string key, CancellationToken ct = default)
    {
        try
        {
            return await client.GetBlobContainerClient(ContainerName).GetBlobClient(key).OpenReadAsync(cancellationToken: ct);
        }
        catch (RequestFailedException e) when (e.Status == 404)
        {
            // The blob (or its container) is gone: callers answer 404 rather than fail.
            throw new FileNotFoundException("No file is stored under that key.", key, e);
        }
    }

    public Task DeleteAsync(string key, CancellationToken ct = default) =>
        client.GetBlobContainerClient(ContainerName).GetBlobClient(key).DeleteIfExistsAsync(cancellationToken: ct);
}
