namespace Ipc.Application.Contracts;

// Admission identifies the physical work accepted before a local session opened.
// Change advances on subsequent commits, including results for earlier admissions.
public sealed record ProductionCursor(long Admission, long Change);
public sealed record ProductionResult(string OperationId, string PositionId, string Barcode, string? Slot,
    DateTimeOffset ObservedAt, ParcelState State);
public sealed record ProductionPage(long Through, ProductionResult[] Results);

public interface IParcelProductionFacts
{
    ProductionCursor ProductionHead { get; }
    Task<ProductionPage> ReadProductionAsync(long openedAfter, long after, ProductionCursor through, CancellationToken token);
}
