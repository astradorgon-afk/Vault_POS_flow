namespace Pos.Application.Transfers;

/// <summary>
/// The order lots must leave a location in: in-date lots only, earliest expiry
/// first. The pick sheet shows this order and the pick handler enforces it, so
/// both read it from here.
/// </summary>
public static class PickOrder
{
    /// <summary>A lot is good through the end of its expiry date.</summary>
    /// <param name="expiresOn">The lot's expiry date, if it has one.</param>
    /// <param name="today">Today at the source location.</param>
    /// <returns>True when the date has passed.</returns>
    public static bool IsExpired(DateOnly? expiresOn, DateOnly today) => expiresOn < today;

    /// <summary>Leaves out expired lots and puts the rest in the order they must go.</summary>
    /// <param name="buckets">The available stock at the source.</param>
    /// <param name="today">Today at the source location.</param>
    /// <returns>The stock that may be picked; lots without an expiry date come last.</returns>
    public static IReadOnlyList<PickableStockItem> InDate(IEnumerable<PickableStockItem> buckets, DateOnly today)
        => [.. buckets
            .Where(b => !IsExpired(b.ExpiresOn, today))
            .OrderBy(b => b.ExpiresOn ?? DateOnly.MaxValue)
            .ThenBy(b => b.BatchKey.Value)];
}
