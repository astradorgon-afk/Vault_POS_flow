using System.Globalization;
using Pos.Application.Common.Abstractions;
using Pos.Application.Common.Messaging;
using Pos.Application.Identity;
using Pos.Domain.Catalog;
using Pos.Domain.Common;
using Pos.Domain.Inventory;
using Pos.Domain.Sales;
using Pos.Domain.Transfers;

namespace Pos.Application.Transfers;

internal static class RestockWarehouseGuard
{
    public static Error SourceRequired { get; } = Error.Forbidden(
        "restock.warehouse_required", "Only warehouse staff assigned to the source or the owner can handle this shipment.");

    public static bool CanHandleAtSource(Transfer transfer, ICurrentUser user)
        => transfer.Mode != TransferMode.StoreRestock ||
           user.AssignedLocations.Contains(transfer.SourceLocationId) ||
           RestockOwnerGuard.IsOwner(user);
}

/// <summary>Whether a lot may still leave a location, judged on that location's own day.</summary>
internal static class LotExpiry
{
    /// <summary>A lot is good through the end of its expiry date.</summary>
    /// <param name="expiresOn">The lot's expiry date, if it has one.</param>
    /// <param name="today">Today at the source location.</param>
    /// <returns>True when the date has passed.</returns>
    public static bool IsPast(DateOnly? expiresOn, DateOnly today) => expiresOn < today;
}

/// <summary>
/// Handles <see cref="PickTransferCommand"/>. Validates the requested
/// allocations against the available buckets at the source: batch-tracked
/// products must name real lots of this product that are still in date at the
/// source, no allocation may exceed the stock its lot actually has, and the picked lots must form a prefix of
/// first-expiry-first-out order. Unit costs are snapshotted here from master
/// data, never accepted from the caller.
/// </summary>
public sealed class PickTransferCommandHandler(
    ITransferRepository transfers,
    ICurrentUser currentUser,
    ISystemClock clock) : ICommandHandler<PickTransferCommand, TransferOrderId>
{
    /// <inheritdoc />
    public async Task<Result<TransferOrderId>> HandleAsync(
        PickTransferCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        Transfer? transfer = await transfers
            .GetByIdAsync(command.TransferId, cancellationToken)
            .ConfigureAwait(false);

        if (transfer is null)
        {
            return Result<TransferOrderId>.Failure(TransferErrors.TransferUnknown(command.TransferId));
        }

        if (!RestockWarehouseGuard.CanHandleAtSource(transfer, currentUser))
        {
            return Result<TransferOrderId>.Failure(RestockWarehouseGuard.SourceRequired);
        }

        TransferLocationInfo? source = await transfers
            .GetLocationInfoAsync(transfer.SourceLocationId, cancellationToken)
            .ConfigureAwait(false);

        if (source is null)
        {
            return Result<TransferOrderId>.Failure(TransferErrors.SourceLocationUnknown(transfer.SourceLocationId));
        }

        if (source.TimeZoneId is null)
        {
            return Result<TransferOrderId>.Failure(TransferErrors.SourceTimeZoneMissing(transfer.SourceLocationId));
        }

        ProductId[] productIds = [.. transfer.Lines.Select(l => l.ProductId).Distinct()];

        Dictionary<ProductId, Product> productById = (await transfers
            .GetProductsAsync(productIds, cancellationToken)
            .ConfigureAwait(false)).ToDictionary(p => p.Id);

        foreach (ProductId productId in productIds)
        {
            if (!productById.ContainsKey(productId))
            {
                return Result<TransferOrderId>.Failure(TransferErrors.ProductUnknown(productId));
            }
        }

        BatchId[] namedBatches = [.. command.Allocations
            .Where(a => a.BatchId is not null)
            .Select(a => a.BatchId!.Value)
            .Distinct()];

        Dictionary<BatchId, Batch> batchById = (await transfers
            .GetBatchesAsync(namedBatches, cancellationToken)
            .ConfigureAwait(false)).ToDictionary(b => b.Id);

        IReadOnlyList<PickableStockItem> buckets = await transfers
            .GetPickableStockAsync(transfer.SourceLocationId, productIds, cancellationToken)
            .ConfigureAwait(false);

        // Expired lots stay in available stock until the sweep moves them, so
        // they are left out here: otherwise first-expiry-first-out would demand
        // that they go first.
        DateOnly today = clock.BusinessDateFor(source.TimeZoneId);

        List<Error> validationErrors = EnforcePickability(
            transfer,
            command,
            productById,
            batchById,
            [.. buckets.Where(b => !LotExpiry.IsPast(b.ExpiresOn, today))],
            today);

        if (validationErrors.Count > 0)
        {
            return Result<TransferOrderId>.Failure(validationErrors);
        }

        List<TransferPickAllocationSpec> specs = [.. command.Allocations.Select(a => new TransferPickAllocationSpec(
            a.LineNo,
            a.BatchId,
            a.Quantity,
            UnitCostFor(transfer, a, productById, batchById)))];

        Result picked = transfer.Pick(currentUser.UserId ?? UserId.Empty, clock.UtcNow, specs);

        return picked.IsSuccess
            ? Result<TransferOrderId>.Success(transfer.Id)
            : Result<TransferOrderId>.Failure(picked.Errors);
    }

    /// <summary>
    /// Validates that the requested allocations are physically possible and
    /// first-expiry-first-out: every named batch belongs to its line's product
    /// and carries enough available stock, and together the allocations match
    /// the canonical FEFO allocation for the requested total.
    /// </summary>
    private static List<Error> EnforcePickability(
        Transfer transfer,
        PickTransferCommand command,
        Dictionary<ProductId, Product> productById,
        Dictionary<BatchId, Batch> batchById,
        IReadOnlyList<PickableStockItem> buckets,
        DateOnly today)
    {
        List<Error> errors = [];

        // Keyed by product as well as batch: every product that does not track
        // batches shares the empty batch key, so a transfer carrying two such
        // products would otherwise collide (and check the wrong product's stock).
        Dictionary<(ProductId ProductId, BatchId BatchKey), PickableStockItem> pickable =
            buckets.ToDictionary(b => (b.ProductId, b.BatchKey));

        foreach (IGrouping<int, TransferPickRequestItem> group in command.Allocations.GroupBy(a => a.LineNo))
        {
            int lineNo = group.Key;
            TransferLine? line = transfer.Lines.FirstOrDefault(l => l.LineNo == lineNo);

            if (line is null || !productById.TryGetValue(line.ProductId, out Product? product))
            {
                continue;
            }

            decimal totalRequested = group.Sum(a => a.Quantity);
            bool namesExpiredLot = false;

            foreach (TransferPickRequestItem allocation in group)
            {
                BatchId batchKey = allocation.BatchId is null ? BatchId.Empty : allocation.BatchId.Value;

                if (!product.TracksBatches && !batchKey.IsEmpty)
                {
                    errors.Add(TransferErrors.BatchNotAllowed(lineNo));
                    continue;
                }

                if (product.TracksBatches && batchKey.IsEmpty)
                {
                    errors.Add(TransferErrors.BatchRequired(lineNo));
                    continue;
                }

                if (product.TracksBatches)
                {
                    if (!batchById.TryGetValue(batchKey, out Batch? batch))
                    {
                        errors.Add(TransferErrors.StockUnavailable(lineNo, allocation.Quantity));
                        continue;
                    }

                    if (batch.ProductId != product.Id)
                    {
                        errors.Add(TransferErrors.BatchProductMismatch(lineNo));
                        continue;
                    }

                    if (batch.ExpiresOn is { } expiresOn && LotExpiry.IsPast(expiresOn, today))
                    {
                        errors.Add(TransferErrors.LotExpired(product.Name, batch.LotNumber, expiresOn));
                        namesExpiredLot = true;
                        continue;
                    }

                    if (!pickable.TryGetValue((product.Id, batchKey), out PickableStockItem? bucket)
                        || bucket.AvailableQuantity < allocation.Quantity)
                    {
                        errors.Add(TransferErrors.StockUnavailable(lineNo, allocation.Quantity));
                    }
                }
                else if (!pickable.TryGetValue((product.Id, BatchId.Empty), out PickableStockItem? bucket)
                         || bucket.AvailableQuantity < allocation.Quantity)
                {
                    errors.Add(TransferErrors.StockUnavailable(lineNo, allocation.Quantity));
                }
            }

            if (!product.TracksBatches || namesExpiredLot)
            {
                continue;
            }

            // First-expiry-first-out: the canonical FEFO allocation fills
            // earlier-expiring lots completely before touching later ones. Any
            // deviation means an earlier lot was skipped.
            List<PickableStockItem> productBuckets = buckets
                .Where(b => b.ProductId == line.ProductId)
                .OrderBy(b => b.ExpiresOn ?? DateOnly.MaxValue)
                .ThenBy(b => b.BatchKey.Value)
                .ToList();

            Result<IReadOnlyList<AllocatedSlice>> canonical = FefoBatches.Allocate(
                line.ProductId,
                transfer.SourceLocationId,
                totalRequested,
                [.. productBuckets.Select(bucket => new AllocatableBatch(
                    bucket.BatchKey,
                    BatchCode: null,
                    bucket.AvailableQuantity,
                    bucket.UnitCost,
                    bucket.ExpiresOn))]);

            if (canonical.IsFailure)
            {
                errors.Add(TransferErrors.StockUnavailable(lineNo, totalRequested));
                continue;
            }

            Dictionary<BatchId, decimal> expected = canonical.Value
                .ToDictionary(slice => slice.BatchId ?? BatchId.Empty, slice => slice.Quantity);
            Dictionary<BatchId, decimal> actual = group
                .GroupBy(a => a.BatchId ?? BatchId.Empty)
                .ToDictionary(g => g.Key, g => g.Sum(a => a.Quantity));

            bool matchesGreedy = actual.Count == expected.Count
                && actual.All(pair => expected.TryGetValue(pair.Key, out decimal allocated)
                    && pair.Value == allocated);

            if (!matchesGreedy)
            {
                errors.Add(TransferErrors.PickSkipsEarlierExpiry(lineNo));
            }
        }

        return errors;
    }

    /// <summary>Snapshots the unit cost from master data: the lot cost, or the product default cost.</summary>
    private static decimal UnitCostFor(
        Transfer transfer,
        TransferPickRequestItem allocation,
        Dictionary<ProductId, Product> productById,
        Dictionary<BatchId, Batch> batchById)
    {
        TransferLine line = transfer.Lines.First(l => l.LineNo == allocation.LineNo);
        Product product = productById[line.ProductId];

        if (product.TracksBatches && allocation.BatchId is { } batchId)
        {
            return batchById[batchId].UnitCost;
        }

        return product.DefaultPurchaseCost;
    }
}

/// <summary>Handles <see cref="ReadyTransferCommand"/>.</summary>
public sealed class ReadyTransferCommandHandler(
    ITransferRepository transfers,
    ICurrentUser currentUser,
    ISystemClock clock) : ICommandHandler<ReadyTransferCommand, TransferOrderId>
{
    /// <inheritdoc />
    public async Task<Result<TransferOrderId>> HandleAsync(
        ReadyTransferCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        Transfer? transfer = await transfers
            .GetByIdAsync(command.TransferId, cancellationToken)
            .ConfigureAwait(false);

        if (transfer is null)
        {
            return Result<TransferOrderId>.Failure(TransferErrors.TransferUnknown(command.TransferId));
        }

        if (!RestockWarehouseGuard.CanHandleAtSource(transfer, currentUser))
        {
            return Result<TransferOrderId>.Failure(RestockWarehouseGuard.SourceRequired);
        }

        Result ready = transfer.Ready(currentUser.UserId ?? UserId.Empty, clock.UtcNow);

        return ready.IsSuccess
            ? Result<TransferOrderId>.Success(transfer.Id)
            : Result<TransferOrderId>.Failure(ready.Errors);
    }
}

/// <summary>
/// Handles <see cref="DispatchTransferCommand"/>. Allocates the TRF and SHP
/// numbers, moves the aggregate to Dispatched and posts the ledger group that
/// pulls the stock from available into in-transit at the source location. A
/// failed post rolls the whole transaction back, including the counter rows, so
/// a failed dispatch can never burn a sequence.
/// </summary>
public sealed class DispatchTransferCommandHandler(
    ITransferRepository transfers,
    IInventoryLedger ledger,
    IDocumentNumberGenerator numbers,
    ICurrentUser currentUser,
    ISystemClock clock) : ICommandHandler<DispatchTransferCommand, TransferOrderId>
{
    /// <inheritdoc />
    public async Task<Result<TransferOrderId>> HandleAsync(
        DispatchTransferCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        Transfer? transfer = await transfers
            .GetByIdAsync(command.TransferId, cancellationToken)
            .ConfigureAwait(false);

        if (transfer is null)
        {
            return Result<TransferOrderId>.Failure(TransferErrors.TransferUnknown(command.TransferId));
        }

        if (!RestockWarehouseGuard.CanHandleAtSource(transfer, currentUser))
        {
            return Result<TransferOrderId>.Failure(RestockWarehouseGuard.SourceRequired);
        }

        TransferLocationInfo? source = await transfers
            .GetLocationInfoAsync(transfer.SourceLocationId, cancellationToken)
            .ConfigureAwait(false);

        if (source is null)
        {
            return Result<TransferOrderId>.Failure(TransferErrors.SourceLocationUnknown(transfer.SourceLocationId));
        }

        if (source.TimeZoneId is null)
        {
            return Result<TransferOrderId>.Failure(TransferErrors.SourceTimeZoneMissing(transfer.SourceLocationId));
        }

        UserId dispatcher = currentUser.UserId ?? UserId.Empty;

        DocumentNumber number = await numbers
            .NextAsync(DocumentType.TransferOrder, cancellationToken)
            .ConfigureAwait(false);

        DocumentNumber shipmentNumber = await numbers
            .NextAsync(DocumentType.TransferShipment, cancellationToken)
            .ConfigureAwait(false);

        // The DR is the document that accompanies the goods out of the door, so
        // it is issued at the same instant as the shipment it travels with.
        DocumentNumber deliveryReceiptNumber = await numbers
            .NextAsync(DocumentType.DeliveryReceipt, cancellationToken)
            .ConfigureAwait(false);

        Result dispatched = transfer.Dispatch(
            clock.UtcNow,
            number,
            TransferShipmentId.New(),
            shipmentNumber.Value,
            deliveryReceiptNumber.Value,
            dispatcher);

        if (dispatched.IsFailure)
        {
            return Result<TransferOrderId>.Failure(dispatched.Errors);
        }

        ProductId[] productIds = [.. transfer.Lines.Select(l => l.ProductId).Distinct()];

        Dictionary<ProductId, Product> productById = (await transfers
            .GetProductsAsync(productIds, cancellationToken)
            .ConfigureAwait(false)).ToDictionary(p => p.Id);

        DateOnly businessDate = clock.BusinessDateFor(source.TimeZoneId);

        List<Error> expired = await FindExpiredLotsAsync(transfer, productById, businessDate, cancellationToken)
            .ConfigureAwait(false);

        if (expired.Count > 0)
        {
            return Result<TransferOrderId>.Failure(expired);
        }

        MovementGroupSpec group = new(
            EventId: EventId.New(),
            MovementType: InventoryMovementType.TransferDispatch,
            ReferenceDocumentType: ReferenceDocumentType.TransferShipment,
            ReferenceDocumentId: transfer.ShipmentId!.Value.Value,
            ReferenceNumber: transfer.ShipmentNumber!,
            Legs: BuildDispatchLegs(transfer, source, productById),
            Actor: new LedgerActor(
                dispatcher,
                null,
                currentUser.DeviceId,
                currentUser.CorrelationId),
            OccurredAtUtc: clock.UtcNow,
            BusinessDate: businessDate);

        Result<PostedMovementGroup> posted = await ledger.PostAsync(group, cancellationToken).ConfigureAwait(false);

        return posted.IsSuccess
            ? Result<TransferOrderId>.Success(transfer.Id)
            : Result<TransferOrderId>.Failure(NameTheShortfall(posted.Errors, productById));
    }

    /// <summary>Finds picked lots that expired while the transfer waited to leave.</summary>
    private async Task<List<Error>> FindExpiredLotsAsync(
        Transfer transfer,
        Dictionary<ProductId, Product> productById,
        DateOnly today,
        CancellationToken cancellationToken)
    {
        BatchId[] lotIds = [.. transfer.Allocations.Select(a => a.BatchId).OfType<BatchId>().Distinct()];

        IReadOnlyList<Batch> lots = await transfers
            .GetBatchesAsync(lotIds, cancellationToken)
            .ConfigureAwait(false);

        List<Error> errors = [];

        foreach (Batch lot in lots)
        {
            if (lot.ExpiresOn is { } expiresOn && LotExpiry.IsPast(expiresOn, today))
            {
                errors.Add(TransferErrors.PickedLotExpired(
                    productById[lot.ProductId].Name, lot.LotNumber, expiresOn));
            }
        }

        return errors;
    }

    /// <summary>
    /// Rewrites the ledger's shortfall errors so they name the product and say
    /// what to do about it.
    /// </summary>
    /// <remarks>
    /// The ledger works in identifiers and reports "Available 15, requested 40",
    /// which is true and useless: a four-line transfer gives no clue which line
    /// is short. The product is already loaded here to build the movement legs,
    /// so this is the last point where the number can be given a name. Kept to
    /// one line — a banner is read at a glance, and the explanation of how the
    /// stock went missing belongs on the page, not in the error.
    /// </remarks>
    /// <param name="errors">What the ledger refused with.</param>
    /// <param name="productById">The products on this transfer.</param>
    /// <returns>The same errors, with shortfalls made legible.</returns>
    private static IReadOnlyList<Error> NameTheShortfall(
        IReadOnlyList<Error> errors,
        Dictionary<ProductId, Product> productById)
        => [.. errors.Select(error =>
        {
            if (error.Code != "inventory.insufficient_stock"
                || error.Metadata is not { } metadata
                || !metadata.TryGetValue("productId", out object? raw)
                || raw is not Guid productId)
            {
                return error;
            }

            string name = productById.TryGetValue(new ProductId(productId), out Product? product)
                ? product.Name
                : "A picked product";

            decimal available = metadata.TryGetValue("available", out object? a) && a is decimal availableQuantity
                ? availableQuantity
                : 0m;
            decimal requested = metadata.TryGetValue("requested", out object? r) && r is decimal requestedQuantity
                ? requestedQuantity
                : 0m;

            return new Error(
                error.Code,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"{name}: picked {requested:0.###}, only {available:0.###} in stock. Re-pick or abandon this transfer."),
                error.Type,
                error.Metadata);
        })];

    /// <summary>
    /// Builds the dispatch legs per allocation: the negative available leg and
    /// the positive in-transit leg, both at the source location.
    /// </summary>
    private static List<MovementLegSpec> BuildDispatchLegs(
        Transfer transfer,
        TransferLocationInfo source,
        Dictionary<ProductId, Product> productById)
    {
        List<MovementLegSpec> legs = [];

        foreach (TransferLine line in transfer.Lines)
        {
            Product product = productById[line.ProductId];

            foreach (TransferPickAllocation allocation in transfer.Allocations.Where(a => a.LineNo == line.LineNo))
            {
                legs.Add(new MovementLegSpec(
                    line.ProductId,
                    allocation.BatchId,
                    transfer.SourceLocationId,
                    source.Kind,
                    InventoryState.Available,
                    -allocation.Quantity,
                    allocation.UnitCost,
                    product.TracksBatches));

                legs.Add(new MovementLegSpec(
                    line.ProductId,
                    allocation.BatchId,
                    transfer.SourceLocationId,
                    source.Kind,
                    InventoryState.InTransit,
                    +allocation.Quantity,
                    allocation.UnitCost,
                    product.TracksBatches));
            }
        }

        return legs;
    }
}

/// <summary>
/// Handles <see cref="CancelTransferBeforeDispatchCommand"/>.
/// </summary>
/// <remarks>
/// No ledger work: a transfer that never dispatched never moved anything, so
/// abandoning it is a state change and nothing more. That is also why this does
/// not need the approval authority the post-dispatch cancel does.
/// </remarks>
public sealed class CancelTransferBeforeDispatchCommandHandler(
    ITransferRepository transfers,
    ICurrentUser currentUser,
    ISystemClock clock) : ICommandHandler<CancelTransferBeforeDispatchCommand, TransferOrderId>
{
    /// <inheritdoc />
    public async Task<Result<TransferOrderId>> HandleAsync(
        CancelTransferBeforeDispatchCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        Transfer? transfer = await transfers
            .GetByIdAsync(command.TransferId, cancellationToken)
            .ConfigureAwait(false);

        if (transfer is null)
        {
            return Result<TransferOrderId>.Failure(TransferErrors.TransferUnknown(command.TransferId));
        }

        Result cancelled = transfer.CancelBeforeDispatch(
            clock.UtcNow,
            command.Reason,
            currentUser.UserId ?? UserId.Empty);

        return cancelled.IsFailure
            ? Result<TransferOrderId>.Failure(cancelled.Errors)
            : Result<TransferOrderId>.Success(transfer.Id);
    }
}

/// <summary>
/// Handles <see cref="CancelTransferDispatchCommand"/>. Undoing a dispatch posts
/// an approved, reason-bearing movement, so the handler additionally requires
/// transfer.approve before the aggregate moves to Cancelled and the reverse
/// ledger group is posted.
/// </summary>
public sealed class CancelTransferDispatchCommandHandler(
    ITransferRepository transfers,
    IInventoryLedger ledger,
    IPermissionEvaluator permissions,
    ICurrentUser currentUser,
    ISystemClock clock) : ICommandHandler<CancelTransferDispatchCommand, TransferOrderId>
{
    /// <inheritdoc />
    public async Task<Result<TransferOrderId>> HandleAsync(
        CancelTransferDispatchCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        Transfer? transfer = await transfers
            .GetByIdAsync(command.TransferId, cancellationToken)
            .ConfigureAwait(false);

        if (transfer is null)
        {
            return Result<TransferOrderId>.Failure(TransferErrors.TransferUnknown(command.TransferId));
        }

        if (!RestockWarehouseGuard.CanHandleAtSource(transfer, currentUser))
        {
            return Result<TransferOrderId>.Failure(RestockWarehouseGuard.SourceRequired);
        }

        UserId canceller = currentUser.UserId ?? UserId.Empty;

        bool hasApproval = await permissions
            .HasPermissionAsync(
                canceller,
                Permissions.Transfer.Approve,
                transfer.SourceLocationId,
                cancellationToken)
            .ConfigureAwait(false);

        if (!hasApproval)
        {
            return Result<TransferOrderId>.Failure(Error.Forbidden(
                "auth.permission_denied",
                "You do not have permission to perform this action."));
        }

        TransferLocationInfo? source = await transfers
            .GetLocationInfoAsync(transfer.SourceLocationId, cancellationToken)
            .ConfigureAwait(false);

        if (source is null)
        {
            return Result<TransferOrderId>.Failure(TransferErrors.SourceLocationUnknown(transfer.SourceLocationId));
        }

        if (source.TimeZoneId is null)
        {
            return Result<TransferOrderId>.Failure(TransferErrors.SourceTimeZoneMissing(transfer.SourceLocationId));
        }

        Result cancelled = transfer.CancelDispatch(clock.UtcNow, command.Reason, canceller);

        if (cancelled.IsFailure)
        {
            return Result<TransferOrderId>.Failure(cancelled.Errors);
        }

        ProductId[] productIds = [.. transfer.Lines.Select(l => l.ProductId).Distinct()];

        Dictionary<ProductId, Product> productById = (await transfers
            .GetProductsAsync(productIds, cancellationToken)
            .ConfigureAwait(false)).ToDictionary(p => p.Id);

        MovementGroupSpec group = new(
            EventId: EventId.New(),
            MovementType: InventoryMovementType.TransferCancelDispatch,
            ReferenceDocumentType: ReferenceDocumentType.TransferShipment,
            ReferenceDocumentId: transfer.ShipmentId!.Value.Value,
            ReferenceNumber: transfer.ShipmentNumber!,
            Legs: BuildCancellationLegs(transfer, source, productById),
            Actor: new LedgerActor(
                canceller,
                canceller,
                currentUser.DeviceId,
                currentUser.CorrelationId),
            OccurredAtUtc: clock.UtcNow,
            BusinessDate: clock.BusinessDateFor(source.TimeZoneId),
            ReasonCode: AdjustmentReasonCode.TransferCancelled,
            Notes: command.Reason);

        Result<PostedMovementGroup> posted = await ledger.PostAsync(group, cancellationToken).ConfigureAwait(false);

        return posted.IsSuccess
            ? Result<TransferOrderId>.Success(transfer.Id)
            : Result<TransferOrderId>.Failure(posted.Errors);
    }

    /// <summary>
    /// Builds the cancellation legs per allocation: the negative in-transit leg
    /// and the positive available leg, both at the source location.
    /// </summary>
    private static List<MovementLegSpec> BuildCancellationLegs(
        Transfer transfer,
        TransferLocationInfo source,
        Dictionary<ProductId, Product> productById)
    {
        List<MovementLegSpec> legs = [];

        foreach (TransferLine line in transfer.Lines)
        {
            Product product = productById[line.ProductId];

            foreach (TransferPickAllocation allocation in transfer.Allocations.Where(a => a.LineNo == line.LineNo))
            {
                legs.Add(new MovementLegSpec(
                    line.ProductId,
                    allocation.BatchId,
                    transfer.SourceLocationId,
                    source.Kind,
                    InventoryState.InTransit,
                    -allocation.Quantity,
                    allocation.UnitCost,
                    product.TracksBatches));

                legs.Add(new MovementLegSpec(
                    line.ProductId,
                    allocation.BatchId,
                    transfer.SourceLocationId,
                    source.Kind,
                    InventoryState.Available,
                    +allocation.Quantity,
                    allocation.UnitCost,
                    product.TracksBatches));
            }
        }

        return legs;
    }
}
