using FluentAssertions;
using Pos.Web.Services;

namespace Pos.Web.Tests;

/// <summary>Every status the API can send has a stage, an icon and plain words.</summary>
public sealed class StatusLookTests
{
    [Theory]
    [InlineData("Draft", TransferStage.Draft)]
    [InlineData("Submitted", TransferStage.Review)]
    [InlineData("InReview", TransferStage.Review)]
    [InlineData("PendingCentralReview", TransferStage.Review)]
    [InlineData("Approved", TransferStage.Send)]
    [InlineData("Picking", TransferStage.Send)]
    [InlineData("Ready", TransferStage.Send)]
    [InlineData("Dispatched", TransferStage.Transit)]
    [InlineData("PartiallyReceived", TransferStage.Transit)]
    [InlineData("Received", TransferStage.Done)]
    [InlineData("Closed", TransferStage.Done)]
    [InlineData("Cancelled", TransferStage.Done)]
    public void TransferStatus_HasAStageAndItsOwnLook(string status, string stage)
    {
        TransferStage.Of(status).Should().Be(stage);
        StatusLook.For(status).Icon.Should().NotBe("circle", "an unlisted status falls back to a blank circle");
    }

    [Fact]
    public void UnknownStatus_KeepsItsOwnWords()
        => StatusLook.For("OnHoldAtGate").Label.Should().Be("On hold at gate");

    [Fact]
    public void MissingStatus_SaysSo()
        => StatusLook.For(null).Label.Should().Be("Unknown");
}
