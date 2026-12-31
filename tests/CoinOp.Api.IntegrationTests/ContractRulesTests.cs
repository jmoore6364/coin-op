using CoinOp.Clients;

namespace CoinOp.Api.IntegrationTests;

// Worlds (#38): the contract stream's transitions, its projection and the billing terms. Pure, no database.
public sealed class ContractRulesTests
{
    private static DateOnly D(int y, int m, int d) => new(y, m, d);
    private static readonly DateTimeOffset At = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly BillingTerms Retainer = BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1);

    private static Contract Drafted(DateOnly? end = null)
    {
        var c = new Contract();
        c.Apply(new ContractDrafted(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Sample retainer", D(2027, 1, 1), end, Retainer, At));
        return c;
    }

    private static Contract Signed(DateOnly? end = null)
    {
        var c = Drafted(end);
        c.Apply(new ContractSigned(c.Id, D(2027, 1, 1), At));
        return c;
    }

    private static Contract Ended()
    {
        var c = Signed(D(2027, 12, 31));
        c.Apply(new ContractEnded(c.Id, D(2027, 6, 30), "Done", At));
        return c;
    }

    [Fact]
    public void Only_a_draft_can_be_signed()
    {
        ContractRules.CannotSign(Drafted()).ShouldBeNull();
        ContractRules.CannotSign(Signed()).ShouldNotBeNull();
        ContractRules.CannotSign(Ended()).ShouldNotBeNull();
    }

    [Fact]
    public void Terms_change_until_the_contract_ends()
    {
        ContractRules.CannotChangeRate(Drafted()).ShouldBeNull();
        ContractRules.CannotChangeRate(Signed()).ShouldBeNull();
        ContractRules.CannotChangeRate(Ended()).ShouldNotBeNull();
    }

    [Fact]
    public void Only_a_signed_contract_with_an_end_date_can_be_renewed()
    {
        ContractRules.CannotRenew(Drafted(D(2027, 12, 31))).ShouldNotBeNull();
        ContractRules.CannotRenew(Signed()).ShouldNotBeNull();
        ContractRules.CannotRenew(Signed(D(2027, 12, 31))).ShouldBeNull();
        ContractRules.CannotRenew(Ended()).ShouldNotBeNull();
    }

    [Fact]
    public void Ends_once()
    {
        ContractRules.CannotEnd(Drafted()).ShouldBeNull();
        ContractRules.CannotEnd(Signed()).ShouldBeNull();
        ContractRules.CannotEnd(Ended()).ShouldNotBeNull();
    }

    [Fact]
    public void The_projection_keeps_each_period_of_terms_and_the_history()
    {
        var c = Signed(D(2027, 12, 31));
        var raise = BillingTerms.Retainer(120_000, RetainerPeriod.Monthly, 1);
        c.Apply(new RateChanged(c.Id, D(2027, 4, 1), raise, At));
        // The same day again replaces that period.
        var fix = BillingTerms.Retainer(125_000, RetainerPeriod.Monthly, 1);
        c.Apply(new RateChanged(c.Id, D(2027, 4, 1), fix, At));
        c.Apply(new ContractRenewed(c.Id, D(2028, 12, 31), null, At));
        var hourly = BillingTerms.Hourly(10_000, InvoiceCadence.Monthly);
        c.Apply(new ContractRenewed(c.Id, D(2029, 12, 31), hourly, At));

        c.Status.ShouldBe(ContractStatus.Active);
        c.EndDate.ShouldBe(D(2029, 12, 31));
        c.Rates.ShouldBe([new TermsPeriod(D(2027, 1, 1), Retainer), new TermsPeriod(D(2027, 4, 1), fix), new TermsPeriod(D(2029, 1, 1), hourly)]);
        c.Terms.ShouldBe(hourly);
        c.History.Select(h => h.Change).ShouldBe([ContractChange.Drafted, ContractChange.Signed, ContractChange.RateChanged,
            ContractChange.RateChanged, ContractChange.Renewed, ContractChange.Renewed]);
    }

    [Fact]
    public void Rate_changes_start_within_the_contract_and_not_before_the_latest_terms()
    {
        var c = Signed(D(2027, 12, 31));
        c.Apply(new RateChanged(c.Id, D(2027, 6, 1), Retainer, At));

        ContractRules.ValidateRateChange(c, new ChangeRateRequest(D(2027, 6, 1), Retainer)).ShouldBeEmpty();
        ContractRules.ValidateRateChange(c, new ChangeRateRequest(D(2027, 12, 31), Retainer)).ShouldBeEmpty();
        ContractRules.ValidateRateChange(c, new ChangeRateRequest(D(2027, 5, 31), Retainer)).Keys.ShouldBe(["effectiveOn"]);
        ContractRules.ValidateRateChange(c, new ChangeRateRequest(D(2026, 12, 31), Retainer)).Keys.ShouldBe(["effectiveOn"]);
        ContractRules.ValidateRateChange(c, new ChangeRateRequest(D(2028, 1, 1), Retainer)).Keys.ShouldBe(["effectiveOn"]);
    }

    [Fact]
    public void A_renewal_moves_the_end_date_later_and_an_end_is_not_before_signing()
    {
        var c = Signed(D(2027, 12, 31));
        ContractRules.ValidateRenew(c, new RenewContractRequest(D(2028, 1, 1), null)).ShouldBeEmpty();
        ContractRules.ValidateRenew(c, new RenewContractRequest(D(2027, 12, 31), null)).Keys.ShouldBe(["newEndDate"]);
        ContractRules.ValidateRenew(c, new RenewContractRequest(D(2028, 12, 31), new BillingTerms(BillingKind.Hourly))).Keys
            .ShouldBe(["terms.hourlyRateCents", "terms.cadence"], ignoreOrder: true);

        ContractRules.ValidateEnd(c, new EndContractRequest(D(2027, 1, 1), "Wrapped up")).ShouldBeEmpty();
        ContractRules.ValidateEnd(c, new EndContractRequest(D(2026, 12, 31), "Wrapped up")).Keys.ShouldBe(["endedOn"]);
        ContractRules.ValidateEnd(c, new EndContractRequest(D(2027, 6, 1), new string('x', 201))).Keys.ShouldBe(["reason"]);
        // A draft was never signed, so it can be ended on any day.
        ContractRules.ValidateEnd(Drafted(), new EndContractRequest(D(2020, 1, 1), "Declined")).ShouldBeEmpty();
    }

    [Fact]
    public void Clean_keeps_only_the_fields_of_the_kind()
    {
        var mixed = new BillingTerms(BillingKind.Hourly, AmountCents: 5, Every: RetainerPeriod.Quarterly, DueDay: 3,
            HourlyRateCents: 9_000, Cadence: InvoiceCadence.BiWeekly, ExpectedHours: 10, Milestones: [new Milestone("x", 1, D(2027, 1, 1))]);
        ContractRules.Clean(mixed).ShouldBe(BillingTerms.Hourly(9_000, InvoiceCadence.BiWeekly, 10));

        var milestones = ContractRules.Clean(new BillingTerms(BillingKind.Milestone, AmountCents: 5,
            Milestones: [new Milestone(" Launch ", 300, D(2027, 6, 1)), new Milestone("Design", 200, D(2027, 3, 1))]));
        milestones.AmountCents.ShouldBeNull();
        milestones.Milestones!.ShouldBe([new Milestone("Design", 200, D(2027, 3, 1)), new Milestone("Launch", 300, D(2027, 6, 1))]);
    }

    [Fact]
    public void Estimates_a_period_for_a_retainer_and_hourly_with_expected_hours()
    {
        ContractRules.PeriodEstimateCents(Retainer).ShouldBe(100_000);
        ContractRules.PeriodEstimateCents(BillingTerms.Hourly(12_500, InvoiceCadence.Monthly, 20)).ShouldBe(250_000);
        ContractRules.PeriodEstimateCents(BillingTerms.Hourly(12_500, InvoiceCadence.Monthly)).ShouldBeNull();
        ContractRules.PeriodEstimateCents(BillingTerms.ByMilestone(new Milestone("Design", 200, D(2027, 3, 1)))).ShouldBeNull();
    }

    [Fact]
    public void Validates_each_kind_of_terms()
    {
        Errors(Retainer).ShouldBeEmpty();
        Errors(BillingTerms.Retainer(100, RetainerPeriod.Quarterly, 31)).ShouldBeEmpty();
        Errors(BillingTerms.Retainer(ContractRules.MaxAmountCents + 1, RetainerPeriod.Monthly, 0)).ShouldBe(["terms.amountCents", "terms.dueDay"], ignoreOrder: true);
        Errors(BillingTerms.Hourly(15_000, InvoiceCadence.BiWeekly)).ShouldBeEmpty();
        Errors(BillingTerms.Hourly(15_000, InvoiceCadence.BiWeekly, ContractRules.MaxExpectedHours + 1)).ShouldBe(["terms.expectedHours"]);
        Errors(BillingTerms.ByMilestone(new Milestone("Design", 200, D(2027, 3, 1)))).ShouldBeEmpty();
        Errors(BillingTerms.ByMilestone(new Milestone(" ", 200, D(2027, 3, 1)))).ShouldBe(["terms.milestones"]);
        Errors(BillingTerms.ByMilestone(new Milestone("Design", 0, D(2027, 3, 1)))).ShouldBe(["terms.milestones"]);
        Errors(BillingTerms.ByMilestone(new Milestone("Design", 1, D(1800, 3, 1)))).ShouldBe(["terms.milestones"]);
        Errors(null).ShouldBe(["terms"]);
        Errors(new BillingTerms((BillingKind)99)).ShouldBe(["terms.kind"]);
    }

    private static List<string> Errors(BillingTerms? t)
    {
        var errors = new Dictionary<string, string[]>();
        ContractRules.ValidateTerms(t, errors);
        return errors.Keys.ToList();
    }

    [Fact]
    public void Payer_names_are_trimmed_and_kept_once()
    {
        ClientRules.CleanPayerNames([" SAMPLE CLIENT ", "sample client", null, "", "SMPL"]).ShouldBe(["SAMPLE CLIENT", "SMPL"]);
        var other = new Client { Name = "Sample Client Two", PayerNames = ["SMPL"] };
        ClientRules.Validate(new ClientDetails("Sample Client", ["smpl"], null), [other]).Keys.ShouldBe(["payerNames"]);
        ClientRules.Validate(new ClientDetails("Sample Client", ["OTHER"], null), [other]).ShouldBeEmpty();
        ClientRules.Validate(new ClientDetails("Sample Client", [.. Enumerable.Range(0, 21).Select(i => $"P{i}")], null), []).Keys.ShouldBe(["payerNames"]);
    }
}
