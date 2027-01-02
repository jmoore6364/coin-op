using System.Net;
using CoinOp.Contracts.Intake;
using CoinOp.Intake.Worker.Receipts;

namespace CoinOp.Intake.Worker.Documents;

/// <summary>An Inventory document's file, fetched through the short-lived read link in <see cref="IntakeRequested"/> (#47).</summary>
public sealed record DocumentFile(string FileName, string ContentType, byte[] Content);

/// <summary>Fetches a document's file through its read link. The worker has no database and no access to the file store.</summary>
public interface IDocumentFileSource
{
    /// <summary>The file, or null when the link no longer works (it ran out, was refused, or the document is gone).</summary>
    Task<DocumentFile?> FetchAsync(IntakeRequested request, CancellationToken ct);
}

/// <summary>Over HTTP from the API, with the same client (and service discovery) as receipts.</summary>
public sealed class HttpDocumentFileSource(IHttpClientFactory clients) : IDocumentFileSource
{
    public async Task<DocumentFile?> FetchAsync(IntakeRequested request, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(request.ReadLink)) return null;
        var http = clients.CreateClient(HttpReceiptFileSource.ClientName);
        using var response = await http.GetAsync(request.ReadLink, ct);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone) return null;
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        return new DocumentFile(request.FileName, request.ContentType, bytes);
    }
}
