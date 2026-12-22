namespace Pos.Web.Services;

/// <summary>
/// Which parts of the workspace this person can use. The menu, the phone tab
/// bar, the overview and the to-do queue all ask here, so a link never shows in
/// one place and hides in another. The API still decides every request.
/// </summary>
/// <param name="session">The signed-in session.</param>
public sealed class WorkspaceAccess(UserSession session)
{
    private const int Warehouse = 0;
    private const int Store = 1;

    /// <summary>Gets whether this is the business owner.</summary>
    public bool IsOwner => HasRole("Owner");

    /// <summary>Gets whether the person works at one place rather than overseeing all of them.</summary>
    public bool IsOnSite => session.WorkLocationId is not null;

    /// <summary>Gets whether sales are visible.</summary>
    public bool Sales => session.HasPermission("sale.view");

    /// <summary>Gets whether stock and counts are visible.</summary>
    public bool Inventory => session.HasPermission("inventory.view");

    /// <summary>Gets whether a stock count can be opened.</summary>
    public bool Count => Inventory && session.HasPermission("inventory.count");

    /// <summary>Gets whether a stock count can be approved.</summary>
    public bool ApproveCounts => Inventory && session.HasPermission("inventory.count.approve");

    /// <summary>Gets whether transfers are visible.</summary>
    public bool Transfers => session.HasPermission("transfer.view");

    /// <summary>Gets whether a transfer can be raised.</summary>
    public bool RequestTransfers => Transfers && session.HasPermission("transfer.request");

    /// <summary>Gets whether restock requests are this person's to decide.</summary>
    public bool ApproveRestock => session.HasPermission("transfer.approve") && IsOwner;

    /// <summary>
    /// Gets whether restock can be requested from here. A store asks the
    /// warehouse for stock; the warehouse asks the owner to buy. Different
    /// documents, same page, same right.
    /// </summary>
    public bool RequestRestock => session.WorkLocationKind is Warehouse or Store && RequestTransfers;

    /// <summary>Gets whether approved restock requests are picked here.</summary>
    public bool FulfillRestock => session.WorkLocationKind == Warehouse &&
        session.HasPermission("transfer.pick") && session.HasPermission("transfer.dispatch") &&
        (HasRole("MainInventoryManager") || HasRole("InventoryStaff"));

    /// <summary>Gets whether incoming transfers are received here.</summary>
    public bool ReceiveTransfers => Transfers && session.HasPermission("transfer.receive");

    /// <summary>Gets whether purchase orders are visible.</summary>
    public bool Purchasing => session.HasPermission("purchase.view") && IsOwner;

    /// <summary>Gets whether a purchase order can be raised.</summary>
    public bool CreateOrders => Purchasing && session.HasPermission("purchase.create");

    /// <summary>Gets whether supplier deliveries can be received.</summary>
    public bool Receiving => session.HasPermission("purchase.view") && session.HasPermission("purchase.receive");

    /// <summary>Gets whether daily reports are visible.</summary>
    public bool Reports => session.HasPermission("report.view");

    /// <summary>Gets whether refused stock draws are visible.</summary>
    public bool Exceptions => session.HasPermission("inventory.view.all");

    /// <summary>Gets whether the product catalogue is visible.</summary>
    public bool Catalogue => session.HasPermission("product.view");

    /// <summary>Gets whether held catalogue changes are this person's to decide.</summary>
    public bool ApproveCatalogue => Catalogue && session.HasPermission("product.change.approve");

    /// <summary>Gets whether locations can be managed.</summary>
    public bool Locations => session.HasPermission("location.manage");

    /// <summary>Gets whether devices can be managed.</summary>
    public bool Devices => session.HasPermission("device.manage");

    /// <summary>Gets whether sync failures can be managed.</summary>
    public bool Sync => session.HasPermission("sync.manage");

    /// <summary>Gets whether people and roles can be managed.</summary>
    public bool People => session.HasAnyPermission("user.manage", "role.manage");

    /// <summary>
    /// Gets whether the activity log is visible. The permission alone, matching
    /// the page policy and the API: a role shortcut here would show a link the
    /// audit endpoint then refuses.
    /// </summary>
    public bool Audit => session.HasPermission("audit.view");

    private bool HasRole(string role)
        => session.Current?.User.Roles.Contains(role, StringComparer.Ordinal) == true;
}
