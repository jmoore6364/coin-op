using CoinOp.Clients;
using CoinOp.Contracts.Ledger;

namespace CoinOp.Api.IntegrationTests;

// Worlds (#40): scoring which expected payment a deposit is. Pure, no database. Made-up names only.
public sealed class PaymentMatchingRulesTests
{
    private static readonly Guid Entity = Guid.NewGuid();
    private static readonly Guid OtherEntity = Guid.NewGuid();
    private static DateOnly D(int y, int m, int d) => new(y, m, d);

    private static readonly Client Client = new() { Id = Guid.NewGuid(), EntityId = Entity, Name = "Sample Client", PayerNames = ["SAMPLE CLIENT LLC", "SCL Payments"] };

    private static ExpectedPayment Payment(long cents, DateOnly due, bool estimate = false, string? invoice = null, long? invoiced = null) => new()
    {
        Id = Guid.NewGuid(), EntityId = Entity, ClientId = Client.Id, ContractId = Guid.NewGuid(), Label = "Retainer",
        DueDate = due, ScheduledCents = cents, ScheduledIsEstimate = estimate, InvoiceNumber = invoice, InvoicedCents = invoiced,
        Status = ExpectedPaymentStatus.Expected,
    };

    private static Deposit Deposit(long cents, DateOnly on, string description = "DEPOSIT", Guid? entity = null) => new()
    {
        Id = Guid.NewGuid(), EntityId = entity ?? Entity, PostedOn = on, AmountCents = cents, Description = description,
    };

    [Fact]
    public void Exact_amount_on_the_due_date_scores_amount_and_date()
    {
        var s = PaymentMatching.Score(Deposit(250_000, D(2027, 3, 1)), Payment(250_000, D(2027, 3, 1)), Client).ShouldNotBeNull();

        s.Score.ShouldBe(PaymentMatching.ExactAmount + PaymentMatching.OnTheDay);
        s.Reasons.ShouldBe(["Exact amount", "On the due date"]);
        s.CloseToEstimate.ShouldBeFalse();
        s.CanBePartial.ShouldBeFalse();
        s.DaysFromDue.ShouldBe(0);
    }

    [Fact]
    public void Payer_name_is_found_ignoring_case_and_spacing()
    {
        var s = PaymentMatching.Score(Deposit(99_00, D(2027, 3, 4), "ACH credit  sample client llc  ref"), Payment(250_000, D(2027, 3, 1)), Client)
            .ShouldNotBeNull();

        s.Score.ShouldBe(PaymentMatching.PayerName + PaymentMatching.WithinThreeDays);
        s.Reasons.ShouldBe(["Payer name \"SAMPLE CLIENT LLC\" in the description", "3 days after the due date"]);
        s.CanBePartial.ShouldBeTrue();
    }

    [Fact]
    public void Invoice_number_is_the_strongest_sign_and_is_found_masked_too()
    {
        var plain = PaymentMatching.Score(Deposit(250_000, D(2027, 3, 1), "Wire inv-1001"), Payment(250_000, D(2027, 3, 1), invoice: "INV-1001"), Client)
            .ShouldNotBeNull();
        plain.Score.ShouldBe(PaymentMatching.ExactAmount + PaymentMatching.InvoiceNumber + PaymentMatching.OnTheDay);
        plain.Reasons.ShouldContain("Invoice INV-1001 in the description");

        // The ledger keeps only the last four digits of a long number: the invoice is still found.
        var masked = PaymentMatching.Score(Deposit(1_00, D(2027, 3, 1), "Wire INV ••••3456"), Payment(250_000, D(2027, 3, 1), invoice: "INV 123456"), Client)
            .ShouldNotBeNull();
        masked.Reasons.ShouldContain("Invoice INV 123456 in the description");
    }

    [Fact]
    public void An_hourly_estimate_matches_within_the_tolerance_and_is_flagged()
    {
        var p = Payment(100_000, D(2027, 3, 31), estimate: true);

        var near = PaymentMatching.Score(Deposit(109_000, D(2027, 4, 2)), p, Client).ShouldNotBeNull();
        near.CloseToEstimate.ShouldBeTrue();
        near.Reasons.ShouldBe(["Within 10% of the estimate", "2 days after the due date"]);
        near.Score.ShouldBe(PaymentMatching.NearEstimate + PaymentMatching.WithinThreeDays);

        PaymentMatching.Score(Deposit(111_000, D(2027, 4, 2)), p, Client).ShouldBeNull();
        // Not for a fixed amount: only exact counts.
        PaymentMatching.Score(Deposit(109_000, D(2027, 4, 2)), Payment(100_000, D(2027, 3, 31)), Client).ShouldBeNull();
        // Once invoiced, the amount is no estimate.
        PaymentMatching.Score(Deposit(109_000, D(2027, 4, 2)), Payment(100_000, D(2027, 3, 31), estimate: true, invoiced: 100_000), Client).ShouldBeNull();
    }

    [Fact]
    public void An_hourly_payment_without_an_estimate_matches_by_name_only()
    {
        var p = Payment(0, D(2027, 3, 31), estimate: true);

        PaymentMatching.Score(Deposit(123_45, D(2027, 3, 31)), p, Client).ShouldBeNull();
        var s = PaymentMatching.Score(Deposit(123_45, D(2027, 3, 31), "SCL PAYMENTS"), p, Client).ShouldNotBeNull();
        s.CanBePartial.ShouldBeTrue();
    }

    [Theory]
    [InlineData(-10, true)]
    [InlineData(-11, false)]
    [InlineData(30, true)]
    [InlineData(31, false)]
    public void Only_deposits_from_ten_days_before_to_thirty_after_the_due_date(int days, bool suggested)
    {
        var due = D(2027, 3, 1);
        var s = PaymentMatching.Score(Deposit(250_000, due.AddDays(days)), Payment(250_000, due), Client);

        (s is not null).ShouldBe(suggested);
        if (s is not null) s.Score.ShouldBe(PaymentMatching.ExactAmount + PaymentMatching.InTheWindow);
    }

    [Fact]
    public void A_date_alone_is_not_enough()
    {
        PaymentMatching.Score(Deposit(1_00, D(2027, 3, 1), "Interest"), Payment(250_000, D(2027, 3, 1)), Client).ShouldBeNull();
    }

    [Fact]
    public void Another_entity_money_out_rejected_and_closed_payments_are_never_suggested()
    {
        var p = Payment(250_000, D(2027, 3, 1));

        PaymentMatching.Score(Deposit(250_000, D(2027, 3, 1), "SAMPLE CLIENT LLC", OtherEntity), p, Client).ShouldBeNull();
        PaymentMatching.Score(Deposit(-250_000, D(2027, 3, 1), "SAMPLE CLIENT LLC"), p, Client).ShouldBeNull();

        var rejected = Deposit(250_000, D(2027, 3, 1));
        rejected.Rejected.Add(p.Id);
        PaymentMatching.Score(rejected, p, Client).ShouldBeNull();

        foreach (var status in new[] { ExpectedPaymentStatus.Received, ExpectedPaymentStatus.Waived })
        {
            var closed = Payment(250_000, D(2027, 3, 1));
            closed.Status = status;
            PaymentMatching.Score(Deposit(250_000, D(2027, 3, 1)), closed, Client).ShouldBeNull();
        }
    }

    [Fact]
    public void After_a_partial_payment_the_rest_is_what_matches_exactly()
    {
        var p = Payment(250_000, D(2027, 3, 1));
        p.ReceivedCents = 100_000;

        var s = PaymentMatching.Score(Deposit(150_000, D(2027, 3, 5)), p, Client).ShouldNotBeNull();
        s.Reasons[0].ShouldBe("Exact amount still expected");
        PaymentMatching.Score(Deposit(250_000, D(2027, 3, 5)), p, Client).ShouldBeNull();
    }

    [Fact]
    public void Suggest_keeps_the_best_three_highest_score_first_then_the_nearest_due_date()
    {
        var feb = Payment(250_000, D(2027, 2, 1));
        var mar = Payment(250_000, D(2027, 3, 1));
        var apr = Payment(250_000, D(2027, 4, 1));
        var marInvoice = Payment(250_000, D(2027, 3, 3), invoice: "INV-7");
        var none = Payment(1_00, D(2027, 3, 1));
        var deposit = Deposit(250_000, D(2027, 3, 2), "Wire INV-7");
        var lonely = Deposit(5_00, D(2027, 3, 2));

        var result = PaymentMatching.Suggest([deposit, lonely], [feb, apr, mar, marInvoice, none], new Dictionary<Guid, Client> { [Client.Id] = Client });

        var (d, suggestions) = result.ShouldHaveSingleItem();
        d.ShouldBe(deposit);
        suggestions.Select(s => s.Payment).ShouldBe([marInvoice, mar, feb]);
        suggestions.Count.ShouldBe(PaymentMatching.MaxSuggestions);
    }

    [Fact]
    public void A_partial_match_needs_less_than_what_is_still_expected()
    {
        var p = Payment(250_000, D(2027, 3, 1));

        PaymentMatching.ValidateMatch(Deposit(100_000, D(2027, 3, 1)), p, partial: true).ShouldBeEmpty();
        PaymentMatching.ValidateMatch(Deposit(250_000, D(2027, 3, 1)), p, partial: true).ShouldContainKey("partial");
        PaymentMatching.ValidateMatch(Deposit(300_000, D(2027, 3, 1)), p, partial: false).ShouldBeEmpty();
        PaymentMatching.ValidateMatch(Deposit(300_000, D(2027, 3, 1)), Payment(0, D(2027, 3, 1), estimate: true), partial: true).ShouldBeEmpty();
    }

    [Fact]
    public void A_match_is_refused_for_a_taken_deposit_or_a_closed_payment()
    {
        var p = Payment(250_000, D(2027, 3, 1));
        var d = Deposit(250_000, D(2027, 3, 1));

        PaymentMatching.CannotMatch(d, p, depositTaken: false).ShouldBeNull();
        PaymentMatching.CannotMatch(d, p, depositTaken: true).ShouldNotBeNull();
        p.Status = ExpectedPaymentStatus.Waived;
        PaymentMatching.CannotMatch(d, p, depositTaken: false).ShouldBe("That payment was waived.");
    }

    [Fact]
    public void The_kept_deposit_masks_long_numbers_again()
    {
        var d = Clients.Deposit.From(new TransactionRecorded("t", Entity, Guid.NewGuid(), Guid.NewGuid(), D(2027, 3, 1), 100, "From acct 123456789", DateTimeOffset.UnixEpoch));

        d.Description.ShouldBe("From acct ••••6789");
    }
}
