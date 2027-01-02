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
}
