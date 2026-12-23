using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using Pos.Application.Common.Abstractions;
using Pos.Application.Common.Messaging;
using Pos.Application.Identity;
using Pos.Application.Sales;
using Pos.Application.Catalog;
using Pos.Application.Purchasing;
using Pos.Application.Quarantine;
using Pos.Application.Transfers;
using NSubstitute;
using Pos.Domain.Common;
using Pos.Domain.Devices;
using Pos.Domain.Locations;
using Pos.Domain.Organizations;
using Pos.Domain.Purchasing;
using Pos.Domain.Sales;
using Pos.Domain.Transfers;
using Pos.Infrastructure.Configuration;
using Pos.Infrastructure.Identity;
using Pos.Infrastructure.Persistence;
using Pos.Infrastructure.Offline;
using Pos.Infrastructure.Sync;

namespace Pos.Sync.Tests;

public sealed class SyncPushServiceTests
{
    [Fact]
    public async Task FirstEvent_IsParkedAndReplayReturnsTheOriginalOutcome()
    {
        await using TestHost host = await TestHost.CreateAsync();
        SyncPushEvent item = host.Event(1, "{\"value\":1}");

        SyncPushResponse first = await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 10, [item]), CancellationToken.None);
        SyncPushResponse replay = await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 10, [item]), CancellationToken.None);

        first.Results.Single().Outcome.Should().Be("RequiresReview");
        first.NextCursor.Should().Be(1);
        replay.Results.Single().Outcome.Should().Be("RequiresReview");
        replay.Results.Single().AppliedAtUtc.Should().Be(first.Results.Single().AppliedAtUtc);

        await using PosDbContext context = host.CreateContext();
        (await context.ProcessedSyncEvents.CountAsync()).Should().Be(1);
        (await context.SyncDeviceCheckpoints.SingleAsync()).LastAcceptedSequence.Should().Be(1);
    }

    [Fact]
    public async Task ReusingEventIdWithDifferentPayloadHash_IsRejected()
    {
        await using TestHost host = await TestHost.CreateAsync();
        SyncPushEvent first = host.Event(1, "{\"value\":1}");
        await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 1, [first]), CancellationToken.None);

        SyncPushEvent tampered = first with
        {
            PayloadJson = "{\"value\":2}",
            PayloadHash = Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes("{\"value\":2}"))),
        };

        SyncPushResponse response = await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 2, [tampered]), CancellationToken.None);

        response.Results.Single().Outcome.Should().Be("Rejected");
        response.Results.Single().ErrorCode.Should().Be("sync.idempotency_key_reuse");
    }

    [Fact]
    public async Task SequenceGap_IsDeferredWithoutAdvancingTheCheckpoint()
    {
        await using TestHost host = await TestHost.CreateAsync();
        SyncPushResponse response = await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 1, [host.Event(2, "{}")]),
            CancellationToken.None);

        response.Results.Single().Outcome.Should().Be("Deferred");
        response.Results.Single().ErrorCode.Should().Be("sync.sequence_gap");
        response.NextCursor.Should().Be(0);
    }

    [Fact]
    public async Task ExpiredSequenceGap_ParksLaterEventAndRejectsLateMissingSequence()
    {
        await using TestHost host = await TestHost.CreateAsync();
        await using (PosDbContext context = host.CreateContext())
        {
            SyncDeviceCheckpoint checkpoint = new(host.Device.Id, 0, host.Now);
            checkpoint.MarkGapDetected(host.Now.AddMinutes(-31));
            context.SyncDeviceCheckpoints.Add(checkpoint);
            await context.SaveChangesAsync();
        }

        SyncPushResponse timedOut = await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 1, [host.Event(2, "{\"value\":2}")]),
            CancellationToken.None);

        timedOut.Results.Single().Outcome.Should().Be("RequiresReview");
        timedOut.Results.Single().ErrorCode.Should().Be("sync.sequence_gap_timeout");
        timedOut.NextCursor.Should().Be(2);

        SyncPushResponse late = await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 2, [host.Event(1, "{\"value\":1}")]),
            CancellationToken.None);

        late.Results.Single().Outcome.Should().Be("Conflict");
        late.Results.Single().ErrorCode.Should().Be("sync.sequence_expired");
    }

    [Fact]
    public async Task OutOfOrderEvents_AreBufferedThenAppliedWhenTheGapCloses()
    {
        await using TestHost host = await TestHost.CreateAsync();
        SyncPushResponse deferred = await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 1, [host.Event(2, "{\"value\":2}")]),
            CancellationToken.None);
        deferred.Results.Single().Outcome.Should().Be("Deferred");

        SyncPushResponse first = await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 2, [host.Event(1, "{\"value\":1}")]),
            CancellationToken.None);
        first.Results.Single().Outcome.Should().Be("RequiresReview");

        SyncPushResponse second = await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 3, [host.Event(2, "{\"value\":2}")]),
            CancellationToken.None);
        second.Results.Single().Outcome.Should().Be("RequiresReview");
        second.NextCursor.Should().Be(2);
    }

    [Fact]
    public async Task TokenDeviceMustMatchThePushEnvelope()
    {
        await using TestHost host = await TestHost.CreateAsync();
        SyncPushResponse response = await host.Service.PushAsync(
            new SyncPushRequest(Guid.NewGuid(), host.Now, 1, []), CancellationToken.None);

        response.ErrorCode.Should().Be("sync.device_binding");
    }

    [Fact]
    public async Task ShiftOpen_IsDispatchedAndReportedAccepted()
    {
        await using TestHost host = await TestHost.CreateAsync();
        CashierShiftId shiftId = CashierShiftId.New();
        ShiftSyncPayload payload = new(
            shiftId.Value,
            "SHF-2026-D03-0001",
            host.Location.Value,
            host.Device.Id.Value,
            host.User.Value,
            200m,
            new DateOnly(2026, 9, 18),
            host.Now,
            "Open");
        SyncPushEvent item = host.Event(1, System.Text.Json.JsonSerializer.Serialize(payload), "ShiftOpened");

        host.Dispatcher.SendAsync<CashierShiftId>(Arg.Any<ICommand<CashierShiftId>>(), Arg.Any<CancellationToken>())
            .Returns(Result<CashierShiftId>.Success(shiftId));

        SyncPushResponse response = await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 1, [item]), CancellationToken.None);

        response.Results.Single().Outcome.Should().Be("Accepted");
        response.NextCursor.Should().Be(1);
        await host.Transaction.Received(1).CommitAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SaleCompleted_IsDispatchedThroughTheSharedSaleCommand()
    {
        await using TestHost host = await TestHost.CreateAsync();
        SaleId saleId = SaleId.New();
        SaleSyncPayload payload = new(
            "SAL-2026-D03-0001",
            host.Location.Value,
            CashierShiftId.New().Value,
            host.Device.Id.Value,
            host.User.Value,
            null,
            new DateOnly(2026, 9, 18),
            host.Now,
            [new SaleSyncLine(
                ProductId.New().Value,
                1m,
                UnitOfMeasureId.New().Value,
                null,
                null,
                null,
                0m,
                null,
                false,
                null)],
            [new SaleSyncPayment(PaymentMethod.Cash, 10m, 10m, null)]);
        SyncPushEvent item = host.Event(
            1,
            System.Text.Json.JsonSerializer.Serialize(payload),
            "SaleCompleted");

        host.Dispatcher.SendAsync<SaleId>(Arg.Any<ICommand<SaleId>>(), Arg.Any<CancellationToken>())
            .Returns(Result<SaleId>.Success(saleId));

        SyncPushResponse response = await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 1, [item]), CancellationToken.None);

        response.Results.Single().Outcome.Should().Be("Accepted");
        response.NextCursor.Should().Be(1);
        await host.Dispatcher.Received(1).SendAsync<SaleId>(
            Arg.Is<ICommand<SaleId>>(command => command.GetType() == typeof(CompleteSaleCommand)),
            Arg.Any<CancellationToken>());
        await host.Transaction.Received(1).CommitAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TransferReceived_IsDispatchedThroughTheSharedTransferCommand()
    {
        await using TestHost host = await TestHost.CreateAsync();
        TransferOrderId transferId = TransferOrderId.New();
        TransferReceiveSyncPayload payload = new(
            transferId.Value,
            [new TransferReceiveSyncLine(1, null, 8m, 1m)]);
        SyncPushEvent item = host.Event(
            1,
            System.Text.Json.JsonSerializer.Serialize(payload),
            "TransferReceived");

        host.Dispatcher.SendAsync<TransferOrderId>(Arg.Any<ICommand<TransferOrderId>>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransferOrderId>.Success(transferId));

        SyncPushResponse response = await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 1, [item]), CancellationToken.None);

        response.Results.Single().Outcome.Should().Be("Accepted");
        await host.Dispatcher.Received(1).SendAsync<TransferOrderId>(
            Arg.Is<ICommand<TransferOrderId>>(command => command.GetType() == typeof(Pos.Application.Transfers.ReceiveTransferCommand)),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TransferReceiptAgainstClosedTransfer_RemainsAConflict()
    {
        await using TestHost host = await TestHost.CreateAsync();
        TransferOrderId transferId = TransferOrderId.New();
        TransferReceiveSyncPayload payload = new(
            transferId.Value,
            [new TransferReceiveSyncLine(1, null, 8m, 1m)]);
        SyncPushEvent item = host.Event(
            1,
            System.Text.Json.JsonSerializer.Serialize(payload),
            "TransferReceived");

        host.Dispatcher.SendAsync<TransferOrderId>(Arg.Any<ICommand<TransferOrderId>>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransferOrderId>.Failure(
                Error.Conflict("transfer.invalid_state", "The transfer was already received.")));

        SyncPushResponse response = await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 1, [item]), CancellationToken.None);

        response.Results.Single().Outcome.Should().Be("Conflict");
        response.Results.Single().ErrorCode.Should().Be("transfer.invalid_state");
    }

    [Fact]
    public async Task ReplayConflict_IsRequiresReviewAndPreservesTheEvent()
    {
        await using TestHost host = await TestHost.CreateAsync();
        CashierShiftId shiftId = CashierShiftId.New();
        ShiftSyncPayload payload = new(
            shiftId.Value,
            "SHF-2026-D03-0002",
            host.Location.Value,
            host.Device.Id.Value,
            host.User.Value,
            200m,
            new DateOnly(2026, 9, 18),
            host.Now,
            "Open");
        SyncPushEvent item = host.Event(
            1,
            System.Text.Json.JsonSerializer.Serialize(payload),
            "ShiftOpened");

        host.Dispatcher.SendAsync<CashierShiftId>(Arg.Any<ICommand<CashierShiftId>>(), Arg.Any<CancellationToken>())
            .Returns(Result<CashierShiftId>.Failure(
                Error.Conflict("shift.already_open", "The shift is already open.")));

        SyncPushResponse response = await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 1, [item]), CancellationToken.None);

        response.Results.Single().Outcome.Should().Be("RequiresReview");
        response.Results.Single().ErrorCode.Should().Be("shift.already_open");
        response.NextCursor.Should().Be(1);

        SyncPushResponse duplicate = await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 1, [item]), CancellationToken.None);
        duplicate.Results.Single().Outcome.Should().Be("RequiresReview");
        duplicate.Results.Single().ErrorCode.Should().Be("shift.already_open");
        duplicate.Results.Single().Message.Should().Be("The shift is already open.");

        await using PosDbContext context = host.CreateContext();
        (await context.ProcessedSyncEvents.SingleAsync()).Outcome.Should().Be(SyncProcessingOutcome.RequiresReview);
        (await context.SyncFailures.SingleAsync()).ErrorCode.Should().Be("shift.already_open");
    }

    [Fact]
    public async Task ReplayStaleMasterData_IsRejectedWithQuarantineRemediation()
    {
        await using TestHost host = await TestHost.CreateAsync();
        CashierShiftId shiftId = CashierShiftId.New();
        ShiftSyncPayload payload = new(
            shiftId.Value,
            "SHF-2026-D03-0003",
            host.Location.Value,
            host.Device.Id.Value,
            host.User.Value,
            200m,
            new DateOnly(2026, 9, 18),
            host.Now,
            "Open");
        SyncPushEvent item = host.Event(
            1,
            System.Text.Json.JsonSerializer.Serialize(payload),
            "ShiftOpened");

        host.Dispatcher.SendAsync<CashierShiftId>(Arg.Any<ICommand<CashierShiftId>>(), Arg.Any<CancellationToken>())
            .Returns(Result<CashierShiftId>.Failure(
                Error.NotFound("sale.product_unknown", "The product is no longer available.")));

        SyncPushResponse response = await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 1, [item]), CancellationToken.None);

        response.Results.Single().Outcome.Should().Be("Rejected");
        response.Results.Single().Remediation.Should().Be("QuarantineAndReview");

        await using PosDbContext context = host.CreateContext();
        (await context.ProcessedSyncEvents.SingleAsync()).ResponseJson.Should().Contain("QuarantineAndReview");
    }

    [Fact]
    public async Task Pull_ReturnsScopedOrderedPageAndAdvancesCursorToLastEntry()
    {
        await using TestHost host = await TestHost.CreateAsync();
        await using (PosDbContext context = host.CreateContext())
        {
            ChangeFeedPublisher publisher = new(context, new FixedClock(host.Now));
            (await publisher.PublishAsync("ProductChanged", new { productId = "one" }, null, CancellationToken.None)).Should().Be(1);
            (await publisher.PublishAsync("LocationChanged", new { locationId = "local" }, host.Location, CancellationToken.None)).Should().Be(2);
            (await publisher.PublishAsync("LocationChanged", new { locationId = "other" }, LocationId.New(), CancellationToken.None)).Should().Be(3);
        }

        SyncPullResponse response = await host.Pull.PullAsync(0, 2, CancellationToken.None);

        response.ErrorCode.Should().BeNull();
        response.Changes.Select(change => change.Sequence).Should().Equal(1, 2);
        response.NextCursor.Should().Be(2);
        response.Changes[0].Type.Should().Be("ProductChanged");
    }

    [Fact]
    public async Task Pull_WithNoScopedChangesMovesCursorPastGlobalFeed()
    {
        await using TestHost host = await TestHost.CreateAsync();
        await using (PosDbContext context = host.CreateContext())
        {
            ChangeFeedPublisher publisher = new(context, new FixedClock(host.Now));
            (await publisher.PublishAsync("ProductChanged", new { }, LocationId.New(), CancellationToken.None)).Should().Be(1);
        }

        SyncPullResponse response = await host.Pull.PullAsync(0, 50, CancellationToken.None);

        response.Changes.Should().BeEmpty();
        response.NextCursor.Should().Be(1);
    }

    [Fact]
    public async Task Pull_WhenCursorFallsOutsideRetainedWindow_RequiresRebaseline()
    {
        await using TestHost host = await TestHost.CreateAsync();
        await using (PosDbContext context = host.CreateContext())
        {
            ChangeFeedPublisher publisher = new(context, new FixedClock(host.Now));
            (await publisher.PublishAsync("ProductChanged", new { version = 1 }, null, CancellationToken.None))
                .Should().Be(1);
            await context.Database.ExecuteSqlRawAsync("DELETE FROM change_log");
            (await publisher.PublishAsync("ProductChanged", new { version = 2 }, null, CancellationToken.None))
                .Should().Be(2);
        }

        SyncPullResponse response = await host.Pull.PullAsync(0, 50, CancellationToken.None);

        response.RebaselineRequired.Should().BeTrue();
        response.ErrorCode.Should().Be("sync.cursor_expired");
        response.EarliestRetainedCursor.Should().Be(1);
    }

    [Fact]
    public async Task FailureRetry_UsesExponentialBackoffAndKeepsFailureOpen()
    {
        await using TestHost host = await TestHost.CreateAsync();
        Guid failureId;
        await using (PosDbContext context = host.CreateContext())
        {
            SyncFailure failure = new(EventId.New(), host.Device.Id, "sync.handler_unavailable", "Needs review.", host.Now);
            context.SyncFailures.Add(failure);
            await context.SaveChangesAsync();
            failureId = failure.Id;
        }

        Result<SyncFailureView> result = await host.Failures.RetryAsync(failureId, CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Status.Should().Be(nameof(SyncFailureStatus.RetryScheduled));
        result.Value.AttemptCount.Should().Be(1);
        result.Value.NextRetryAtUtc.Should().Be(host.Now.AddMinutes(2));
    }

    [Fact]
    public async Task FailureDismiss_RequiresAndStoresOperatorNote()
    {
        await using TestHost host = await TestHost.CreateAsync();
        Guid failureId;
        await using (PosDbContext context = host.CreateContext())
        {
            SyncFailure failure = new(EventId.New(), host.Device.Id, "sync.conflict", "Conflict.", host.Now);
            context.SyncFailures.Add(failure);
            await context.SaveChangesAsync();
            failureId = failure.Id;
        }

        Result<SyncFailureView> result = await host.Failures.DismissAsync(failureId, "Reviewed with store manager.", CancellationToken.None);

        result.IsSuccess.Should().BeTrue();
        result.Value!.Status.Should().Be(nameof(SyncFailureStatus.Dismissed));
    }

    [Fact]
    public async Task ReusingDeviceSequenceWithAnotherEventId_IsConflictAndDoesNotAdvance()
    {
        await using TestHost host = await TestHost.CreateAsync();
        SyncPushEvent first = host.Event(1, "{\"value\":1}");
        await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 1, [first]), CancellationToken.None);

        SyncPushEvent conflicting = host.Event(1, "{\"value\":2}");
        SyncPushResponse response = await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 2, [conflicting]), CancellationToken.None);

        response.Results.Single().Outcome.Should().Be("Conflict");
        response.Results.Single().ErrorCode.Should().Be("sync.sequence_reuse");
        response.NextCursor.Should().Be(1);
        await using PosDbContext context = host.CreateContext();
        (await context.SyncFailures.CountAsync()).Should().Be(2);
    }

    [Fact]
    public async Task ReplayingEventIdWithDifferentSequence_IsMetadataConflict()
    {
        await using TestHost host = await TestHost.CreateAsync();
        SyncPushEvent first = host.Event(1, "{\"value\":1}");
        await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 1, [first]), CancellationToken.None);

        SyncPushEvent mutated = first with { DeviceSequence = 2 };
        SyncPushResponse response = await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 2, [mutated]), CancellationToken.None);

        response.Results.Single().Outcome.Should().Be("Conflict");
        response.Results.Single().ErrorCode.Should().Be("sync.event_metadata_mismatch");
        response.NextCursor.Should().Be(1);
    }

    [Fact]
        public async Task Baseline_ReturnsTheDeviceLocationAndCurrentFeedCursor()
    {
        await using TestHost host = await TestHost.CreateAsync();
        SyncBaselineResponse response = await host.Baseline.GetAsync(CancellationToken.None);

        response.ErrorCode.Should().BeNull();
        response.Cursor.Should().Be(0);
        response.Items.Should().BeEmpty();
    }

    [Fact]
    public async Task Baseline_IssuesTheCallersOfflineSnapshotScopedToTheRegistersStore()
    {
        await using TestHost host = await TestHost.CreateAsync();
        await using (PosDbContext context = host.CreateContext())
        {
            Guid roleId = Guid.CreateVersion7();
            context.Users.Add(new AppUser
            {
                Id = host.User.Value,
                UserName = "cashier1",
                DisplayName = "Cashier One",
                CreatedAtUtc = host.Now,
            });
            context.Roles.Add(new AppRole { Id = roleId, Name = "Cashier", CreatedAtUtc = host.Now });
            context.UserRoles.Add(new IdentityUserRole<Guid> { UserId = host.User.Value, RoleId = roleId });
            foreach (string code in new[] { Permissions.Sales.OpenShift, Permissions.Catalog.Create, Permissions.Administration.AllLocations })
            {
                PermissionDefinition definition = Permissions.Find(code)!;
                context.Permissions.Add(new PermissionRecord
                {
                    Code = code,
                    Module = definition.Module,
                    Description = definition.Description,
                    IsOfflineCapable = definition.IsOfflineCapable,
                    IsReadOnly = definition.IsReadOnly,
                });
                context.RolePermissions.Add(new RolePermissionGrant { RoleId = roleId, PermissionCode = code, GrantedAtUtc = host.Now });
            }

            await context.SaveChangesAsync();
        }

        SyncBaselineResponse response = await host.Baseline.GetAsync(CancellationToken.None);

        response.ErrorCode.Should().BeNull();
        response.Items.Select(i => i.Type).Should().Equal("UserChanged", "PermissionSnapshotIssued");
        SyncBaselineItem snapshot = response.Items[1];
        snapshot.Payload.GetProperty("expiresAtUtc").GetDateTimeOffset().Should().Be(host.Now.AddHours(72));
        System.Text.Json.JsonElement grant = snapshot.Payload.GetProperty("grants").EnumerateArray().Should().ContainSingle().Subject;
        grant.GetProperty("permission").GetString().Should().Be(Permissions.Sales.OpenShift, "only offline-capable permissions travel to a device");
        grant.GetProperty("locationId").GetGuid().Should().Be(host.Location.Value, "a grant is scoped to the register's own store");
    }

    [Fact]
    public async Task Status_ReturnsDeviceCheckpointFeedCursorAndOpenFailures()
    {
        await using TestHost host = await TestHost.CreateAsync();
        await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 10, [host.Event(1, "{}")] ),
            CancellationToken.None);

        SyncStatusResponse response = await host.Status.GetAsync(CancellationToken.None);

        response.ErrorCode.Should().BeNull();
        response.DeviceId.Should().Be(host.Device.Id.Value);
        response.DeviceOperational.Should().BeTrue();
        response.LastAcceptedSequence.Should().Be(1);
        response.OpenFailureCount.Should().Be(1);
        response.CurrentFeedCursor.Should().Be(0);
    }

    [Fact]
    public async Task PwaPurchaseDraft_CreatesProposedProductsAndOrderAsOneEvent()
    {
        await using TestHost host = await TestHost.CreateAsync();
        Guid proposalId = Guid.NewGuid();
        ProductId productId = ProductId.New();
        PurchaseOrderId orderId = PurchaseOrderId.New();
        UnitOfMeasureId unitId = UnitOfMeasureId.New();
        PurchaseDraftSyncPayload payload = new(
            null, "New supplier", host.Location.Value, "PHP", null,
            [new PwaProposedProduct(proposalId, "PWA-1", "New product",
                CategoryId.New().Value, unitId.Value, "5901234123457", 10m)],
            [new PwaPurchaseLine(null, proposalId, unitId.Value, 2m, 10m)]);
        SyncPushEvent item = host.Event(1, System.Text.Json.JsonSerializer.Serialize(payload), "PwaPurchaseDraft");

        host.Dispatcher.SendAsync<ProductId>(Arg.Any<CreateProductCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result<ProductId>.Success(productId));
        host.Dispatcher.SendAsync<PurchaseOrderId>(Arg.Any<CreatePurchaseOrderCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result<PurchaseOrderId>.Success(orderId));

        SyncPushResponse first = await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 1, [item]), CancellationToken.None);
        SyncPushResponse duplicate = await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 1, [item]), CancellationToken.None);

        first.Results.Single().Outcome.Should().Be("Accepted");
        first.Results.Single().EntityId.Should().Be(orderId.Value);
        duplicate.Results.Single().EntityId.Should().Be(orderId.Value);
        await host.Dispatcher.Received(1).SendAsync<PurchaseOrderId>(
            Arg.Is<CreatePurchaseOrderCommand>(command =>
                command.DestinationLocationId == host.Location &&
                command.Lines.Single().ProductId == productId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PwaRestockDraft_CreatesTheRequestAndSubmitsItForApproval()
    {
        await using TestHost host = await TestHost.CreateAsync();
        await using PosDbContext seed = host.CreateContext();
        seed.Locations.Add(Location.Create(
            Organization.DefaultId, "MAIN", "Main Warehouse", LocationKind.MainWarehouse, "Asia/Manila").Value);
        await seed.SaveChangesAsync();

        ProductId productId = ProductId.New();
        TransferOrderId transferId = TransferOrderId.New();
        PwaRestockSyncPayload payload = new(host.Location.Value, [new PwaRestockLine(productId.Value, 3m)]);
        SyncPushEvent item = host.Event(1, System.Text.Json.JsonSerializer.Serialize(payload), "PwaRestockDraft");

        host.Dispatcher.SendAsync<TransferOrderId>(Arg.Any<CreateTransferCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransferOrderId>.Success(transferId));
        host.Dispatcher.SendAsync<TransferOrderId>(Arg.Any<SubmitTransferCommand>(), Arg.Any<CancellationToken>())
            .Returns(Result<TransferOrderId>.Success(transferId));

        SyncPushResponse response = await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 1, [item]), CancellationToken.None);

        response.Results.Single().Outcome.Should().Be("Accepted");
        response.Results.Single().EntityId.Should().Be(transferId.Value);
        await host.Dispatcher.Received(1).SendAsync<TransferOrderId>(
            Arg.Is<CreateTransferCommand>(command =>
                command.DestinationLocationId == host.Location &&
                command.Mode == TransferMode.StoreRestock &&
                command.Lines.Single().ProductId == productId &&
                command.Lines.Single().RequestedQuantity == 3m),
            Arg.Any<CancellationToken>());
        await host.Dispatcher.Received(1).SendAsync<TransferOrderId>(
            Arg.Is<SubmitTransferCommand>(command => command.TransferId == transferId),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PwaRestockDraft_ForAnotherLocation_IsRejectedForScope()
    {
        await using TestHost host = await TestHost.CreateAsync();
        PwaRestockSyncPayload payload = new(LocationId.New().Value, [new PwaRestockLine(ProductId.New().Value, 1m)]);
        SyncPushEvent item = host.Event(1, System.Text.Json.JsonSerializer.Serialize(payload), "PwaRestockDraft");

        SyncPushResponse response = await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 1, [item]), CancellationToken.None);

        response.Results.Single().Outcome.Should().Be("Rejected");
        response.Results.Single().ErrorCode.Should().Be("sync.restock_scope");
        await host.Dispatcher.DidNotReceive().SendAsync<TransferOrderId>(
            Arg.Any<CreateTransferCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PwaUnexpectedGoods_AreHeldInQuarantine_AndTheCountedGoodsStillGoThrough()
    {
        await using TestHost host = await TestHost.CreateAsync();
        PurchaseOrder order = await host.AddOrderAsync();
        Guid line = order.Lines.Single().Id.Value;
        GoodsReceiptId receipt = GoodsReceiptId.New();
        host.ReceiptsReturn(Result<GoodsReceiptId>.Success(receipt));
        host.QuarantineReturns(Result<QuarantineIncidentId>.Success(QuarantineIncidentId.New()));
        SyncPushEvent item = Count(host, 1, new(order.Id.Value,
            [Line(line, 4m), Line(Guid.NewGuid(), 0m)],
            [new PwaUnexpectedGood("UNKNOWN", "Extra box", 2m)], false));

        SyncPushEventResult result = await PushAsync(host, item);

        result.Outcome.Should().Be("Accepted");
        result.EntityId.Should().Be(receipt.Value);
        await host.Dispatcher.Received(1).SendAsync<QuarantineIncidentId>(
            Arg.Is<CreateQuarantineIncidentCommand>(command =>
                command.LocationId == host.Location && command.Lines.Single().Barcode == "UNKNOWN" &&
                command.Lines.Single().Quantity == 2m && command.Lines.Single().ClaimedProductName == "Extra box"),
            Arg.Any<CancellationToken>());
        // The line at zero is not in this delivery, so it is not sent on.
        await host.Dispatcher.Received(1).SendAsync<GoodsReceiptId>(
            Arg.Is<CreateGoodsReceiptCommand>(command => command.Lines.Single().PurchaseOrderLineId.Value == line),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PwaUnexpectedGoods_OnTheirOwn_AreHeldWithoutAReceipt()
    {
        await using TestHost host = await TestHost.CreateAsync();
        PurchaseOrder order = await host.AddOrderAsync();
        QuarantineIncidentId incident = QuarantineIncidentId.New();
        host.QuarantineReturns(Result<QuarantineIncidentId>.Success(incident));

        SyncPushEventResult result = await PushAsync(host, Count(host, 1, new(order.Id.Value,
            [Line(order.Lines.Single().Id.Value, 0m)], [new PwaUnexpectedGood("UNKNOWN", "", 1m)], false)));

        result.Outcome.Should().Be("Accepted");
        result.EntityId.Should().Be(incident.Value);
        await host.Dispatcher.DidNotReceive().SendAsync<GoodsReceiptId>(
            Arg.Any<CreateGoodsReceiptCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task PwaUnexpectedGoods_AreRolledBack_WhenTheCountIsRefused()
    {
        await using TestHost host = await TestHost.CreateAsync();
        PurchaseOrder order = await host.AddOrderAsync();
        host.QuarantineReturns(Result<QuarantineIncidentId>.Success(QuarantineIncidentId.New()));
        host.ReceiptsReturn(Result<GoodsReceiptId>.Failure(PurchasingErrors.ReceiptExpiryRequired(1)));

        SyncPushEventResult result = await PushAsync(host, Count(host, 1, new(order.Id.Value,
            [Line(order.Lines.Single().Id.Value, 4m)], [new PwaUnexpectedGood("UNKNOWN", "", 1m)], false)));

        result.Outcome.Should().Be("Rejected");
        await host.Transaction.Received(1).RollbackAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CorrectedPwaCount_ClosesEveryRefusedVersion_SoNoneCanBeRecordedLater()
    {
        await using TestHost host = await TestHost.CreateAsync();
        PurchaseOrder order = await host.AddOrderAsync();
        Guid line = order.Lines.Single().Id.Value;
        host.ReceiptsReturn(Result<GoodsReceiptId>.Failure(PurchasingErrors.ReceiptExpiryRequired(1)));
        SyncPushEvent first = Count(host, 1, new(order.Id.Value, [Line(line, 4m)], [], false));
        SyncPushEvent second = Count(host, 2, new(order.Id.Value, [Line(line, 5m)], [], false, ReplacesEventId: first.EventId));
        (await PushAsync(host, first)).Outcome.Should().Be("Rejected");
        (await PushAsync(host, second)).Outcome.Should().Be("Rejected");
        (await host.Failures.ListAsync(10, CancellationToken.None)).Should().HaveCount(2);

        host.ReceiptsReturn(Result<GoodsReceiptId>.Success(GoodsReceiptId.New()));
        SyncPushEvent third = Count(host, 3, new(order.Id.Value, [Line(line, 6m)], [], false, ReplacesEventId: second.EventId));
        (await PushAsync(host, third)).Outcome.Should().Be("Accepted");

        (await host.Failures.ListAsync(10, CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task CorrectedPwaCount_IsRefused_WhenTheFirstVersionWasAlreadyRecorded()
    {
        await using TestHost host = await TestHost.CreateAsync();
        PurchaseOrder order = await host.AddOrderAsync();
        Guid line = order.Lines.Single().Id.Value;
        host.ReceiptsReturn(Result<GoodsReceiptId>.Success(GoodsReceiptId.New()));
        SyncPushEvent first = Count(host, 1, new(order.Id.Value, [Line(line, 4m)], [], false));
        (await PushAsync(host, first)).Outcome.Should().Be("Accepted");

        SyncPushEventResult result = await PushAsync(host,
            Count(host, 2, new(order.Id.Value, [Line(line, 4m)], [], false, ReplacesEventId: first.EventId)));

        result.Outcome.Should().Be("Conflict");
        result.ErrorCode.Should().Be("sync.count_already_recorded");
        await host.Dispatcher.Received(1).SendAsync<GoodsReceiptId>(
            Arg.Any<CreateGoodsReceiptCommand>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FailureActions_AreSaved_AndSoIsTheDevicesLastSync()
    {
        await using TestHost host = await TestHost.CreateAsync();
        PurchaseOrder order = await host.AddOrderAsync();
        host.ReceiptsReturn(Result<GoodsReceiptId>.Failure(PurchasingErrors.ReceiptExpiryRequired(1)));
        await PushAsync(host, Count(host, 1, new(order.Id.Value, [Line(order.Lines.Single().Id.Value, 4m)], [], false)));
        SyncFailureView listed = (await host.Failures.ListAsync(10, CancellationToken.None)).Single();
        listed.DeviceName.Should().Be(host.Device.Name, "people know a device by its name, not its identifier");
        Guid failure = listed.Id;

        await host.Failures.RetryAsync(failure, CancellationToken.None);
        (await host.Failures.ListAsync(10, CancellationToken.None)).Single().Status.Should().Be("RetryScheduled");
        await host.Failures.DismissAsync(failure, "Counted again.", CancellationToken.None);
        (await host.Failures.ListAsync(10, CancellationToken.None)).Should().BeEmpty();

        await using PosDbContext saved = host.CreateContext();
        (await saved.Devices.SingleAsync()).LastSyncAtUtc.Should().Be(host.Now);
    }

    private static PwaReceivingLine Line(Guid id, decimal received)
        => new(id, received, 0m, 0m, 0m, 10m, null, null, null);

    private static SyncPushEvent Count(TestHost host, long sequence, PwaReceivingSyncPayload payload)
        => host.Event(sequence, System.Text.Json.JsonSerializer.Serialize(payload), "PwaReceivingCount");

    private static async Task<SyncPushEventResult> PushAsync(TestHost host, SyncPushEvent item)
        => (await host.Service.PushAsync(
            new SyncPushRequest(host.Device.Id.Value, host.Now, 1, [item]), CancellationToken.None)).Results.Single();

    private sealed class TestHost : IAsyncDisposable
    {
        private readonly SqliteConnection connection;
        private readonly DbContextOptions<PosDbContext> options;
        private readonly PosDbContext serviceContext;
        private readonly MemoryCache cache = new(new MemoryCacheOptions());

        private TestHost(
            SqliteConnection connection,
            DbContextOptions<PosDbContext> options,
            Device device,
            UserId user,
            LocationId location)
        {
            this.connection = connection;
            this.options = options;
            serviceContext = new PosDbContext(options);
            Device = device;
            User = user;
            Location = location;
            Now = new DateTimeOffset(2026, 9, 18, 12, 0, 0, TimeSpan.Zero);
            Dispatcher = Substitute.For<IDispatcher>();
            Transaction = Substitute.For<IUnitOfWorkTransaction>();
            IUnitOfWork unitOfWork = Substitute.For<IUnitOfWork>();
            unitOfWork.BeginTransactionAsync(Arg.Any<CancellationToken>()).Returns(Transaction);
            Service = new SyncPushService(
                serviceContext,
                new CurrentUser(user, device.Id),
                new FixedClock(Now),
                Dispatcher,
                unitOfWork,
                Substitute.For<ICurrentUserOverride>());
            Pull = new SyncPullService(
                serviceContext,
                new CurrentUser(user, device.Id),
                new FixedClock(Now));
            Failures = new SyncFailureService(serviceContext, new FixedClock(Now));
            PolicyVersionProvider policy = new(serviceContext, cache, new FixedClock(Now));
            Baseline = new SyncBaselineService(
                serviceContext,
                new CurrentUser(user, device.Id),
                new FixedClock(Now),
                new DatabasePermissionEvaluator(serviceContext, cache, policy, new FixedClock(Now)),
                policy,
                Options.Create(new SecurityOptions()));
            Status = new SyncStatusService(
                serviceContext,
                new CurrentUser(user, device.Id),
                new FixedClock(Now));
        }

        public Device Device { get; }
        public UserId User { get; }
        public LocationId Location { get; }
        public DateTimeOffset Now { get; }
        public SyncPushService Service { get; }
        public SyncPullService Pull { get; }
        public SyncFailureService Failures { get; }
        public SyncBaselineService Baseline { get; }
        public SyncStatusService Status { get; }
        public IDispatcher Dispatcher { get; }
        public IUnitOfWorkTransaction Transaction { get; }

        public static async Task<TestHost> CreateAsync()
        {
            SqliteConnection connection = new("Data Source=:memory:");
            await connection.OpenAsync();
            DbContextOptions<PosDbContext> options = new DbContextOptionsBuilder<PosDbContext>()
                .UseSqlite(connection)
                // As the server registers it: nothing read is written back unless asked for.
                .UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking)
                .Options;

            UserId user = UserId.New();
            LocationId location = LocationId.New();
            Device result = Device.Register("D03", "Register", location, DevicePlatform.Web, DateTimeOffset.UtcNow, user).Value;
            result.ActivateForWeb(DateTimeOffset.UtcNow).IsSuccess.Should().BeTrue();

            await using PosDbContext context = new(options);
            await context.Database.EnsureCreatedAsync();
            context.Devices.Add(result);
            await context.SaveChangesAsync();

            return new TestHost(connection, options, result, user, location);
        }

        public PosDbContext CreateContext() => new(options);

        /// <summary>Stores an order for this location. Its supplier and product are not needed here.</summary>
        public async Task<PurchaseOrder> AddOrderAsync()
        {
            PurchaseOrder order = PurchaseOrder.Create(SupplierId.New(), Location,
                [new PurchaseOrderLineSpec(ProductId.New(), UnitOfMeasureId.New(), 10m, 10m)], User, Now, "PHP", null).Value;
            await using PosDbContext context = CreateContext();
            await context.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = OFF");
            context.PurchaseOrders.Add(order);
            await context.SaveChangesAsync();
            await context.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = ON");
            return order;
        }

        public void ReceiptsReturn(Result<GoodsReceiptId> result)
            => Dispatcher.SendAsync<GoodsReceiptId>(Arg.Any<CreateGoodsReceiptCommand>(), Arg.Any<CancellationToken>())
                .Returns(result);

        public void QuarantineReturns(Result<QuarantineIncidentId> result)
            => Dispatcher.SendAsync<QuarantineIncidentId>(Arg.Any<CreateQuarantineIncidentCommand>(), Arg.Any<CancellationToken>())
                .Returns(result);

        public SyncPushEvent Event(long sequence, string payload, string eventType = "FutureEvent")
            => new(
                Guid.CreateVersion7(),
                sequence,
                eventType,
                payload,
                Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(payload))),
                User.Value,
                Location.Value,
                Now,
                sequence,
                Guid.CreateVersion7());

        public async ValueTask DisposeAsync()
        {
            await serviceContext.DisposeAsync();
            cache.Dispose();
            await connection.DisposeAsync();
        }
    }

    private sealed class CurrentUser(UserId user, DeviceId device) : ICurrentUser
    {
        public UserId? UserId => user;
        public DeviceId? DeviceId => device;
        public IReadOnlyCollection<LocationId> AssignedLocations => [];
        public bool HasAllLocations => false;
        public CorrelationId CorrelationId => new(Guid.CreateVersion7());
        public string? IpAddress => null;
        public string? UserAgent => null;
        public string? RoleSnapshot => null;
    }

    private sealed class FixedClock(DateTimeOffset now) : ISystemClock
    {
        public DateTimeOffset UtcNow => now;
        public DateOnly BusinessDateFor(string timeZoneId) => DateOnly.FromDateTime(now.DateTime);
    }
}
