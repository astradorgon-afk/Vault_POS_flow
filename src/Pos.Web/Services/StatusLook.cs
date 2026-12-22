namespace Pos.Web.Services;

/// <summary>
/// How a document status looks everywhere: one icon, one colour and one short
/// label, so "waiting", "moving" and "done" are recognised before they are read.
/// </summary>
/// <param name="Icon">The icon name.</param>
/// <param name="Tone">The colour family: wait, go, move, done, stop or idle.</param>
/// <param name="Label">The short label.</param>
public sealed record StatusLook(string Icon, string Tone, string Label)
{
    /// <summary>Gets the look of a transfer, request or count status.</summary>
    /// <param name="status">The status as the API names it.</param>
    /// <returns>Its look; an unknown status keeps its own words.</returns>
    public static StatusLook For(string? status) => status switch
    {
        "Draft" => new("edit", "idle", "Draft"),
        "Submitted" or "InReview" => new("clock", "wait", "To approve"),
        "PendingApproval" or "Pending" => new("clock", "wait", "To approve"),
        "PendingCentralReview" => new("warning", "wait", "Central review"),
        "Approved" => new("box", "go", "To pick"),
        "Picking" or "Ready" => new("box-out", "go", "To dispatch"),
        "Dispatched" => new("truck", "move", "On the way"),
        "PartiallyReceived" => new("box-in", "wait", "Partly received"),
        "Received" => new("box-in", "done", "Received"),
        "Closed" => new("check-circle", "done", "Closed"),
        "Counting" => new("count", "go", "Counting"),
        "Posted" => new("check-circle", "done", "Posted"),
        "PartiallyOrdered" => new("receipt", "go", "Part ordered"),
        "Ordered" => new("receipt", "move", "Ordered"),
        "Cancelled" => new("void", "stop", "Cancelled"),
        "Rejected" => new("void", "stop", "Rejected"),
        null or "" => new("circle", "idle", "Unknown"),
        _ => new("circle", "idle", Words(status)),
    };

    private static string Words(string status) => string.Concat(status.Select((character, index) =>
        index > 0 && char.IsUpper(character) ? $" {char.ToLowerInvariant(character)}" : character.ToString()));
}
