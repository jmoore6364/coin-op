using CoinOp.Contracts.Documents;
using CoinOp.Contracts.Subscriptions;
using CoinOp.Deadlines;

namespace CoinOp.Api.IntegrationTests;

// Levels (#33): the pure rules that turn other modules' events into deadlines. No database.
public sealed class DeadlineSourceRulesTests
{
    private static readonly Guid Entity = Guid.Parse("0b9f6a52-3c1d-4b8e-9a51-0c0f1e7d2a01");
    private static readonly DateOnly Day = new(2030, 5, 31);

    [Fact]
    public void An_expiring_document_is_a_renewal_named_after_it_due_on_its_expiry_date()
    {
        var id = Guid.NewGuid();
        var s = DeadlineSources.From(new DocumentExpiring(id, "t1", Entity, "Sample COI", "CertificateOfInsurance", Day, DateTimeOffset.UnixEpoch));

        s.Title.ShouldBe("Renew Sample COI");
        s.DueDate.ShouldBe(Day);
        s.EntityId.ShouldBe(Entity);
        s.TenantId.ShouldBe("t1");
        s.SourceModule.ShouldBe("Documents");
        s.SourceId.ShouldBe(id);
        s.Notes.ShouldBeNull();
        s.Key.ShouldBe($"Documents:{id:N}:2030-05-31");
    }

    [Fact]
    public void A_renewal_due_is_named_after_the_vendor_and_a_drained_one_gets_a_note()
    {
        var id = Guid.NewGuid();
        var due = new RenewalDue(id, "t1", Entity, "Sample Streaming", 1_299, "USD", Day, false, DateTimeOffset.UnixEpoch);

        var s = DeadlineSources.From(due);
        s.Title.ShouldBe("Sample Streaming renews");
        s.DueDate.ShouldBe(Day);
        s.SourceModule.ShouldBe("Subscriptions");
        s.Notes.ShouldBeNull();
        s.Key.ShouldBe($"Subscriptions:{id:N}:2030-05-31");

        DeadlineSources.From(due with { Drained = true }).Notes!.ShouldStartWith("Unused for 60 days or more");
    }

    [Fact]
    public void The_key_changes_with_the_date_and_the_source()
    {
        var id = Guid.NewGuid();
        DeadlineSources.Key("Documents", id, Day).ShouldNotBe(DeadlineSources.Key("Documents", id, Day.AddDays(1)));
        DeadlineSources.Key("Documents", id, Day).ShouldNotBe(DeadlineSources.Key("Subscriptions", id, Day));
        DeadlineSources.Key("Documents", id, Day).ShouldNotBe(DeadlineSources.Key("Documents", Guid.NewGuid(), Day));
    }

    [Fact]
    public void Titles_fit_the_limit_and_tidy_the_name()
    {
        DeadlineSources.Title("Renew ", "  Sample   license  ", "").ShouldBe("Renew Sample license");
        DeadlineSources.Title("", "   ", " renews").ShouldBe("Untitled renews");
        DeadlineSources.Title("Renew ", null, "").ShouldBe("Renew Untitled");

        var exact = new string('a', DeadlineRules.MaxTitleLength - "Renew ".Length);
        DeadlineSources.Title("Renew ", exact, "").ShouldBe("Renew " + exact);

        var long_ = DeadlineSources.Title("", new string('b', 300), " renews");
        long_.Length.ShouldBe(DeadlineRules.MaxTitleLength);
        long_.ShouldEndWith("… renews");
        DeadlineRules.Validate(new DeadlineDetails(long_, DeadlineKind.Renewal, Day, null, DeadlineRecurrence.None)).ShouldBeEmpty();
    }
}
