using FluentAssertions;
using Pos.Web.Services;

namespace Pos.Web.Tests;

/// <summary>Quantities stored with the ledger's four decimals read cleanly on screen.</summary>
public sealed class DisplayTextTests
{
    [Theory]
    [InlineData("0.0000 units available; minimum 6.0000, reorder point 16.0000.", "0 units available; minimum 6, reorder point 16.")]
    [InlineData("Lot LOT-42 has 12.5000 units available and expires on 2026-09-24.", "Lot LOT-42 has 12.5 units available and expires on 2026-09-24.")]
    [InlineData("1,234.5000 units available", "1,234.5 units available")]
    public void LedgerDecimals_LoseTheirTrailingZeros(string stored, string shown)
        => DisplayText.TidyQuantities(stored).Should().Be(shown);

    [Theory]
    [InlineData("Price is 12.50 today")]
    [InlineData("Version 1.2.3456 shipped")]
    [InlineData("Order PO-2026-000009 is ready")]
    [InlineData("")]
    public void OtherNumbers_AreLeftAlone(string text)
        => DisplayText.TidyQuantities(text).Should().Be(text);

    [Theory]
    [InlineData("MainInventoryManager", "Main Inventory Manager")]
    [InlineData("Owner", "Owner")]
    [InlineData(null, "")]
    public void StoredNames_ReadAsWords(string? stored, string shown)
        => DisplayText.Words(stored).Should().Be(shown);

    [Theory]
    [InlineData("Pending", "Needs review")]
    [InlineData("RetryScheduled", "Will try again")]
    [InlineData("SomethingNew", "Something New")]
    public void SyncStatus_SaysWhatHappensNext(string stored, string shown)
        => DisplayText.SyncStatus(stored).Should().Be(shown);

    [Theory]
    [InlineData(-3, "Expired")]
    [InlineData(0, "Expires today")]
    [InlineData(1, "1 day left")]
    [InlineData(45, "45 days left")]
    public void ExpiryLabel_SaysHowLongIsLeft(int daysLeft, string shown)
        => DisplayText.ExpiryLabel(daysLeft).Should().Be(shown);

    [Theory]
    [InlineData("sync.sequence_gap_timeout", "The missing device sequence did not arrive before the gap timeout.", "Earlier work from this device never arrived.")]
    [InlineData("purchasing.receipt_expires_on_required", "Paracetamol needs an expiry date.", "Paracetamol needs an expiry date.")]
    [InlineData("inventory.insufficient", "Only 4.0000 left.", "Only 4 left.")]
    [InlineData("anything", "", "The server could not accept this work.")]
    public void SyncProblem_NeverShowsACode(string code, string message, string shown)
        => DisplayText.SyncProblem(code, message).Should().Be(shown);
}
