using CoinOp.Clients;

namespace CoinOp.Api.IntegrationTests;

// Worlds (#41): received against expected per contract and per client, and the renewal calendar. Pure, no database.
public sealed class ContractProgressTests
{
    private static DateOnly D(int y, int m, int d) => new(y, m, d);
    private static readonly DateTimeOffset At = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Entity = Guid.NewGuid();

    private static Contract Draft(BillingTerms terms, DateOnly start, DateOnly? end = null, Guid? clientId = null, string title = "Sample contract")
    {
        var c = new Contract();
        c.Apply(new ContractDrafted(Guid.NewGuid(), clientId ?? Guid.NewGuid(), Entity, title, start, end, terms, At));
        return c;
    }

    private static Contract Active(BillingTerms terms, DateOnly start, DateOnly? end = null, Guid? clientId = null, string title = "Sample contract")
    {
        var c = Draft(terms, start, end, clientId, title);
        c.Apply(new ContractSigned(c.Id, start, At));
        return c;
    }

    /// <summary>The expected payments as the module saves them on <paramref name="today"/>.</summary>
    private static List<ExpectedPayment> Saved(Contract c, DateOnly today) =>
        ExpectedPaymentSchedule.Reconcile(c, [], ExpectedPaymentSchedule.For(c, today), At).Added;

    private static Client Client(string name) => new() { Id = Guid.NewGuid(), EntityId = Entity, Name = name };

    [Fact]
    public void A_retainer_with_an_end_date_shows_received_against_expected_to_date_and_over_the_term()
    {
        // $1,000 a month on the 1st for 2027: twelve payments, $12,000 over the term.
        var c = Active(BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1), D(2027, 1, 1), D(2027, 12, 31));
        var today = D(2027, 4, 10);
        var saved = Saved(c, today); // Jan to Jul (three months ahead)
        saved.Count.ShouldBe(7);
        saved[0].ReceivedCents = 100_000; saved[0].Status = ExpectedPaymentStatus.Received; // Jan received
        saved[1].ReceivedCents = 40_000; // Feb: part received, overdue
        saved[2].Status = ExpectedPaymentStatus.Waived; // Mar waived
        // Apr 1 is overdue; May 1 on is not due yet.

        var p = ContractProgress.For(c, saved, today);

        p.ExpectedToDateCents.ShouldBe(300_000); // Jan, Feb, Apr
        p.ReceivedToDateCents.ShouldBe(140_000);
        p.ReceivedCents.ShouldBe(140_000);
        p.ToDateIsEstimate.ShouldBeFalse();
        p.TermExpectedCents.ShouldBe(1_100_000); // twelve less the waived one
        p.TermIsEstimate.ShouldBeFalse();
        p.TermEnd.ShouldBe(D(2027, 12, 31));
        p.OverdueCount.ShouldBe(2);
        p.OverdueCents.ShouldBe(160_000); // $600 left of Feb, $1,000 of Apr
        p.Overdue.Select(o => (o.DueDate, o.DaysOverdue)).ShouldBe([(D(2027, 2, 1), 68), (D(2027, 4, 1), 9)]);
        p.Overdue.ShouldAllBe(o => o.ContractTitle == "Sample contract" && o.ContractId == c.Id);
    }

    [Fact]
    public void Money_received_ahead_of_its_due_date_counts_as_received_but_not_to_date()
    {
        var c = Active(BillingTerms.Retainer(50_000, RetainerPeriod.Monthly, 15), D(2027, 1, 1), D(2027, 6, 30));
        var today = D(2027, 1, 20);
        var saved = Saved(c, today);
        saved.Single(s => s.DueDate == D(2027, 2, 15)).ReceivedCents = 50_000;
        saved.Single(s => s.DueDate == D(2027, 2, 15)).Status = ExpectedPaymentStatus.Received;

        var p = ContractProgress.For(c, saved, today);

        p.ExpectedToDateCents.ShouldBe(50_000);
        p.ReceivedToDateCents.ShouldBe(0);
        p.ReceivedCents.ShouldBe(50_000);
        p.TermExpectedCents.ShouldBe(300_000);
        p.OverdueCount.ShouldBe(1);
    }

    [Fact]
    public void An_invoiced_amount_replaces_the_estimate_in_both_figures()
    {
        // $100 an hour, 10 hours a month expected: $1,000 estimates until invoiced.
        var c = Active(BillingTerms.Hourly(10_000, InvoiceCadence.Monthly, 10), D(2027, 1, 1), D(2027, 3, 31));
        var today = D(2027, 2, 5);
        var saved = Saved(c, today);
        saved[0].InvoicedCents = 125_000;

        var p = ContractProgress.For(c, saved, today);

        p.ExpectedToDateCents.ShouldBe(125_000);
        p.ToDateIsEstimate.ShouldBeFalse();
        p.TermExpectedCents.ShouldBe(325_000);
        p.TermIsEstimate.ShouldBeTrue();
    }

    [Fact]
    public void An_open_ended_retainer_or_hourly_term_has_no_total_but_open_ended_milestones_do()
    {
        var today = D(2027, 3, 10);
        var retainer = Active(BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1), D(2027, 1, 1));
        ContractProgress.For(retainer, Saved(retainer, today), today).TermExpectedCents.ShouldBeNull();
        ContractProgress.For(retainer, Saved(retainer, today), today).TermEnd.ShouldBeNull();

        var milestones = Active(BillingTerms.ByMilestone(new Milestone("Design", 200_000, D(2027, 2, 1)), new Milestone("Launch", 400_000, D(2028, 6, 1))),
            D(2027, 1, 1));
        var p = ContractProgress.For(milestones, Saved(milestones, today), today);
        p.TermExpectedCents.ShouldBe(600_000);
        p.ExpectedToDateCents.ShouldBe(200_000);
        p.OverdueCount.ShouldBe(1);
    }

    [Fact]
    public void Hourly_without_expected_hours_has_no_term_total_and_counts_what_is_not_estimated()
    {
        var c = Active(BillingTerms.Hourly(10_000, InvoiceCadence.Monthly), D(2027, 1, 1), D(2027, 12, 31));
        var today = D(2027, 3, 10);

        var p = ContractProgress.For(c, Saved(c, today), today);

        p.TermExpectedCents.ShouldBeNull();
        p.NotEstimatedCount.ShouldBe(2); // Jan and Feb
        p.ExpectedToDateCents.ShouldBe(0);
        p.ToDateIsEstimate.ShouldBeTrue();
    }

    [Fact]
    public void An_ended_contract_counts_up_to_the_day_it_ended()
    {
        var c = Active(BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1), D(2027, 1, 1), D(2027, 12, 31));
        c.Apply(new ContractEnded(c.Id, D(2027, 3, 15), "Wrapped up early", At));
        var today = D(2027, 5, 1);

        var p = ContractProgress.For(c, Saved(c, today), today);

        p.TermEnd.ShouldBe(D(2027, 3, 15));
        p.TermExpectedCents.ShouldBe(300_000);
        p.ExpectedToDateCents.ShouldBe(300_000);
        p.Status.ShouldBe(ContractStatus.Ended);
    }

    [Fact]
    public void A_client_adds_up_its_own_signed_contracts_and_lists_their_overdue_payments_oldest_first()
    {
        var client = Client("Sample Client");
        var today = D(2027, 3, 10);
        var a = Active(BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1), D(2027, 1, 1), D(2027, 12, 31), client.Id, "Retainer");
        var b = Active(BillingTerms.ByMilestone(new Milestone("Kickoff", 50_000, D(2027, 2, 20))), D(2027, 2, 1), null, client.Id, "Project");
        var draft = Draft(BillingTerms.Retainer(999_00, RetainerPeriod.Monthly, 1), D(2027, 1, 1), null, client.Id, "Not signed");
        var otherClient = Active(BillingTerms.Retainer(70_000, RetainerPeriod.Monthly, 1), D(2027, 1, 1), null, Guid.NewGuid(), "Someone else's");
        var saved = new[] { a, b, otherClient }.SelectMany(c => Saved(c, today)).ToList();
        saved.First(p => p.ContractId == a.Id).ReceivedCents = 100_000;
        saved.First(p => p.ContractId == a.Id).Status = ExpectedPaymentStatus.Received;

        var p = ContractProgress.ForClient(client, [a, b, draft, otherClient], saved, today);

        p.Contracts.Select(c => c.Title).ShouldBe(["Project", "Retainer"]);
        p.ExpectedToDateCents.ShouldBe(350_000); // three retainers and the kickoff
        p.ReceivedToDateCents.ShouldBe(100_000);
        p.ReceivedCents.ShouldBe(100_000);
        p.OverdueCount.ShouldBe(3);
        p.OverdueCents.ShouldBe(250_000);
        p.Overdue.Select(o => o.Label).ShouldBe(["Retainer for February 2027", "Kickoff", "Retainer for March 2027"]);
        p.ClientName.ShouldBe("Sample Client");
    }

    [Fact]
    public void The_calendar_lists_active_contract_ends_and_open_milestones_for_the_next_twelve_months_by_date()
    {
        var one = Client("Sample Client");
        var two = Client("Sample Client Two");
        var today = D(2027, 3, 10);
        var ending = Active(BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1), D(2026, 4, 1), D(2027, 3, 31), one.Id, "Ends soon");
        var later = Active(BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1), D(2027, 1, 1), D(2028, 3, 10), two.Id, "Ends in a year");
        var tooFar = Active(BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1), D(2027, 1, 1), D(2028, 3, 11), two.Id, "Too far");
        var ended = Active(BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1), D(2027, 1, 1), D(2027, 6, 30), one.Id, "Ended");
        ended.Apply(new ContractEnded(ended.Id, D(2027, 3, 1), "Done", At));
        var draft = Draft(BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1), D(2027, 1, 1), D(2027, 5, 1), one.Id, "Draft");
        var project = Active(BillingTerms.ByMilestone(
            new Milestone("Overdue one", 10_000, D(2027, 3, 1)),
            new Milestone("Paid one", 20_000, D(2027, 5, 1)),
            new Milestone("Design", 30_000, D(2027, 6, 1)),
            new Milestone("Launch", 40_000, D(2027, 3, 31))), D(2027, 1, 1), null, two.Id, "Project");
        var saved = Saved(project, today);
        saved.Single(p => p.Label == "Paid one").Status = ExpectedPaymentStatus.Received;

        var cal = ContractProgress.Calendar([one, two], [ending, later, tooFar, ended, draft, project], saved, today);

        cal.From.ShouldBe(today);
        cal.To.ShouldBe(D(2028, 3, 10));
        cal.Entries.Select(e => (e.Date, e.Kind, e.Label)).ShouldBe([
            (D(2027, 3, 31), CalendarEntryKind.ContractEnds, "Ends soon"),
            (D(2027, 3, 31), CalendarEntryKind.MilestoneDue, "Launch"),
            (D(2027, 6, 1), CalendarEntryKind.MilestoneDue, "Design"),
            (D(2028, 3, 10), CalendarEntryKind.ContractEnds, "Ends in a year"),
        ]);
        var first = cal.Entries[0];
        first.DaysLeft.ShouldBe(21);
        first.ClientName.ShouldBe("Sample Client");
        first.CanRenew.ShouldBeTrue();
        first.AmountCents.ShouldBeNull();
        var design = cal.Entries[2];
        design.AmountCents.ShouldBe(30_000);
        design.ContractTitle.ShouldBe("Project");
        design.ClientName.ShouldBe("Sample Client Two");
    }
    [Fact]
    public void An_active_contract_past_its_end_date_is_on_the_calendar_as_lapsed_however_long_ago()
    {
        var one = Client("Sample Client");
        var today = D(2027, 3, 10);
        var lapsed = Active(BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1), D(2026, 1, 1), D(2027, 3, 5), one.Id, "Lapsed");
        var longAgo = Active(BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1), D(2024, 1, 1), D(2025, 1, 31), one.Id, "Long ago");
        var endsToday = Active(BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1), D(2026, 1, 1), D(2027, 3, 10), one.Id, "Ends today");
        var ended = Active(BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1), D(2026, 1, 1), D(2027, 2, 28), one.Id, "Ended");
        ended.Apply(new ContractEnded(ended.Id, D(2027, 2, 28), "Done", At));
        var openEnded = Active(BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1), D(2026, 1, 1), null, one.Id, "Open-ended");
        var draft = Draft(BillingTerms.Retainer(100_000, RetainerPeriod.Monthly, 1), D(2026, 1, 1), D(2027, 1, 1), one.Id, "Draft");

        var cal = ContractProgress.Calendar([one], [lapsed, longAgo, endsToday, ended, openEnded, draft], [], today);

        cal.Entries.Select(e => (e.Date, e.Kind, e.Label, e.DaysLeft)).ShouldBe([
            (D(2025, 1, 31), CalendarEntryKind.ContractLapsed, "Long ago", -768),
            (D(2027, 3, 5), CalendarEntryKind.ContractLapsed, "Lapsed", -5),
            (D(2027, 3, 10), CalendarEntryKind.ContractEnds, "Ends today", 0),
        ]);
        cal.Entries.ShouldAllBe(e => e.CanRenew && e.ClientName == "Sample Client" && e.AmountCents == null);
    }
}
