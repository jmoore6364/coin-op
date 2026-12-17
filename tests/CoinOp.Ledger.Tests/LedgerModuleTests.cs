using CoinOp.SharedKernel;

namespace CoinOp.Ledger.Tests;

public sealed class LedgerModuleTests
{
    [Fact]
    public void Ledger_is_event_sourced_in_its_own_schema()
    {
        var module = new LedgerModule();

        module.Schema.ShouldBe("ledger");
        module.EventSourced.ShouldBeTrue();
        module.ArcadeName.ShouldBe("Coins");
    }
}

public sealed class MoneyTests
{
    [Fact]
    public void Adds_and_subtracts_in_the_same_currency()
    {
        var total = Money.Usd(49.99m) + Money.Usd(38m) - Money.Usd(10m);

        total.ShouldBe(Money.Usd(77.99m));
    }

    [Fact]
    public void Refuses_to_mix_currencies()
    {
        Should.Throw<InvalidOperationException>(() => Money.Usd(1m) + new Money(1m, "EUR"));
    }

    [Fact]
    public void Formats_dollars()
    {
        Money.Usd(-1234.5m).ToString().ShouldBe("-$1,234.50");
    }
}
