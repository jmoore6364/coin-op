using CoinOp.Clients;

namespace CoinOp.Api.IntegrationTests;

// Worlds (#39): the payments a contract's terms say to expect, and bringing saved ones in line. Pure, no database.
public sealed class ExpectedPaymentScheduleTests
{
    private static DateOnly D(int y, int m, int d) => new(y, m, d);
    private static readonly DateTimeOffset At = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);

    private static Contract Active(BillingTerms terms, DateOnly start, DateOnly? end = null)
    {
        var c = new Contract();
        c.Apply(new ContractDrafted(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Sample contract", start, end, terms, At));
        c.Apply(new ContractSigned(c.Id, start, At));
        return c;
    }

    [Fact]
    public void A_draft_has_no_expected_payments()
    {
        var c = new Contract();
        c.Apply(new ContractDrafted(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Draft", D(2027, 1, 1), null,
            BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1), At));

        ExpectedPaymentSchedule.For(c, D(2027, 1, 1)).ShouldBeEmpty();
    }

    [Fact]
    public void A_contract_ended_without_being_signed_has_no_expected_payments()
    {
        var c = new Contract();
        c.Apply(new ContractDrafted(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "Draft", D(2026, 1, 1), null,
            BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1), At));
        c.Apply(new ContractEnded(c.Id, D(2026, 12, 31), "Never went ahead", At));

        c.Status.ShouldBe(ContractStatus.Ended);
        ExpectedPaymentSchedule.For(c, D(2026, 12, 31)).ShouldBeEmpty();
    }

    [Fact]
    public void A_monthly_retainer_is_due_on_its_day_since_the_start_and_three_months_ahead_clamped_to_month_end()
    {
        var c = Active(BillingTerms.Retainer(250_000, RetainerPeriod.Monthly, 31), D(2026, 11, 15));

        var list = ExpectedPaymentSchedule.For(c, D(2027, 1, 10));

        list.Select(p => p.DueDate).ShouldBe([D(2026, 11, 30), D(2026, 12, 31), D(2027, 1, 31), D(2027, 2, 28), D(2027, 3, 31)]);
        list.ShouldAllBe(p => p.AmountCents == 250_000 && !p.IsEstimate && p.Kind == BillingKind.Retainer);
        list[3].Label.ShouldBe("Retainer for February 2027");
        // Apr 30 is past the horizon (three months from Jan 10).
    }

    [Fact]
    public void A_retainer_due_day_before_the_start_begins_the_next_month_and_quarters_follow_every_three_months()
    {
        var c = Active(BillingTerms.Retainer(900_000, RetainerPeriod.Quarterly, 5), D(2027, 1, 10));

        var list = ExpectedPaymentSchedule.For(c, D(2027, 6, 1));

        list.Select(p => p.DueDate).ShouldBe([D(2027, 2, 5), D(2027, 5, 5), D(2027, 8, 5)]);
        list[0].Label.ShouldBe("Retainer for the quarter from February 2027");
    }

    [Fact]
    public void Hourly_monthly_is_one_estimate_per_calendar_month_due_at_its_end()
    {
        var c = Active(BillingTerms.Hourly(15_000, InvoiceCadence.Monthly, 20), D(2027, 1, 15));

        var list = ExpectedPaymentSchedule.For(c, D(2027, 1, 20));

        list.Select(p => (p.PeriodStart, p.PeriodEnd)).ShouldBe([
            (D(2027, 1, 15), D(2027, 1, 31)), (D(2027, 2, 1), D(2027, 2, 28)), (D(2027, 3, 1), D(2027, 3, 31))]);
        list.ShouldAllBe(p => p.IsEstimate && p.AmountCents == 300_000 && p.DueDate == p.PeriodEnd);
        list[1].Label.ShouldBe("Hours Feb 1 – Feb 28, 2027");
        // Apr 1 to Apr 30 is due after the horizon (Apr 20).
    }

    [Fact]
    public void Hourly_every_two_weeks_counts_from_the_start_and_without_expected_hours_has_no_estimate()
    {
        var c = Active(BillingTerms.Hourly(15_000, InvoiceCadence.BiWeekly), D(2027, 1, 4));

        var list = ExpectedPaymentSchedule.For(c, D(2027, 1, 4));

        list.First().PeriodStart.ShouldBe(D(2027, 1, 4));
        list.First().DueDate.ShouldBe(D(2027, 1, 17));
        list[1].PeriodStart.ShouldBe(D(2027, 1, 18));
        list.Last().DueDate.ShouldBeLessThanOrEqualTo(D(2027, 4, 4));
        list.Count.ShouldBe(6);
        list.ShouldAllBe(p => p.AmountCents == 0 && p.IsEstimate);
    }

    [Fact]
    public void Milestones_are_one_each_whenever_they_are_due_but_not_after_the_end()
    {
        var c = Active(BillingTerms.ByMilestone(
            new Milestone("Design", 200_000, D(2027, 3, 1)),
            new Milestone("Launch", 400_000, D(2028, 6, 1)),
            new Milestone("Support", 100_000, D(2029, 1, 1))), D(2027, 1, 1), D(2028, 12, 31));

        var list = ExpectedPaymentSchedule.For(c, D(2027, 1, 1));

        list.Select(p => (p.Label, p.AmountCents, p.DueDate)).ShouldBe([("Design", 200_000L, D(2027, 3, 1)), ("Launch", 400_000L, D(2028, 6, 1))]);
    }

    [Fact]
    public void A_rate_change_applies_from_its_effective_date()
    {
        var c = Active(BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1), D(2027, 1, 1));
        c.Apply(new RateChanged(c.Id, D(2027, 3, 1), BillingTerms.Retainer(120_000, RetainerPeriod.Monthly, 1), At));

        var list = ExpectedPaymentSchedule.For(c, D(2027, 2, 15));

        list.Select(p => (p.DueDate, p.AmountCents)).ShouldBe([
            (D(2027, 1, 1), 100_000L), (D(2027, 2, 1), 100_000L), (D(2027, 3, 1), 120_000L), (D(2027, 4, 1), 120_000L), (D(2027, 5, 1), 120_000L)]);
    }

    [Fact]
    public void A_change_of_kind_mid_stream_splits_the_periods()
    {
        var c = Active(BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1), D(2027, 1, 1));
        c.Apply(new RateChanged(c.Id, D(2027, 2, 15), BillingTerms.Hourly(10_000, InvoiceCadence.Monthly, 10), At));

        var list = ExpectedPaymentSchedule.For(c, D(2027, 1, 1));

        list.Select(p => (p.Kind, p.DueDate)).ShouldBe([
            (BillingKind.Retainer, D(2027, 1, 1)), (BillingKind.Retainer, D(2027, 2, 1)),
            (BillingKind.Hourly, D(2027, 2, 28)), (BillingKind.Hourly, D(2027, 3, 31))]);
        list[2].PeriodStart.ShouldBe(D(2027, 2, 15));
    }

    [Fact]
    public void Nothing_is_due_after_the_end_date_or_the_day_it_ended_and_a_renewal_extends()
    {
        var c = Active(BillingTerms.Hourly(10_000, InvoiceCadence.Monthly, 10), D(2027, 1, 1), D(2027, 2, 15));

        ExpectedPaymentSchedule.For(c, D(2027, 1, 1)).Select(p => p.DueDate).ShouldBe([D(2027, 1, 31), D(2027, 2, 15)]);

        c.Apply(new ContractRenewed(c.Id, D(2027, 12, 31), BillingTerms.Retainer(50_000, RetainerPeriod.Monthly, 20), At));
        ExpectedPaymentSchedule.For(c, D(2027, 1, 1)).Select(p => (p.Kind, p.DueDate)).ShouldBe([
            (BillingKind.Hourly, D(2027, 1, 31)), (BillingKind.Hourly, D(2027, 2, 15)), (BillingKind.Retainer, D(2027, 2, 20)),
            (BillingKind.Retainer, D(2027, 3, 20))]);

        c.Apply(new ContractEnded(c.Id, D(2027, 2, 25), "Done", At));
        ExpectedPaymentSchedule.For(c, D(2027, 1, 1)).Select(p => p.DueDate).ShouldBe([D(2027, 1, 31), D(2027, 2, 15), D(2027, 2, 20)]);
    }

    [Fact]
    public void Ids_are_stable_for_the_contract_and_key()
    {
        var contract = Guid.NewGuid();
        ExpectedPaymentSchedule.StableId(contract, "R:2027-01-01").ShouldBe(ExpectedPaymentSchedule.StableId(contract, "R:2027-01-01"));
        ExpectedPaymentSchedule.StableId(contract, "R:2027-01-01").ShouldNotBe(ExpectedPaymentSchedule.StableId(contract, "R:2027-02-01"));
        ExpectedPaymentSchedule.StableId(contract, "R:2027-01-01").ShouldNotBe(ExpectedPaymentSchedule.StableId(Guid.NewGuid(), "R:2027-01-01"));
    }

    [Fact]
    public void Reconcile_adds_once_updates_unsettled_ones_and_never_touches_settled_ones()
    {
        var c = Active(BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1), D(2027, 1, 1));
        var first = ExpectedPaymentSchedule.Reconcile(c, [], ExpectedPaymentSchedule.For(c, D(2027, 1, 1)), At);
        first.Added.Count.ShouldBe(4);
        var saved = first.Added;

        // Made again: nothing new.
        var again = ExpectedPaymentSchedule.Reconcile(c, saved, ExpectedPaymentSchedule.For(c, D(2027, 1, 1)), At);
        again.Added.ShouldBeEmpty();
        again.Changed.ShouldBeEmpty();
        again.Removed.ShouldBeEmpty();

        // February is invoiced and March waived; then new terms from February, due on the 5th.
        saved[1].InvoicedCents = 95_000;
        saved[2].Status = ExpectedPaymentStatus.Waived;
        c.Apply(new RateChanged(c.Id, D(2027, 2, 1), BillingTerms.Retainer(120_000, RetainerPeriod.Monthly, 1), At));
        var changed = ExpectedPaymentSchedule.Reconcile(c, saved, ExpectedPaymentSchedule.For(c, D(2027, 1, 1)), At);
        changed.Added.ShouldBeEmpty();
        changed.Changed.ShouldHaveSingleItem().DueDate.ShouldBe(D(2027, 4, 1));
        saved[3].ScheduledCents.ShouldBe(120_000);
        saved[1].AmountCents.ShouldBe(95_000);
        saved[2].ScheduledCents.ShouldBe(100_000);

        // Ended in February: the unsettled April one goes, the settled ones stay.
        c.Apply(new ContractEnded(c.Id, D(2027, 2, 10), "Done", At));
        var ended = ExpectedPaymentSchedule.Reconcile(c, saved, ExpectedPaymentSchedule.For(c, D(2027, 1, 1)), At);
        ended.Removed.ShouldHaveSingleItem().DueDate.ShouldBe(D(2027, 4, 1));
    }

    [Fact]
    public void Overdue_is_an_expected_payment_past_its_due_date()
    {
        var p = new ExpectedPayment { DueDate = D(2027, 1, 1), Status = ExpectedPaymentStatus.Expected };
        p.StatusOn(D(2027, 1, 1)).ShouldBe(ExpectedPaymentStatus.Expected);
        p.StatusOn(D(2027, 1, 2)).ShouldBe(ExpectedPaymentStatus.Overdue);
        p.Status = ExpectedPaymentStatus.Waived;
        p.StatusOn(D(2027, 1, 2)).ShouldBe(ExpectedPaymentStatus.Waived);
    }

    [Fact]
    public void Invoice_needs_an_amount_and_a_short_number()
    {
        ExpectedPaymentSchedule.ValidateInvoice(new SetInvoiceRequest(1, null)).ShouldBeEmpty();
        ExpectedPaymentSchedule.ValidateInvoice(new SetInvoiceRequest(0, null)).Keys.ShouldBe(["amountCents"]);
        ExpectedPaymentSchedule.ValidateInvoice(new SetInvoiceRequest(5, new string('9', 41))).Keys.ShouldBe(["invoiceNumber"]);
    }
}
