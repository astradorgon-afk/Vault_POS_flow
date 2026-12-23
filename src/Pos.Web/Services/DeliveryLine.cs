namespace Pos.Web.Services;

/// <summary>
/// One ordered product as it is being counted in a delivery. Every entry point
/// that records a delivery uses this, so they all ask for the same facts: how
/// many arrived and how many were damaged, plus the expiry date and lot number
/// for products that are tracked by them.
/// </summary>
/// <param name="orderLine">The ordered line.</param>
/// <param name="due">What is still owed on it.</param>
public sealed class DeliveryLine(PosPurchaseOrderLine orderLine, decimal due)
{
    /// <summary>Gets the ordered line.</summary>
    public PosPurchaseOrderLine OrderLine { get; } = orderLine;

    /// <summary>Gets what is still owed on the line.</summary>
    public decimal Due { get; } = due;

    /// <summary>Gets or sets the units that arrived; null until someone has looked.</summary>
    public decimal? Arrived { get; set; }

    /// <summary>Gets or sets the damaged units among them; null until someone has looked.</summary>
    public decimal? Damaged { get; set; }

    /// <summary>Gets or sets the units that were the wrong item.</summary>
    public decimal WrongItem { get; set; }

    /// <summary>Gets or sets the units already expired on arrival.</summary>
    public decimal Expired { get; set; }

    /// <summary>Gets or sets the cost on the supplier's invoice; the ordered cost unless changed.</summary>
    public decimal UnitCost { get; set; } = orderLine.UnitCost;

    /// <summary>Gets or sets the lot number, for batch-tracked products.</summary>
    public string? LotNumber { get; set; }

    /// <summary>Gets or sets the date made.</summary>
    public DateOnly? ManufacturedOn { get; set; }

    /// <summary>Gets or sets the expiry date.</summary>
    public DateOnly? ExpiresOn { get; set; }

    /// <summary>Gets the name to show.</summary>
    public string Name => OrderLine.ProductName ?? OrderLine.ProductSku ?? "Product";

    /// <summary>Gets whether any of it is in this delivery.</summary>
    public bool IsHere => Arrived > 0m;

    /// <summary>Gets the units that will not be shelved.</summary>
    public decimal Refused => (Damaged ?? 0m) + WrongItem + Expired;

    /// <summary>Gets the units left to shelve.</summary>
    public decimal Usable => Math.Max(0m, (Arrived ?? 0m) - Refused);

    /// <summary>Gets how many more arrived than were owed.</summary>
    public decimal Over => Math.Max(0m, (Arrived ?? 0m) - Due);

    /// <summary>Gets whether the optional details hold anything.</summary>
    public bool HasDetails => WrongItem > 0m || Expired > 0m || ManufacturedOn is not null
        || (ExpiresOn is not null && !OrderLine.TracksExpiry);

    /// <summary>Gets the required answer still to be given, or null when there is none.</summary>
    public string? Missing => this switch
    {
        { Arrived: null } => "enter how many arrived, or 0",
        { IsHere: false } => null,
        { Damaged: null } => "enter how many are damaged, or 0",
        { OrderLine.TracksExpiry: true, ExpiresOn: null } => "enter the expiry date",
        { OrderLine.TracksBatches: true } when string.IsNullOrWhiteSpace(LotNumber) => "enter the lot number",
        _ => null,
    };

    /// <summary>Says what does not add up, or null when it all does.</summary>
    /// <param name="today">Today at the receiving location.</param>
    /// <returns>The problem, in words.</returns>
    public string? Problem(DateOnly today)
    {
        if (!IsHere)
        {
            return null;
        }

        if (Refused > Arrived)
        {
            return "Damaged, wrong and expired add up to more than arrived.";
        }

        if (ExpiresOn < ManufacturedOn)
        {
            return "The expiry date is before the date made.";
        }

        // The server refuses to shelve anything from a lot that is past its date.
        if (ExpiresOn <= today && Refused < Arrived)
        {
            return "This date has passed. Check it, or mark every unit as expired.";
        }

        return UnitCost < 0m ? "The cost cannot be negative." : null;
    }

    /// <summary>Whether the line needs nothing more before the delivery is recorded.</summary>
    /// <param name="today">Today at the receiving location.</param>
    /// <returns><see langword="true"/> when it is complete.</returns>
    public bool IsDone(DateOnly today) => Missing is null && Problem(today) is null;

    /// <summary>Sets what arrived. Nothing arrived means there is nothing to inspect either.</summary>
    /// <param name="quantity">The units counted, or null to clear the answer.</param>
    public void SetArrived(decimal? quantity)
    {
        Arrived = quantity is { } value ? Math.Max(0m, value) : null;
        if (!IsHere)
        {
            Damaged = null;
            WrongItem = 0m;
            Expired = 0m;
        }
    }

    /// <summary>Everything still owed arrived and none of it is damaged.</summary>
    public void AllGood()
    {
        SetArrived(Due);
        Damaged = 0m;
    }

    /// <summary>Counts every unit that is not damaged or wrong as expired.</summary>
    public void MarkRestExpired() => Expired = Math.Max(0m, (Arrived ?? 0m) - (Damaged ?? 0m) - WrongItem);

    /// <summary>The line as the server takes it.</summary>
    /// <returns>The request line.</returns>
    public PosCreateGoodsReceiptLine ToRequest() => new(
        OrderLine.Id,
        Arrived ?? 0m,
        Damaged ?? 0m,
        WrongItem,
        Expired,
        UnitCost,
        OrderLine.TracksBatches && !string.IsNullOrWhiteSpace(LotNumber) ? LotNumber.Trim() : null,
        ManufacturedOn,
        ExpiresOn);

    /// <summary>The lines of an order that are still owed, given what has arrived so far.</summary>
    /// <param name="order">The order.</param>
    /// <param name="receipts">Its recorded deliveries.</param>
    /// <returns>One line for each product still owed.</returns>
    public static List<DeliveryLine> StillDue(PosPurchaseOrder order, IEnumerable<PosGoodsReceipt> receipts)
    {
        // Good units only: refused units are still owed.
        Dictionary<Guid, decimal> accepted = receipts
            .SelectMany(receipt => receipt.Lines)
            .GroupBy(line => line.PurchaseOrderLineId)
            .ToDictionary(
                group => group.Key,
                group => group.Sum(line =>
                    line.QuantityReceived - line.QuantityDamaged - line.QuantityWrongItem - line.QuantityExpired));

        return
        [
            .. order.Lines
                .Select(line => new DeliveryLine(line, line.OrderedQuantity - accepted.GetValueOrDefault(line.Id)))
                .Where(line => line.Due > 0m),
        ];
    }
}
