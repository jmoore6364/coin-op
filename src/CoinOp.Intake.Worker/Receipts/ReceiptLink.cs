using System.Net;
using CoinOp.Contracts.Documents;

namespace CoinOp.Intake.Worker.Receipts;

/// <summary>Fetches a receipt's file through the short-lived read link in <see cref="ReceiptReceived"/>.</summary>
public interface IReceiptFileSource
{
    /// <summary>The file, or null when the link no longer works (it ran out, or the receipt is gone).</summary>
    Task<ReceiptFile?> FetchAsync(ReceiptReceived receipt, CancellationToken ct);
}

/// <summary>Over HTTP from the API, found through service discovery ("api" in the AppHost).</summary>
public sealed class HttpReceiptFileSource(IHttpClientFactory clients) : IReceiptFileSource
{
    public const string ClientName = "coinop-api";

    public async Task<ReceiptFile?> FetchAsync(ReceiptReceived receipt, CancellationToken ct)
    {
        var http = clients.CreateClient(ClientName);
        using var response = await http.GetAsync(receipt.ReadLink, ct);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound or HttpStatusCode.Gone) return null;
        response.EnsureSuccessStatusCode();
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        return new ReceiptFile(receipt.FileName, receipt.ContentType, bytes);
    }
}
