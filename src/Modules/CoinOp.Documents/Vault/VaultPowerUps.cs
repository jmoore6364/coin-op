namespace CoinOp.Documents.Vault;

/// <summary>
/// Power-ups (#27): the documents of one entity pinned for one-click download or share link (the W-9, the certificate of
/// insurance, good standing). They are kept in an order the owner chooses; these rules give the new order after a pin, a move or
/// an unpin. Positions count from 0 and are always renumbered 0, 1, 2… so there are never gaps or ties after a change.
/// </summary>
public static class VaultPowerUps
{
    /// <summary>A strip, not a second list: at most this many per entity.</summary>
    public const int Max = 12;

    /// <summary>
    /// The order after pinning <paramref name="id"/> at <paramref name="position"/> (or moving it there when it is pinned
    /// already). A position past the end puts it last. Null puts a new one last and leaves one already pinned where it is.
    /// The position must not be negative.
    /// </summary>
    public static List<Guid> Pin(IReadOnlyList<Guid> ordered, Guid id, int? position)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(position ?? 0, nameof(position));
        if (position is null && ordered.Contains(id)) return [.. ordered];
        var next = ordered.Where(x => x != id).ToList();
        next.Insert(Math.Min(position ?? next.Count, next.Count), id);
        return next;
    }

    /// <summary>The order without <paramref name="id"/>; unchanged when it was not pinned.</summary>
    public static List<Guid> Unpin(IReadOnlyList<Guid> ordered, Guid id) => ordered.Where(x => x != id).ToList();

    /// <summary>Whether pinning <paramref name="id"/> would go over <see cref="Max"/>. Moving one already pinned never does.</summary>
    public static bool IsFull(IReadOnlyList<Guid> ordered, Guid id) => !ordered.Contains(id) && ordered.Count >= Max;

    /// <summary>
    /// The stored order as a list: by position, then oldest first and by id, so documents that somehow share a position
    /// (stored before a renumbering) still come out the same way every time.
    /// </summary>
    public static List<Guid> Order(IEnumerable<(Guid Id, int Position, DateTimeOffset CreatedAt)> pinned) =>
        pinned.OrderBy(p => p.Position).ThenBy(p => p.CreatedAt).ThenBy(p => p.Id).Select(p => p.Id).ToList();
}
