using CoinOp.Contracts.Intake;
using CoinOp.Documents;
using Microsoft.AspNetCore.DataProtection;

namespace CoinOp.Api.IntegrationTests;

// AI intake of Inventory documents (#47): the pure rules. No database, no worker.
public sealed class VaultIntakeRulesTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly VaultReadLinks Links = new(new EphemeralDataProtectionProvider());

    private static VaultDocument Document(VaultDocumentType type) => new()
    {
        Id = Guid.NewGuid(),
        EntityId = Guid.NewGuid(),
        Type = type,
        Title = "Sample",
        CreatedAt = Now,
        IntakeNote = "old note",
        Versions = [new VaultFileVersion { Number = 1, FileName = "sample.pdf", ContentType = "application/pdf" },
                    new VaultFileVersion { Number = 2, FileName = "sample-2.pdf", ContentType = "application/pdf" }],
    };

    [Fact]
    public void Start_sends_the_current_version_and_waits()
    {
        var document = Document(VaultDocumentType.Contract);

        var request = VaultIntake.Start(document, "local", Links, Now).ShouldNotBeNull();

        document.IntakeStatus.ShouldBe(VaultIntakeStatus.Waiting);
        document.IntakeRequestId.ShouldBe(request.RequestId);
        document.IntakeNote.ShouldBeNull();
        request.FileName.ShouldBe("sample-2.pdf");
        request.DeclaredType.ShouldBe("Contract");
        request.RequestedAt.ShouldBe(Now);
        var link = request.ReadLink.ShouldNotBeNull();
        Links.Check(Uri.UnescapeDataString(link[(link.IndexOf("token=", StringComparison.Ordinal) + 6)..]))
            .ShouldBe(new VaultReadGrant("local", document.EntityId, document.Id, 2));
    }

    [Theory]
    [InlineData(VaultDocumentType.Passport)]
    [InlineData(VaultDocumentType.DriversLicense)]
    [InlineData(VaultDocumentType.StateId)]
    [InlineData(VaultDocumentType.GovernmentId)]
    public void A_personal_id_is_skipped_and_nothing_is_sent(VaultDocumentType type)
    {
        var document = Document(type);

        VaultIntake.Start(document, "local", Links, Now).ShouldBeNull();
        document.IntakeStatus.ShouldBe(VaultIntakeStatus.Skipped);
        document.IntakeRequestId.ShouldBeNull();
        IntakeDocumentKinds.IsPersonalId(type.ToString()).ShouldBeTrue();
    }

    [Theory]
    [InlineData(IntakeOutcomes.Read, 0, VaultIntakeStatus.NeedsReview)]
    [InlineData(IntakeOutcomes.NotRead, 0, VaultIntakeStatus.CouldNotRead)]
    [InlineData(IntakeOutcomes.Skipped, 0, VaultIntakeStatus.Skipped)]
    [InlineData(IntakeOutcomes.LooksLikePersonalId, 0, VaultIntakeStatus.Skipped)]
    [InlineData(IntakeOutcomes.LinkExpired, 1, VaultIntakeStatus.CouldNotRead)]
    [InlineData("SomethingNew", 0, VaultIntakeStatus.CouldNotRead)]
    public void The_answer_sets_the_status(string outcome, int retries, VaultIntakeStatus expected) =>
        VaultIntake.StatusAfter(outcome, retries).ShouldBe(expected);

    [Fact]
    public void A_run_out_link_is_sent_again_the_first_time() =>
        VaultIntake.StatusAfter(IntakeOutcomes.LinkExpired, 0).ShouldBeNull();

    [Fact]
    public void Only_the_answer_to_the_request_waited_on_counts()
    {
        var document = Document(VaultDocumentType.W9);
        var request = VaultIntake.Start(document, "local", Links, Now)!;
        IntakeCompleted Answer(Guid requestId, Guid entityId) =>
            new(requestId, "local", entityId, document.Id, IntakeDocumentKinds.Unknown, [], [], Now);

        VaultIntake.IsAwaited(document, Answer(request.RequestId, document.EntityId)).ShouldBeTrue();
        VaultIntake.IsAwaited(document, Answer(Guid.NewGuid(), document.EntityId)).ShouldBeFalse();
        VaultIntake.IsAwaited(document, Answer(request.RequestId, Guid.NewGuid())).ShouldBeFalse();
        document.IntakeStatus = VaultIntakeStatus.CouldNotRead;
        VaultIntake.IsAwaited(document, Answer(request.RequestId, document.EntityId)).ShouldBeFalse();
    }

    [Fact]
    public void The_note_is_masked() =>
        VaultIntake.NoteAfter(IntakeOutcomes.NotRead, "Account 123456789 unreadable").ShouldBe("Account •••••6789 unreadable");

    [Fact]
    public void Recording_a_reading_masks_every_value_but_plain_amounts()
    {
        var document = Document(VaultDocumentType.Other);
        var message = new IntakeCompleted(Guid.NewGuid(), "local", document.EntityId, document.Id, "Invoice",
            [new ExtractedField("amountCents", "125000", 2), new ExtractedField("invoiceNumber", "INV-100042", 0.8),
             new ExtractedField("totalCents", "1250 or 4111111111111111", 0.5), new ExtractedField(" ", "x", 1)],
            [new SuggestedDeadline("Invoice due 4111111111111111", new DateOnly(2027, 2, 1), "Routing 021000021")], Now, IntakeOutcomes.Read, null, double.NaN);

        VaultIntake.Record(document, message, VaultIntakeStatus.NeedsReview);

        document.IntakeKind.ShouldBe("Invoice");
        document.IntakeKindConfidence.ShouldBe(0);
        document.IntakeFields.ShouldBe([
            new VaultIntakeField("amountCents", "125000", 1),
            new VaultIntakeField("invoiceNumber", "INV-••0042", 0.8),
            new VaultIntakeField("totalCents", "1250 or ••••••••••••1111", 0.5),
        ]);
        document.IntakeDeadlines.ShouldBe([new VaultSuggestedDeadline("Invoice due ••••••••••••1111", new DateOnly(2027, 2, 1), "Routing •••••0021")]);
    }

    [Theory]
    [InlineData(IntakeOutcomes.LooksLikePersonalId, VaultIntakeStatus.Skipped)]
    [InlineData(IntakeOutcomes.NotRead, VaultIntakeStatus.CouldNotRead)]
    public void Nothing_read_is_kept_unless_the_document_was_read(string outcome, VaultIntakeStatus status)
    {
        var document = Document(VaultDocumentType.Other);
        document.IntakeKind = "Contract";
        document.IntakeFields = [new VaultIntakeField("title", "old", 1)];
        var message = new IntakeCompleted(Guid.NewGuid(), "local", document.EntityId, document.Id, IntakeDocumentKinds.GovernmentId,
            [new ExtractedField("number", "X1234567", 1)], [new SuggestedDeadline("Expires", new DateOnly(2030, 1, 1), "")], Now, outcome, "Note");

        VaultIntake.Record(document, message, status);

        document.IntakeStatus.ShouldBe(status);
        document.IntakeKind.ShouldBeNull();
        document.IntakeFields.ShouldBeEmpty();
        document.IntakeDeadlines.ShouldBeEmpty();
    }
}
