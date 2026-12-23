using FluentAssertions;
using Pos.Web.Services;

namespace Pos.Web.Tests;

/// <summary>What a receiver must answer before a delivery can be recorded.</summary>
public sealed class DeliveryLineTests
{
    private static readonly DateOnly Today = new(2026, 12, 23);

    private static DeliveryLine Line(decimal due = 10m, bool expiry = false, bool batches = false)
        => new(
            new PosPurchaseOrderLine(Guid.NewGuid(), 1, Guid.NewGuid(), Guid.NewGuid(), due, 25m, 250m, "SKU-1", "Rice")
            {
                TracksExpiry = expiry,
                TracksBatches = batches,
            },
            due);

    [Fact]
    public void ANewLine_AsksForWhatArrived_ThenForDamage()
    {
        DeliveryLine line = Line();
        line.Missing.Should().Contain("how many arrived");

        line.SetArrived(4m);
        line.Missing.Should().Contain("damaged");
        line.IsDone(Today).Should().BeFalse("nobody has said whether any were damaged");

        line.Damaged = 0m;
        line.IsDone(Today).Should().BeTrue();
        line.Usable.Should().Be(4m);
    }

    [Fact]
    public void AnItemThatIsNotHere_NeedsNothingElse()
    {
        DeliveryLine line = Line(expiry: true, batches: true);
        line.SetArrived(3m);
        line.Damaged = 2m;
        line.Expired = 1m;

        line.SetArrived(0m);

        line.IsDone(Today).Should().BeTrue();
        line.Refused.Should().Be(0m);
    }

    [Fact]
    public void ExpiryAndLot_AreAskedOnlyOfProductsTrackedByThem()
    {
        DeliveryLine plain = Line();
        plain.AllGood();
        plain.IsDone(Today).Should().BeTrue();

        DeliveryLine tracked = Line(expiry: true, batches: true);
        tracked.AllGood();
        tracked.Missing.Should().Contain("expiry date");
        tracked.ExpiresOn = Today.AddDays(90);
        tracked.Missing.Should().Contain("lot number");
        tracked.LotNumber = "L-7";
        tracked.IsDone(Today).Should().BeTrue();
    }

    [Fact]
    public void ADatePassed_IsHeldBack_UntilEveryUnitIsRefused()
    {
        DeliveryLine line = Line(expiry: true);
        line.AllGood();
        line.Damaged = 2m;
        line.ExpiresOn = Today;
        line.Problem(Today).Should().Contain("passed");

        line.MarkRestExpired();

        line.Expired.Should().Be(8m);
        line.IsDone(Today).Should().BeTrue();
        line.Usable.Should().Be(0m);
    }

    [Fact]
    public void Contradictions_AreSaid()
    {
        DeliveryLine tooMany = Line();
        tooMany.SetArrived(2m);
        tooMany.Damaged = 3m;
        tooMany.Problem(Today).Should().Contain("more than arrived");

        DeliveryLine dates = Line();
        dates.AllGood();
        dates.ManufacturedOn = Today.AddDays(20);
        dates.ExpiresOn = Today.AddDays(10);
        dates.Problem(Today).Should().Contain("before the date made");
    }

    [Fact]
    public void TheRequest_CarriesTheOrderedCost_AndNoLotTheServerWouldRefuse()
    {
        DeliveryLine line = Line();
        line.AllGood();
        line.LotNumber = "typed before the product stopped tracking lots";

        PosCreateGoodsReceiptLine sent = line.ToRequest();

        sent.UnitCost.Should().Be(25m);
        sent.LotNumber.Should().BeNull();
        sent.QuantityReceived.Should().Be(10m);
    }

    [Fact]
    public void StillDue_CountsRefusedUnitsAsOwed()
    {
        PosPurchaseOrderLine first = Line(10m).OrderLine;
        PosPurchaseOrderLine second = Line(5m).OrderLine;
        PosPurchaseOrder order = new(
            Guid.NewGuid(), "PO-1", "PartiallyReceived", Guid.NewGuid(), Guid.NewGuid(), "PHP", 0m, 0m, 0m,
            Guid.NewGuid(), DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, null, null, [first, second], []);

        List<DeliveryLine> due = DeliveryLine.StillDue(
            order,
            [Receipt(Received(first, 6m, damaged: 2m), Received(second, 5m, damaged: 0m))]);

        due.Should().ContainSingle();
        due[0].OrderLine.Should().Be(first);
        due[0].Due.Should().Be(6m, "four of the ten were good");
    }

    private static PosGoodsReceiptLine Received(PosPurchaseOrderLine line, decimal arrived, decimal damaged) => new(
        1, line.Id, line.ProductId, line.OrderedQuantity, arrived, damaged, 0m, 0m, 0m, arrived - damaged,
        "PendingInspection", 25m, null, null, null, 0m, null, null);

    private static PosGoodsReceipt Receipt(params PosGoodsReceiptLine[] lines) => new(
        Guid.NewGuid(), "GR-1", "Posted", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), false,
        new DateOnly(2026, 12, 20), DateTimeOffset.UnixEpoch, Guid.NewGuid(), false, 0m, lines, []);
}
