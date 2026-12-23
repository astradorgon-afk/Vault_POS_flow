using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Pos.Application.Common.Abstractions;
using Pos.Application.Identity;
using Pos.Application.Notifications;
using Pos.Domain.Common;
using Pos.Domain.Identity;
using Pos.Domain.Inventory;
using Pos.Domain.Locations;
using Pos.Domain.Purchasing;
using Pos.Infrastructure.Persistence;

namespace Pos.Api.IntegrationTests;

/// <summary>
/// The goods receipt endpoints exercised through the real pipeline: receiving
/// permission enforcement, disposition planning, cost-variance approval, the GRN
/// counter and the ledger posting.
/// </summary>
[Collection("api")]
public sealed class GoodsReceiptEndpointTests(PosApiFactory factory)
{
    // Product barcodes must be unique within the shared database. A process-wide
    // counter is the simplest way to guarantee that even if collections ever run
    // in parallel.
    private static long _barcodeSequence = 7200000000000;

    [Theory]
    [InlineData(-2, true)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task Receiving_UsesActualArrivalTime_AndCannotPrecedeOrdering(int orderedDaysFromToday, bool allowed)
    {
        string prefix = $"grn-date-{orderedDaysFromToday}";
        Seed seed = await SeedAsync(prefix);
        await factory.CreateUserAsync(prefix + "-rec", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateUserAsync(prefix + "-app", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateExternalLocationAsync(SystemLocationCodes.ExternalSupplier);
        using HttpClient client = factory.CreateClient();
        string receiver = await SignInAsync(client, prefix + "-rec");
        string approver = await SignInAsync(client, prefix + "-app");
        Guid orderId = await CreateOrderAsync(client, receiver, seed, quantity: 10m, unitCost: 100m);
        await SendOrderAsync(client, receiver, approver, orderId);
        Guid lineId = await LineIdAsync(client, receiver, orderId);

        // Simulate separately dated orders only in the isolated integration database.
        DateTimeOffset orderedAt = DateTimeOffset.UtcNow.AddDays(orderedDaysFromToday);
        await factory.WithServiceAsync(async context =>
        {
            PurchaseOrder entity = await context.PurchaseOrders.AsTracking()
                .SingleAsync(o => o.Id == new PurchaseOrderId(orderId));
            context.Entry(entity).Property(o => o.OrderedAtUtc).CurrentValue = orderedAt;
            await context.SaveChangesAsync();
            return 0;
        });

        (HttpStatusCode _, JsonElement before) = await GetOrderAsync(client, receiver, orderId);
        before.GetProperty("status").GetString().Should().Be("Ordered");
        before.GetProperty("orderedAtUtc").GetDateTimeOffset().Should().Be(orderedAt);
        before.GetProperty("receivingTimeZoneId").GetString().Should().NotBeNullOrWhiteSpace();
        using HttpResponseMessage emptyHistory = await GetAsync(client,
            $"/api/v1/purchasing/orders/{orderId}/receipts", receiver);
        using JsonDocument history = JsonDocument.Parse(await emptyHistory.Content.ReadAsStringAsync());
        history.RootElement.GetArrayLength().Should().Be(0, "sending an order must not create a delivery");

        DateTimeOffset arrivalStartedAt = DateTimeOffset.UtcNow;
        using HttpResponseMessage response = await PostAsJsonAsync(client,
            $"/api/v1/purchasing/orders/{orderId}/receipts", ReceiptBody(lineId, received: 10m, unitCost: 100m), receiver);

        if (!allowed)
        {
            response.StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await ReadErrorCodeAsync(response)).Should().Be("purchasing.receiving_before_order");
            (HttpStatusCode _, JsonElement unchanged) = await GetOrderAsync(client, receiver, orderId);
            unchanged.GetProperty("status").GetString().Should().Be("Ordered");
            (await ReceiptCountAsync(orderId)).Should().Be(0);
            return;
        }

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using JsonDocument created = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Guid receiptId = created.RootElement.GetProperty("id").GetGuid();
        (HttpStatusCode _, JsonElement receipt) = await GetReceiptAsync(client, receiver, orderId, receiptId);
        receipt.GetProperty("receivedAtUtc").GetDateTimeOffset().Should().BeOnOrAfter(arrivalStartedAt);
        (HttpStatusCode _, JsonElement after) = await GetOrderAsync(client, receiver, orderId);
        after.GetProperty("orderedAtUtc").GetDateTimeOffset().Should().Be(orderedAt, "receiving must preserve the order date");
        after.GetProperty("status").GetString().Should().Be("FullyReceived");
    }

    [Fact]
    public async Task Receipt_CarriesTheSuppliersPaperwork_AndReturnsItOnRead()
    {
        string prefix = "grn-supdocs";
        Seed seed = await SeedAsync(prefix);
        await factory.CreateUserAsync(prefix + "-rec", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateUserAsync(prefix + "-app", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateExternalLocationAsync(SystemLocationCodes.ExternalSupplier);
        using HttpClient client = factory.CreateClient();
        string receiver = await SignInAsync(client, prefix + "-rec");
        string approver = await SignInAsync(client, prefix + "-app");
        Guid orderId = await CreateOrderAsync(client, receiver, seed, quantity: 10m, unitCost: 100m);
        await SendOrderAsync(client, receiver, approver, orderId);
        Guid lineId = await LineIdAsync(client, receiver, orderId);

        // The supplier's paperwork is transcribed, not issued: we keep whatever
        // they printed, including the moment they released the goods, which can
        // be well before we counted them at the door.
        DateTimeOffset released = DateTimeOffset.UtcNow.AddDays(-1).AddHours(-2);
        object body = new
        {
            lines = new object[]
            {
                new
                {
                    purchaseOrderLineId = lineId,
                    quantityReceived = 10m,
                    quantityDamaged = 0m,
                    quantityWrongItem = 0m,
                    quantityExpired = 0m,
                    unitCost = 100m,
                },
            },
            supplierDeliveryReceiptNumber = "  DR-8841  ",
            supplierOfficialReceiptNumber = "OR-2026-0777",
            supplierReleasedAtUtc = released,
        };

        using HttpResponseMessage response = await PostAsJsonAsync(
            client,
            FormattableString.Invariant($"/api/v1/purchasing/orders/{orderId}/receipts"),
            body,
            receiver);
        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        using JsonDocument created = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Guid receiptId = created.RootElement.GetProperty("id").GetGuid();

        (HttpStatusCode status, JsonElement receipt) = await GetReceiptAsync(client, receiver, orderId, receiptId);
        status.Should().Be(HttpStatusCode.OK);
        receipt.GetProperty("supplierDeliveryReceiptNumber").GetString().Should().Be("DR-8841");
        receipt.GetProperty("supplierOfficialReceiptNumber").GetString().Should().Be("OR-2026-0777");
        receipt.GetProperty("supplierReleasedAtUtc").GetDateTimeOffset()
            .Should().BeCloseTo(released, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task FullReceipt_PostsTheGrn_AndCompletesTheOrder()
    {
        Seed seed = await SeedAsync("grnf");
        await factory.CreateUserAsync("grnf-rec", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateUserAsync("grnf-app", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateExternalLocationAsync(SystemLocationCodes.ExternalSupplier);
        using HttpClient client = factory.CreateClient();
        string receiver = await SignInAsync(client, "grnf-rec");
        string approver = await SignInAsync(client, "grnf-app");

        Guid orderId = await CreateOrderAsync(client, receiver, seed, quantity: 10m, unitCost: 100m);
        await SendOrderAsync(client, receiver, approver, orderId);
        Guid lineId = await LineIdAsync(client, receiver, orderId);

        using HttpResponseMessage post = await PostAsJsonAsync(
            client,
            FormattableString.Invariant($"/api/v1/purchasing/orders/{orderId}/receipts"),
            ReceiptBody(lineId, received: 10m, unitCost: 100m),
            receiver);
        post.StatusCode.Should().Be(HttpStatusCode.OK, await post.Content.ReadAsStringAsync());

        using JsonDocument created = JsonDocument.Parse(await post.Content.ReadAsStringAsync());
        Guid receiptId = created.RootElement.GetProperty("id").GetGuid();

        (HttpStatusCode _, JsonElement detail) = await GetReceiptAsync(client, receiver, orderId, receiptId);
        detail.GetProperty("number").GetString()!.Should().MatchRegex(@"^GRN-\d{4}-\d{6}$");
        detail.GetProperty("status").GetString().Should().Be("Posted");
        detail.GetProperty("costVariancePendingApproval").GetBoolean().Should().BeFalse();
        detail.GetProperty("costVarianceValueAtStake").GetDecimal().Should().Be(0m);

        JsonElement line = detail.GetProperty("lines").EnumerateArray().Single();
        line.GetProperty("quantityExpected").GetDecimal().Should().Be(10m);
        line.GetProperty("quantityReceived").GetDecimal().Should().Be(10m);
        line.GetProperty("quantityAccepted").GetDecimal().Should().Be(10m);
        line.GetProperty("acceptedState").GetString().Should().Be("Available");
        detail.GetProperty("discrepancies").GetArrayLength().Should().Be(0);

        // The ledger moved ten out of the supplier and ten into the store, with
        // the receipt's GRN number on both legs.
        (decimal sum, int legs, string referenceNumber) = await MovementTotalsAsync(receiptId);
        legs.Should().Be(2);
        sum.Should().Be(0m);
        referenceNumber.Should().MatchRegex(@"^GRN-\d{4}-\d{6}$");

        // What was accepted can be sold or sent on straight away.
        (await InventoryControlTestSupport.QuantityAsync(factory, seed.Store, seed.Product)).Should().Be(10m);

        (HttpStatusCode _, JsonElement order) = await GetOrderAsync(client, receiver, orderId);
        order.GetProperty("status").GetString().Should().Be("FullyReceived");
    }

    [Fact]
    public async Task PartialReceipt_RecordsTheShortage_AndMarksTheOrderPartiallyReceived()
    {
        Seed seed = await SeedAsync("grnp");
        await factory.CreateUserAsync("grnp-rec", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateUserAsync("grnp-app", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateExternalLocationAsync(SystemLocationCodes.ExternalSupplier);
        using HttpClient client = factory.CreateClient();
        string receiver = await SignInAsync(client, "grnp-rec");
        string approver = await SignInAsync(client, "grnp-app");

        Guid orderId = await CreateOrderAsync(client, receiver, seed, quantity: 10m, unitCost: 100m);
        await SendOrderAsync(client, receiver, approver, orderId);
        Guid lineId = await LineIdAsync(client, receiver, orderId);

        using HttpResponseMessage post = await PostAsJsonAsync(
            client,
            FormattableString.Invariant($"/api/v1/purchasing/orders/{orderId}/receipts"),
            ReceiptBody(lineId, received: 4m, unitCost: 100m),
            receiver);
        post.StatusCode.Should().Be(HttpStatusCode.OK, await post.Content.ReadAsStringAsync());

        using JsonDocument created = JsonDocument.Parse(await post.Content.ReadAsStringAsync());
        Guid receiptId = created.RootElement.GetProperty("id").GetGuid();

        (HttpStatusCode _, JsonElement detail) = await GetReceiptAsync(client, receiver, orderId, receiptId);
        JsonElement discrepancy = detail.GetProperty("discrepancies").EnumerateArray().Single();
        discrepancy.GetProperty("kind").GetString().Should().Be("Shortage");
        discrepancy.GetProperty("quantity").GetDecimal().Should().Be(6m);
        discrepancy.GetProperty("valueImpact").GetDecimal().Should().Be(600m);

        // The unresolved shortage is what the discrepancy alert worker reads.
        IReadOnlyList<ReceivingDiscrepancyAlert> open = await factory.WithServiceAsync(context =>
            new DiscrepancyAlertRepository(context)
                .GetOpenReceivingDiscrepanciesAsync(DateTimeOffset.UtcNow.AddDays(-1), CancellationToken.None));
        ReceivingDiscrepancyAlert alert = open.Should()
            .ContainSingle(a => a.ReceiptId == new GoodsReceiptId(receiptId)).Subject;
        alert.Discrepancies.Should().ContainSingle()
            .Which.Should().Be(new ReceivingDiscrepancyAlertLine(ReceivingDiscrepancyKind.Shortage, 6m, 600m));

        (decimal sum, int legs, _) = await MovementTotalsAsync(receiptId);
        legs.Should().Be(2);
        sum.Should().Be(0m);

        (HttpStatusCode _, JsonElement order) = await GetOrderAsync(client, receiver, orderId);
        order.GetProperty("status").GetString().Should().Be("PartiallyReceived");
    }

    [Fact]
    public async Task OverageBeyondTolerance_PutsTheExcessOnHoldInQuarantine()
    {
        Seed seed = await SeedAsync("grno");
        await factory.CreateUserAsync("grno-rec", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateUserAsync("grno-app", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateExternalLocationAsync(SystemLocationCodes.ExternalSupplier);
        using HttpClient client = factory.CreateClient();
        string receiver = await SignInAsync(client, "grno-rec");
        string approver = await SignInAsync(client, "grno-app");

        Guid orderId = await CreateOrderAsync(client, receiver, seed, quantity: 10m, unitCost: 100m);
        await SendOrderAsync(client, receiver, approver, orderId);
        Guid lineId = await LineIdAsync(client, receiver, orderId);

        using HttpResponseMessage post = await PostAsJsonAsync(
            client,
            FormattableString.Invariant($"/api/v1/purchasing/orders/{orderId}/receipts"),
            ReceiptBody(lineId, received: 12m, unitCost: 100m),
            receiver);
        post.StatusCode.Should().Be(HttpStatusCode.OK, await post.Content.ReadAsStringAsync());

        using JsonDocument created = JsonDocument.Parse(await post.Content.ReadAsStringAsync());
        Guid receiptId = created.RootElement.GetProperty("id").GetGuid();

        (HttpStatusCode _, JsonElement detail) = await GetReceiptAsync(client, receiver, orderId, receiptId);
        JsonElement line = detail.GetProperty("lines").EnumerateArray().Single();
        line.GetProperty("quantityAccepted").GetDecimal().Should().Be(10.5m);
        line.GetProperty("overageBeyondTolerance").GetDecimal().Should().Be(1.5m);

        JsonElement overage = detail.GetProperty("discrepancies").EnumerateArray().Single();
        overage.GetProperty("kind").GetString().Should().Be("Overage");
        overage.GetProperty("quantity").GetDecimal().Should().Be(1.5m);

        // Three legs: supplier out, accepted in, excess quarantined.
        List<MovementSnapshot> movements = await MovementSnapshotsAsync(receiptId);
        movements.Select(m => m.State).Should().BeEquivalentTo("External", "Available", "Quarantine");
        movements.Sum(m => m.QuantityDelta).Should().Be(0m);
        movements.Single(m => m.State == "Quarantine").QuantityDelta.Should().Be(1.5m);
    }

    [Fact]
    public async Task CostVarianceBeyondTolerance_WithoutApprovalAuthority_IsRefused_AndPostsNothing()
    {
        Seed seed = await SeedAsync("grnv");
        LocationId external = await factory.CreateExternalLocationAsync(SystemLocationCodes.ExternalSupplier);
        await factory.CreateUserAsync("grnv-manager", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateUserAsync("grnv-approver", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        // A store staff member may receive at their location but never
        // self-approve a cost variance: that is the segregation of duties.
        await factory.CreateUserAsync(
            "grnv-staff", Roles.InventoryStaff, locations: [seed.Store], tier: ApprovalTier.None);
        using HttpClient client = factory.CreateClient();
        string manager = await SignInAsync(client, "grnv-manager");
        string approver = await SignInAsync(client, "grnv-approver");
        string staff = await SignInAsync(client, "grnv-staff");

        Guid orderId = await CreateOrderAsync(client, manager, seed, quantity: 10m, unitCost: 100m);
        await SendOrderAsync(client, manager, approver, orderId);
        Guid lineId = await LineIdAsync(client, staff, orderId);

        using HttpResponseMessage post = await PostAsJsonAsync(
            client,
            FormattableString.Invariant($"/api/v1/purchasing/orders/{orderId}/receipts"),
            ReceiptBody(lineId, received: 10m, unitCost: 110m),
            staff);
        post.StatusCode.Should().Be(HttpStatusCode.Forbidden, await post.Content.ReadAsStringAsync());
        (await ReadErrorCodeAsync(post)).Should().Be("purchasing.cost_variance_requires_approval");

        // Nothing was written: no receipt, no GRN, no movement, order untouched.
        (await ReceiptCountAsync(orderId)).Should().Be(0);
        (HttpStatusCode _, JsonElement order) = await GetOrderAsync(client, manager, orderId);
        order.GetProperty("status").GetString().Should().Be("Ordered");

        // Delivering at the ordered cost is within the staff member's authority.
        using HttpResponseMessage clean = await PostAsJsonAsync(
            client,
            FormattableString.Invariant($"/api/v1/purchasing/orders/{orderId}/receipts"),
            ReceiptBody(lineId, received: 10m, unitCost: 100m),
            staff);
        clean.StatusCode.Should().Be(HttpStatusCode.OK, await clean.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task CostVarianceBeyondTolerance_WithAuthority_IsGranted_AndRecordsTheApprover()
    {
        Seed seed = await SeedAsync("grna");
        // The receiver must not be the person who raised the order: the approval
        // gate refuses the order creator from signing off their own document.
        await factory.CreateUserAsync("grna-creator", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateUserAsync("grna-rec", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateUserAsync("grna-app", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateExternalLocationAsync(SystemLocationCodes.ExternalSupplier);
        using HttpClient client = factory.CreateClient();
        string creator = await SignInAsync(client, "grna-creator");
        string receiver = await SignInAsync(client, "grna-rec");
        string approver = await SignInAsync(client, "grna-app");

        Guid orderId = await CreateOrderAsync(client, creator, seed, quantity: 10m, unitCost: 100m);
        await SendOrderAsync(client, creator, approver, orderId);
        Guid lineId = await LineIdAsync(client, receiver, orderId);

        using HttpResponseMessage post = await PostAsJsonAsync(
            client,
            FormattableString.Invariant($"/api/v1/purchasing/orders/{orderId}/receipts"),
            ReceiptBody(lineId, received: 10m, unitCost: 110m),
            receiver);
        post.StatusCode.Should().Be(HttpStatusCode.OK, await post.Content.ReadAsStringAsync());

        using JsonDocument created = JsonDocument.Parse(await post.Content.ReadAsStringAsync());
        Guid receiptId = created.RootElement.GetProperty("id").GetGuid();

        (HttpStatusCode _, JsonElement detail) = await GetReceiptAsync(client, receiver, orderId, receiptId);
        detail.GetProperty("costVariancePendingApproval").GetBoolean().Should().BeTrue();
        detail.GetProperty("costVarianceValueAtStake").GetDecimal().Should().Be(1100m);

        JsonElement line = detail.GetProperty("lines").EnumerateArray().Single();
        line.GetProperty("costVariancePercent").GetDecimal().Should().Be(10m);
        line.GetProperty("costVarianceApprovedByUserId").ValueKind.Should().NotBe(JsonValueKind.Null);
        line.GetProperty("costVarianceApprovedAtUtc").ValueKind.Should().NotBe(JsonValueKind.Null);
    }

    [Fact]
    public async Task DuplicateLine_WithinOneReceipt_IsRejected()
    {
        Seed seed = await SeedAsync("grnd");
        await factory.CreateUserAsync("grnd-rec", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateUserAsync("grnd-app", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateExternalLocationAsync(SystemLocationCodes.ExternalSupplier);
        using HttpClient client = factory.CreateClient();
        string receiver = await SignInAsync(client, "grnd-rec");
        string approver = await SignInAsync(client, "grnd-app");

        Guid orderId = await CreateOrderAsync(client, receiver, seed, quantity: 10m, unitCost: 100m);
        await SendOrderAsync(client, receiver, approver, orderId);
        Guid lineId = await LineIdAsync(client, receiver, orderId);

        object body = new
        {
            lines = new object[]
            {
                new { purchaseOrderLineId = lineId, quantityReceived = 4m, quantityDamaged = 0m, quantityWrongItem = 0m, quantityExpired = 0m, unitCost = 100m },
                new { purchaseOrderLineId = lineId, quantityReceived = 3m, quantityDamaged = 0m, quantityWrongItem = 0m, quantityExpired = 0m, unitCost = 100m },
            },
        };

        using HttpResponseMessage post = await PostAsJsonAsync(
            client,
            FormattableString.Invariant($"/api/v1/purchasing/orders/{orderId}/receipts"),
            body,
            receiver);

        post.StatusCode.Should().Be(HttpStatusCode.BadRequest, await post.Content.ReadAsStringAsync());
        (await ReadErrorCodeAsync(post)).Should().Be("purchasing.receipt_duplicate_line");
    }

    [Fact]
    public async Task EmptyReceipt_IsRejected()
    {
        Seed seed = await SeedAsync("grne");
        await factory.CreateUserAsync("grne-rec", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateUserAsync("grne-app", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateExternalLocationAsync(SystemLocationCodes.ExternalSupplier);
        using HttpClient client = factory.CreateClient();
        string receiver = await SignInAsync(client, "grne-rec");
        string approver = await SignInAsync(client, "grne-app");

        Guid orderId = await CreateOrderAsync(client, receiver, seed, quantity: 10m, unitCost: 100m);
        await SendOrderAsync(client, receiver, approver, orderId);

        using HttpResponseMessage post = await PostAsJsonAsync(
            client,
            FormattableString.Invariant($"/api/v1/purchasing/orders/{orderId}/receipts"),
            new { lines = Array.Empty<object>() },
            receiver);

        post.StatusCode.Should().Be(HttpStatusCode.BadRequest, await post.Content.ReadAsStringAsync());
        (await ReadErrorCodeAsync(post)).Should().Be("purchasing.receipt_nothing_received");
    }

    [Fact]
    public async Task Cashier_CannotReceive()
    {
        await factory.CreateUserAsync("grnc-cashier", Roles.Cashier);
        using HttpClient client = factory.CreateClient();
        string cashier = await SignInAsync(client, "grnc-cashier");

        using HttpResponseMessage post = await PostAsJsonAsync(
            client,
            FormattableString.Invariant($"/api/v1/purchasing/orders/{Guid.CreateVersion7()}/receipts"),
            new { lines = Array.Empty<object>() },
            cashier);

        post.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task ExpiredLot_PartiallyRefused_IsRejected_AndFullyRefused_IsOnHoldInQuarantine()
    {
        Seed seed = await SeedAsync("grnx", batchTracked: true, expiryTracked: true);
        await factory.CreateUserAsync("grnx-rec", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateUserAsync("grnx-app", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateExternalLocationAsync(SystemLocationCodes.ExternalSupplier);
        using HttpClient client = factory.CreateClient();
        string receiver = await SignInAsync(client, "grnx-rec");
        string approver = await SignInAsync(client, "grnx-app");

        Guid orderId = await CreateOrderAsync(client, receiver, seed, quantity: 10m, unitCost: 100m);
        await SendOrderAsync(client, receiver, approver, orderId);
        Guid lineId = await LineIdAsync(client, receiver, orderId);

        DateOnly yesterday = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1));

        // Refusing only nine of the ten expired units would leak one into stock.
        object partial = new
        {
            lines = new object[]
            {
                new
                {
                    purchaseOrderLineId = lineId,
                    quantityReceived = 10m,
                    quantityDamaged = 0m,
                    quantityWrongItem = 0m,
                    quantityExpired = 9m,
                    unitCost = 100m,
                    lotNumber = "LOT-EXP-1",
                    expiresOn = yesterday,
                },
            },
        };

        using HttpResponseMessage refused = await PostAsJsonAsync(
            client,
            FormattableString.Invariant($"/api/v1/purchasing/orders/{orderId}/receipts"),
            partial,
            receiver);
        refused.StatusCode.Should().Be(HttpStatusCode.BadRequest, await refused.Content.ReadAsStringAsync());
        (await ReadErrorCodeAsync(refused)).Should().Be("purchasing.receipt_expired_on_arrival");

        // Refusing the whole lot posts everything to quarantine.
        object full = new
        {
            lines = new object[]
            {
                new
                {
                    purchaseOrderLineId = lineId,
                    quantityReceived = 10m,
                    quantityDamaged = 0m,
                    quantityWrongItem = 0m,
                    quantityExpired = 10m,
                    unitCost = 100m,
                    lotNumber = "LOT-EXP-1",
                    expiresOn = yesterday,
                },
            },
        };

        using HttpResponseMessage posted = await PostAsJsonAsync(
            client,
            FormattableString.Invariant($"/api/v1/purchasing/orders/{orderId}/receipts"),
            full,
            receiver);
        posted.StatusCode.Should().Be(HttpStatusCode.OK, await posted.Content.ReadAsStringAsync());

        using JsonDocument created = JsonDocument.Parse(await posted.Content.ReadAsStringAsync());
        Guid receiptId = created.RootElement.GetProperty("id").GetGuid();

        (HttpStatusCode _, JsonElement detail) = await GetReceiptAsync(client, receiver, orderId, receiptId);
        JsonElement line = detail.GetProperty("lines").EnumerateArray().Single();
        line.GetProperty("quantityAccepted").GetDecimal().Should().Be(0m);
        line.GetProperty("lotNumber").GetString().Should().Be("LOT-EXP-1");

        JsonElement expiry = detail.GetProperty("discrepancies").EnumerateArray().Single();
        expiry.GetProperty("kind").GetString().Should().Be("Expired");
        expiry.GetProperty("quantity").GetDecimal().Should().Be(10m);

        List<MovementSnapshot> movements = await MovementSnapshotsAsync(receiptId);
        movements.Single(m => m.State == "Quarantine").QuantityDelta.Should().Be(10m);

        // A batch row was materialised for the lot through the pipeline.
        (await factory.WithServiceAsync(context => context.Batches
            .CountAsync(b => b.LotNumber == "LOT-EXP-1"))).Should().Be(1);
    }

    [Fact]
    public async Task SecondReceipt_AccumulatesToFullyReceived()
    {
        Seed seed = await SeedAsync("grnacc");
        await factory.CreateUserAsync("grnacc-rec", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateUserAsync("grnacc-app", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateExternalLocationAsync(SystemLocationCodes.ExternalSupplier);
        using HttpClient client = factory.CreateClient();
        string receiver = await SignInAsync(client, "grnacc-rec");
        string approver = await SignInAsync(client, "grnacc-app");

        Guid orderId = await CreateOrderAsync(client, receiver, seed, quantity: 10m, unitCost: 100m);
        await SendOrderAsync(client, receiver, approver, orderId);
        Guid lineId = await LineIdAsync(client, receiver, orderId);

        using HttpResponseMessage first = await PostAsJsonAsync(
            client,
            FormattableString.Invariant($"/api/v1/purchasing/orders/{orderId}/receipts"),
            ReceiptBody(lineId, received: 6m, unitCost: 100m),
            receiver);
        first.StatusCode.Should().Be(HttpStatusCode.OK, await first.Content.ReadAsStringAsync());

        (HttpStatusCode _, JsonElement afterFirst) = await GetOrderAsync(client, receiver, orderId);
        afterFirst.GetProperty("status").GetString().Should().Be("PartiallyReceived");
        afterFirst.GetProperty("lines").EnumerateArray().Single()
            .GetProperty("receivedQuantity").GetDecimal().Should().Be(6m);

        // The second line expects only the remaining four.
        using HttpResponseMessage second = await PostAsJsonAsync(
            client,
            FormattableString.Invariant($"/api/v1/purchasing/orders/{orderId}/receipts"),
            ReceiptBody(lineId, received: 4m, unitCost: 100m),
            receiver);
        second.StatusCode.Should().Be(HttpStatusCode.OK, await second.Content.ReadAsStringAsync());

        using JsonDocument created = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        Guid receiptId = created.RootElement.GetProperty("id").GetGuid();

        (HttpStatusCode _, JsonElement detail) = await GetReceiptAsync(client, receiver, orderId, receiptId);
        JsonElement line = detail.GetProperty("lines").EnumerateArray().Single();
        line.GetProperty("quantityExpected").GetDecimal().Should().Be(4m);
        line.GetProperty("quantityReceived").GetDecimal().Should().Be(4m);
        line.GetProperty("quantityAccepted").GetDecimal().Should().Be(4m);
        line.GetProperty("acceptedState").GetString().Should().Be("Available");
        detail.GetProperty("discrepancies").GetArrayLength().Should().Be(0);

        (HttpStatusCode _, JsonElement completed) = await GetOrderAsync(client, receiver, orderId);
        completed.GetProperty("status").GetString().Should().Be("FullyReceived");
    }

    private static async Task<decimal> ListedOutstandingAsync(HttpClient client, string token, Guid orderId)
    {
        using HttpResponseMessage listed = await GetAsync(client, "/api/v1/purchasing/orders?limit=200", token);
        using JsonDocument list = JsonDocument.Parse(await listed.Content.ReadAsStringAsync());
        return list.RootElement.EnumerateArray()
            .Single(o => o.GetProperty("id").GetGuid() == orderId)
            .GetProperty("outstandingQuantity").GetDecimal();
    }

    [Fact]
    public async Task DamagedUnits_LeaveTheOrderIncomplete_UntilReplacementsArrive()
    {
        Seed seed = await SeedAsync("grndmg");
        await factory.CreateUserAsync("grndmg-rec", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateUserAsync("grndmg-app", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateExternalLocationAsync(SystemLocationCodes.ExternalSupplier);
        using HttpClient client = factory.CreateClient();
        string receiver = await SignInAsync(client, "grndmg-rec");
        string approver = await SignInAsync(client, "grndmg-app");

        Guid orderId = await CreateOrderAsync(client, receiver, seed, quantity: 10m, unitCost: 100m);
        await SendOrderAsync(client, receiver, approver, orderId);
        Guid lineId = await LineIdAsync(client, receiver, orderId);
        (await ListedOutstandingAsync(client, receiver, orderId)).Should().Be(10m, "nothing has arrived yet");

        // All ten counted, three of them refused as damaged.
        using HttpResponseMessage delivered = await PostAsJsonAsync(
            client,
            FormattableString.Invariant($"/api/v1/purchasing/orders/{orderId}/receipts"),
            new
            {
                lines = new object[]
                {
                    new { purchaseOrderLineId = lineId, quantityReceived = 10m, quantityDamaged = 3m, quantityWrongItem = 0m, quantityExpired = 0m, unitCost = 100m },
                },
            },
            receiver);
        delivered.StatusCode.Should().Be(HttpStatusCode.OK, await delivered.Content.ReadAsStringAsync());

        (HttpStatusCode _, JsonElement afterDamage) = await GetOrderAsync(client, receiver, orderId);
        afterDamage.GetProperty("status").GetString().Should().Be("PartiallyReceived", "refused units do not fill the order");
        afterDamage.GetProperty("lines")[0].GetProperty("productName").GetString().Should().NotBeNullOrWhiteSpace();

        (await ListedOutstandingAsync(client, receiver, orderId)).Should().Be(3m);

        // The replacements complete it.
        using HttpResponseMessage replacement = await PostAsJsonAsync(
            client,
            FormattableString.Invariant($"/api/v1/purchasing/orders/{orderId}/receipts"),
            ReceiptBody(lineId, received: 3m, unitCost: 100m),
            receiver);
        replacement.StatusCode.Should().Be(HttpStatusCode.OK, await replacement.Content.ReadAsStringAsync());

        (HttpStatusCode _, JsonElement completed) = await GetOrderAsync(client, receiver, orderId);
        completed.GetProperty("status").GetString().Should().Be("FullyReceived");
    }

    [Fact]
    public async Task StoreManager_ReceivesAtTheirOwnStore_ThroughTheScopedPath()
    {
        Seed seed = await SeedAsync("grnscope");
        await factory.CreateUserAsync("grnscope-manager", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateUserAsync("grnscope-approver", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        // A store manager holds purchase.receive and inventory.receive but never
        // location.all: every check must resolve through the location assignment.
        await factory.CreateUserAsync("grnscope-store", Roles.StoreManager, locations: [seed.Store]);
        await factory.CreateExternalLocationAsync(SystemLocationCodes.ExternalSupplier);
        using HttpClient client = factory.CreateClient();
        string manager = await SignInAsync(client, "grnscope-manager");
        string approver = await SignInAsync(client, "grnscope-approver");
        string store = await SignInAsync(client, "grnscope-store");

        Guid orderId = await CreateOrderAsync(client, manager, seed, quantity: 10m, unitCost: 100m);
        await SendOrderAsync(client, manager, approver, orderId);
        Guid lineId = await LineIdAsync(client, store, orderId);

        using HttpResponseMessage post = await PostAsJsonAsync(
            client,
            FormattableString.Invariant($"/api/v1/purchasing/orders/{orderId}/receipts"),
            ReceiptBody(lineId, received: 10m, unitCost: 100m),
            store);
        post.StatusCode.Should().Be(HttpStatusCode.OK, await post.Content.ReadAsStringAsync());

        using JsonDocument created = JsonDocument.Parse(await post.Content.ReadAsStringAsync());
        Guid receiptId = created.RootElement.GetProperty("id").GetGuid();

        (HttpStatusCode _, JsonElement detail) = await GetReceiptAsync(client, store, orderId, receiptId);
        detail.GetProperty("status").GetString().Should().Be("Posted");
        detail.GetProperty("destinationLocationId").GetGuid().Should().Be(seed.Store.Value);
    }

    [Fact]
    public async Task HeldDeliveries_AreReleasedOnce_PerDelivery_AndOnlyByAnApprover()
    {
        Seed seed = await SeedAsync("grnh");
        LocationId supplier = await factory.CreateExternalLocationAsync(SystemLocationCodes.ExternalSupplier);
        await factory.CreateUserAsync("grnh-app", Roles.MainInventoryManager, tier: ApprovalTier.Unlimited);
        await factory.CreateUserAsync("grnh-staff", Roles.InventoryStaff, locations: [seed.Store]);
        using HttpClient client = factory.CreateClient();
        string approver = await SignInAsync(client, "grnh-app");
        string staff = await SignInAsync(client, "grnh-staff");

        // Two deliveries of one product from before accepted goods went on sale
        // at once; four of the units have been written off since.
        Guid older = Guid.CreateVersion7();
        Guid newer = Guid.CreateVersion7();
        await PostHeldAsync(seed, supplier, older, "GRN-2026-900001", 10m, 100m);
        await PostHeldAsync(seed, supplier, newer, "GRN-2026-900002", 6m, 100m);
        await InventoryControlTestSupport.SetBucketAsync(
            factory, seed.Store, seed.Product, 12m, 100m, InventoryState.PendingInspection);

        string list = FormattableString.Invariant($"/api/v1/purchasing/held-deliveries?locationId={seed.Store.Value}");
        const string release = "/api/v1/purchasing/held-deliveries/release";
        object body = new { locationId = seed.Store.Value };

        using HttpResponseMessage hidden = await GetAsync(client, list, staff);
        hidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        using HttpResponseMessage refused = await PostAsJsonAsync(client, release, body, staff);
        refused.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await InventoryControlTestSupport.QuantityAsync(factory, seed.Store, seed.Product)).Should().Be(0m);

        using HttpResponseMessage listed = await GetAsync(client, list, approver);
        listed.StatusCode.Should().Be(HttpStatusCode.OK, await listed.Content.ReadAsStringAsync());
        using JsonDocument held = JsonDocument.Parse(await listed.Content.ReadAsStringAsync());
        held.RootElement.EnumerateArray()
            .Select(d => (d.GetProperty("number").GetString(), d.GetProperty("units").GetDecimal()))
            .Should().Equal(("GRN-2026-900001", 10m), ("GRN-2026-900002", 2m));

        using HttpResponseMessage released = await PostAsJsonAsync(client, release, body, approver);
        released.StatusCode.Should().Be(HttpStatusCode.OK, await released.Content.ReadAsStringAsync());
        using JsonDocument result = JsonDocument.Parse(await released.Content.ReadAsStringAsync());
        result.RootElement.GetProperty("deliveries").GetInt32().Should().Be(2);
        result.RootElement.GetProperty("units").GetDecimal().Should().Be(12m);

        (await InventoryControlTestSupport.QuantityAsync(factory, seed.Store, seed.Product)).Should().Be(12m);
        (await InventoryControlTestSupport.QuantityAsync(
            factory, seed.Store, seed.Product, InventoryState.PendingInspection)).Should().Be(0m);

        List<InventoryMovement> legs = await InventoryControlTestSupport.MovementsAsync(factory, newer);
        legs.Where(m => m.MovementType == InventoryMovementType.InspectionPass)
            .Select(m => (m.State, m.QuantityDelta, m.ReferenceNumber))
            .Should().BeEquivalentTo([
                (InventoryState.PendingInspection, -2m, "GRN-2026-900002"),
                (InventoryState.Available, 2m, "GRN-2026-900002")]);

        using HttpResponseMessage again = await PostAsJsonAsync(client, release, body, approver);
        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await ReadErrorCodeAsync(again)).Should().Be("purchasing.nothing_held");
        (await InventoryControlTestSupport.QuantityAsync(factory, seed.Store, seed.Product)).Should().Be(12m);
    }

    private Task PostHeldAsync(
        Seed seed, LocationId supplier, Guid receiptId, string number, decimal quantity, decimal unitCost)
        => factory.WithServiceAsync<IInventoryLedger>(async ledger =>
        {
            Result<PostedMovementGroup> posted = await ledger.PostAsync(
                new MovementGroupSpec(
                    EventId.New(),
                    InventoryMovementType.SupplierReceipt,
                    ReferenceDocumentType.GoodsReceipt,
                    receiptId,
                    number,
                    [
                        new MovementLegSpec(
                            seed.Product, null, supplier, LocationKind.External,
                            InventoryState.External, -quantity, unitCost, ProductTracksBatches: false),
                        new MovementLegSpec(
                            seed.Product, null, seed.Store, LocationKind.Store,
                            InventoryState.PendingInspection, quantity, unitCost, ProductTracksBatches: false),
                    ],
                    new LedgerActor(UserId.New(), null, null, CorrelationId.New()),
                    DateTimeOffset.UtcNow,
                    DateOnly.FromDateTime(DateTime.UtcNow)),
                CancellationToken.None);

            posted.IsSuccess.Should().BeTrue();
        });

    private async Task<Seed> SeedAsync(string suffix, bool batchTracked = false, bool expiryTracked = false)
    {
        SupplierId supplier = await factory.CreateSupplierAsync($"SUP-{suffix}", $"Supplier {suffix}");
        LocationId store = await factory.CreateLocationAsync($"PO-{suffix}", $"Store {suffix}");
        string barcode = Interlocked.Increment(ref _barcodeSequence).ToString(CultureInfo.InvariantCulture);
        ProductId product = await factory.CreateProductAsync($"PO-{suffix}", $"Product {suffix}", barcode, batchTracked, expiryTracked);
        UnitOfMeasureId baseUnit = await factory.CreateUnitOfMeasureAsync("PC", "Piece");

        return new Seed(supplier, store, product, baseUnit);
    }

    private static object ReceiptBody(Guid purchaseOrderLineId, decimal received, decimal unitCost)
        => new
        {
            lines = new object[]
            {
                new
                {
                    purchaseOrderLineId,
                    quantityReceived = received,
                    quantityDamaged = 0m,
                    quantityWrongItem = 0m,
                    quantityExpired = 0m,
                    unitCost,
                },
            },
        };

    private static object OrderBody(Seed seed, decimal quantity, decimal unitCost)
        => new
        {
            supplierId = seed.Supplier.Value,
            destinationLocationId = seed.Store.Value,
            lines = new object[]
            {
                new { productId = seed.Product.Value, unitOfMeasureId = seed.BaseUnit.Value, orderedQuantity = quantity, unitCost },
            },
        };

    private static async Task<Guid> CreateOrderAsync(
        HttpClient client, string accessToken, Seed seed, decimal quantity, decimal unitCost)
    {
        using HttpResponseMessage response = await PostAsJsonAsync(
            client, "/api/v1/purchasing/orders", OrderBody(seed, quantity, unitCost), accessToken);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return document.RootElement.GetProperty("id").GetGuid();
    }

    private static async Task<Guid> LineIdAsync(HttpClient client, string accessToken, Guid orderId)
    {
        (HttpStatusCode _, JsonElement detail) = await GetOrderAsync(client, accessToken, orderId);
        return detail.GetProperty("lines").EnumerateArray().Single().GetProperty("id").GetGuid();
    }

    private static async Task SendOrderAsync(
        HttpClient client, string creator, string approver, Guid orderId)
    {
        using HttpResponseMessage submitted = await PostAsync(
            client, FormattableString.Invariant($"/api/v1/purchasing/orders/{orderId}/submit"), creator);
        submitted.StatusCode.Should().Be(HttpStatusCode.OK, await submitted.Content.ReadAsStringAsync());

        using HttpResponseMessage approved = await PostAsJsonAsync(
            client,
            FormattableString.Invariant($"/api/v1/purchasing/orders/{orderId}/approve"),
            new { notes = "Within budget" },
            approver);
        approved.StatusCode.Should().Be(HttpStatusCode.OK, await approved.Content.ReadAsStringAsync());

        using HttpResponseMessage sent = await PostAsync(
            client, FormattableString.Invariant($"/api/v1/purchasing/orders/{orderId}/send"), approver);
        sent.StatusCode.Should().Be(HttpStatusCode.OK, await sent.Content.ReadAsStringAsync());
    }

    private static async Task<(HttpStatusCode Status, JsonElement Detail)> GetOrderAsync(
        HttpClient client, string accessToken, Guid orderId)
    {
        using HttpResponseMessage response = await GetAsync(
            client, FormattableString.Invariant($"/api/v1/purchasing/orders/{orderId}"), accessToken);

        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, document.RootElement.Clone());
    }

    private static async Task<(HttpStatusCode Status, JsonElement Detail)> GetReceiptAsync(
        HttpClient client, string accessToken, Guid orderId, Guid receiptId)
    {
        using HttpResponseMessage response = await GetAsync(
            client,
            FormattableString.Invariant($"/api/v1/purchasing/orders/{orderId}/receipts/{receiptId}"),
            accessToken);

        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return (response.StatusCode, document.RootElement.Clone());
    }

    private async Task<(decimal Sum, int Legs, string ReferenceNumber)> MovementTotalsAsync(Guid referenceDocumentId)
    {
        List<MovementSnapshot> movements = await MovementSnapshotsAsync(referenceDocumentId);
        return (movements.Sum(m => m.QuantityDelta), movements.Count, movements[0].ReferenceNumber);
    }

    private async Task<List<MovementSnapshot>> MovementSnapshotsAsync(Guid referenceDocumentId)
        => await factory.WithServiceAsync(context => context.InventoryMovements
            .Where(m => m.ReferenceDocumentId == referenceDocumentId)
            .OrderBy(m => m.QuantityDelta)
            .Select(m => new MovementSnapshot(m.QuantityDelta, m.State.ToString(), m.ReferenceNumber))
            .ToListAsync());

    private async Task<int> ReceiptCountAsync(Guid orderId)
        => await factory.WithServiceAsync(context => context.GoodsReceipts
            .CountAsync(r => r.PurchaseOrderId == new PurchaseOrderId(orderId)));

    private static async Task<string?> ReadErrorCodeAsync(HttpResponseMessage response)
    {
        using JsonDocument document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        return document.RootElement.TryGetProperty("errorCode", out JsonElement code)
            ? code.GetString()
            : null;
    }

    private static async Task<HttpResponseMessage> GetAsync(HttpClient client, string path, string accessToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, new Uri(path, UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        return await client.SendAsync(request, CancellationToken.None);
    }

    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string accessToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, new Uri(path, UriKind.Relative));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);

        return await client.SendAsync(request, CancellationToken.None);
    }

    private static async Task<HttpResponseMessage> PostAsJsonAsync(
        HttpClient client, string path, object body, string accessToken)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, new Uri(path, UriKind.Relative))
        {
            Content = JsonContent.Create(body),
        };

        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return await client.SendAsync(request, CancellationToken.None).ConfigureAwait(false);
    }

    private static async Task<string> SignInAsync(HttpClient client, string userName)
    {
        using HttpResponseMessage response = await client.PostAsJsonAsync(
            "/api/v1/auth/login",
            new { userName, password = PosApiFactory.TestPassword },
            CancellationToken.None);

        response.StatusCode.Should().Be(HttpStatusCode.OK, await response.Content.ReadAsStringAsync());

        using JsonDocument document = JsonDocument.Parse(
            await response.Content.ReadAsStringAsync(CancellationToken.None));

        return document.RootElement.GetProperty("accessToken").GetString()!;
    }

    private sealed record MovementSnapshot(decimal QuantityDelta, string State, string ReferenceNumber);

    private sealed record Seed(
        SupplierId Supplier,
        LocationId Store,
        ProductId Product,
        UnitOfMeasureId BaseUnit);
}
