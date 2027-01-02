using CoinOp.Contracts.Documents;
using CoinOp.Intake.Worker.Receipts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace CoinOp.Intake.Worker.Tests;

// Reading receipts (#19): the worker's pure rules and its handler, with a fake reader. Never calls the Claude API.
public sealed class ReceiptReadingTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 25, 18, 0, 0, TimeSpan.Zero);

    private static ReceiptReceived Receipt(string contentType = "image/jpeg", string name = "lunch.jpg") =>
        new(Guid.NewGuid(), "local", Guid.NewGuid(), "local/key", name, contentType, 10, "Upload", Now, "/api/documents/receipts/x/read-file?token=t");

    [Fact]
    public void A_reading_with_figures_needs_review_and_is_masked()
    {
        var receipt = Receipt();
        var read = ReceiptReadings.ToMessage(receipt,
            new ReceiptReading("  Sample\nCafe  4111111111111111 ", "2026-12-24", 1250, "usd", 0.87, "Paid with card 4111 1111 1111 1111"), Now);

        read.ReceiptId.ShouldBe(receipt.ReceiptId);
        read.TenantId.ShouldBe("local");
        read.EntityId.ShouldBe(receipt.EntityId);
        read.Outcome.ShouldBe(ReceiptRead.Read);
        read.Merchant.ShouldBe("Sample Cafe ••••••••••••1111");
        read.Date.ShouldBe(new DateOnly(2026, 12, 24));
        read.TotalCents.ShouldBe(1250);
        read.Currency.ShouldBe("USD");
        read.Confidence.ShouldBe(0.87);
        read.Note.ShouldBe("Paid with card •••• •••• •••• 1111");
        read.ReadAt.ShouldBe(Now);
    }

    [Fact]
    public void Drops_figures_that_cannot_be_right()
    {
        var read = ReceiptReadings.ToMessage(Receipt(), new ReceiptReading("Sample Store", "2027-03-01", -5, "dollars", 7, null), Now);

        read.Outcome.ShouldBe(ReceiptRead.Read);
        read.Date.ShouldBeNull(); // in the future
        read.TotalCents.ShouldBeNull(); // negative
        read.Currency.ShouldBeNull(); // no total, no currency
        read.Confidence.ShouldBe(1);
    }

    [Fact]
    public void A_total_without_a_currency_is_taken_as_dollars()
    {
        var read = ReceiptReadings.ToMessage(Receipt(), new ReceiptReading(null, "not a date", 999, null, double.NaN, null), Now);

        read.TotalCents.ShouldBe(999);
        read.Currency.ShouldBe("USD");
        read.Date.ShouldBeNull();
        read.Confidence.ShouldBe(0);
    }

    [Fact]
    public void Nothing_readable_needs_manual_entry()
    {
        var read = ReceiptReadings.ToMessage(Receipt(), new ReceiptReading(" ", null, null, null, 0.9, null), Now);

        read.Outcome.ShouldBe(ReceiptRead.NeedsManualEntry);
        read.Confidence.ShouldBe(0);
        read.Note.ShouldBe("Nothing could be read from this receipt.");
    }

    [Fact]
    public void Long_text_is_cut_after_masking()
    {
        var merchant = new string('A', 116) + " 12345678";
        var cleaned = ReceiptReadings.Clean(merchant, ReceiptReadings.MaxMerchantLength)!;
        cleaned.Length.ShouldBeLessThanOrEqualTo(ReceiptReadings.MaxMerchantLength);
        cleaned.ShouldNotContain("1234");
    }

    [Theory]
    [InlineData("2026-12-26", true)] // a day of slack for time zones
    [InlineData("2026-12-27", false)]
    [InlineData("1999-12-31", false)]
    [InlineData("12/24/2026", false)]
    public void Dates_must_be_plausible(string text, bool kept)
    {
        (ReceiptReadings.ParseDate(text, Now) is not null).ShouldBe(kept);
    }

    [Fact]
    public void Parses_the_structured_reply()
    {
        var reading = ClaudeReceiptReader.Parse("""
            {"merchant":"Sample Bakery","date":"2026-12-20","totalCents":845,"currency":"USD","confidence":0.95,"note":null}
            """).ShouldNotBeNull();
        reading.ShouldBe(new ReceiptReading("Sample Bakery", "2026-12-20", 845, "USD", 0.95, null));

        var empty = ClaudeReceiptReader.Parse("""{"merchant":null,"date":null,"totalCents":null,"currency":null,"confidence":0,"note":"Blurry"}""")!;
        empty.Merchant.ShouldBeNull();
        empty.TotalCents.ShouldBeNull();
        empty.Note.ShouldBe("Blurry");

        ClaudeReceiptReader.Parse("not json").ShouldBeNull();
    }

    [Theory]
    [InlineData("image/heic", "HEIC photos cannot be read automatically yet. Enter the figures by hand.")]
    [InlineData("application/zip", "This file type cannot be read automatically. Enter the figures by hand.")]
    public async Task A_type_claude_cannot_read_needs_manual_entry_without_calling_the_api(string contentType, string note)
    {
        // A made-up key: this path returns before any request is made.
        var reader = new ClaudeReceiptReader(new Anthropic.AnthropicClient { ApiKey = "test-not-a-key" }, new ReceiptReadingOptions(),
            NullLogger<ClaudeReceiptReader>.Instance);

        var reading = await reader.ReadAsync(new ReceiptFile("x", contentType, [1, 2, 3]), TestContext.Current.CancellationToken);

        reading.ShouldBe(ReceiptReading.Manual(note));
    }

    [Fact]
    public async Task The_handler_fetches_the_file_reads_it_and_sends_a_masked_result()
    {
        var files = new FakeFiles(new ReceiptFile("lunch.jpg", "image/jpeg", [9, 9]));
        var reader = new FakeReader(new ReceiptReading("Sample Deli", "2026-12-23", 1599, "USD", 0.8, "Card 4111111111111111"));
        var handler = new ReceiptReceivedHandler(files, reader, new FixedClock(Now), NullLogger<ReceiptReceivedHandler>.Instance);
        var receipt = Receipt();

        var read = await handler.Handle(receipt, TestContext.Current.CancellationToken);

        files.Asked.ShouldBe([receipt.ReadLink]);
        reader.Read.Single().Content.ShouldBe(new byte[] { 9, 9 });
        read.Outcome.ShouldBe(ReceiptRead.Read);
        read.Merchant.ShouldBe("Sample Deli");
        read.TotalCents.ShouldBe(1599);
        read.Note.ShouldBe("Card ••••••••••••1111");
    }

    [Fact]
    public async Task A_link_that_ran_out_needs_manual_entry()
    {
        var reader = new FakeReader(new ReceiptReading("never", null, null, null, 1, null));
        var handler = new ReceiptReceivedHandler(new FakeFiles(null), reader, new FixedClock(Now), NullLogger<ReceiptReceivedHandler>.Instance);

        var read = await handler.Handle(Receipt(), TestContext.Current.CancellationToken);

        read.Outcome.ShouldBe(ReceiptRead.NeedsManualEntry);
        read.Note.ShouldBe("The file link ran out before the receipt was read. Use Read again.");
        reader.Read.ShouldBeEmpty();
    }

    [Fact]
    public async Task A_timeout_is_tried_again_but_shutting_down_still_cancels()
    {
        var handler = new ReceiptReceivedHandler(new TimingOutFiles(), new FakeReader(new ReceiptReading("never", null, null, null, 1, null)),
            new FixedClock(Now), NullLogger<ReceiptReceivedHandler>.Instance);

        // #52: Wolverine tries it again, and tells the API only after the last try.
        var e = await Should.ThrowAsync<IntakeUnavailableException>(() => handler.Handle(Receipt(), TestContext.Current.CancellationToken));
        e.Reason.ShouldBe(IntakeFailures.TookTooLong);

        using var stopping = new CancellationTokenSource();
        await stopping.CancelAsync();
        await Should.ThrowAsync<TaskCanceledException>(() => handler.Handle(Receipt(), stopping.Token));
    }

    [Fact]
    public async Task Without_an_api_key_every_receipt_needs_manual_entry()
    {
        var handler = new ReceiptReceivedHandler(new FakeFiles(new ReceiptFile("a.pdf", "application/pdf", [1])), new NoKeyReceiptReader(),
            new FixedClock(Now), NullLogger<ReceiptReceivedHandler>.Instance);

        var read = await handler.Handle(Receipt("application/pdf"), TestContext.Current.CancellationToken);

        read.Outcome.ShouldBe(ReceiptRead.NeedsManualEntry);
        read.Note.ShouldBe(NoKeyReceiptReader.Note);
    }

    [Fact]
    public void Only_a_configured_key_counts()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Anthropic:ApiKey"] = "" }).Build();
        ReceiptReadingOptions.ApiKey(config).ShouldBeNull();
    }

    private sealed class FakeFiles(ReceiptFile? file) : IReceiptFileSource
    {
        public List<string> Asked { get; } = [];

        public Task<ReceiptFile?> FetchAsync(ReceiptReceived receipt, CancellationToken ct)
        {
            Asked.Add(receipt.ReadLink);
            return Task.FromResult(file);
        }
    }

    /// <summary>Times out like HttpClient does: a TaskCanceledException that is not the caller's token.</summary>
    private sealed class TimingOutFiles : IReceiptFileSource
    {
        public Task<ReceiptFile?> FetchAsync(ReceiptReceived receipt, CancellationToken ct) =>
            Task.FromException<ReceiptFile?>(new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException(), ct));
    }

    private sealed class FakeReader(ReceiptReading reading) : IReceiptReader
    {
        public List<ReceiptFile> Read { get; } = [];

        public Task<ReceiptReading> ReadAsync(ReceiptFile file, CancellationToken ct)
        {
            Read.Add(file);
            return Task.FromResult(reading);
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}
