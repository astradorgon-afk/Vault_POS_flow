using Microsoft.EntityFrameworkCore;
using Pos.Domain.Common;
using Pos.Domain.Inventory;
using Pos.Infrastructure.Persistence;

namespace Pos.Infrastructure.Inventory;

/// <summary>Reads an authorization-scoped movement chain for one document.</summary>
public sealed class InventoryTimelineService(PosDbContext context)
{
    /// <summary>Reads the movements of one document, oldest first.</summary>
    /// <param name="documentType">The kind of document.</param>
    /// <param name="documentId">The document.</param>
    /// <param name="locations">The locations the reader may see, or null when they act business-wide.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The movements the reader may see, or null when there are none.</returns>
    public async Task<InventoryTimeline?> GetAsync(
        ReferenceDocumentType documentType,
        Guid documentId,
        IReadOnlyCollection<LocationId>? locations,
        CancellationToken cancellationToken)
    {
        IQueryable<InventoryMovement> query = context.InventoryMovements
            .AsNoTracking()
            .Where(m => m.ReferenceDocumentType == documentType
                        && m.ReferenceDocumentId == documentId);

        if (locations is not null)
        {
            LocationId[] assigned = [.. locations];
            query = query.Where(m => assigned.Contains(m.LocationId));
        }

        List<InventoryMovement> movements = await query
            .OrderBy(m => m.RecordedAtUtc)
            .ThenBy(m => m.MovementGroupId)
            .ThenBy(m => m.LegNumber)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);

        if (movements.Count == 0)
        {
            return null;
        }

        ProductId[] productIds = [.. movements.Select(m => m.ProductId).Distinct()];
        Dictionary<Guid, string> productNames = await context.Products
            .AsNoTracking()
            .Where(p => productIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id.Value, p => p.Name, cancellationToken)
            .ConfigureAwait(false);

        LocationId[] locationIds = [.. movements.Select(m => m.LocationId).Distinct()];
        Dictionary<Guid, string> locationNames = await context.Locations
            .AsNoTracking()
            .Where(l => locationIds.Contains(l.Id))
            .ToDictionaryAsync(l => l.Id.Value, l => l.Name, cancellationToken)
            .ConfigureAwait(false);

        List<InventoryTimelineGroup> groups = [.. movements
            .GroupBy(m => m.MovementGroupId)
            .Select(group => new InventoryTimelineGroup(
                group.Key.Value,
                group.First().MovementType.ToString(),
                group.First().ReferenceNumber,
                group.First().OccurredAtUtc,
                group.First().RecordedAtUtc,
                group.Select(m => new InventoryTimelineLeg(
                    m.Id.Value,
                    m.LegNumber,
                    m.ProductId.Value,
                    productNames.GetValueOrDefault(m.ProductId.Value, "Unknown product"),
                    m.LocationId.Value,
                    m.State.ToString(),
                    m.QuantityDelta,
                    m.UnitCost,
                    m.SourceLocationId?.Value,
                    m.DestinationLocationId?.Value,
                    m.ReversesMovementGroupId?.Value)
                {
                    LocationName = locationNames.GetValueOrDefault(m.LocationId.Value),
                }).ToList()))];

        return new InventoryTimeline(
            documentType.ToString(),
            documentId,
            movements[0].ReferenceNumber,
            groups);
    }
}

public sealed record InventoryTimeline(
    string DocumentType,
    Guid DocumentId,
    string ReferenceNumber,
    IReadOnlyList<InventoryTimelineGroup> Groups);

public sealed record InventoryTimelineGroup(
    Guid MovementGroupId,
    string MovementType,
    string ReferenceNumber,
    DateTimeOffset OccurredAtUtc,
    DateTimeOffset RecordedAtUtc,
    IReadOnlyList<InventoryTimelineLeg> Legs);

public sealed record InventoryTimelineLeg(
    Guid MovementId,
    short LegNumber,
    Guid ProductId,
    string ProductName,
    Guid LocationId,
    string State,
    decimal QuantityDelta,
    decimal UnitCost,
    Guid? SourceLocationId,
    Guid? DestinationLocationId,
    Guid? ReversesMovementGroupId)
{
    /// <summary>Gets the name of the location whose stock moved.</summary>
    public string? LocationName { get; init; }
}
