using CoinOp.Documents.Vault;

namespace CoinOp.Api.IntegrationTests;

// Inventory (#27): the order of an entity's power-ups. Pure rules, no database.
public sealed class VaultPowerUpRulesTests
{
    private static readonly Guid A = Guid.Parse("00000000-0000-0000-0000-00000000000a");
    private static readonly Guid B = Guid.Parse("00000000-0000-0000-0000-00000000000b");
    private static readonly Guid C = Guid.Parse("00000000-0000-0000-0000-00000000000c");
    private static readonly Guid D = Guid.Parse("00000000-0000-0000-0000-00000000000d");

    [Fact]
    public void A_new_power_up_goes_last_unless_a_position_is_given()
    {
        VaultPowerUps.Pin([], A, null).ShouldBe([A]);
        VaultPowerUps.Pin([A, B], C, null).ShouldBe([A, B, C]);
        VaultPowerUps.Pin([A, B], C, 0).ShouldBe([C, A, B]);
        VaultPowerUps.Pin([A, B], C, 1).ShouldBe([A, C, B]);
        VaultPowerUps.Pin([A, B], C, 99).ShouldBe([A, B, C]);
    }

    [Fact]
    public void Pinning_one_already_pinned_moves_it_or_with_no_position_leaves_it()
    {
        VaultPowerUps.Pin([A, B, C], C, 0).ShouldBe([C, A, B]);
        VaultPowerUps.Pin([A, B, C], A, 2).ShouldBe([B, C, A]);
        VaultPowerUps.Pin([A, B, C], A, 1).ShouldBe([B, A, C]);
        VaultPowerUps.Pin([A, B, C], B, 1).ShouldBe([A, B, C]);
        VaultPowerUps.Pin([A, B, C], B, 50).ShouldBe([A, C, B]);
        VaultPowerUps.Pin([A, B, C], B, null).ShouldBe([A, B, C]);
    }

    [Fact]
    public void A_negative_position_is_refused() =>
        Should.Throw<ArgumentOutOfRangeException>(() => VaultPowerUps.Pin([A], B, -1));

    [Fact]
    public void Unpinning_keeps_the_others_in_order()
    {
        VaultPowerUps.Unpin([A, B, C], B).ShouldBe([A, C]);
        VaultPowerUps.Unpin([A, B, C], D).ShouldBe([A, B, C]);
        VaultPowerUps.Unpin([], A).ShouldBeEmpty();
    }

    [Fact]
    public void Only_a_new_power_up_can_go_over_the_limit()
    {
        var full = Enumerable.Range(1, VaultPowerUps.Max).Select(i => Guid.CreateVersion7()).ToList();

        VaultPowerUps.IsFull(full, A).ShouldBeTrue();
        VaultPowerUps.IsFull(full, full[3]).ShouldBeFalse();
        VaultPowerUps.IsFull(full[1..], A).ShouldBeFalse();
    }

    [Fact]
    public void The_stored_order_is_by_position_then_oldest_then_id()
    {
        var early = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var late = early.AddDays(1);

        VaultPowerUps.Order([(A, 2, early), (B, 0, late), (C, 1, early)]).ShouldBe([B, C, A]);
        // Two with the same position (stored before a renumbering): the older first, then by id.
        VaultPowerUps.Order([(B, 1, late), (A, 1, early), (D, 0, late), (C, 1, early)]).ShouldBe([D, A, C, B]);
    }
}
