namespace CoinOp.Api.IntegrationTests;

/// <summary>
/// The app's clock in tests: the real time, unless a test pins it. Tests in the collection run one at a time, so a
/// test that pins it unpins it again when it is done (see <see cref="Pin"/>).
/// </summary>
public sealed class TestClock : TimeProvider
{
    private DateTimeOffset? _pinned;

    // Always offset 0, as TimeProvider promises: Wolverine writes this time to Postgres, which refuses any other offset.
    public override DateTimeOffset GetUtcNow() => _pinned?.ToUniversalTime() ?? System.GetUtcNow();

    /// <summary>Stops the clock at <paramref name="at"/> until the returned handle is disposed.</summary>
    public IDisposable Pin(DateTimeOffset at)
    {
        _pinned = at;
        return new Unpin(this);
    }

    /// <summary>Today by the app's clock.</summary>
    public DateOnly Today => DateOnly.FromDateTime(GetLocalNow().DateTime);

    private sealed class Unpin(TestClock clock) : IDisposable
    {
        public void Dispose() => clock._pinned = null;
    }
}
