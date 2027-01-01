namespace CoinOp.Api.IntegrationTests;

/// <summary>
/// Last four digits for test accounts. The tests share one database, and an entity refuses a second account with the
/// same last four, so a random pick from 10,000 collided now and then across a full run (the old flaky test). A counter
/// gives every account in the run its own number, starting at a random point so separate runs differ too.
/// </summary>
public static class TestLast4
{
    private static int _next = Random.Shared.Next(0, 10_000);

    public static string Next() => (Interlocked.Increment(ref _next) % 10_000).ToString("D4");
}
