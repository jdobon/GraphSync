using GraphSync.Configuration;
using Microsoft.EntityFrameworkCore;

namespace GraphSync.Internal;

internal sealed class GraphOperationContext(
    DbContext dbContext,
    IEntityGraphConfig? configuration,
    CancellationToken cancellationToken)
{
    internal DbContext DbContext { get; } = dbContext;
    internal IEntityGraphConfig? Configuration { get; } = configuration;
    internal CancellationToken CancellationToken { get; } = cancellationToken;

    internal HashSet<object> VisitedEntities { get; } = CreateReferenceSet();
    internal HashSet<object> NormalizationVisitedEntities { get; } = CreateReferenceSet();
    internal HashSet<object> ActiveEntities { get; } = CreateReferenceSet();
    internal HashSet<object> AttachedEntities { get; } = CreateReferenceSet();
    internal HashSet<object> RemovedEntities { get; } = CreateReferenceSet();
    internal HashSet<object> ValidatedEntities { get; } = CreateReferenceSet();
    internal HashSet<object> ForeignKeyVisitedEntities { get; } = CreateReferenceSet();
    internal Dictionary<object, object> NormalizedEntities { get; } =
        new(ReferenceEqualityComparer.Instance);
    internal Dictionary<EntityIdentity, object> NormalizedByIdentity { get; } = [];

    internal void BeginNormalizationPass()
    {
        NormalizationVisitedEntities.Clear();
        NormalizedByIdentity.Clear();
    }

    private static HashSet<object> CreateReferenceSet() =>
        new(ReferenceEqualityComparer.Instance);
}
