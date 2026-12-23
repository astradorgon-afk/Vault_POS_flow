using Microsoft.EntityFrameworkCore;
using Pos.Application.Purchasing;
using Pos.Domain.Common;
using Pos.Domain.Inventory;

namespace Pos.Infrastructure.Persistence;

/// <summary>
/// Works out which past deliveries still sit in pending inspection, from the
/// ledger legs that put them there and what the location holds in that state now.
/// </summary>
/// <param name="context">The database context.</param>
public sealed class HeldDeliveryReader(PosDbContext context) : IHeldDeliveryReader
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<HeldDelivery>> GetAsync(
        LocationId locationId,
        CancellationToken cancellationToken)
    {
        List<InventoryBalance> balances = await context.InventoryBalances
            .AsNoTracking()
            .Where(b => b.LocationId == locationId
                && b.State == InventoryState.PendingInspection
                && b.Quantity > 0m)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (balances.Count == 0)
        {
            return [];
        }

        List<InventoryMovement> legs = await context.InventoryMovements
            .AsNoTracking()
            .Where(m => m.LocationId == locationId
                && m.State == InventoryState.PendingInspection
                && m.ReferenceDocumentId != null
                && (m.MovementType == InventoryMovementType.SupplierReceipt
                    || m.MovementType == InventoryMovementType.InspectionPass))
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        HashSet<Guid> released = [.. legs
            .Where(m => m.MovementType == InventoryMovementType.InspectionPass)
            .Select(m => m.ReferenceDocumentId!.Value)];

        // An adjustment may have taken some of it since, so a delivery is only
        // ever credited with what is left in the bucket, oldest delivery first.
        Dictionary<(ProductId, BatchId), decimal> left = balances
            .ToDictionary(b => (b.ProductId, b.BatchKey), b => b.Quantity);
        Dictionary<(ProductId, BatchId), decimal> cost = balances
            .ToDictionary(b => (b.ProductId, b.BatchKey), b => b.AverageUnitCost);

        List<HeldDelivery> deliveries = [];

        foreach (IGrouping<Guid, InventoryMovement> receipt in legs
            .Where(m => !released.Contains(m.ReferenceDocumentId!.Value))
            .GroupBy(m => m.ReferenceDocumentId!.Value)
            .OrderBy(g => g.Min(m => m.RecordedAtUtc)))
        {
            List<HeldDeliveryLot> lots = [];

            foreach (IGrouping<(ProductId, BatchId), InventoryMovement> bucket in receipt
                .GroupBy(m => (m.ProductId, m.BatchId ?? BatchId.Empty)))
            {
                decimal quantity = Math.Min(bucket.Sum(m => m.QuantityDelta), left.GetValueOrDefault(bucket.Key));

                if (quantity <= 0m)
                {
                    continue;
                }

                left[bucket.Key] -= quantity;
                (ProductId product, BatchId batch) = bucket.Key;
                lots.Add(new HeldDeliveryLot(product, batch.IsEmpty ? null : batch, quantity, cost[bucket.Key]));
            }

            if (lots.Count > 0)
            {
                InventoryMovement first = receipt.First();
                deliveries.Add(new HeldDelivery(
                    new GoodsReceiptId(receipt.Key), first.ReferenceNumber, first.OccurredAtUtc, lots));
            }
        }

        return deliveries;
    }
}
