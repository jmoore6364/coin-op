using CoinOp.SharedKernel.Tenancy;

namespace CoinOp.SharedKernel.Files;

/// <summary>Document file storage. Azurite locally, Azure Blob Storage in SaaS.</summary>
public interface IFileStore
{
    Task<StoredFile> SaveAsync(TenantId tenant, EntityId entity, string fileName, string contentType, Stream content, CancellationToken ct = default);
    Task<Stream> OpenReadAsync(string key, CancellationToken ct = default);
    Task DeleteAsync(string key, CancellationToken ct = default);
}

public sealed record StoredFile(string Key, string FileName, string ContentType, long Length);
