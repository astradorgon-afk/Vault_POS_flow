using System.Globalization;
using System.Text.RegularExpressions;

namespace Pos.Web.Services;

/// <summary>Tidies text the server stored for the record before a person reads it.</summary>
public static partial class DisplayText
{
    /// <summary>
    /// Removes the ledger's fixed four decimals from quantities in a sentence, so
    /// "16.0000 units available" reads "16 units available" and "12.5000" reads
    /// "12.5". The stored text is unchanged.
    /// </summary>
    /// <param name="text">The stored text.</param>
    /// <returns>The text with whole and trailing-zero decimals shortened.</returns>
    public static string TidyQuantities(string text)
        => string.IsNullOrEmpty(text)
            ? text
            : LedgerDecimal().Replace(text, match =>
            {
                string fraction = match.Groups["fraction"].Value.TrimEnd('0');
                return fraction.Length == 0
                    ? match.Groups["whole"].Value
                    : $"{match.Groups["whole"].Value}.{fraction}";
            });

    /// <summary>Spaces out a name the code writes as one word: "StoreManager" reads "Store Manager".</summary>
    /// <param name="name">The name as stored.</param>
    /// <returns>The same name with spaces between its words.</returns>
    public static string Words(string? name)
        => string.IsNullOrEmpty(name) ? string.Empty : WordBreak().Replace(name, "$1 $2");

    /// <summary>What happens next to work the server could not accept.</summary>
    /// <param name="status">The stored failure status.</param>
    /// <returns>A short status a person can act on.</returns>
    public static string SyncStatus(string? status) => status switch
    {
        "Pending" => "Needs review",
        "RetryScheduled" => "Will try again",
        "Resolved" => "Fixed",
        "Dismissed" => "Closed",
        _ => Words(status),
    };

    /// <summary>
    /// Why the server could not accept a piece of work. Business refusals already
    /// read as sentences; the few faults raised by the sync itself are reworded.
    /// </summary>
    /// <param name="code">The stored error code.</param>
    /// <param name="message">The stored error message.</param>
    /// <returns>The reason in plain words.</returns>
    public static string SyncProblem(string? code, string? message) => code switch
    {
        "sync.event_metadata_mismatch" => "This work was already sent once with different details.",
        "sync.sequence_reuse" => "This device sent two different pieces of work under the same number.",
        "sync.sequence_gap_timeout" => "Earlier work from this device never arrived.",
        "sync.handler_unavailable" => "The server cannot process this kind of work yet, so it was kept for review.",
        _ when string.IsNullOrWhiteSpace(message) => "The server could not accept this work.",
        _ => TidyQuantities(message),
    };

    /// <summary>How long a lot has left before its expiry date.</summary>
    /// <param name="daysLeft">Whole days left; 0 on the expiry date, negative after it.</param>
    /// <returns>The time left in plain words.</returns>
    public static string ExpiryLabel(int daysLeft) => daysLeft switch
    {
        < 0 => "Expired",
        0 => "Expires today",
        1 => "1 day left",
        _ => string.Create(CultureInfo.InvariantCulture, $"{daysLeft:N0} days left"),
    };

    [GeneratedRegex("([a-z])([A-Z])", RegexOptions.CultureInvariant)]
    private static partial Regex WordBreak();

    [GeneratedRegex(@"(?<![\d.])(?<whole>\d[\d,]*)\.(?<fraction>\d{4})(?!\d|\.\d)", RegexOptions.CultureInvariant)]
    private static partial Regex LedgerDecimal();
}
