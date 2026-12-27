using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using CoinOp.Contracts.Documents;
using CoinOp.Documents;
using CoinOp.Documents.Mail;
using Marten;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Tracking;

namespace CoinOp.Api.IntegrationTests;

// Receipts: Gmail pickup (#18). Gmail is the fake mail provider here: no sign-in, no network. Made-up mail only.
[Collection(ApiCollection.Name)]
public sealed class MailboxTests : IAsyncLifetime
{
    private static readonly Guid Business = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private const string Origin = "http://localhost:4310";
    private readonly ApiFactory _factory;
    private readonly HttpClient _client;
    private CancellationToken Ct => TestContext.Current.CancellationToken;

    public MailboxTests(ApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
    }

    public async ValueTask InitializeAsync()
    {
        _factory.Mail.Reset();
        await _client.DeleteAsync("/api/documents/mailbox", TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        _factory.Mail.Reset();
        return ValueTask.CompletedTask;
    }

    private async Task<MailboxResponse> Status() =>
        (await _client.GetFromJsonAsync<MailboxResponse>("/api/documents/mailbox", Ct))!;

    private async Task<HttpResponseMessage> Connect(Guid entity)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, $"/api/documents/mailbox/connect?entityId={entity}");
        request.Headers.Add("Origin", Origin);
        return await _client.SendAsync(request, Ct);
    }

    private async Task<Uri> ConnectedAuthorizationUrl()
    {
        var response = await Connect(Business);
        response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
        return new Uri((await response.Content.ReadFromJsonAsync<MailboxConnectResponse>(Ct))!.AuthorizationUrl);
    }

    private static string Param(Uri url, string name) =>
        Uri.UnescapeDataString(url.Query.TrimStart('?').Split('&').Single(p => p.StartsWith(name + "=")).Split('=', 2)[1]);

    private Task<HttpResponseMessage> Callback(string query) => _client.GetAsync($"/api/documents/mailbox/callback?{query}", Ct);

    private async Task ConnectGmail()
    {
        var url = await ConnectedAuthorizationUrl();
        var response = await Callback($"code={FakeMailProvider.GoodCode}&state={Uri.EscapeDataString(Param(url, "state"))}");
        response.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        response.Headers.Location!.ToString().ShouldBe($"{Origin}/settings?mailbox=connected");
    }

    private async Task<(MailPickupResponse Result, ITrackedSession Tracked)> PickUp()
    {
        MailPickupResponse result = null!;
        var tracked = await _factory.Host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).ExecuteAndWaitAsync((IMessageContext _) => Run());
        return (result, tracked);

        async Task Run()
        {
            var response = await _client.PostAsync("/api/documents/mailbox/pickup", null, Ct);
            response.StatusCode.ShouldBe(HttpStatusCode.OK, await response.Content.ReadAsStringAsync(Ct));
            result = (await response.Content.ReadFromJsonAsync<MailPickupResponse>(Ct))!;
        }
    }

    private void Add(string id, string subject, int minutesAgo, string? html = null, string? text = null, params MailAttachment[] attachments) =>
        _factory.Mail.Messages[id] = new MailMessage(id, subject, DateTimeOffset.UtcNow.AddMinutes(-minutesAgo), html, text, attachments);

    /// <summary>Letters only: a run of digits in a name would be masked.</summary>
    private static string Tag() => new(Guid.NewGuid().ToString("N").Select(c => (char)('a' + c % 26)).Take(10).ToArray());

    private async Task<List<ReceiptResponse>> Receipts() =>
        (await _client.GetFromJsonAsync<List<ReceiptResponse>>($"/api/documents/receipts?entityId={Business}", Ct))!;

    [Fact]
    public async Task Is_off_until_gmail_is_set_up()
    {
        _factory.Mail.Configured = false;

        var status = await Status();
        status.Configured.ShouldBeFalse();
        status.Connected.ShouldBeFalse();
        status.Label.ShouldBe("Receipts");

        (await Connect(Business)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await _client.PostAsync("/api/documents/mailbox/pickup", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        _factory.Mail.Exchanges.ShouldBeEmpty();
    }

    [Fact]
    public async Task Connect_hands_back_a_sign_in_link_and_the_callback_keeps_the_token_protected()
    {
        var url = await ConnectedAuthorizationUrl();
        // Back to the address the browser opened the app at, with PKCE.
        Param(url, "redirect_uri").ShouldBe($"{Origin}/api/documents/mailbox/callback");
        var challenge = Param(url, "code_challenge");
        challenge.ShouldNotBeNullOrEmpty();

        var response = await Callback($"code={FakeMailProvider.GoodCode}&state={Uri.EscapeDataString(Param(url, "state"))}");
        response.Headers.Location!.ToString().ShouldBe($"{Origin}/settings?mailbox=connected");

        var exchange = _factory.Mail.Exchanges.Last();
        exchange.RedirectUri.ShouldBe($"{Origin}/api/documents/mailbox/callback");
        System.Buffers.Text.Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(exchange.Verifier))).ShouldBe(challenge);

        var status = await Status();
        status.Connected.ShouldBeTrue();
        status.Account.ShouldBe(FakeMailProvider.Account);
        status.EntityId.ShouldBe(Business);
        status.ConnectedAt.ShouldNotBeNull();

        // The refresh token is never kept in plain text.
        var store = _factory.Services.GetRequiredService<IVaultStore>();
        await using var session = store.QuerySession("local");
        var connection = (await session.LoadAsync<MailboxConnection>(MailboxConnection.KeyOf("local"), Ct)).ShouldNotBeNull();
        connection.ProtectedRefreshToken.ShouldNotContain(FakeMailProvider.RefreshToken);
    }

    [Fact]
    public async Task A_callback_the_app_did_not_start_or_a_refused_sign_in_connects_nothing()
    {
        (await Callback($"code={FakeMailProvider.GoodCode}&state=forged")).Headers.Location!.ToString().ShouldBe("/settings?mailbox=failed");
        (await Callback($"code={FakeMailProvider.GoodCode}")).Headers.Location!.ToString().ShouldBe("/settings?mailbox=failed");

        var state = Uri.EscapeDataString(Param(await ConnectedAuthorizationUrl(), "state"));
        (await Callback($"error=access_denied&state={state}")).Headers.Location!.ToString().ShouldBe($"{Origin}/settings?mailbox=cancelled");
        (await Callback($"code=wrong&state={state}")).Headers.Location!.ToString().ShouldBe($"{Origin}/settings?mailbox=failed");

        (await Status()).Connected.ShouldBeFalse();
    }

    [Fact]
    public async Task Refuses_an_entity_that_is_not_on_the_account()
    {
        (await Connect(Guid.NewGuid())).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Picking_up_needs_a_connected_mailbox()
    {
        var response = await _client.PostAsync("/api/documents/mailbox/pickup", null, Ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<ProblemDetails>(Ct))!.Title.ShouldBe("No mailbox is connected.");
    }

    [Fact]
    public async Task Picks_up_attachments_and_bodies_as_email_receipts_once()
    {
        await ConnectGmail();
        var tag = Tag();
        Add($"pdf-{tag}", "Your Sample Store order", 30, html: "<p>See attached</p>", text: null,
            new MailAttachment($"Sample Store {tag}.pdf", "application/pdf", ReceiptFilesTests.PdfBytes, Inline: false),
            // A logo in the message and a file that is not a receipt are left out.
            new MailAttachment("logo.png", "image/png", ReceiptFilesTests.PngBytes, Inline: true),
            new MailAttachment("terms.docx", "application/octet-stream", "PK not a receipt"u8.ToArray(), Inline: false));
        Add($"html-{tag}", $"Sample Cafe {tag}", 20, html: "<h1>Sample Cafe</h1><p>$4.50</p>", text: "Sample Cafe $4.50");
        Add($"text-{tag}", $"Sample Taxi {tag}", 10, html: null, text: "Sample Taxi $12.00");
        Add($"empty-{tag}", "Nothing here", 5);

        var (result, tracked) = await PickUp();

        result.Messages.ShouldBe(4);
        result.Receipts.ShouldBe(3);
        _factory.Mail.Labels.Last().ShouldBe("Receipts");
        _factory.Mail.OpenedWith.Last().ShouldBe(FakeMailProvider.RefreshToken);

        var mine = (await Receipts()).Where(r => r.FileName.Contains(tag)).ToList();
        mine.Count.ShouldBe(3);
        mine.ShouldAllBe(r => r.Source == ReceiptSource.Email && r.Status == ReceiptStatus.New && r.EntityId == Business);
        mine.Single(r => r.ContentType == "application/pdf").FileName.ShouldBe($"Sample Store {tag}.pdf");
        mine.Single(r => r.ContentType == "text/html").FileName.ShouldBe($"Sample Cafe {tag}.html");
        mine.Single(r => r.ContentType == "text/plain").FileName.ShouldBe($"Sample Taxi {tag}.txt");

        // Through the same path as an upload: stored file, and ReceiptReceived for reading it later (#19).
        var received = tracked.AllRecordsInOrder().Select(r => r.Envelope?.Message).OfType<ReceiptReceived>()
            .Where(r => r.FileName.Contains(tag)).DistinctBy(r => r.ReceiptId).ToList();
        received.Count.ShouldBe(3);
        received.ShouldAllBe(r => r.Source == "Email" && r.TenantId == "local" && r.EntityId == Business);
        var store = _factory.Services.GetRequiredService<IVaultStore>();
        await using (var session = store.QuerySession("local"))
        {
            var pdf = (await session.LoadAsync<Receipt>(mine.Single(r => r.ContentType == "application/pdf").Id, Ct)).ShouldNotBeNull();
            pdf.SourceMessageId.ShouldBe($"pdf-{tag}");
            _factory.Files.Read(pdf.FileKey).ShouldBe(ReceiptFilesTests.PdfBytes);
        }

        var status = await Status();
        status.LastPickupCount.ShouldBe(3);
        status.LastPickupAt.ShouldNotBeNull();
        status.LastError.ShouldBeNull();

        // A message is never picked up twice, even one that held no receipt, and no file is left behind.
        var files = _factory.Files.Keys.Count;
        var (again, _) = await PickUp();
        again.ShouldBe(new MailPickupResponse(0, 0));
        (await Receipts()).Count(r => r.FileName.Contains(tag)).ShouldBe(3);
        _factory.Files.Keys.Count.ShouldBe(files);

        // A new message is.
        Add($"later-{tag}", $"Sample Hardware {tag}", 1, html: "<p>Nails</p>");
        (await PickUp()).Result.ShouldBe(new MailPickupResponse(1, 1));
    }

    [Fact]
    public async Task An_email_body_is_served_sandboxed()
    {
        await ConnectGmail();
        var tag = Tag();
        Add($"body-{tag}", $"Sample Diner {tag}", 1, html: "<p>Pie</p><script>alert(1)</script>");
        await PickUp();
        var receipt = (await Receipts()).Single(r => r.FileName == $"Sample Diner {tag}.html");

        var response = await _client.GetAsync(receipt.FileUrl, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.ShouldBe("text/html");
        response.Content.Headers.ContentType.CharSet.ShouldBe("utf-8");
        string.Join(";", response.Headers.GetValues("Content-Security-Policy")).ShouldStartWith("sandbox; default-src 'none'");
        response.Headers.GetValues("X-Content-Type-Options").ShouldBe(["nosniff"]);
    }

    [Fact]
    public async Task A_mailbox_that_cannot_be_read_says_why()
    {
        await ConnectGmail();
        _factory.Mail.Failure = "Gmail access was refused. Connect again.";

        var response = await _client.PostAsync("/api/documents/mailbox/pickup", null, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.BadGateway);
        (await response.Content.ReadFromJsonAsync<ProblemDetails>(Ct))!.Title.ShouldBe("Gmail access was refused. Connect again.");
        (await Status()).LastError.ShouldBe("Gmail access was refused. Connect again.");
    }

    [Fact]
    public async Task A_mailbox_whose_player_left_the_account_picks_nothing_up()
    {
        await ConnectGmail();
        var tag = Tag();
        Add($"orphan-{tag}", $"Sample Bakery {tag}", 1, text: "Thanks");
        // The player it files under is no longer on the account (removed from the account's players since connecting).
        var store = _factory.Services.GetRequiredService<IVaultStore>();
        await using (var session = store.LightweightSession("local"))
        {
            var connection = (await session.LoadAsync<MailboxConnection>(MailboxConnection.KeyOf("local"), Ct))!;
            connection.EntityId = Guid.NewGuid();
            session.Store(connection);
            await session.SaveChangesAsync(Ct);
        }

        var response = await _client.PostAsync("/api/documents/mailbox/pickup", null, Ct);

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadFromJsonAsync<ProblemDetails>(Ct))!.Title.ShouldBe(MailPickup.EntityGoneError);
        (await Status()).LastError.ShouldBe(MailPickup.EntityGoneError);
        _factory.Files.Keys.ShouldNotContain(k => k.Contains(tag));
        await using (var query = store.QuerySession("local"))
        {
            // Not marked picked up: it waits under the label for a mailbox connected for a player on the account.
            (await query.LoadAsync<PickedUpMail>(PickedUpMail.KeyOf("local", $"orphan-{tag}"), Ct)).ShouldBeNull();
            (await query.Query<Receipt>().Where(r => r.SourceMessageId == $"orphan-{tag}").CountAsync(Ct)).ShouldBe(0);
        }
    }

    [Fact]
    public async Task Disconnect_forgets_the_mailbox()
    {
        await ConnectGmail();

        (await _client.DeleteAsync("/api/documents/mailbox", Ct)).StatusCode.ShouldBe(HttpStatusCode.NoContent);

        (await Status()).Connected.ShouldBeFalse();
        (await _client.PostAsync("/api/documents/mailbox/pickup", null, Ct)).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await _client.DeleteAsync("/api/documents/mailbox", Ct)).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }
}
