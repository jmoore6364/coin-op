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
    [InlineData("Card 4111.1111.1111.1234", "Card ••••.••••.••••.1234")]
    [InlineData("Card 4111/1111/1111/1234", "Card ••••/••••/••••/1234")]
    [InlineData("Total 1234.56", "Total 1234.56")]
    [InlineData("Total 12345.67", "Total •2345.67")]
    public void Masks_every_digit_run_longer_than_four_but_the_last_four(string text, string masked)
    {
        AccountNumbers.Mask(text).ShouldBe(masked);
    }

    [Theory]
    [InlineData("Read on 2026-12-25")]
    [InlineData("Read on 12-25-2026")]
    [InlineData("Read on 12/25/2026 and 2026/12/25")]
    [InlineData("Read on 25.12.2026")]
    [InlineData("Due 12/25/26")]
    public void Dates_stay_as_written(string text)
    {
        AccountNumbers.Mask(text).ShouldBe(text);
        AccountNumbers.MaskFolded(text).ShouldBe(text);
    }

    [Theory]
    [InlineData("Paid 2026-12-25 card 4111 1111 1111 1234", "Paid 2026-12-25 card •••• •••• •••• 1234")]
    [InlineData("Invoice 1234 2026-12-25", "Invoice 1234 2026-12-25")]
    // Not a date: a month of 13, or more digits glued on.
    [InlineData("Ref 2026-13-45", "Ref ••••-13-45")]
    [InlineData("Acct 12-25-2026-1234", "Acct ••-••-••••-1234")]
    public void A_date_never_hides_a_number(string text, string masked)
    {
        AccountNumbers.Mask(text).ShouldBe(masked);
    }

    [Theory]
    [InlineData("CARD 4111 1111 1111 1234 PURCHASE", "CARD ••••1234 PURCHASE")]
    [InlineData("Card 4111.1111.1111.1234", "Card ••••1234")]
    [InlineData("Acct 12-345-6789 on 2026-12-25", "Acct ••••6789 on 2026-12-25")]
    [InlineData("12345", "••••2345")]
    [InlineData("Store 1234", "Store 1234")]
    public void The_folded_style_hides_how_long_the_number_was(string text, string masked)
    {
        AccountNumbers.MaskFolded(text).ShouldBe(masked);
    }

    [Fact]
    public void Leaves_nothing_to_mask_alone()
    {
        AccountNumbers.Mask(null).ShouldBeNull();
        AccountNumbers.Mask("").ShouldBe("");
    }
}
