using CoinOp.Clients;
using CoinOp.Contracts.Documents;
using CoinOp.Contracts.Intake;
using CoinOp.Deadlines;
using CoinOp.Documents;

namespace CoinOp.Api.IntegrationTests;

// The review queue (#50): the pure rules of Inventory, Levels and Worlds. No database, no worker. Made-up names only.
public sealed class ReviewQueueRulesTests
{
    private static readonly DateTimeOffset Now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly ContractDocumentBilling Retainer = new("Retainer", AmountCents: 250_000, Every: "Monthly", DueDay: 1);

    private static VaultDocument Waiting(VaultDocumentType type = VaultDocumentType.Other)
    {
        var request = Guid.NewGuid();
        return new VaultDocument
        {
            Id = Guid.NewGuid(),
            EntityId = Guid.NewGuid(),
            Type = type,
            Title = "Sample scan",
            CreatedAt = Now,
            IntakeStatus = VaultIntakeStatus.NeedsReview,
            IntakeRequestId = request,
            IntakeKind = IntakeDocumentKinds.Contract,
            Versions = [new VaultFileVersion { Number = 1, FileName = "sample.pdf", ContentType = "application/pdf" }],
        };
    }

    private static DeadlineSuggested Suggested(VaultDocument d, int index, string title = "Give notice", string kind = "Renewal") =>
        new(d.IntakeRequestId!.Value, "local", d.EntityId, d.Id, index, IntakeDocumentKinds.Contract, title, new DateOnly(2027, 11, 1), "Notice date", kind, Now);

    [Fact]
    public void A_suggestion_id_is_the_same_for_the_same_request_and_place_only()
    {
        var request = Guid.NewGuid();
        VaultReview.SuggestionId(request, 0).ShouldBe(VaultReview.SuggestionId(request, 0));
        VaultReview.SuggestionId(request, 0).ShouldNotBe(VaultReview.SuggestionId(request, 1));
        VaultReview.SuggestionId(request, 0).ShouldNotBe(VaultReview.SuggestionId(Guid.NewGuid(), 0));
    }

    [Fact]
    public void A_suggestion_is_kept_masked_and_only_for_the_request_waited_on()
    {
        var d = Waiting();
        var kept = VaultReview.Suggestion(Suggested(d, 0, "Pay card 4111 1111 1111 1111\n soon", "whatever"));
        kept.Id.ShouldBe(VaultReview.SuggestionId(d.IntakeRequestId!.Value, 0));
        kept.Title.ShouldBe("Pay card •••• •••• •••• 1111 soon");
        kept.Kind.ShouldBe(IntakeDeadlineKinds.Task);

        VaultReview.Accepts(d, Suggested(d, 0)).ShouldBeTrue();
        // While it is still being read, too: it may come before the classification.
        d.IntakeStatus = VaultIntakeStatus.Waiting;
        VaultReview.Accepts(d, Suggested(d, 0)).ShouldBeTrue();
        VaultReview.Accepts(d, Suggested(d, 0) with { RequestId = Guid.NewGuid() }).ShouldBeFalse();
        VaultReview.Accepts(d, Suggested(d, 0) with { EntityId = Guid.NewGuid() }).ShouldBeFalse();
        VaultReview.Accepts(d, Suggested(d, VaultIntake.MaxDeadlines)).ShouldBeFalse();
        VaultReview.Accepts(d, Suggested(d, 0, " ")).ShouldBeFalse();
        VaultReview.Accepts(d, Suggested(d, 0) with { DocumentKind = IntakeDocumentKinds.GovernmentId }).ShouldBeFalse();
        foreach (var status in new[] { VaultIntakeStatus.Filed, VaultIntakeStatus.Rejected, VaultIntakeStatus.Skipped, VaultIntakeStatus.CouldNotRead })
        {
            d.IntakeStatus = status;
            VaultReview.Accepts(d, Suggested(d, 0)).ShouldBeFalse();
        }
        VaultReview.Accepts(Waiting(VaultDocumentType.Passport), Suggested(Waiting(), 0)).ShouldBeFalse();
    }

    [Fact]
    public void Only_the_current_requests_suggestions_are_pending_soonest_first()
    {
        var d = Waiting();
        var later = VaultReview.Suggestion(Suggested(d, 0) with { DueOn = new DateOnly(2027, 12, 31) });
        var sooner = VaultReview.Suggestion(Suggested(d, 1));
        var older = VaultReview.Suggestion(Suggested(d, 0) with { RequestId = Guid.NewGuid() });
        var other = VaultReview.Suggestion(Suggested(Waiting(), 0));

        VaultReview.PendingOf(d, [later, older, other, sooner]).ShouldBe([sooner, later]);
        d.IntakeStatus = VaultIntakeStatus.Filed;
        VaultReview.PendingOf(d, [later, sooner]).ShouldBeEmpty();
    }

    [Theory]
    [InlineData(IntakeDocumentKinds.Contract, VaultDocumentType.Other, VaultDocumentType.Contract)]
    [InlineData(IntakeDocumentKinds.Contract, VaultDocumentType.Agreement, VaultDocumentType.Agreement)]
    [InlineData(IntakeDocumentKinds.W9, VaultDocumentType.Other, VaultDocumentType.W9)]
    [InlineData(IntakeDocumentKinds.CertificateOfInsurance, VaultDocumentType.License, VaultDocumentType.CertificateOfInsurance)]
    [InlineData(IntakeDocumentKinds.Invoice, VaultDocumentType.Other, VaultDocumentType.Other)]
    [InlineData(IntakeDocumentKinds.Receipt, VaultDocumentType.Other, VaultDocumentType.Other)]
    [InlineData(IntakeDocumentKinds.BankStatement, VaultDocumentType.Formation, VaultDocumentType.Formation)]
    [InlineData(IntakeDocumentKinds.Other, VaultDocumentType.GoodStanding, VaultDocumentType.GoodStanding)]
    public void A_kind_files_the_document_as_its_own_type_or_keeps_the_one_uploaded(string kind, VaultDocumentType current, VaultDocumentType expected) =>
        VaultReview.TypeFor(kind, current).ShouldBe(expected);

    [Fact]
    public void A_government_id_can_never_be_filed_from_the_queue()
    {
        VaultReview.FileableKinds.ShouldNotContain(IntakeDocumentKinds.GovernmentId);
        VaultReview.FileableKinds.Count.ShouldBe(IntakeDocumentKinds.Classified.Count - 1);
    }

    [Fact]
    public void Confirming_files_the_document_and_names_the_events_masked()
    {
        var d = Waiting();
        var kept = VaultReview.Suggestion(Suggested(d, 0));
        var dropped = VaultReview.Suggestion(Suggested(d, 1, "Contract ends"));
        var request = new ConfirmReviewRequest(IntakeDocumentKinds.Contract, "Sample retainer acct 123456789012", new DateOnly(2027, 12, 31), new DateOnly(2027, 1, 1),
            [new ConfirmReviewDeadline(kept.Id, "Give notice, card 4111111111111111", new DateOnly(2027, 10, 30))],
            new ConfirmReviewContract(null, "Sample Client 000-45-6789", "Sample retainer", new DateOnly(2027, 1, 1), null, Retainer));
        VaultReview.Validate(request, [kept, dropped]).ShouldBeEmpty();

        var events = VaultReview.Confirm(d, request, [kept, dropped], "local", Now);

        d.IntakeStatus.ShouldBe(VaultIntakeStatus.Filed);
        d.Type.ShouldBe(VaultDocumentType.Contract);
        d.Title.ShouldBe("Sample retainer acct ••••••••9012");
        d.ExpiresOn.ShouldBe(new DateOnly(2027, 12, 31));
        d.DocumentDate.ShouldBe(new DateOnly(2027, 1, 1));
        d.FiledAt.ShouldBe(Now);
        kept.Chosen.ShouldBeTrue();
        dropped.Chosen.ShouldBeFalse();

        var deadline = events.OfType<DocumentDeadlineConfirmed>().ShouldHaveSingleItem();
        deadline.ShouldBe(new DocumentDeadlineConfirmed("local", d.EntityId, d.Id, kept.Id, "Give notice, card ••••••••••••1111", new DateOnly(2027, 10, 30),
            "Renewal", "Notice date", Now));
        var contract = events.OfType<ContractDocumentConfirmed>().ShouldHaveSingleItem();
        contract.ClientName.ShouldBe("Sample Client •••-••-6789");
        contract.Title.ShouldBe("Sample retainer");
        contract.Billing.ShouldBe(Retainer);
        contract.ContractId.ShouldNotBe(Guid.Empty);
        events.Count.ShouldBe(2);
    }

    [Fact]
    public void Only_a_contract_drafts_a_contract()
    {
        var d = Waiting();
        var events = VaultReview.Confirm(d, new ConfirmReviewRequest(IntakeDocumentKinds.W9, "Sample W-9", null, null, null,
            new ConfirmReviewContract(null, "Sample Client", "x", new DateOnly(2027, 1, 1), null, Retainer)), [], "local", Now);
        events.ShouldBeEmpty();
        d.Type.ShouldBe(VaultDocumentType.W9);
    }

    [Fact]
    public void Rejecting_keeps_nothing_read()
    {
        var d = Waiting();
        d.IntakeFields = [new VaultIntakeField("title", "Sample", 1)];
        d.IntakeDeadlinesExpected = 2;

        VaultReview.Reject(d, Now);

        d.IntakeStatus.ShouldBe(VaultIntakeStatus.Rejected);
        d.IntakeKind.ShouldBeNull();
        d.IntakeFields.ShouldBeEmpty();
        d.IntakeDeadlinesExpected.ShouldBe(0);
        d.Title.ShouldBe("Sample scan");
    }

    [Fact]
    public void Billing_terms_are_checked_as_Worlds_checks_them()
    {
        var launch = new ContractDocumentMilestone("Launch", 500_000, new DateOnly(2027, 6, 1));
        ContractDocumentBillingRules.Problems(Retainer).ShouldBeEmpty();
        ContractDocumentBillingRules.Problems(new ContractDocumentBilling("Hourly", HourlyRateCents: 15_000, Cadence: "BiWeekly", ExpectedHours: 40)).ShouldBeEmpty();
        ContractDocumentBillingRules.Problems(new ContractDocumentBilling("Milestone", Milestones: [launch])).ShouldBeEmpty();

        ContractDocumentBillingRules.Problems(null).Keys.ShouldBe(["billing.kind"]);
        ContractDocumentBillingRules.Problems(new ContractDocumentBilling("Barter")).Keys.ShouldBe(["billing.kind"]);
        ContractDocumentBillingRules.Problems(new ContractDocumentBilling("Retainer", AmountCents: 0, Every: "Weekly", DueDay: 32)).Keys
            .ShouldBe(["billing.amountCents", "billing.every", "billing.dueDay"], ignoreOrder: true);
        ContractDocumentBillingRules.Problems(new ContractDocumentBilling("Hourly", HourlyRateCents: ContractDocumentBillingRules.MaxAmountCents + 1, ExpectedHours: 0)).Keys
            .ShouldBe(["billing.hourlyRateCents", "billing.cadence", "billing.expectedHours"], ignoreOrder: true);
        ContractDocumentBillingRules.Problems(new ContractDocumentBilling("Milestone"), "contract.billing").Keys.ShouldBe(["contract.billing.milestones"]);
        ContractDocumentBillingRules.Problems(new ContractDocumentBilling("Milestone", Milestones: [launch with { AmountCents = 0 }])).Keys.ShouldBe(["billing.milestones"]);
        ContractDocumentBillingRules.Problems(new ContractDocumentBilling("Milestone", Milestones: [launch with { Name = " " }])).Keys.ShouldBe(["billing.milestones"]);

        // Worlds reads the same terms in its own shape, and checks them the same way.
        ContractFromDocument.Terms(Retainer).ShouldBe(BillingTerms.Retainer(250_000, RetainerPeriod.Monthly, 1));
        ContractFromDocument.Terms(new ContractDocumentBilling("Hourly", HourlyRateCents: 15_000, Cadence: "BiWeekly", ExpectedHours: 40))
            .ShouldBe(BillingTerms.Hourly(15_000, InvoiceCadence.BiWeekly, 40));
        ContractFromDocument.Terms(new ContractDocumentBilling("Milestone", Milestones: [launch]))!
            .Milestones.ShouldNotBeNull().ShouldHaveSingleItem().ShouldBe(new Milestone("Launch", 500_000, new DateOnly(2027, 6, 1)));
        ContractFromDocument.Terms(new ContractDocumentBilling("Barter")).ShouldBeNull();
        ContractFromDocument.Terms(new ContractDocumentBilling("Retainer", AmountCents: 1, Every: "Weekly", DueDay: 1)).ShouldBeNull();
    }

    [Fact]
    public void Worlds_picks_the_client_by_id_then_by_name_ignoring_case()
    {
        var entity = Guid.NewGuid();
        var named = new Client { Id = Guid.NewGuid(), EntityId = entity, Name = "Sample Client" };
        var picked = new Client { Id = Guid.NewGuid(), EntityId = entity, Name = "Sample Other" };
        var elsewhere = new Client { Id = Guid.NewGuid(), EntityId = Guid.NewGuid(), Name = "Sample Client" };
        ContractDocumentConfirmed Event(Guid? clientId, string name) =>
            new("local", entity, Guid.NewGuid(), Guid.NewGuid(), clientId, name, "Sample", new DateOnly(2027, 1, 1), null, Retainer, Now);

        ContractFromDocument.ClientFor(Event(picked.Id, "Sample Client"), [named, picked]).ShouldBe(picked);
        ContractFromDocument.ClientFor(Event(null, " sample CLIENT "), [elsewhere, named, picked]).ShouldBe(named);
        // Another entity's client is never used, picked or named.
        ContractFromDocument.ClientFor(Event(elsewhere.Id, "Nobody"), [elsewhere, named]).ShouldBeNull();
        ContractFromDocument.ClientFor(Event(null, "Sample Client"), [elsewhere]).ShouldBeNull();
        ContractFromDocument.ClientName("  ").ShouldBe(ContractFromDocument.UnnamedClient);
        ContractFromDocument.Title(new string('x', 200)).Length.ShouldBe(ContractRules.MaxTitleLength);
    }

    [Fact]
    public void Levels_makes_the_kept_suggestion_a_deadline_from_Inventory()
    {
        var e = new DocumentDeadlineConfirmed("local", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Give notice: Sample retainer",
            new DateOnly(2027, 11, 1), "Renewal", " Notice date ", Now);

        var source = DeadlineSources.From(e);

        source.SourceModule.ShouldBe(DeadlineSources.Documents);
        source.SourceId.ShouldBe(e.DocumentId);
        source.DueDate.ShouldBe(e.DueOn);
        source.Title.ShouldBe("Give notice: Sample retainer");
        source.Notes.ShouldBe("Notice date");
        source.Kind.ShouldBe(DeadlineKind.Renewal);
        // The same key as the document's own expiry notice for that day, so the two never make two deadlines.
        source.Key.ShouldBe(DeadlineSources.From(new DocumentExpiring(e.DocumentId, "local", e.EntityId, "Sample", "Other", e.DueOn, Now)).Key);

        DeadlineSources.KindOf("task").ShouldBe(DeadlineKind.Task);
        DeadlineSources.KindOf("Filing").ShouldBe(DeadlineKind.Filing);
        DeadlineSources.KindOf("7").ShouldBe(DeadlineKind.Task);
        DeadlineSources.KindOf(null).ShouldBe(DeadlineKind.Task);
        DeadlineSources.From(e with { Reason = null }).Notes.ShouldBeNull();
    }
}
