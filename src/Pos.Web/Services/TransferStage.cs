namespace Pos.Web.Services;

/// <summary>
/// The five things a transfer can be doing, in place of its dozen internal
/// statuses. Lists filter by these and the transfer page draws them as steps.
/// </summary>
public static class TransferStage
{
    /// <summary>Not sent yet.</summary>
    public const string Draft = "draft";

    /// <summary>Waiting for a decision.</summary>
    public const string Review = "review";

    /// <summary>Approved: to be picked and dispatched.</summary>
    public const string Send = "send";

    /// <summary>On its way, wholly or partly.</summary>
    public const string Transit = "transit";

    /// <summary>Received, closed or cancelled.</summary>
    public const string Done = "done";

    /// <summary>Gets the stage a status belongs to.</summary>
    /// <param name="status">The status as the API names it.</param>
    /// <returns>The stage.</returns>
    public static string Of(string? status) => status switch
    {
        "Submitted" or "InReview" or "PendingCentralReview" => Review,
        "Approved" or "Picking" or "Ready" => Send,
        "Dispatched" or "PartiallyReceived" => Transit,
        "Received" or "Closed" or "Cancelled" => Done,
        _ => Draft,
    };
}
