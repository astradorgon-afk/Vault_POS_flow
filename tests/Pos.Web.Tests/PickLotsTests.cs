using FluentAssertions;
using Pos.Web.Services;

namespace Pos.Web.Tests;

/// <summary>Which lots a picker is told to take, and what is recorded.</summary>
public sealed class PickLotsTests
{
    private static readonly PosPickLot First = new(Guid.NewGuid(), "LOT-A", new DateOnly(2026, 12, 23), 5m);
    private static readonly PosPickLot Second = new(Guid.NewGuid(), "LOT-B", new DateOnly(2027, 2, 21), 5m);

    [Fact]
    public void AQuantity_EmptiesTheFirstLot_BeforeTheNext()
    {
        PickLots.Split(3m, [First, Second]).Should().Equal((First, 3m));
        PickLots.Split(5m, [First, Second]).Should().Equal((First, 5m));
        PickLots.Split(6m, [First, Second]).Should().Equal((First, 5m), (Second, 1m));
        PickLots.Split(0m, [First, Second]).Should().BeEmpty();
    }

    [Fact]
    public void TheLimit_IsWhatIsInDate_ForProductsTrackedByLot()
    {
        PickLots.Limit(6m, [First, Second]).Should().Be(6m);
        PickLots.Limit(20m, [First, Second]).Should().Be(10m);
        PickLots.Limit(6m, []).Should().Be(0m);
        PickLots.Limit(20m, null).Should().Be(20m, "a product without lots is only limited by the request");
    }

    [Fact]
    public void TheRequest_NamesEachLot_OrNoneWhenTheProductHasNone()
    {
        PickLots.ToRequest(2, 6m, [First, Second]).Should().Equal(
            new PosTransferPickLine(First.BatchId, 2, 5m), new PosTransferPickLine(Second.BatchId, 2, 1m));
        PickLots.ToRequest(1, 4m, null).Should().Equal(new PosTransferPickLine(null, 1, 4m));
    }
}
