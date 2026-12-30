using CoinOp.Documents.Vault;

namespace CoinOp.Api.IntegrationTests;

// Inventory (#26): share link tokens, lifetimes and states. Pure rules, no database.
public sealed class VaultShareRulesTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 29, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Tokens_are_random_url_safe_and_long()
    {
        var tokens = Enumerable.Range(0, 50).Select(_ => VaultShareTokens.NewToken()).ToList();

        tokens.Distinct().Count().ShouldBe(50);
        tokens.ShouldAllBe(t => t.Length == 43 && VaultShareTokens.LooksLikeToken(t));
        tokens.ShouldAllBe(t => !t.Contains('+') && !t.Contains('/') && !t.Contains('='));
    }

    [Fact]
    public void The_hash_is_sha256_hex_and_not_the_token()
    {
        // SHA-256 of "abc".
        VaultShareTokens.Hash("abc").ShouldBe("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad");
        var token = VaultShareTokens.NewToken();
        VaultShareTokens.Hash(token).ShouldBe(VaultShareTokens.Hash(token));
        VaultShareTokens.Hash(token).ShouldNotContain(token);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("has space", false)]
    [InlineData("dot.dot", false)]
    [InlineData("abc-DEF_123", true)]
    public void Only_token_shaped_text_is_looked_up(string? text, bool looks) => VaultShareTokens.LooksLikeToken(text).ShouldBe(looks);

    [Fact]
    public void Nothing_longer_than_a_token_is_looked_up() =>
        VaultShareTokens.LooksLikeToken(new string('a', VaultShareTokens.MaxTokenLength + 1)).ShouldBeFalse();

    [Theory]
    [InlineData(null, 7)]
    [InlineData(1, 1)]
    [InlineData(30, 30)]
    public void Lifetimes_default_to_seven_days_and_go_up_to_thirty(int? asked, int days)
    {
        var (got, error) = VaultShareRules.Lifetime(asked);
        got.ShouldBe(days);
        error.ShouldBeNull();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(31)]
    [InlineData(-5)]
    public void Refuses_lifetimes_out_of_range(int asked) => VaultShareRules.Lifetime(asked).Error.ShouldBe("A link can last 1 to 30 days.");

    [Fact]
    public void A_link_is_active_until_the_moment_it_expires_and_revoked_wins()
    {
        VaultShareRules.StateOf(Now.AddTicks(1), null, Now).ShouldBe(VaultShareLinkState.Active);
        VaultShareRules.StateOf(Now, null, Now).ShouldBe(VaultShareLinkState.Expired);
        VaultShareRules.StateOf(Now.AddDays(-1), null, Now).ShouldBe(VaultShareLinkState.Expired);
        VaultShareRules.StateOf(Now.AddDays(1), Now, Now).ShouldBe(VaultShareLinkState.Revoked);
        VaultShareRules.StateOf(Now.AddDays(-1), Now.AddDays(-2), Now).ShouldBe(VaultShareLinkState.Revoked);
    }
}
