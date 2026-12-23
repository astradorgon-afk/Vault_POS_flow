using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Pos.Application.Common.Abstractions;
using Pos.Domain.Catalog;
using Pos.Domain.Common;
using Pos.Domain.Inventory;
using Pos.Domain.Locations;
using Pos.Domain.Organizations;
using Pos.Infrastructure.Inventory;
using Pos.Infrastructure.Persistence;

namespace Pos.Infrastructure.Tests.Inventory;

/// <summary>
/// The expiry reads against a real relational provider. The batch-key filter
/// must translate to SQL: an unmapped member such as <c>BatchId.IsEmpty</c>
/// compiles but throws at query time, which only a provider-backed test sees.
/// "Expired" is judged on the location's own calendar day, never the UTC one:
/// the clock here stands at 00:30 on 2 March in Manila, still 1 March in UTC.
/// </summary>
public sealed class ExpiryServiceQueryTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = new(2026, 3, 1, 16, 30, 0, TimeSpan.Zero);
    private static readonly DateOnly StoreToday = new(2026, 3, 2);
    private static readonly UserId Actor = UserId.New();

    private SqliteConnection _connection = null!;
    private PosDbContext _context = null!;
    private ExpiryService _service = null!;
    private LocationId _store;

    /// <inheritdoc />
    public async Task InitializeAsync()
    {
        _connection = new SqliteConnection("Data Source=:memory:");
        await _connection.OpenAsync();

        _context = new PosDbContext(new DbContextOptionsBuilder<PosDbContext>().UseSqlite(_connection).Options);
        await _context.Database.EnsureCreatedAsync();

        _store = await SeedLocationAsync("MNL-1", "Asia/Manila");

        _service = new ExpiryService(
            _context,
            new ExpiryRepository(_context),
            Substitute.For<IInventoryLedger>(),
            Substitute.For<IDocumentNumberGenerator>(),
            new FixedClock());
    }

    /// <inheritdoc />
    public async Task DisposeAsync()
    {
        await _context.DisposeAsync();
        await _connection.DisposeAsync();
    }

    [Fact]
    public async Task GetExpiredBatchesAsync_ReturnsPastExpiryAvailableBuckets_Only()
    {
        DateOnly today = StoreToday;
        Product product = await SeedProductAsync();

        Batch expired = await SeedBatchAsync(product.Id, "LOT-OLD", today.AddDays(-10));
        Batch current = await SeedBatchAsync(product.Id, "LOT-NEW", today.AddDays(30));

        await SeedBalanceAsync(product.Id, expired.Id, 5m);
        await SeedBalanceAsync(product.Id, current.Id, 7m);
        await SeedBalanceAsync(product.Id, BatchId.Empty, 9m);

        IReadOnlyList<ExpiredBatchItem> items = await _service.GetExpiredBatchesAsync(_store, CancellationToken.None);

        ExpiredBatchItem item = items.Should().ContainSingle().Subject;
        item.BatchId.Should().Be(expired.Id);
        item.Quantity.Should().Be(5m);
    }

    [Fact]
    public async Task GetExpiringBatchesAsync_ReturnsBucketsWithinTheWarningHorizon()
    {
        DateOnly today = StoreToday;
        Product product = await SeedProductAsync();

        Batch soon = await SeedBatchAsync(product.Id, "LOT-SOON", today.AddDays(30));
        Batch far = await SeedBatchAsync(product.Id, "LOT-FAR", today.AddDays(200));

        await SeedBalanceAsync(product.Id, soon.Id, 4m);
        await SeedBalanceAsync(product.Id, far.Id, 6m);
        await SeedBalanceAsync(product.Id, BatchId.Empty, 9m);

        IReadOnlyList<ExpiringBatchSummary> items = await _service.GetExpiringBatchesAsync(_store, CancellationToken.None);

        ExpiringBatchSummary item = items.Should().ContainSingle().Subject;
        item.BatchId.Should().Be(soon.Id);
        item.DaysUntilExpiry.Should().Be(30);
    }

    [Fact]
    public async Task JustAfterMidnightAtTheStore_YesterdaysLot_IsExpired_AndTodaysLotStillSells()
    {
        Product product = await SeedProductAsync();
        Batch yesterday = await SeedBatchAsync(product.Id, "LOT-YESTERDAY", StoreToday.AddDays(-1));
        Batch today = await SeedBatchAsync(product.Id, "LOT-TODAY", StoreToday);

        await SeedBalanceAsync(product.Id, yesterday.Id, 5m);
        await SeedBalanceAsync(product.Id, today.Id, 7m);

        (await _service.GetSellableBatchesAsync(_store, product.Id, CancellationToken.None))
            .Should().ContainSingle().Which.BatchId.Should().Be(today.Id);

        (await _service.GetExpiredBatchesAsync(_store, CancellationToken.None))
            .Should().ContainSingle().Which.BatchId.Should().Be(yesterday.Id);

        ExpiringBatchSummary expiring = (await _service.GetExpiringBatchesAsync(_store, CancellationToken.None))
            .Should().ContainSingle().Subject;
        expiring.BatchId.Should().Be(today.Id);
        expiring.DaysUntilExpiry.Should().Be(0);
    }

    [Fact]
    public async Task ExpiryFollowsEachLocationsOwnDay()
    {
        // At the same instant it is still 1 March in Honolulu, so a lot dated
        // 1 March has another day to sell there.
        _store = await SeedLocationAsync("HNL-1", "Pacific/Honolulu");
        Product product = await SeedProductAsync();
        Batch lot = await SeedBatchAsync(product.Id, "LOT-HNL", StoreToday.AddDays(-1));
        await SeedBalanceAsync(product.Id, lot.Id, 5m);

        (await _service.GetSellableBatchesAsync(_store, product.Id, CancellationToken.None))
            .Should().ContainSingle().Which.BatchId.Should().Be(lot.Id);
        (await _service.GetExpiredBatchesAsync(_store, CancellationToken.None)).Should().BeEmpty();
    }

    private async Task<LocationId> SeedLocationAsync(string code, string timeZoneId)
    {
        Location location = Location.Create(
                OrganizationId.New(), code, code, LocationKind.Store, timeZoneId,
                LocationSettings.Default with { ExpiryWarningDays = 90 })
            .Value;

        _context.Locations.Add(location);
        await _context.SaveChangesAsync();
        return location.Id;
    }

    private async Task<Product> SeedProductAsync()
    {
        Product product = Product.Create(
                "EXP-01", "Expiring", CategoryId.New(), UnitOfMeasureId.New(), Actor,
                tracksBatches: true, tracksExpiry: true, shelfLifeDays: 365)
            .Value;

        _context.Products.Add(product);
        await _context.SaveChangesAsync();
        return product;
    }

    private async Task<Batch> SeedBatchAsync(ProductId productId, string lot, DateOnly expiresOn)
    {
        Batch batch = Batch.Create(
                productId, SupplierId.New(), lot, expiresOn.AddDays(-400), manufacturedOn: null, expiresOn,
                unitCost: 10m, Actor, DateTimeOffset.UtcNow)
            .Value;

        _context.Batches.Add(batch);
        await _context.SaveChangesAsync();
        return batch;
    }

    private async Task SeedBalanceAsync(ProductId productId, BatchId batchKey, decimal quantity)
    {
        InventoryBalance balance = InventoryBalance.CreateEmpty(_store, productId, batchKey, InventoryState.Available);
        _context.InventoryBalances.Add(balance);

        // Seeded directly: this pins the read queries, not the posting rules.
        _context.Entry(balance).Property(b => b.Quantity).CurrentValue = quantity;
        _context.Entry(balance).Property(b => b.AverageUnitCost).CurrentValue = 10m;

        await _context.SaveChangesAsync();
    }

    /// <summary>A clock stopped at <see cref="Now"/>, with real time zone rules.</summary>
    private sealed class FixedClock : ISystemClock
    {
        /// <inheritdoc />
        public DateTimeOffset UtcNow => Now;

        /// <inheritdoc />
        public DateOnly BusinessDateFor(string timeZoneId)
            => DateOnly.FromDateTime(
                TimeZoneInfo.ConvertTime(UtcNow, TimeZoneInfo.FindSystemTimeZoneById(timeZoneId)).DateTime);
    }
}
