using CoinOp.Contracts.Documents;

namespace CoinOp.Intake.Worker.Tests;

// Only the last four digits of any account or card number are ever kept. Made-up numbers only.
public sealed class AccountNumbersTests
{
    [Theory]
    [InlineData("Card 4111111111111111", "Card ••••••••••••1111")]
    [InlineData("Visa 4242 4242 4242 4242 approved", "Visa •••• •••• •••• 4242 approved")]
    [InlineData("Acct 12-345-6789", "Acct ••-•••-6789")]
    [InlineData("12345", "•2345")]
    [InlineData("Store 1234", "Store 1234")]
    [InlineData("Total 12.50, 3 items", "Total 12.50, 3 items")]
    [InlineData("Sample Coffee Co", "Sample Coffee Co")]
    [InlineData("ending in 9876", "ending in 9876")]
    [InlineData("call 555 0100 1234", "call ••• •••• 1234")]
    [InlineData("trailing 123456-", "trailing ••3456-")]
    public void Masks_every_digit_run_longer_than_four_but_the_last_four(string text, string masked)
    {
        AccountNumbers.Mask(text).ShouldBe(masked);
    }

    [Fact]
    public void Leaves_nothing_to_mask_alone()
    {
        AccountNumbers.Mask(null).ShouldBeNull();
        AccountNumbers.Mask("").ShouldBe("");
    }
}
