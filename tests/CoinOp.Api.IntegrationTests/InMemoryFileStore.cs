using System.Collections.Concurrent;
using CoinOp.SharedKernel.Files;
using CoinOp.SharedKernel.Tenancy;

namespace CoinOp.Api.IntegrationTests;

/// <summary>IFileStore in memory, with keys shaped like the blob store's (tenant/entity/id/name).</summary>
public sealed class InMemoryFileStore : IFileStore
{
    private readonly ConcurrentDictionary<string, (string ContentType, byte[] Bytes)> _files = new();

    public IReadOnlyCollection<string> Keys => _files.Keys.ToList();

    public async Task<StoredFile> SaveAsync(TenantId tenant, EntityId entity, string fileName, string contentType, Stream content, CancellationToken ct = default)
    {
        using var copy = new MemoryStream();
        await content.CopyToAsync(copy, ct);
        var key = $"{tenant.Value}/{entity.Value}/{Guid.NewGuid():N}/{Path.GetFileName(fileName)}";
        _files[key] = (contentType, copy.ToArray());
        return new StoredFile(key, fileName, contentType, copy.Length);
    }

    public Task<Stream> OpenReadAsync(string key, CancellationToken ct = default) =>
        _files.TryGetValue(key, out var file)
            ? Task.FromResult<Stream>(new MemoryStream(file.Bytes, writable: false))
            : throw new FileNotFoundException("No such file.", key);

    public Task DeleteAsync(string key, CancellationToken ct = default)
    {
        _files.TryRemove(key, out _);
        return Task.CompletedTask;
    }

    public byte[]? Read(string key) => _files.TryGetValue(key, out var file) ? file.Bytes : null;
}
