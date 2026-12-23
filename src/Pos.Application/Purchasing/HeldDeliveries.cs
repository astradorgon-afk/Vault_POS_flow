using Pos.Application.Common.Abstractions;
using Pos.Application.Common.Messaging;
using Pos.Application.Identity;
using Pos.Application.Inventory;
using Pos.Domain.Auditing;
using Pos.Domain.Common;
using Pos.Domain.Inventory;
using Pos.Domain.Locations;
using Pos.Domain.Purchasing;

namespace Pos.Application.Purchasing;

/// <summary>
/// Accepted goods of one past delivery that are still waiting for an inspection
/// nobody could record, so they can be neither sold nor transferred.
/// </summary>
/// <param name="ReceiptId">The goods receipt that brought them in.</param>
/// <param name="Number">The receipt's GRN number.</param>
/// <param name="ReceivedAtUtc">When the delivery was received.</param>
/// <param name="Lots">What is still held, by product and lot.</param>
public sealed record HeldDelivery(
    GoodsReceiptId ReceiptId,
    string Number,
    DateTimeOffset ReceivedAtUtc,
    IReadOnlyList<HeldDeliveryLot> Lots);

/// <summary>One product lot held from a past delivery.</summary>
/// <param name="ProductId">The product.</param>
/// <param name="BatchId">The lot, or null for a product without lots.</param>
/// <param name="Quantity">The quantity still held.</param>
/// <param name="UnitCost">What the held stock is carried at per unit.</param>
public sealed record HeldDeliveryLot(ProductId ProductId, BatchId? BatchId, decimal Quantity, decimal UnitCost);

/// <summary>Finds goods held from past deliveries.</summary>
public interface IHeldDeliveryReader
{
    /// <summary>
    /// Gets the deliveries a location still holds back, oldest first. Never
    /// reports more than the location holds in the pending-inspection state now.
    /// </summary>
    /// <param name="locationId">The location.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The held deliveries, or an empty list.</returns>
    Task<IReadOnlyList<HeldDelivery>> GetAsync(LocationId locationId, CancellationToken cancellationToken);
}

/// <summary>
/// Puts every delivery a location still holds back on sale. New deliveries are
/// sellable as soon as they are recorded; this clears those received before.
/// </summary>
/// <param name="LocationId">The location.</param>
public sealed record ReleaseHeldDeliveriesCommand(LocationId LocationId)
    : ICommand<ReleasedDeliveries>, IAuthorizedMessage, ILocationScoped
{
    /// <inheritdoc />
    public string RequiredPermission => Permissions.Purchasing.Approve;
}

/// <summary>What a release put on sale.</summary>
/// <param name="Deliveries">How many deliveries were released.</param>
/// <param name="Units">How many units they held.</param>
public sealed record ReleasedDeliveries(int Deliveries, decimal Units);

/// <summary>
/// Handles <see cref="ReleaseHeldDeliveriesCommand"/>: one inspection-pass event
/// per delivery, under that delivery's own number, all in one transaction.
/// </summary>
/// <param name="held">Finds what is held.</param>
/// <param name="locations">Location facts.</param>
/// <param name="ledger">The inventory ledger.</param>
/// <param name="unitOfWork">The unit of work.</param>
/// <param name="audit">The audit writer.</param>
/// <param name="currentUser">The caller.</param>
/// <param name="clock">The clock.</param>
public sealed class ReleaseHeldDeliveriesCommandHandler(
    IHeldDeliveryReader held,
    IExpiryRepository locations,
    IInventoryLedger ledger,
    IUnitOfWork unitOfWork,
    IAuditWriter audit,
    ICurrentUser currentUser,
    ISystemClock clock) : ICommandHandler<ReleaseHeldDeliveriesCommand, ReleasedDeliveries>
{
    /// <inheritdoc />
    public async Task<Result<ReleasedDeliveries>> HandleAsync(
        ReleaseHeldDeliveriesCommand command,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);

        ExpiryLocationInfo? location = await locations
            .GetLocationAsync(command.LocationId, cancellationToken)
            .ConfigureAwait(false);

        if (location is null || location.Kind == LocationKind.External)
        {
            return Result<ReleasedDeliveries>.Failure(PurchasingErrors.HeldLocationUnknown);
        }

        if (location.TimeZoneId is not { } timeZoneId)
        {
            return Result<ReleasedDeliveries>.Failure(
                PurchasingErrors.ReceiptLocationTimeZoneMissing(command.LocationId));
        }

        IReadOnlyList<HeldDelivery> deliveries = await held
            .GetAsync(command.LocationId, cancellationToken)
            .ConfigureAwait(false);

        if (deliveries.Count == 0)
        {
            return Result<ReleasedDeliveries>.Failure(PurchasingErrors.NothingHeld);
        }

        LedgerActor actor = new(
            currentUser.UserId ?? UserId.Empty,
            ApprovedBy: null,
            currentUser.DeviceId,
            currentUser.CorrelationId);

        foreach (HeldDelivery delivery in deliveries)
        {
            MovementGroupSpec release = new(
                EventId: EventId.New(),
                MovementType: InventoryMovementType.InspectionPass,
                ReferenceDocumentType: ReferenceDocumentType.GoodsReceipt,
                ReferenceDocumentId: delivery.ReceiptId.Value,
                ReferenceNumber: delivery.Number,
                Legs: [.. delivery.Lots.SelectMany(lot => new[]
                {
                    Leg(lot, location, InventoryState.PendingInspection, -lot.Quantity),
                    Leg(lot, location, InventoryState.Available, lot.Quantity),
                })],
                Actor: actor,
                OccurredAtUtc: clock.UtcNow,
                BusinessDate: clock.BusinessDateFor(timeZoneId),
                Notes: "Held delivery released for sale.");

            Result<PostedMovementGroup> posted = await ledger
                .PostAsync(release, cancellationToken)
                .ConfigureAwait(false);

            if (posted.IsFailure)
            {
                return Result<ReleasedDeliveries>.Failure(posted.Errors);
            }

            await PurchasingAudit
                .WriteAsync(
                    audit,
                    AuditActions.Purchasing.HeldGoodsReleased,
                    nameof(GoodsReceipt),
                    delivery.ReceiptId.Value,
                    command.LocationId,
                    new { delivery.Number, Units = delivery.Lots.Sum(lot => lot.Quantity) },
                    reason: null,
                    ReferenceDocumentType.GoodsReceipt,
                    delivery.ReceiptId.Value,
                    cancellationToken)
                .ConfigureAwait(false);

            // Two deliveries may bring the same product into an Available bucket
            // that does not exist yet: the next posting has to find the one this
            // posting created. Still one transaction, so it is all or nothing.
            await unitOfWork.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        }

        return Result<ReleasedDeliveries>.Success(new ReleasedDeliveries(
            deliveries.Count,
            deliveries.Sum(delivery => delivery.Lots.Sum(lot => lot.Quantity))));
    }

    private static MovementLegSpec Leg(
        HeldDeliveryLot lot,
        ExpiryLocationInfo location,
        InventoryState state,
        decimal quantity)
        => new(
            lot.ProductId,
            lot.BatchId,
            location.LocationId,
            location.Kind,
            state,
            quantity,
            lot.UnitCost,
            ProductTracksBatches: lot.BatchId is not null);
}
