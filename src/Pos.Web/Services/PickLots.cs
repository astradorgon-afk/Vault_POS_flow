namespace Pos.Web.Services;

/// <summary>
/// Turns "pick 6 of this" into which lots to take them from. The server sends
/// the lots in the order they must leave, so this only fills them in turn.
/// </summary>
public static class PickLots
{
    /// <summary>Splits a quantity over the lots, in the order given.</summary>
    /// <param name="quantity">The units being picked.</param>
    /// <param name="lots">The lots that may be picked, first to go first.</param>
    /// <returns>What to take from each lot; lots that are not needed are left out.</returns>
    public static IReadOnlyList<(PosPickLot Lot, decimal Quantity)> Split(decimal quantity, IReadOnlyList<PosPickLot> lots)
    {
        List<(PosPickLot, decimal)> taken = [];

        foreach (PosPickLot lot in lots)
        {
            decimal take = Math.Min(quantity, lot.Available);
            if (take <= 0m)
            {
                continue;
            }

            taken.Add((lot, take));
            quantity -= take;
        }

        return taken;
    }

    /// <summary>Gets how many units of a line can be picked now.</summary>
    /// <param name="remaining">The units still requested.</param>
    /// <param name="lots">The lots that may be picked, or null when the product has none.</param>
    /// <returns>The request, held down to what is in date for products tracked by lot.</returns>
    public static decimal Limit(decimal remaining, IReadOnlyList<PosPickLot>? lots)
        => lots is null ? remaining : Math.Min(remaining, lots.Sum(lot => lot.Available));

    /// <summary>Builds the pick to record for one line.</summary>
    /// <param name="lineNo">The transfer line.</param>
    /// <param name="quantity">The units being picked.</param>
    /// <param name="lots">The lots that may be picked, or null when the product has none.</param>
    /// <returns>One entry per lot, or a single entry without a lot.</returns>
    public static IEnumerable<PosTransferPickLine> ToRequest(int lineNo, decimal quantity, IReadOnlyList<PosPickLot>? lots)
        => lots is null
            ? [new PosTransferPickLine(null, lineNo, quantity)]
            : Split(quantity, lots).Select(part => new PosTransferPickLine(part.Lot.BatchId, lineNo, part.Quantity));
}
