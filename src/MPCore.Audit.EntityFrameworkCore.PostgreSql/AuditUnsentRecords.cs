using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MPCore.Audit.EntityFrameworkCore;

/// <summary>Hands over the unsent records of the audit table of <typeparamref name="TContext"/>.</summary>
public sealed class EntityFrameworkUnsentAuditRecords<TContext> : IAuditUnsentRecords
    where TContext : DbContext
{
    private readonly TContext _context;
    private readonly TimeProvider _clock;

    /// <summary>Creates the reader.</summary>
    public EntityFrameworkUnsentAuditRecords(TContext context, TimeProvider clock)
    {
        _context = context;
        _clock = clock;
    }

    /// <inheritdoc />
    public async Task<int> HandOverAsync(int maxRecords, Func<IReadOnlyList<AuditEntry>, DbTransaction, CancellationToken, Task> handOver,
        CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(maxRecords, 1);
        ArgumentNullException.ThrowIfNull(handOver);
        if (_context.AuditShape() != AuditTableShape.Collected)
        {
            throw new InvalidOperationException($"{typeof(TContext).Name} does not map the collected audit table, so its records have no sent mark. Map it with ApplyMPCoreAudit(AuditTableShape.Collected).");
        }

        await using var connection = AuditAppend.OwnConnection(_context);
        await using var records = AuditWriter.For(_context, connection);
        await using var transaction = await records.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken).ConfigureAwait(false);

        // SKIP LOCKED: another replica's records are passed over instead of waited for.
        var taken = await records.Set<AuditRecord>()
            .FromSqlRaw(EntityFrameworkUnsentAuditRecords.Take, maxRecords)
            .AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false);
        if (taken.Count == 0)
        {
            return 0;
        }

        await handOver(taken.ConvertAll(record => record.ToEntry()), transaction.GetDbTransaction(), cancellationToken).ConfigureAwait(false);

        var ids = taken.ConvertAll(record => record.Id);
        var now = _clock.GetUtcNow();
        await records.Set<AuditRecord>().Where(record => ids.Contains(record.Id))
            .ExecuteUpdateAsync(set => set.SetProperty(record => record.SentAtUtc, now), cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return taken.Count;
    }
}

internal static class EntityFrameworkUnsentAuditRecords
{
    /// <summary>The filter of the index and of the query. PostgreSQL uses the index only while the two agree.</summary>
    public const string Unsent = """
        "SentAtUtc" IS NULL AND "Scope" IS NOT NULL
        """;

    // The placeholder EF Core replaces with a parameter.
    private const string Limit = "{0}";

    public const string Take = $"""
        SELECT * FROM {AuditModelBuilderExtensions.Schema}.{AuditModelBuilderExtensions.Table} WHERE {Unsent} ORDER BY "Id" LIMIT {Limit} FOR UPDATE SKIP LOCKED
        """;
}
