using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pos.Application.Common.Abstractions;
using Pos.Application.Common.Messaging;
using Pos.Application.Sales;
using Pos.Application.Catalog;
using Pos.Application.Purchasing;
using Pos.Application.Quarantine;
using Pos.Application.Transfers;
using Pos.Domain.Common;
using Pos.Domain.Devices;
using Pos.Domain.Locations;
using Pos.Domain.Organizations;
using Pos.Domain.Transfers;
using Pos.Domain.Purchasing;
using Pos.Domain.Quarantine;
using Pos.Infrastructure.Offline;
using Pos.Infrastructure.Persistence;

namespace Pos.Infrastructure.Sync;

/// <summary>Accepts device events without ever claiming an unimplemented event was applied.</summary>
public sealed class SyncPushService(
    PosDbContext context,
    ICurrentUser currentUser,
    ISystemClock clock,
    IDispatcher dispatcher,
    IUnitOfWork unitOfWork,
    ICurrentUserOverride replayOverride)
{
    // The context reads without tracking by default. Whatever is changed here must
    // be read with AsTracking, or the change is dropped without an error.
    private static readonly TimeSpan GapTimeout = TimeSpan.FromMinutes(30);
    private static readonly JsonSerializerOptions PwaJsonOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Processes one push batch in device-sequence order.</summary>
    public async Task<SyncPushResponse> PushAsync(
        SyncPushRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        DateTimeOffset now = clock.UtcNow;
        DeviceId? authenticatedDevice = currentUser.DeviceId;
        UserId? authenticatedUser = currentUser.UserId;

        if (authenticatedDevice is null || authenticatedUser is null || authenticatedDevice.Value.Value != request.DeviceId)
        {
            return SyncPushResponse.Refused("sync.device_binding", "The upload device does not match the authenticated device.");
        }

        Device? device = await context.Devices.AsTracking()
            .SingleOrDefaultAsync(d => d.Id == authenticatedDevice.Value, cancellationToken)
            .ConfigureAwait(false);

        if (device is null || !device.IsOperational)
        {
            return SyncPushResponse.Refused("sync.device_not_operational", "The device is not permitted to synchronize.");
        }

        if (request.Events.Count > 100)
        {
            return SyncPushResponse.Refused("sync.batch_too_large", "A synchronization batch may contain at most 100 events.");
        }

        List<SyncPushEventResult> results = [];
        foreach (SyncPushEvent item in request.Events.OrderBy(e => e.DeviceSequence))
        {
            results.Add(await ProcessOneAsync(
                request.DeviceId,
                authenticatedUser.Value,
                device.AllowedLocationIds,
                item,
                now,
                cancellationToken).ConfigureAwait(false));
        }

        // A refused event clears what was being tracked, so the device is read again.
        device = await context.Devices.AsTracking()
            .SingleAsync(d => d.Id == authenticatedDevice.Value, cancellationToken)
            .ConfigureAwait(false);
        device.RecordSync(now);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        long cursor = await context.SyncDeviceCheckpoints
            .Where(c => c.DeviceId == device.Id)
            .Select(c => (long?)c.LastAcceptedSequence)
            .SingleOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false) ?? 0;

        return new SyncPushResponse(now, results, cursor, null, null);
    }

    /// <summary>Retries one stored event under its original device identity.</summary>
    public async Task<Result> RetryFailureAsync(Guid failureId, CancellationToken cancellationToken)
    {
        SyncFailure? failure = await context.SyncFailures.AsTracking()
            .SingleOrDefaultAsync(f => f.Id == failureId, cancellationToken)
            .ConfigureAwait(false);
        if (failure is null)
        {
            return Result.Failure(Error.NotFound("sync.failure_unknown", "The synchronization failure was not found."));
        }

        if (failure.Status != SyncFailureStatus.RetryScheduled
            || failure.NextRetryAtUtc is not { } dueAt
            || dueAt > clock.UtcNow)
        {
            return Result.Failure(Error.Conflict("sync.failure_not_due", "The synchronization failure is not due for retry."));
        }

        ProcessedSyncEvent? stored = await context.ProcessedSyncEvents.AsTracking()
            .SingleOrDefaultAsync(e => e.EventId == failure.EventId, cancellationToken)
            .ConfigureAwait(false);
        if (stored is null || !IsReplayableEvent(stored.EventType))
        {
            return Result.Failure(Error.Unavailable("sync.handler_unavailable", "No retry handler is registered for this event."));
        }

        replayOverride.Set(stored.UserId, stored.DeviceId, stored.LocationId, stored.CorrelationId);
        SyncPushEvent item = new(
            stored.EventId.Value,
            stored.DeviceSequence,
            stored.EventType,
            stored.PayloadJson,
            Convert.ToBase64String(stored.PayloadHash),
            stored.UserId.Value,
            stored.LocationId.Value,
            stored.OccurredAtUtc,
            stored.DeviceUptimeTicks,
            stored.CorrelationId.Value);

        Result<Guid> replay;
        DateTimeOffset now = clock.UtcNow;
        await using (IUnitOfWorkTransaction transaction =
            await unitOfWork.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
        {
            replay = await ReplayBusinessEventAsync(item, cancellationToken).ConfigureAwait(false);
            if (replay.IsSuccess)
            {
                stored.MarkAccepted(now, $"{{\"entityId\":\"{replay.Value}\"}}");
                failure.Resolve(now, "Automatically replayed successfully.");
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                return Result.Success();
            }

            await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
        }
        context.ChangeTracker.Clear();
        SyncFailure retry = await context.SyncFailures.AsTracking().SingleAsync(f => f.Id == failureId, cancellationToken)
            .ConfigureAwait(false);
        retry.ScheduleRetry(now);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return Result.Failure(replay.Error);
    }

    private async Task<SyncPushEventResult> ProcessOneAsync(
        Guid deviceId,
        UserId authenticatedUser,
        IReadOnlyList<LocationId> deviceLocations,
        SyncPushEvent item,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        if (item.EventId == Guid.Empty || item.DeviceSequence <= 0 || item.PayloadJson.Length == 0)
        {
            return SyncPushEventResult.Rejected(item.EventId, "sync.event_invalid", "The event envelope is invalid.");
        }

        byte[] suppliedHash;
        try
        {
            suppliedHash = Convert.FromBase64String(item.PayloadHash);
        }
        catch (FormatException)
        {
            return SyncPushEventResult.Rejected(item.EventId, "sync.payload_hash_invalid", "The payload hash is not valid base64.");
        }

        byte[] computedHash = SHA256.HashData(Encoding.UTF8.GetBytes(item.PayloadJson));
        if (!CryptographicOperations.FixedTimeEquals(suppliedHash, computedHash))
        {
            return SyncPushEventResult.Rejected(item.EventId, "sync.payload_hash_mismatch", "The payload hash does not match the payload.");
        }

        ProcessedSyncEvent? existing = await context.ProcessedSyncEvents
            .SingleOrDefaultAsync(e => e.EventId == new EventId(item.EventId), cancellationToken)
            .ConfigureAwait(false);

        if (existing is not null)
        {
            if (!CryptographicOperations.FixedTimeEquals(existing.PayloadHash, suppliedHash))
            {
                return SyncPushEventResult.Rejected(item.EventId, "sync.idempotency_key_reuse", "The event identifier was reused with different content.");
            }

            if (existing.DeviceSequence != item.DeviceSequence
                || !string.Equals(existing.EventType, item.EventType, StringComparison.Ordinal))
            {
                bool failureExists = await context.SyncFailures
                    .AnyAsync(f => f.EventId == new EventId(item.EventId), cancellationToken)
                    .ConfigureAwait(false);
                if (!failureExists)
                {
                    context.SyncFailures.Add(new SyncFailure(
                        new EventId(item.EventId),
                        new DeviceId(deviceId),
                        "sync.event_metadata_mismatch",
                        "The event identifier was replayed with different device metadata.",
                        now));
                    await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                }
                return SyncPushEventResult.Conflict(
                    item.EventId,
                    "sync.event_metadata_mismatch",
                    "The event identifier was replayed with different device metadata.");
            }

            return SyncPushEventResult.Duplicate(item.EventId, existing.Outcome, existing.AppliedAtUtc,
                existing.ResponseJson);
        }

        if (item.UserId != authenticatedUser.Value || !deviceLocations.Contains(new LocationId(item.LocationId)))
        {
            return SyncPushEventResult.Rejected(item.EventId, "sync.event_scope", "The event identity or location is outside the authenticated device scope.");
        }

        SyncDeviceCheckpoint? existingCheckpoint = await context.SyncDeviceCheckpoints.AsTracking()
            .SingleOrDefaultAsync(c => c.DeviceId == new DeviceId(deviceId), cancellationToken)
            .ConfigureAwait(false);
        bool isNewCheckpoint = existingCheckpoint is null;
        SyncDeviceCheckpoint checkpoint = existingCheckpoint ?? new SyncDeviceCheckpoint(new DeviceId(deviceId), 0, now);

        ProcessedSyncEvent? sequenceOwner = await context.ProcessedSyncEvents
            .SingleOrDefaultAsync(
                e => e.DeviceId == new DeviceId(deviceId) && e.DeviceSequence == item.DeviceSequence,
                cancellationToken)
            .ConfigureAwait(false);

        if (sequenceOwner is not null && sequenceOwner.EventId.Value != item.EventId)
        {
            context.SyncFailures.Add(new SyncFailure(
                new EventId(item.EventId),
                new DeviceId(deviceId),
                "sync.sequence_reuse",
                "The device sequence was already used by a different event identifier.",
                now));
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            return SyncPushEventResult.Conflict(
                item.EventId,
                "sync.sequence_reuse",
                "The device sequence was already used by a different event identifier.");
        }

        if (item.DeviceSequence <= checkpoint.LastAcceptedSequence)
        {
            return SyncPushEventResult.Conflict(
                item.EventId,
                "sync.sequence_expired",
                "The event sequence arrived after an earlier gap was closed; rebaseline is required.");
        }

        if (item.DeviceSequence != checkpoint.LastAcceptedSequence + 1)
        {
            checkpoint.MarkGapDetected(now);
            if (checkpoint.GapHasExpired(now, GapTimeout))
            {
                ProcessedSyncEvent skipped = new(
                    new EventId(item.EventId),
                    new DeviceId(deviceId),
                    item.DeviceSequence,
                    item.EventType,
                    item.PayloadJson,
                    suppliedHash,
                    new UserId(item.UserId),
                    new LocationId(item.LocationId),
                    item.OccurredAtUtc,
                    item.DeviceUptimeTicks,
                    new CorrelationId(item.CorrelationId == Guid.Empty ? Guid.CreateVersion7() : item.CorrelationId),
                    SyncProcessingOutcome.RequiresReview,
                    now,
                    "{\"code\":\"sync.sequence_gap_timeout\"}");
                context.ProcessedSyncEvents.Add(skipped);
                context.SyncFailures.Add(new SyncFailure(
                    new EventId(item.EventId),
                    new DeviceId(deviceId),
                    "sync.sequence_gap_timeout",
                    "The missing device sequence did not arrive before the gap timeout.",
                    now));
                if (isNewCheckpoint)
                {
                    context.SyncDeviceCheckpoints.Add(checkpoint);
                }

                checkpoint.SkipToAfterExpiredGap(item.DeviceSequence, now);
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                return SyncPushEventResult.RequiresReview(
                    item.EventId,
                    now,
                    "sync.sequence_gap_timeout",
                    "The missing device sequence did not arrive before the gap timeout.");
            }

            if (isNewCheckpoint)
            {
                context.SyncDeviceCheckpoints.Add(checkpoint);
                await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            }
            return SyncPushEventResult.Deferred(item.EventId, "sync.sequence_gap", "The event is waiting for an earlier device sequence.");
        }

        if (IsReplayableEvent(item.EventType))
        {
            Result<Guid> replay;
            await using (IUnitOfWorkTransaction transaction =
                await unitOfWork.BeginTransactionAsync(cancellationToken).ConfigureAwait(false))
            {
                replay = await ReplayBusinessEventAsync(item, cancellationToken).ConfigureAwait(false);
                if (replay.IsSuccess)
                {
                    await RecordProcessedAsync(
                        item,
                        deviceId,
                        checkpoint,
                        isNewCheckpoint,
                        SyncProcessingOutcome.Accepted,
                        now,
                        responseJson: $"{{\"entityId\":\"{replay.Value}\"}}",
                        cancellationToken).ConfigureAwait(false);
                    await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
                    return SyncPushEventResult.Accepted(item.EventId, now, replay.Value);
                }

                // A compound event can create products before a later line fails.
                // The entire business operation must roll back before we retain
                // its failure in the inbox.
                await transaction.RollbackAsync(cancellationToken).ConfigureAwait(false);
            }

            string? remediation = RemediationForReplayFailure(replay.Error);
            bool hardConflict = replay.Error.Type == ErrorType.Conflict &&
                (item.EventType is "TransferReceived" or "PwaPurchaseDraft" or "PwaReceivingCount"
                    or "PwaRestockDraft");
            SyncProcessingOutcome failedOutcome = hardConflict
                ? SyncProcessingOutcome.Conflict
                : RequiresReviewAfterReplayFailure(replay.Error)
                ? SyncProcessingOutcome.RequiresReview
                : SyncProcessingOutcome.Rejected;

            context.ChangeTracker.Clear();
            await using IUnitOfWorkTransaction failureTransaction =
                await unitOfWork.BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            SyncDeviceCheckpoint? reloadedCheckpoint = await context.SyncDeviceCheckpoints.AsTracking()
                .SingleOrDefaultAsync(c => c.DeviceId == new DeviceId(deviceId), cancellationToken)
                .ConfigureAwait(false);
            isNewCheckpoint = reloadedCheckpoint is null;
            checkpoint = reloadedCheckpoint ?? new SyncDeviceCheckpoint(new DeviceId(deviceId), 0, now);
            await RecordProcessedAsync(
                item,
                deviceId,
                checkpoint,
                isNewCheckpoint,
                failedOutcome,
                now,
                responseJson: JsonSerializer.Serialize(new { code = replay.Error.Code, message = replay.Error.Message, remediation }),
                cancellationToken).ConfigureAwait(false);
            context.SyncFailures.Add(new SyncFailure(
                new EventId(item.EventId),
                new DeviceId(deviceId),
                replay.Error.Code,
                replay.Error.Message,
                now));
            await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
            await failureTransaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return hardConflict
                ? SyncPushEventResult.Conflict(item.EventId, replay.Error.Code, replay.Error.Message)
                : failedOutcome == SyncProcessingOutcome.RequiresReview
                ? SyncPushEventResult.RequiresReview(item.EventId, now, replay.Error.Code, replay.Error.Message)
                : SyncPushEventResult.Rejected(item.EventId, replay.Error.Code, replay.Error.Message, remediation);
        }

        // Event handlers that are not implemented yet are still durable. They
        // are parked rather than reported as accepted, so a future review can
        // replay them without pretending the business effect already happened.
        ProcessedSyncEvent parked = new(
            new EventId(item.EventId),
            new DeviceId(deviceId),
            item.DeviceSequence,
            item.EventType,
            item.PayloadJson,
            suppliedHash,
            new UserId(item.UserId),
            new LocationId(item.LocationId),
            item.OccurredAtUtc,
            item.DeviceUptimeTicks,
            new CorrelationId(item.CorrelationId == Guid.Empty ? Guid.CreateVersion7() : item.CorrelationId),
            SyncProcessingOutcome.RequiresReview,
            now,
            "{\"code\":\"sync.handler_unavailable\"}");

        context.ProcessedSyncEvents.Add(parked);
        context.SyncFailures.Add(new SyncFailure(
            new EventId(item.EventId),
            new DeviceId(deviceId),
            "sync.handler_unavailable",
            "The event was recorded for server-side review.",
            now));
        if (isNewCheckpoint)
        {
            context.SyncDeviceCheckpoints.Add(checkpoint);
        }

        checkpoint.Advance(item.DeviceSequence, now);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);

        return SyncPushEventResult.Parked(item.EventId, now);
    }

    private async Task<Result<Guid>> ReplayBusinessEventAsync(
        SyncPushEvent item,
        CancellationToken cancellationToken)
    {
        if (IsShiftEvent(item.EventType))
        {
            Result<CashierShiftId> shift = await ReplayShiftAsync(item, cancellationToken).ConfigureAwait(false);
            return shift.IsSuccess
                ? Result<Guid>.Success(shift.Value.Value)
                : Result<Guid>.Failure(shift.Errors);
        }

        if (item.EventType == "SaleCompleted")
        {
            return await ReplaySaleAsync(item, cancellationToken).ConfigureAwait(false);
        }

        if (item.EventType == "TransferReceived")
        {
            return await ReplayTransferReceiptAsync(item, cancellationToken).ConfigureAwait(false);
        }

        if (item.EventType == "PwaPurchaseDraft")
        {
            return await ReplayPwaPurchaseDraftAsync(item, cancellationToken).ConfigureAwait(false);
        }

        if (item.EventType == "PwaReceivingCount")
        {
            return await ReplayPwaReceivingAsync(item, cancellationToken).ConfigureAwait(false);
        }

        if (item.EventType == "PwaRestockDraft")
        {
            return await ReplayPwaRestockAsync(item, cancellationToken).ConfigureAwait(false);
        }


        return Result<Guid>.Failure(Error.Validation(
            "sync.event_type_unknown", "The event type is not supported by the replay handler."));
    }

    private static bool RequiresReviewAfterReplayFailure(Error error)
        // A valid offline event can become impossible because server state or
        // authority changed while the device was disconnected. Keep that event
        // visible for reconciliation instead of presenting it as malformed.
        => error.Type is ErrorType.Conflict or ErrorType.Forbidden;

    private static string? RemediationForReplayFailure(Error error)
        => error.Code is "sale.product_unknown" or "sale.customer_unknown"
            ? "QuarantineAndReview"
            : null;

    private async Task<Result<Guid>> ReplayPwaPurchaseDraftAsync(
        SyncPushEvent item,
        CancellationToken cancellationToken)
    {
        PurchaseDraftSyncPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<PurchaseDraftSyncPayload>(item.PayloadJson, PwaJsonOptions);
        }
        catch (JsonException)
        {
            return Result<Guid>.Failure(Error.Validation("sync.payload_invalid", "The purchase draft is invalid."));
        }

        if (payload is null || payload.DestinationLocationId != item.LocationId ||
            payload.Lines is null || payload.Lines.Count == 0 || payload.Lines.Count > 200 ||
            payload.ProposedProducts is null || payload.ProposedProducts.Count > 100)
        {
            return Result<Guid>.Failure(Error.Validation("sync.purchase_scope", "The purchase draft or location is invalid."));
        }

        Dictionary<Guid, ProductId> proposedIds = [];
        foreach (PwaProposedProduct proposal in payload.ProposedProducts)
        {
            if (proposal.ClientId == Guid.Empty || !proposedIds.TryAdd(proposal.ClientId, ProductId.Empty))
            {
                return Result<Guid>.Failure(Error.Validation("sync.proposal_duplicate", "A proposed product identifier is invalid or repeated."));
            }

            Result<ProductId> created = await dispatcher.SendAsync(new CreateProductCommand(
                proposal.Sku, proposal.Name, new CategoryId(proposal.CategoryId),
                new UnitOfMeasureId(proposal.BaseUnitOfMeasureId),
                DefaultPurchaseCost: proposal.DefaultPurchaseCost,
                InitialBarcode: proposal.Barcode), cancellationToken).ConfigureAwait(false);
            if (created.IsFailure)
            {
                return Result<Guid>.Failure(created.Errors);
            }

            proposedIds[proposal.ClientId] = created.Value;
        }

        List<PurchaseOrderLineSpec> lines = [];
        foreach (PwaPurchaseLine line in payload.Lines)
        {
            ProductId productId;
            if (line.ProductId is { } existing && line.ProposedProductClientId is null)
            {
                productId = new ProductId(existing);
            }
            else if (line.ProductId is null && line.ProposedProductClientId is { } clientId &&
                     proposedIds.TryGetValue(clientId, out ProductId proposed))
            {
                productId = proposed;
            }
            else
            {
                return Result<Guid>.Failure(Error.Validation("sync.purchase_line_invalid", "A purchase line has no valid product."));
            }

            lines.Add(new PurchaseOrderLineSpec(productId, new UnitOfMeasureId(line.UnitOfMeasureId),
                line.OrderedQuantity, line.UnitCost));
        }

        Result<PurchaseOrderId> order = await dispatcher.SendAsync(new CreatePurchaseOrderCommand(
            payload.SupplierId is { } supplier ? new SupplierId(supplier) : SupplierId.Empty,
            new LocationId(payload.DestinationLocationId), lines, payload.CurrencyCode,
            payload.ExpectedAtUtc, payload.CustomSupplierName), cancellationToken).ConfigureAwait(false);

        return order.IsSuccess ? Result<Guid>.Success(order.Value.Value) : Result<Guid>.Failure(order.Errors);
    }

    private async Task<Result<Guid>> ReplayPwaReceivingAsync(
        SyncPushEvent item,
        CancellationToken cancellationToken)
    {
        PwaReceivingSyncPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<PwaReceivingSyncPayload>(item.PayloadJson, PwaJsonOptions);
        }
        catch (JsonException)
        {
            return Result<Guid>.Failure(Error.Validation("sync.payload_invalid", "The receiving count is invalid."));
        }

        if (payload is null || payload.Lines is null || payload.Lines.Count == 0 || payload.Lines.Count > 200 ||
            payload.UnexpectedGoods is null)
        {
            return Result<Guid>.Failure(Error.Validation("sync.receiving_invalid", "The receiving count has no valid lines."));
        }

        // An item left at zero is not in this delivery. It is dropped here because
        // a receipt asks for a date and lot on every line it is given.
        GoodsReceiptLineSpec[] counted = [.. payload.Lines
            .Where(line => line.QuantityReceived != 0m || line.QuantityDamaged != 0m
                || line.QuantityWrongItem != 0m || line.QuantityExpired != 0m)
            .Select(line => new GoodsReceiptLineSpec(
                new PurchaseOrderLineId(line.PurchaseOrderLineId), line.QuantityReceived,
                line.QuantityDamaged, line.QuantityWrongItem, line.QuantityExpired,
                line.UnitCost, line.LotNumber, line.ManufacturedOn, line.ExpiresOn))];
        QuarantineLineSpec[] unexpected = [.. payload.UnexpectedGoods
            .Where(good => good.Quantity != 0m)
            .Select(good => new QuarantineLineSpec(good.Barcode ?? string.Empty, good.Quantity,
                ClaimedProductName: string.IsNullOrWhiteSpace(good.Description) ? null : good.Description))];
        if (counted.Length == 0 && unexpected.Length == 0)
        {
            return Result<Guid>.Failure(Error.Validation("sync.receiving_invalid", "The receiving count has no valid lines."));
        }

        PurchaseOrder? order = await context.PurchaseOrders.AsNoTracking()
            .SingleOrDefaultAsync(o => o.Id == new PurchaseOrderId(payload.PurchaseOrderId), cancellationToken)
            .ConfigureAwait(false);
        if (order is null || order.DestinationLocationId.Value != item.LocationId)
        {
            return Result<Guid>.Failure(Error.Conflict("sync.order_changed", "The cached order is no longer available at this location."));
        }

        List<EventId> replaced = [];
        for (Guid? id = payload.ReplacesEventId; id is { } earlier && replaced.Count < 50;)
        {
            EventId earlierId = new(earlier);
            ProcessedSyncEvent? previous = await context.ProcessedSyncEvents.AsNoTracking()
                .SingleOrDefaultAsync(e => e.EventId == earlierId && e.EventType == item.EventType
                    && e.UserId == new UserId(item.UserId), cancellationToken)
                .ConfigureAwait(false);
            if (previous is null || replaced.Contains(earlierId))
            {
                break;
            }

            if (previous.Outcome == SyncProcessingOutcome.Accepted)
            {
                return Result<Guid>.Failure(Error.Conflict("sync.count_already_recorded",
                    "The office already recorded the first version of this count. Refresh to see what is still due."));
            }

            replaced.Add(earlierId);
            id = JsonSerializer.Deserialize<PwaReceivingSyncPayload>(previous.PayloadJson, PwaJsonOptions)?.ReplacesEventId;
        }

        // Goods that are not on the order are held on their own incident, in the
        // same transaction, so they never keep the counted goods waiting.
        Guid recorded = Guid.Empty;
        if (unexpected.Length > 0)
        {
            Result<QuarantineIncidentId> held = await dispatcher.SendAsync(new CreateQuarantineIncidentCommand(
                order.DestinationLocationId, unexpected,
                $"Found while receiving {order.Number ?? "an order"}."), cancellationToken).ConfigureAwait(false);
            if (held.IsFailure)
            {
                return Result<Guid>.Failure(held.Errors);
            }

            recorded = held.Value.Value;
        }

        if (counted.Length > 0)
        {
            Result<GoodsReceiptId> receipt = await dispatcher.SendAsync(new CreateGoodsReceiptCommand(
                new PurchaseOrderId(payload.PurchaseOrderId),
                counted,
                payload.DocumentsMissing,
                payload.SupplierDeliveryReceiptNumber,
                payload.SupplierOfficialReceiptNumber,
                payload.SupplierReleasedAtUtc), cancellationToken).ConfigureAwait(false);
            if (receipt.IsFailure)
            {
                return Result<Guid>.Failure(receipt.Errors);
            }

            recorded = receipt.Value.Value;
        }

        // Close the refused versions, so a later retry cannot record them as well.
        if (replaced.Count > 0)
        {
            List<SyncFailure> open = await context.SyncFailures.AsTracking()
                .Where(f => replaced.Contains(f.EventId) && f.Status != SyncFailureStatus.Resolved)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);
            foreach (SyncFailure failure in open)
            {
                failure.Dismiss(clock.UtcNow, "Replaced by a corrected count.");
            }
        }

        return Result<Guid>.Success(recorded);
    }

    /// <summary>
    /// Replays a restock request drafted while offline. The draft is raised and
    /// submitted in one event, so it reaches the owner's approval queue the
    /// moment the device reconnects instead of waiting for someone to open the
    /// online page and press submit.
    /// </summary>
    private async Task<Result<Guid>> ReplayPwaRestockAsync(
        SyncPushEvent item,
        CancellationToken cancellationToken)
    {
        PwaRestockSyncPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<PwaRestockSyncPayload>(item.PayloadJson, PwaJsonOptions);
        }
        catch (JsonException)
        {
            return Result<Guid>.Failure(Error.Validation("sync.payload_invalid", "The restock request is invalid."));
        }

        if (payload is null || payload.DestinationLocationId != item.LocationId ||
            payload.Lines is null || payload.Lines.Count == 0 || payload.Lines.Count > 200)
        {
            return Result<Guid>.Failure(Error.Validation("sync.restock_scope", "The restock request or location is invalid."));
        }

        HashSet<Guid> products = [];
        foreach (PwaRestockLine line in payload.Lines)
        {
            if (line.ProductId == Guid.Empty || !products.Add(line.ProductId) || line.Quantity <= 0m)
            {
                return Result<Guid>.Failure(Error.Validation(
                    "sync.restock_line_invalid",
                    "Every restock line needs a distinct product and a positive quantity."));
            }
        }

        Location? warehouse = await context.Locations.AsNoTracking()
            .Where(location => location.Kind == LocationKind.MainWarehouse && location.IsActive)
            .OrderBy(location => location.Code)
            .FirstOrDefaultAsync(cancellationToken)
            .ConfigureAwait(false);
        if (warehouse is null)
        {
            return Result<Guid>.Failure(Error.NotFound(
                "restock.warehouse_unavailable", "No active main warehouse is available."));
        }

        Result<TransferOrderId> created = await dispatcher.SendAsync(
            new CreateTransferCommand(
                warehouse.Id,
                new LocationId(payload.DestinationLocationId),
                [.. payload.Lines.Select(line => new TransferLineSpec(
                    new ProductId(line.ProductId), line.Quantity))],
                Mode: TransferMode.StoreRestock),
            cancellationToken).ConfigureAwait(false);
        if (created.IsFailure)
        {
            return Result<Guid>.Failure(created.Errors);
        }

        Result<TransferOrderId> submitted = await dispatcher.SendAsync(
            new SubmitTransferCommand(created.Value), cancellationToken).ConfigureAwait(false);
        return submitted.IsSuccess
            ? Result<Guid>.Success(created.Value.Value)
            : Result<Guid>.Failure(submitted.Errors);
    }

    private async Task<Result<Guid>> ReplayTransferReceiptAsync(
        SyncPushEvent item,
        CancellationToken cancellationToken)
    {
        TransferReceiveSyncPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<TransferReceiveSyncPayload>(item.PayloadJson);
        }
        catch (JsonException)
        {
            return Result<Guid>.Failure(Error.Validation(
                "sync.payload_invalid", "The transfer receipt payload is invalid."));
        }

        if (payload is null || payload.TransferId == Guid.Empty || payload.Receives.Count == 0)
        {
            return Result<Guid>.Failure(Error.Validation(
                "sync.payload_invalid", "The transfer receipt payload is incomplete."));
        }

        TransferReceiveAllocationSpec[] receives =
        [
            .. payload.Receives.Select(receive => new TransferReceiveAllocationSpec(
                receive.LineNo,
                receive.BatchId is { } batchId ? new BatchId(batchId) : null,
                receive.ReceivedQuantity,
                receive.DamagedQuantity)),
        ];

        Result<TransferOrderId> replay = await dispatcher.SendAsync(
            new ReceiveTransferCommand(new TransferOrderId(payload.TransferId), receives),
            cancellationToken).ConfigureAwait(false);

        return replay.IsSuccess
            ? Result<Guid>.Success(replay.Value.Value)
            : Result<Guid>.Failure(replay.Errors);
    }

    private async Task<Result<CashierShiftId>> ReplayShiftAsync(
        SyncPushEvent item,
        CancellationToken cancellationToken)
    {
        ShiftSyncPayload? payload;
        try
        {
            payload = System.Text.Json.JsonSerializer.Deserialize<ShiftSyncPayload>(item.PayloadJson);
        }
        catch (System.Text.Json.JsonException)
        {
            return Result<CashierShiftId>.Failure(Error.Validation(
                "sync.payload_invalid", "The shift event payload is invalid."));
        }

        if (payload is null || payload.ShiftId == Guid.Empty || payload.LocationId == Guid.Empty)
        {
            return Result<CashierShiftId>.Failure(Error.Validation(
                "sync.payload_invalid", "The shift event payload is incomplete."));
        }

        LocationId locationId = new(payload.LocationId);
        CashierShiftId shiftId = new(payload.ShiftId);

        return item.EventType switch
        {
            "ShiftOpened" => await ReplayOpenAsync(payload, locationId, shiftId, cancellationToken).ConfigureAwait(false),
            "ShiftSuspended" => await dispatcher.SendAsync(
                new SuspendShiftCommand(shiftId, locationId), cancellationToken).ConfigureAwait(false),
            "ShiftResumed" => await dispatcher.SendAsync(
                new ResumeShiftCommand(shiftId, locationId), cancellationToken).ConfigureAwait(false),
            _ => Result<CashierShiftId>.Failure(Error.Validation(
                "sync.event_type_unknown", "The event type is not supported by the shift replay handler.")),
        };
    }

    private async Task<Result<Guid>> ReplaySaleAsync(
        SyncPushEvent item,
        CancellationToken cancellationToken)
    {
        SaleSyncPayload? payload;
        try
        {
            payload = System.Text.Json.JsonSerializer.Deserialize<SaleSyncPayload>(item.PayloadJson);
        }
        catch (System.Text.Json.JsonException)
        {
            return Result<Guid>.Failure(Error.Validation(
                "sync.payload_invalid", "The sale event payload is invalid."));
        }

        if (payload is null
            || payload.LocationId == Guid.Empty
            || payload.CashierShiftId == Guid.Empty
            || payload.DeviceId == Guid.Empty
            || payload.CashierId == Guid.Empty
            || payload.Lines.Count == 0
            || payload.Payments.Count == 0)
        {
            return Result<Guid>.Failure(Error.Validation(
                "sync.payload_invalid", "The sale event payload is incomplete."));
        }

        Result<DocumentNumber> number = DocumentNumber.Parse(payload.Number);
        if (number.IsFailure)
        {
            return Result<Guid>.Failure(number.Errors);
        }

        CompleteSaleLine[] lines =
        [
            .. payload.Lines.Select(line => new CompleteSaleLine(
                new ProductId(line.ProductId),
                line.Quantity,
                new UnitOfMeasureId(line.UnitOfMeasureId),
                line.Barcode,
                line.UnitPriceOverride,
                line.PriceOverrideAuthorizedByUserId is { } priceAuthorizer ? new UserId(priceAuthorizer) : null,
                line.Discount,
                line.DiscountAuthorizedByUserId is { } discountAuthorizer ? new UserId(discountAuthorizer) : null,
                line.AllowExpiredOverride,
                line.ExpiredOverrideReason)),
        ];

        CompleteSalePayment[] payments =
        [.. payload.Payments.Select(payment => new CompleteSalePayment(
            payment.Method,
            payment.Amount,
            payment.Tendered,
            payment.ProviderReference))];

        Result<SaleId> replay = await dispatcher.SendAsync(
            new CompleteSaleCommand(
                number.Value,
                new EventId(item.EventId),
                new LocationId(payload.LocationId),
                new CashierShiftId(payload.CashierShiftId),
                new DeviceId(payload.DeviceId),
                new UserId(payload.CashierId),
                payload.CustomerId is { } customerId ? new CustomerId(customerId) : null,
                payload.BusinessDate,
                payload.CompletedAtUtc,
                lines,
                payments),
            cancellationToken).ConfigureAwait(false);

        return replay.IsSuccess
            ? Result<Guid>.Success(replay.Value.Value)
            : Result<Guid>.Failure(replay.Errors);
    }

    private async Task<Result<CashierShiftId>> ReplayOpenAsync(
        ShiftSyncPayload payload,
        LocationId locationId,
        CashierShiftId shiftId,
        CancellationToken cancellationToken)
    {
        Result<DocumentNumber> number = DocumentNumber.Parse(payload.Number);
        if (number.IsFailure)
        {
            return Result<CashierShiftId>.Failure(number.Errors);
        }

        return await dispatcher.SendAsync(
            new OpenShiftCommand(
                number.Value,
                locationId,
                payload.BusinessDate,
                payload.OpeningFloat,
                shiftId,
                payload.OpenedAtUtc == default ? null : payload.OpenedAtUtc),
            cancellationToken).ConfigureAwait(false);
    }

    private async Task RecordProcessedAsync(
        SyncPushEvent item,
        Guid deviceId,
        SyncDeviceCheckpoint checkpoint,
        bool isNewCheckpoint,
        SyncProcessingOutcome outcome,
        DateTimeOffset now,
        string responseJson,
        CancellationToken cancellationToken)
    {
        context.ProcessedSyncEvents.Add(new ProcessedSyncEvent(
            new EventId(item.EventId),
            new DeviceId(deviceId),
            item.DeviceSequence,
            item.EventType,
            item.PayloadJson,
            Convert.FromBase64String(item.PayloadHash),
            new UserId(item.UserId),
            new LocationId(item.LocationId),
            item.OccurredAtUtc,
            item.DeviceUptimeTicks,
            new CorrelationId(item.CorrelationId == Guid.Empty ? Guid.CreateVersion7() : item.CorrelationId),
            outcome,
            now,
            responseJson));

        if (isNewCheckpoint)
        {
            context.SyncDeviceCheckpoints.Add(checkpoint);
        }

        checkpoint.Advance(item.DeviceSequence, now);
        await context.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool IsShiftEvent(string eventType)
        => eventType is "ShiftOpened" or "ShiftSuspended" or "ShiftResumed";

    private static bool IsReplayableEvent(string eventType)
        => IsShiftEvent(eventType) || eventType is "SaleCompleted" or "TransferReceived"
            or "PwaPurchaseDraft" or "PwaReceivingCount" or "PwaRestockDraft";
}

public sealed record SyncPushRequest(Guid DeviceId, DateTimeOffset ClientSentAtUtc, long DeviceUptimeTicks, IReadOnlyList<SyncPushEvent> Events);

public sealed record SyncPushEvent(
    Guid EventId,
    long DeviceSequence,
    string EventType,
    string PayloadJson,
    string PayloadHash,
    Guid UserId,
    Guid LocationId,
    DateTimeOffset OccurredAtUtc,
    long DeviceUptimeTicks,
    Guid CorrelationId);

public sealed record SyncPushEventResult(
    Guid EventId,
    string Outcome,
    DateTimeOffset? AppliedAtUtc,
    string? ErrorCode,
    string? Message,
    string? Remediation = null,
    Guid? EntityId = null)
{
    public static SyncPushEventResult Rejected(Guid id, string code, string message, string? remediation = null)
        => new(id, "Rejected", null, code, message, remediation);

    public static SyncPushEventResult Deferred(Guid id, string code, string message)
        => new(id, "Deferred", null, code, message);

    public static SyncPushEventResult Conflict(Guid id, string code, string message)
        => new(id, "Conflict", null, code, message);

    public static SyncPushEventResult Duplicate(Guid id, SyncProcessingOutcome outcome, DateTimeOffset appliedAtUtc, string? responseJson)
    {
        string? code = null, message = null, remediation = null;
        Guid? entityId = null;
        if (!string.IsNullOrWhiteSpace(responseJson))
        {
            try
            {
                using JsonDocument response = JsonDocument.Parse(responseJson);
                JsonElement root = response.RootElement;
                if (root.TryGetProperty("entityId", out JsonElement entity) && Guid.TryParse(entity.GetString(), out Guid parsed))
                {
                    entityId = parsed;
                }
                if (root.TryGetProperty("code", out JsonElement failureCode))
                {
                    code = failureCode.GetString();
                }
                if (root.TryGetProperty("message", out JsonElement failureMessage))
                {
                    message = failureMessage.GetString();
                }
                if (root.TryGetProperty("remediation", out JsonElement failureRemediation))
                {
                    remediation = failureRemediation.GetString();
                }
            }
            catch (JsonException) { /* Older stored responses may not contain JSON. */ }
        }
        return new(id, outcome.ToString(), appliedAtUtc, code, message, remediation, entityId);
    }

    public static SyncPushEventResult Parked(Guid id, DateTimeOffset appliedAtUtc)
        => new(id, "RequiresReview", appliedAtUtc, "sync.handler_unavailable", "The event was recorded for server-side review.");

    public static SyncPushEventResult RequiresReview(Guid id, DateTimeOffset appliedAtUtc, string code, string message)
        => new(id, "RequiresReview", appliedAtUtc, code, message);

    public static SyncPushEventResult Accepted(Guid id, DateTimeOffset appliedAtUtc, Guid entityId)
        => new(id, "Accepted", appliedAtUtc, null, null, EntityId: entityId);
}

public sealed record SyncPushResponse(
    DateTimeOffset ServerReceivedAtUtc,
    IReadOnlyList<SyncPushEventResult> Results,
    long NextCursor,
    string? ErrorCode,
    string? Message)
{
    public static SyncPushResponse Refused(string code, string message)
        => new(DateTimeOffset.UtcNow, [], 0, code, message);
}
