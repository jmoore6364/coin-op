using CoinOp.Clients;
using CoinOp.Contracts.Clients;
using CoinOp.Deadlines;

namespace CoinOp.Api.IntegrationTests;

// Worlds (#42): the pure rules of client requirements and of the dates Clients sends to Levels. No database.
public sealed class ClientRequirementRulesTests
{
    private static readonly DateOnly Today = new(2030, 5, 15);

    private static RequirementDetails Details(RequirementType type = RequirementType.CertificateOfInsurance, string? name = null,
        DateOnly? renewBy = null, RequirementRecurrence recurrence = RequirementRecurrence.Yearly, string? notes = null) =>
        new(type, name, renewBy ?? Today.AddDays(40), recurrence, null, notes);

    [Fact]
    public void A_requirement_without_a_name_is_called_after_its_type()
    {
        ClientRequirementRules.NameOf(RequirementType.CertificateOfInsurance, null).ShouldBe("Certificate of insurance");
        ClientRequirementRules.NameOf(RequirementType.BankProof, " ").ShouldBe("Bank proof");
        ClientRequirementRules.NameOf(RequirementType.WorkersCompForm, null).ShouldBe("Workers' comp form");
        ClientRequirementRules.NameOf(RequirementType.W9, null).ShouldBe("W-9");
        ClientRequirementRules.NameOf(RequirementType.Other, "  Sample   safety  plan ").ShouldBe("Sample safety plan");
    }

    [Fact]
    public void Validation_needs_a_name_for_other_and_dates_in_range()
    {
        ClientRequirementRules.Validate(Details()).ShouldBeEmpty();
        ClientRequirementRules.Validate(Details(RequirementType.Other)).ShouldContainKey("name");
        ClientRequirementRules.Validate(Details(RequirementType.Other, "Sample safety plan")).ShouldBeEmpty();
        ClientRequirementRules.Validate(Details(name: new string('a', ClientRequirementRules.MaxNameLength + 1))).ShouldContainKey("name");
        ClientRequirementRules.Validate(Details(renewBy: new DateOnly(1899, 12, 31))).ShouldContainKey("renewBy");
        ClientRequirementRules.Validate(Details(recurrence: (RequirementRecurrence)42)).ShouldContainKey("recurrence");
        ClientRequirementRules.Validate(Details(type: (RequirementType)42)).ShouldContainKey("type");
        ClientRequirementRules.Validate(Details(notes: new string('n', ClientRequirementRules.MaxNotesLength + 1))).ShouldContainKey("notes");
    }

    [Fact]
    public void Status_goes_from_current_to_due_soon_thirty_days_out_and_overdue_after_the_date()
    {
        ClientRequirementRules.StatusOn(Today.AddDays(ClientDeadlineRules.NoticeDays + 1), Today).ShouldBe(RequirementStatus.Current);
        ClientRequirementRules.StatusOn(Today.AddDays(ClientDeadlineRules.NoticeDays), Today).ShouldBe(RequirementStatus.DueSoon);
        ClientRequirementRules.StatusOn(Today, Today).ShouldBe(RequirementStatus.DueSoon);
        ClientRequirementRules.StatusOn(Today.AddDays(-1), Today).ShouldBe(RequirementStatus.Overdue);
        ClientRequirementRules.DaysLeft(Today.AddDays(-3), Today).ShouldBe(-3);
    }

    [Fact]
    public void The_next_renew_by_date_is_one_period_on_and_keeps_to_month_end()
    {
        var jan31 = new DateOnly(2031, 1, 31);
        ClientRequirementRules.NextRenewBy(jan31, 31, RequirementRecurrence.Monthly).ShouldBe(new DateOnly(2031, 2, 28));
        ClientRequirementRules.NextRenewBy(new DateOnly(2031, 2, 28), 31, RequirementRecurrence.Monthly).ShouldBe(new DateOnly(2031, 3, 31));
        ClientRequirementRules.NextRenewBy(jan31, 31, RequirementRecurrence.Quarterly).ShouldBe(new DateOnly(2031, 4, 30));
        ClientRequirementRules.NextRenewBy(new DateOnly(2032, 2, 29), 29, RequirementRecurrence.Yearly).ShouldBe(new DateOnly(2033, 2, 28));
        ClientRequirementRules.NextRenewBy(jan31, 31, RequirementRecurrence.None).ShouldBeNull();
    }

    [Fact]
    public void Renewing_moves_a_recurring_one_on_and_a_one_off_needs_a_later_date()
    {
        var yearly = new ClientRequirement();
        yearly.Apply(Details(renewBy: new DateOnly(2030, 6, 1)), DateTimeOffset.UnixEpoch);
        var (next, errors) = ClientRequirementRules.ValidateRenew(yearly, new RenewRequirementRequest(null, null));
        errors.ShouldBeEmpty();
        next.ShouldBe(new DateOnly(2031, 6, 1));
        ClientRequirementRules.ValidateRenew(yearly, new RenewRequirementRequest(new DateOnly(2030, 6, 1), null)).Errors.ShouldContainKey("nextRenewBy");
        ClientRequirementRules.ValidateRenew(yearly, new RenewRequirementRequest(new DateOnly(2030, 9, 1), null)).Next.ShouldBe(new DateOnly(2030, 9, 1));

        var once = new ClientRequirement();
        once.Apply(Details(recurrence: RequirementRecurrence.None, renewBy: new DateOnly(2030, 6, 1)), DateTimeOffset.UnixEpoch);
        ClientRequirementRules.ValidateRenew(once, new RenewRequirementRequest(null, null)).Errors.ShouldContainKey("nextRenewBy");

        var doc = Guid.NewGuid();
        yearly.Renew(next!.Value, doc, Today, DateTimeOffset.UnixEpoch);
        yearly.RenewBy.ShouldBe(new DateOnly(2031, 6, 1));
        yearly.DocumentId.ShouldBe(doc);
        yearly.LastRenewedOn.ShouldBe(Today);
        // Left out, the linked document stays.
        yearly.Renew(new DateOnly(2032, 6, 1), null, Today, DateTimeOffset.UnixEpoch);
        yearly.DocumentId.ShouldBe(doc);
    }

    [Fact]
    public void A_requirement_is_sent_once_per_date_from_thirty_days_out_and_also_when_already_overdue()
    {
        var due = Today.AddDays(ClientDeadlineRules.NoticeDays);
        ClientRequirementRules.RequirementNoticeDue(due, null, Today).ShouldBeTrue();
        ClientRequirementRules.RequirementNoticeDue(due.AddDays(1), null, Today).ShouldBeFalse();
        ClientRequirementRules.RequirementNoticeDue(due, due, Today).ShouldBeFalse();
        ClientRequirementRules.RequirementNoticeDue(due, due.AddYears(-1), Today).ShouldBeTrue();
        ClientRequirementRules.RequirementNoticeDue(Today.AddDays(-5), null, Today).ShouldBeTrue();
    }

    [Fact]
    public void Only_an_active_contract_ending_within_thirty_days_is_sent()
    {
        ClientRequirementRules.ContractNoticeDue(ContractStatus.Active, Today.AddDays(30), Today).ShouldBeTrue();
        ClientRequirementRules.ContractNoticeDue(ContractStatus.Active, Today, Today).ShouldBeTrue();
        ClientRequirementRules.ContractNoticeDue(ContractStatus.Active, Today.AddDays(31), Today).ShouldBeFalse();
        ClientRequirementRules.ContractNoticeDue(ContractStatus.Active, Today.AddDays(-1), Today).ShouldBeFalse();
        ClientRequirementRules.ContractNoticeDue(ContractStatus.Active, null, Today).ShouldBeFalse();
        ClientRequirementRules.ContractNoticeDue(ContractStatus.Draft, Today.AddDays(10), Today).ShouldBeFalse();
        ClientRequirementRules.ContractNoticeDue(ContractStatus.Ended, Today.AddDays(10), Today).ShouldBeFalse();
        var id = Guid.NewGuid();
        ClientRequirementRules.ContractNoticeKey(id, Today).ShouldNotBe(ClientRequirementRules.ContractNoticeKey(id, Today.AddDays(1)));
    }

    [Fact]
    public void Levels_names_a_contract_renewal_and_a_requirement_after_the_client()
    {
        var contract = Guid.NewGuid();
        var r = DeadlineSources.From(new ContractRenewalDue("t1", Guid.Empty, Guid.NewGuid(), contract, "Sample Client", "Retainer", Today, DateTimeOffset.UnixEpoch));
        r.Title.ShouldBe("Renew Sample Client: Retainer");
        r.Kind.ShouldBe(DeadlineKind.Renewal);
        r.DueDate.ShouldBe(Today);
        r.SourceModule.ShouldBe("Clients");
        r.SourceId.ShouldBe(contract);
        r.Key.ShouldBe($"Clients:{contract:N}:2030-05-15");

        var requirement = Guid.NewGuid();
        var q = DeadlineSources.From(new ClientRequirementDue("t1", Guid.Empty, Guid.NewGuid(), requirement, "Sample Client", "CertificateOfInsurance",
            "Certificate of insurance", Today, null, DateTimeOffset.UnixEpoch));
        q.Title.ShouldBe("Certificate of insurance for Sample Client");
        q.Kind.ShouldBe(DeadlineKind.ClientRequirement);
        q.SourceModule.ShouldBe("Clients");
        q.SourceId.ShouldBe(requirement);

        var long_ = DeadlineSources.From(new ContractRenewalDue("t1", Guid.Empty, Guid.NewGuid(), contract, new string('c', 120), new string('k', 120), Today, DateTimeOffset.UnixEpoch));
        long_.Title.Length.ShouldBe(DeadlineRules.MaxTitleLength);
        long_.Title.ShouldEndWith("…");
    }
}
