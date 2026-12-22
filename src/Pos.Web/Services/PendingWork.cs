namespace Pos.Web.Services;

/// <summary>One kind of work waiting for this person.</summary>
/// <param name="Icon">The icon name.</param>
/// <param name="Label">What to do, in two or three words.</param>
/// <param name="Count">How many are waiting.</param>
/// <param name="Href">The list that shows exactly those.</param>
/// <param name="MenuHref">The menu entry that carries the count.</param>
public sealed record WorkItem(string Icon, string Label, int Count, string Href, string MenuHref);

/// <summary>
/// What is waiting for this person right now. The overview shows it as tiles
/// and the menu as counts, so nobody has to open each list to find out whether
/// something needs them.
/// </summary>
/// <param name="api">The API client.</param>
/// <param name="session">The signed-in session.</param>
/// <param name="access">What this person may do.</param>
/// <param name="notifications">The live feed that says when to look again.</param>
public sealed class PendingWork(
    VaultFlowApiClient api,
    UserSession session,
    WorkspaceAccess access,
    NotificationStore notifications) : IDisposable
{
    private static readonly TimeSpan Fresh = TimeSpan.FromSeconds(5);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private RefreshThrottle? _live;
    private DateTimeOffset _loadedAtUtc;
    private Guid? _loadedFor;

    /// <summary>Raised when the queue has been read again.</summary>
    public event Action? Changed;

    /// <summary>Gets the waiting work, most urgent first; only entries with something in them.</summary>
    public IReadOnlyList<WorkItem> Items { get; private set; } = [];

    /// <summary>Gets whether the queue has been read at least once.</summary>
    public bool IsLoaded { get; private set; }

    /// <summary>Gets whether every list answered. A partial read must not claim there is nothing to do.</summary>
    public bool IsComplete { get; private set; }

    /// <summary>Counts what is waiting behind one menu entry.</summary>
    /// <param name="menuHref">The menu entry's address.</param>
    /// <returns>The number waiting.</returns>
    public int CountFor(string menuHref) => Items
        .Where(item => string.Equals(item.MenuHref, menuHref, StringComparison.Ordinal))
        .Sum(item => item.Count);

    /// <summary>Reads the queue unless it was read moments ago, and starts following live changes.</summary>
    /// <param name="force">Whether to read again regardless of age.</param>
    /// <returns>A task that completes once the queue is current.</returns>
    public async Task RefreshAsync(bool force = false)
    {
        if (!session.IsAuthenticated || session.Current is not { } current)
        {
            return;
        }

        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_live is null)
            {
                _live = new RefreshThrottle(TimeSpan.FromSeconds(2), () => RefreshAsync(force: true));
                notifications.TransfersChanged += OnTransfersChanged;
            }

            if (!force && _loadedFor == current.User.Id && DateTimeOffset.UtcNow - _loadedAtUtc < Fresh)
            {
                return;
            }

            if (_loadedFor != current.User.Id)
            {
                // Someone else signed in here: never show them the last person's work.
                Items = [];
                IsLoaded = false;
            }

            bool complete = true;
            async Task<List<T>> ReadAsync<T>(bool wanted, Func<Task<ApiResult<List<T>>>> read)
            {
                if (!wanted)
                {
                    return [];
                }

                try
                {
                    if (await read().ConfigureAwait(false) is { IsSuccess: true, Value: { } rows })
                    {
                        return rows;
                    }
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    // Refused or timed out. The other lists still count; the queue is marked partial.
                }

                complete = false;
                return [];
            }

            Task<List<PosTransferSummary>> transfers = ReadAsync(access.Transfers,
                () => api.GetTransfersAsync(CancellationToken.None));
            Task<List<PosSupplyRequest>> supply = ReadAsync(access.ApproveRestock,
                () => api.GetSupplyRequestsAsync(true, CancellationToken.None));
            Task<List<PosPurchaseOrderSummary>> orders = ReadAsync(access.Purchasing || (access.Receiving && access.IsOnSite),
                () => api.GetPurchaseOrdersAsync(CancellationToken.None));
            Task<List<PosInventoryCountSummary>> counts = ReadAsync(access.ApproveCounts,
                () => api.GetInventoryCountsAsync(session.WorkLocationId, "PendingApproval", CancellationToken.None));
            Task<List<PosProductChangeRequest>> changes = ReadAsync(access.ApproveCatalogue,
                () => api.GetProductChangeRequestsAsync(true, null, CancellationToken.None));
            Task<List<PosSyncFailure>> failures = ReadAsync(access.Sync,
                () => api.GetSyncFailuresAsync(100, CancellationToken.None));
            await Task.WhenAll(transfers, supply, orders, counts, changes, failures).ConfigureAwait(false);

            Items = Build(
                await transfers.ConfigureAwait(false),
                (await supply.ConfigureAwait(false)).Count,
                await orders.ConfigureAwait(false),
                await counts.ConfigureAwait(false),
                (await changes.ConfigureAwait(false)).Count,
                (await failures.ConfigureAwait(false)).Count);
            _loadedAtUtc = DateTimeOffset.UtcNow;
            _loadedFor = current.User.Id;
            IsComplete = complete;
            IsLoaded = true;
        }
        finally
        {
            _gate.Release();
        }

        Changed?.Invoke();
    }

    private List<WorkItem> Build(
        List<PosTransferSummary> transfers,
        int supplyRequests,
        List<PosPurchaseOrderSummary> orders,
        List<PosInventoryCountSummary> counts,
        int catalogueChanges,
        int syncFailures)
    {
        List<WorkItem> items = [];
        void Add(string icon, string label, int count, string href, string? menuHref = null)
        {
            if (count > 0)
            {
                items.Add(new WorkItem(icon, label, count, href, menuHref ?? href));
            }
        }

        bool FromHere(PosTransferSummary transfer) => session.CanUseInventoryLocation(transfer.SourceLocationId);
        bool ToHere(PosTransferSummary transfer) => session.CanUseInventoryLocation(transfer.DestinationLocationId);

        if (access.ApproveRestock)
        {
            Add("check-circle", "Approve restock", supplyRequests + transfers.Count(t => t.Mode == "StoreRestock" &&
                TransferStage.Of(t.Status) == TransferStage.Review), "restock/approvals");
        }

        if (session.HasPermission("transfer.approve"))
        {
            Add("transfer", "Review transfers", transfers.Count(t => t.Mode != "StoreRestock" &&
                TransferStage.Of(t.Status) == TransferStage.Review && (FromHere(t) || ToHere(t))),
                "transfers?show=" + TransferStage.Review, "transfers");
        }

        if (access.FulfillRestock)
        {
            Add("box-out", "Pick and send", transfers.Count(t => t.Mode == "StoreRestock" &&
                TransferStage.Of(t.Status) == TransferStage.Send && FromHere(t)), "restock/fulfillment");
        }

        if (access.IsOnSite && session.HasPermission("transfer.pick"))
        {
            Add("box-out", "Send transfers", transfers.Count(t => t.Mode != "StoreRestock" &&
                TransferStage.Of(t.Status) == TransferStage.Send && FromHere(t)),
                "transfers?show=" + TransferStage.Send, "transfers");
        }

        if (access.IsOnSite)
        {
            // Everything arriving here is one job: the receiving page lists
            // supplier deliveries and transfers together. Someone without that
            // page finds each kind of transfer on the page that lists it.
            List<PosTransferSummary> arriving = access.ReceiveTransfers
                ? [.. transfers.Where(t => TransferStage.Of(t.Status) == TransferStage.Transit && ToHere(t))]
                : [];
            if (access.Receiving)
            {
                Add("box-in", "Receive stock", arriving.Count + orders.Count(o => o.Status is "Ordered" or "PartiallyReceived" &&
                    session.CanUseInventoryLocation(o.DestinationLocationId)), "receiving");
            }
            else
            {
                Add("truck", "Receive restock", arriving.Count(t => t.Mode == "StoreRestock"), "restock?show=transit", "restock");
                Add("truck", "Receive transfers", arriving.Count(t => t.Mode != "StoreRestock"),
                    "transfers?show=" + TransferStage.Transit, "transfers");
            }
        }

        if (access.Purchasing && session.HasPermission("purchase.approve"))
        {
            // The page makes the same exception: nobody approves an order they raised.
            Add("receipt", "Approve orders", orders.Count(o => o.Status == "PendingApproval" && o.CreatedByUserId != session.Current?.User.Id), "purchasing?stage=PendingApproval", "purchasing");
            Add("send", "Send to supplier", orders.Count(o => o.Status == "Approved"), "purchasing?stage=Approved", "purchasing");
        }

        Add("clipboard", "Approve counts", counts.Count, counts.Count == 1
            ? $"inventory/counts/{counts[0].Id:D}"
            : counts.Count > 1 ? $"inventory/counts?store={counts[0].LocationId:D}&show=PendingApproval" : string.Empty, "inventory/counts");
        Add("tag", "Product changes", catalogueChanges, "catalog/change-requests");
        Add("sync", "Sync failures", syncFailures, "sync/failures");
        return items;
    }

    private void OnTransfersChanged(IReadOnlyList<Guid> changed) => _live?.Request();

    /// <inheritdoc />
    public void Dispose()
    {
        notifications.TransfersChanged -= OnTransfersChanged;
        _live?.Dispose();
        _gate.Dispose();
    }
}
