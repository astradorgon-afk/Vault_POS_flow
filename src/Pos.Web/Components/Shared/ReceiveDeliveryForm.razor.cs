using System.Globalization;
using Microsoft.AspNetCore.Components;
using Pos.Application.Identity;
using Pos.Shared.Scanning;
using Pos.Web.Services;

namespace Pos.Web.Components.Shared;

/// <summary>
/// Counts one delivery against a purchase order and records it. The page around
/// it loads the order and reloads it once the delivery is recorded.
/// </summary>
public partial class ReceiveDeliveryForm
{
    private readonly List<DeliveryLine> lines = [];
    private readonly List<UnorderedGood> unordered = [];
    private readonly List<PosCategory> categories = [];
    private readonly List<PosUnitOfMeasure> units = [];
    private readonly Dictionary<Guid, ElementReference> rows = [];

    private PosPurchaseOrder? counted;
    private Pos.Web.Services.ScanLine? scanQueue;
    private DeliveryLine? detailing;
    private string? note;
    private string? error;
    private bool tried;
    private bool saving;
    private bool confirmed;
    private bool documentsMissing;
    private string deliveryReceiptNumber = string.Empty;
    private string officialReceiptNumber = string.Empty;
    private DateTime? releasedAt;

    private string? unorderedError;
    private bool holding;

    private UnorderedGood? capturing;
    private string captureName = string.Empty;
    private string captureCategoryId = string.Empty;
    private string captureUnitId = string.Empty;
    private string? captureError;
    private bool savingProduct;

    /// <summary>Gets or sets the order the delivery is for.</summary>
    [Parameter, EditorRequired]
    public PosPurchaseOrder Order { get; set; } = default!;

    /// <summary>Gets or sets the deliveries already recorded against it.</summary>
    [Parameter, EditorRequired]
    public IReadOnlyList<PosGoodsReceipt> Receipts { get; set; } = [];

    /// <summary>
    /// Gets or sets whether the form is on screen. Hiding it keeps the counts,
    /// and stops it from taking scans meant for the rest of the page.
    /// </summary>
    [Parameter]
    public bool Active { get; set; } = true;

    /// <summary>Gets or sets what happens once the delivery is recorded.</summary>
    [Parameter]
    public EventCallback OnRecorded { get; set; }

    private bool ShowsCost => Session.Current?.User.Roles.Contains(Roles.Owner, StringComparer.Ordinal) == true;

    private bool CanQuarantine => Session.HasPermission("quarantine.create");

    private bool CanScan => Active && !saving && capturing is null && detailing is null;

    private DateOnly Today => DayAtStore(DateTimeOffset.UtcNow);

    private bool SentToday => Order.OrderedAtUtc is { } sent && DayAtStore(sent) == Today;

    private int DoneCount => lines.Count(line => line.IsDone(Today));

    /// <inheritdoc />
    protected override void OnParametersSet()
    {
        // A freshly loaded order means the last count is recorded or out of date.
        if (ReferenceEquals(counted, Order))
        {
            return;
        }

        counted = Order;
        lines.Clear();
        rows.Clear();
        lines.AddRange(DeliveryLine.StillDue(Order, Receipts));
        unordered.Clear();
        detailing = null;
        capturing = null;
        note = null;
        error = null;
        tried = false;
        confirmed = false;
        documentsMissing = false;
        deliveryReceiptNumber = string.Empty;
        officialReceiptNumber = string.Empty;
        releasedAt = null;
    }

    private DateOnly DayAtStore(DateTimeOffset instant) => DateOnly.FromDateTime((Order.ReceivingTimeZoneId is { } zone
        ? TimeZoneInfo.ConvertTime(instant, TimeZoneInfo.FindSystemTimeZoneById(zone))
        : instant.InStoreTime()).DateTime);

    private void RestAllGood()
    {
        foreach (DeliveryLine line in lines.Where(line => line.Arrived is null))
        {
            line.AllGood();
        }
    }

    private void RestNotHere()
    {
        foreach (DeliveryLine line in lines.Where(line => line.Arrived is null))
        {
            line.SetArrived(0m);
        }
    }

    private void NoOtherDamage()
    {
        foreach (DeliveryLine line in lines.Where(line => line.IsHere && line.Damaged is null))
        {
            line.Damaged = 0m;
        }
    }

    private static void Step(DeliveryLine line, decimal by) => line.SetArrived((line.Arrived ?? 0m) + by);

    /// <summary>What still stops the delivery from being recorded, and the row to look at.</summary>
    private (string? Reason, DeliveryLine? Line) Blocker()
    {
        if (unordered.Count > 0)
        {
            return ("Hold or remove the goods that are not on this order first.", null);
        }

        DateOnly today = Today;
        if (lines.FirstOrDefault(line => !line.IsDone(today)) is { } open)
        {
            return ($"{open.Name}: {open.Problem(today) ?? open.Missing + "."}", open);
        }

        if (!lines.Any(line => line.IsHere))
        {
            return ("Nothing is marked as arrived yet.", null);
        }

        return (confirmed ? null : "Tick the box to confirm the goods are here.", null);
    }

    private async Task RecordAsync()
    {
        if (saving)
        {
            return;
        }

        tried = true;
        (error, DeliveryLine? open) = Blocker();
        if (error is not null)
        {
            if (open is not null && rows.TryGetValue(open.OrderLine.Id, out ElementReference row))
            {
                await row.FocusAsync();
            }

            return;
        }

        saving = true;
        try
        {
            PosCreateGoodsReceipt delivery = new(
                [.. lines.Where(line => line.IsHere).Select(line => line.ToRequest())],
                documentsMissing,
                documentsMissing ? null : NullIfBlank(deliveryReceiptNumber),
                documentsMissing ? null : NullIfBlank(officialReceiptNumber),
                releasedAt is { } local ? StoreClock.FromStoreLocal(local) : null);

            ApiResult<PosReference> result = await Api.CreateGoodsReceiptAsync(Order.Id, delivery, CancellationToken.None);
            if (!result.IsSuccess)
            {
                error = result.Error ?? "The delivery could not be recorded.";
                return;
            }
        }
        catch (HttpRequestException)
        {
            // The server may have recorded it before the connection dropped.
            error = "The result could not be confirmed. Reload the page and check the delivery history before trying again.";
            return;
        }
        finally
        {
            saving = false;
        }

        await OnRecorded.InvokeAsync();
    }

    private Task OnScannedAsync(BarcodeScan scan)
    {
        scanQueue ??= new Pos.Web.Services.ScanLine(CountScanAsync);
        return scanQueue.EnqueueAsync(scan);
    }

    private async Task CountScanAsync(BarcodeScan scan)
    {
        if (!CanScan)
        {
            return;
        }

        try
        {
            ApiResult<PosScannedProduct> found = await Api.FindProductByScanAsync(scan.Code, CancellationToken.None);
            if (found is { IsSuccess: true, Value: { } product })
            {
                if (lines.FirstOrDefault(line => line.OrderLine.ProductId == product.Id) is { } line)
                {
                    Step(line, 1m);
                    note = $"{product.Name}: {PurchasingText.Quantity(line.Arrived!.Value)} of {PurchasingText.Quantity(line.Due)}";
                }
                else
                {
                    AddUnordered(scan.Code, product.Name);
                    note = $"{product.Name} is not due on this order.";
                }
            }
            else if (found.ErrorCode is "catalog.barcode_unknown" or "catalog.barcode_retired")
            {
                AddUnordered(scan.Code, null);
                note = $"{scan.Code} is not in the catalogue.";
            }
            else
            {
                note = $"{scan.Code}: {found.Error ?? "The product could not be found."}";
            }
        }
        catch (HttpRequestException)
        {
            note = "The product lookup is unavailable. Try again shortly.";
        }

        await InvokeAsync(StateHasChanged);
    }

    private void AddUnordered(string code, string? productName)
    {
        string barcode = BarcodeText.Clean(code);
        if (unordered.Find(good => string.Equals(good.Barcode, barcode, StringComparison.OrdinalIgnoreCase)) is { } known)
        {
            known.Quantity += 1m;
            return;
        }

        unordered.Add(new UnorderedGood(barcode) { ProductName = productName, Quantity = 1m });
    }

    private async Task HoldUnorderedAsync()
    {
        List<PosCreateQuarantineLine> held = [.. unordered
            .Where(good => good.Quantity > 0m)
            .Select(good => new PosCreateQuarantineLine(good.Barcode, good.Quantity, ClaimedProductName: good.ProductName))];
        if (held.Count == 0)
        {
            unorderedError = "Enter a quantity for at least one item.";
            return;
        }

        holding = true;
        unorderedError = null;
        try
        {
            ApiResult<PosReference> result = await Api.CreateQuarantineIncidentAsync(
                Order.DestinationLocationId,
                held,
                $"Found while receiving {PurchasingText.OrderName(Order.Number)}.",
                CancellationToken.None);
            if (!result.IsSuccess)
            {
                unorderedError = result.Error ?? "The goods could not be held in quarantine.";
                return;
            }

            unordered.Clear();
            error = null;
            note = "Held in quarantine. You can finish the count.";
        }
        catch (HttpRequestException)
        {
            unorderedError = "The result could not be confirmed. Check the quarantine list before trying again.";
        }
        finally
        {
            holding = false;
        }
    }

    private async Task OpenCaptureAsync(UnorderedGood good)
    {
        capturing = good;
        captureName = string.Empty;
        captureCategoryId = string.Empty;
        captureUnitId = string.Empty;
        captureError = null;
        if (units.Count > 0)
        {
            return;
        }

        try
        {
            ApiResult<List<PosCategory>> loadedCategories = await Api.GetCategoriesAsync(CancellationToken.None);
            ApiResult<List<PosUnitOfMeasure>> loadedUnits = await Api.GetUnitsAsync(CancellationToken.None);
            categories.Clear();
            categories.AddRange((loadedCategories.Value ?? []).Where(category => category.IsActive).OrderBy(category => category.Name));
            units.AddRange((loadedUnits.Value ?? []).OrderBy(unit => unit.Code));
        }
        catch (HttpRequestException)
        {
            captureError = "The catalogue is unavailable. Try again shortly.";
        }
    }

    /// <summary>
    /// Adds the scanned product with the few facts the dock can be sure of. Its
    /// price, tax and stocking settings stay with the catalogue owner.
    /// </summary>
    private async Task CaptureAsync()
    {
        if (savingProduct || capturing is not { } good)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(captureName)
            || !Guid.TryParse(captureCategoryId, out Guid categoryId)
            || !Guid.TryParse(captureUnitId, out Guid unitId))
        {
            captureError = "Enter a name, a category and a unit.";
            return;
        }

        savingProduct = true;
        captureError = null;
        try
        {
            string name = captureName.Trim();
            ApiResult<PosReference> created = await Api.CreateProductAsync(
                new PosCreateProduct(SuggestedSku(name), name, categoryId, unitId, InitialBarcode: good.Barcode),
                CancellationToken.None);
            if (!created.IsSuccess)
            {
                captureError = created.Error ?? "The product could not be created.";
                return;
            }

            good.ProductName = name;
            capturing = null;
            note = $"{name} is in the catalogue. It is still not on this order.";
        }
        catch (HttpRequestException)
        {
            captureError = "The catalogue is unavailable. Try again shortly.";
        }
        finally
        {
            savingProduct = false;
        }
    }

    /// <summary>A SKU built from the name, so the dock is not asked to invent one.</summary>
    private static string SuggestedSku(string name)
    {
        string[] words = [.. name.ToUpperInvariant()
            .Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(word => new string([.. word.Where(char.IsAsciiLetterOrDigit)]))
            .Where(word => word.Length > 0)
            .Take(2)];

        // Suffixed because the dock cannot see whether the stem is already taken,
        // and a clash would refuse the product outright.
        return $"{(words.Length == 0 ? "NEW" : string.Join('-', words))}-{DateTime.UtcNow:HHmmss}";
    }

    private static decimal? Read(ChangeEventArgs change)
        => decimal.TryParse(change.Value?.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out decimal value) ? value : null;

    private static decimal? AtLeastZero(decimal? value) => value is { } number ? Math.Max(0m, number) : null;

    private static string? Shown(decimal? value) => value?.ToString("0.####", CultureInfo.InvariantCulture);

    private static string Capitalised(string text) => char.ToUpperInvariant(text[0]) + text[1..];

    private static string? NullIfBlank(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    /// <summary>Something in the delivery that is not due on the order.</summary>
    private sealed class UnorderedGood(string barcode)
    {
        public string Barcode { get; } = barcode;

        public string? ProductName { get; set; }

        public decimal Quantity { get; set; }
    }
}
