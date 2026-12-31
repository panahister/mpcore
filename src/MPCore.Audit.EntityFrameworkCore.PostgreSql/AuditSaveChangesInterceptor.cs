using System.Data.Common;
using System.Diagnostics.Metrics;
using System.Runtime.CompilerServices;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MPCore.Audit.EntityFrameworkCore;

/// <summary>
/// Captures policy-covered entity changes and adds their audit records to the same context before
/// it saves, so they commit with the change — and disappear with it if the transaction rolls back.
/// </summary>
/// <remarks>
/// In a host with <see cref="AuditCaptureOptions"/>, the records of fail-open entities are written after the
/// business rows, in the same transaction, each behind a savepoint. A record that cannot be written is replaced
/// by a gap record there, so the gap commits with the change it describes. The savepoint does not help against an
/// error on which Npgsql closes the connection, such as a full disk: the transaction is gone, and the save fails.
/// </remarks>
internal sealed class AuditSaveChangesInterceptor : SaveChangesInterceptor
{
    private const string Savepoint = "mpcore_audit_fail_open";
    private static readonly Meter Meter = new("MPCore.Audit");
    private static readonly Counter<long> Gaps = Meter.CreateCounter<long>(
        "mpcore.audit.capture_gaps", description: "Changes of fail-open entities committed without their audit detail. recorded=false: the gap record was lost as well.");

    private readonly AuditPolicy _policy;
    private readonly IAuditContext _context;
    private readonly TimeProvider _clock;
    private readonly AuditEnrichment _enrichment;
    private readonly ILogger<AuditSaveChangesInterceptor> _logger;
    private readonly ConditionalWeakTable<DbContext, Pending> _pending = [];

    /// <summary>Creates the interceptor.</summary>
    public AuditSaveChangesInterceptor(AuditPolicy policy, IAuditContext context, TimeProvider clock, AuditEnrichment enrichment, ILogger<AuditSaveChangesInterceptor> logger)
    {
        _policy = policy;
        _context = context;
        _clock = clock;
        _enrichment = enrichment;
        _logger = logger;
    }

    /// <summary>What a save still has to write once its business rows are in.</summary>
    private sealed class Pending
    {
        /// <summary>Each fail-open record, or null when it could not be built, with the gap record that would replace it.</summary>
        public List<(AuditEntry? Detail, AuditEntry Gap)> FailOpen { get; } = [];

        /// <summary>The records added to this save. A save that fails takes them back, or the next one would write them again.</summary>
        public List<AuditRecord> Added { get; } = [];

        /// <summary>The transaction this interceptor began, when the caller had none.</summary>
        public IDbContextTransaction? Own { get; set; }
    }

    /// <inheritdoc />
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        PrepareAsync(eventData.Context, async: false, CancellationToken.None).GetAwaiter().GetResult();
        return base.SavingChanges(eventData, result);
    }

    /// <inheritdoc />
    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await PrepareAsync(eventData.Context, async: true, cancellationToken).ConfigureAwait(false);
        return await base.SavingChangesAsync(eventData, result, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        FinishAsync(eventData.Context, async: false, CancellationToken.None).GetAwaiter().GetResult();
        return base.SavedChanges(eventData, result);
    }

    /// <inheritdoc />
    public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
    {
        await FinishAsync(eventData.Context, async: true, cancellationToken).ConfigureAwait(false);
        return await base.SavedChangesAsync(eventData, result, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override void SaveChangesFailed(DbContextErrorEventData eventData)
    {
        AbandonAsync(eventData.Context, async: false).GetAwaiter().GetResult();
        base.SaveChangesFailed(eventData);
    }

    /// <inheritdoc />
    public override async Task SaveChangesFailedAsync(DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        await AbandonAsync(eventData.Context, async: true).ConfigureAwait(false);
        await base.SaveChangesFailedAsync(eventData, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public override void SaveChangesCanceled(DbContextEventData eventData)
    {
        AbandonAsync(eventData.Context, async: false).GetAwaiter().GetResult();
        base.SaveChangesCanceled(eventData);
    }

    /// <inheritdoc />
    public override async Task SaveChangesCanceledAsync(DbContextEventData eventData, CancellationToken cancellationToken = default)
    {
        await AbandonAsync(eventData.Context, async: true).ConfigureAwait(false);
        await base.SaveChangesCanceledAsync(eventData, cancellationToken).ConfigureAwait(false);
    }

    private async ValueTask PrepareAsync(DbContext? context, bool async, CancellationToken cancellationToken)
    {
        if (context is null)
        {
            return;
        }

        // Left over only when another interceptor threw after this one ran: EF Core reports no failure then.
        await AbandonAsync(context, async).ConfigureAwait(false);

        var pending = Capture(context);
        if (_enrichment.Collected)
        {
            _pending.AddOrUpdate(context, pending);
        }

        if (pending.FailOpen.Count == 0)
        {
            return;
        }

        if (!CanUseSavepoints(context))
        {
            // Nothing can be undone on its own here, so these records share the fate of the change, as fail-closed ones do.
            var room = !_enrichment.Exhausted;
            var records = pending.FailOpen.Where(row => room || row.Detail is not null).Select(row => AuditRecord.From(row.Detail ?? row.Gap)).ToList();
            context.Set<AuditRecord>().AddRange(records);
            pending.Added.AddRange(records);
            foreach (var row in pending.FailOpen.Where(row => row.Detail is null))
            {
                Count(row.Gap, recorded: room);
            }

            pending.FailOpen.Clear();
            return;
        }

        if (context.Database.CurrentTransaction is null)
        {
            pending.Own = async
                ? await context.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
                : context.Database.BeginTransaction();
        }
    }

    // A transaction of our own cannot be begun inside a System.Transactions one, nor under a retrying execution strategy.
    private static bool CanUseSavepoints(DbContext context) =>
        Transaction.Current is null
        && context.Database.GetEnlistedTransaction() is null
        && (context.Database.CurrentTransaction?.SupportsSavepoints ?? !context.Database.CreateExecutionStrategy().RetriesOnFailure);

    private Pending Capture(DbContext context)
    {
        context.ChangeTracker.DetectChanges();
        var pending = new Pending();
        var records = pending.Added;
        var position = 0;
        var collected = _enrichment.Collected;
        if (collected || context.AuditShape() == AuditTableShape.Collected)
        {
            _enrichment.RequireShape(context);
        }

        foreach (var entry in context.ChangeTracker.Entries().ToList())
        {
            if (entry.Entity is AuditRecord recorded)
            {
                if (collected && entry.State == EntityState.Added)
                {
                    recorded.Position = position++;
                }

                continue;
            }

            if (entry.State is not (EntityState.Added or EntityState.Modified or EntityState.Deleted)
                || _policy.Find(entry.Metadata.ClrType) is not { } policy)
            {
                continue;
            }

            if (!collected)
            {
                try
                {
                    records.Add(AuditRecord.From(Build(entry, policy)));
                }
                catch (Exception exception) when (!policy.Required)
                {
                    _logger.LogError(exception, "Best-effort audit capture failed for {EntityType}; the change proceeds without a record.", entry.Metadata.ClrType.Name);
                }

                continue;
            }

            // Outside the policy: a gap record without a scope would belong to nobody, so its lack fails the save.
            var described = _enrichment.Scoped(Describe(entry, policy)) with { Position = position++ };
            if (policy.Required || described.Scope == AuditScopeKind.Platform)
            {
                records.Add(AuditRecord.From(_enrichment.Complete(Build(entry, policy) with { Position = described.Position }, entry.Entity, policy)));
                continue;
            }

            try
            {
                pending.FailOpen.Add((_enrichment.Complete(Build(entry, policy) with { Position = described.Position }, entry.Entity, policy), GapOf(described, policy, null)));
            }
            catch (Exception exception)
            {
                // Without room every such change comes here. Whoever measures the room says it once; the gaps are counted.
                if (exception is not AuditCapacityExceededException) LogGap(exception, described);
                pending.FailOpen.Add((null, GapOf(described, policy, exception)));
            }
        }

        if (records.Count > 0)
        {
            context.Set<AuditRecord>().AddRange(records);
        }

        return pending;
    }

    private async ValueTask FinishAsync(DbContext? context, bool async, CancellationToken cancellationToken)
    {
        if (context is null || !_pending.TryGetValue(context, out var pending))
        {
            return;
        }

        foreach (var (detail, gap) in pending.FailOpen)
        {
            var failure = detail is null ? null : await TryWriteAsync(context, detail, async, cancellationToken).ConfigureAwait(false);
            if (detail is not null && failure is null)
            {
                continue;
            }

            if (failure is not null)
            {
                LogGap(failure, gap);
            }

            if (_enrichment.Exhausted)
            {
                Count(gap, recorded: false);
                continue;
            }

            var lost = await TryWriteAsync(context, failure is null ? gap : gap with { Failure = FailureOf(failure) }, async, cancellationToken).ConfigureAwait(false);
            if (lost is not null)
            {
                _logger.LogCritical(lost, "The audit gap record of {EntityType} {EntityId} ({Action}) could not be written either; the change proceeds with no trace in the audit log.", gap.EntityType, gap.EntityId, gap.Action);
            }

            Count(gap, recorded: lost is null);
        }

        if (pending.Own is not null)
        {
            if (async)
            {
                await pending.Own.CommitAsync(cancellationToken).ConfigureAwait(false);
                await pending.Own.DisposeAsync().ConfigureAwait(false);
            }
            else
            {
                pending.Own.Commit();
                pending.Own.Dispose();
            }
        }

        _pending.Remove(context);
    }

    /// <summary>Writes one record behind a savepoint. Returns why it could not, with the transaction back where it was.</summary>
    private static async ValueTask<Exception?> TryWriteAsync(DbContext context, AuditEntry entry, bool async, CancellationToken cancellationToken)
    {
        var transaction = context.Database.CurrentTransaction!;
        if (async) await transaction.CreateSavepointAsync(Savepoint, cancellationToken).ConfigureAwait(false);
        else transaction.CreateSavepoint(Savepoint);
        try
        {
            // A context of its own on the business connection: the business context's change tracker stays as the
            // save left it, and its save is not entered a second time.
            await using var writer = AuditWriter.For(context, (NpgsqlConnection)context.Database.GetDbConnection());
            writer.Database.AutoSavepointsEnabled = false;
            DbTransaction shared = transaction.GetDbTransaction();
            writer.Set<AuditRecord>().Add(AuditRecord.From(entry));
            if (async)
            {
                await writer.Database.UseTransactionAsync(shared, cancellationToken).ConfigureAwait(false);
                await writer.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
                await transaction.ReleaseSavepointAsync(Savepoint, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                writer.Database.UseTransaction(shared);
                writer.SaveChanges();
                transaction.ReleaseSavepoint(Savepoint);
            }

            return null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Throws when the connection is gone. The transaction is lost with it, and the save must fail.
            if (async) await transaction.RollbackToSavepointAsync(Savepoint, cancellationToken).ConfigureAwait(false);
            else transaction.RollbackToSavepoint(Savepoint);
            return exception;
        }
    }

    private async ValueTask AbandonAsync(DbContext? context, bool async)
    {
        if (context is null || !_pending.TryGetValue(context, out var pending))
        {
            return;
        }

        _pending.Remove(context);
        foreach (var record in pending.Added)
        {
            context.Entry(record).State = EntityState.Detached;
        }

        if (pending.Own is null)
        {
            return;
        }

        // Disposing an uncommitted transaction rolls it back.
        if (async) await pending.Own.DisposeAsync().ConfigureAwait(false);
        else pending.Own.Dispose();
    }

    private AuditEntry GapOf(AuditEntry described, AuditEntityPolicy policy, Exception? exception) =>
        _enrichment.Complete(described with { Category = AuditCategory.CaptureGap, Failure = exception is null ? null : FailureOf(exception) }, null, policy);

    // The kind of the failure and never its message, which may quote the value that caused it.
    private static AuditFailure FailureOf(Exception exception) =>
        new("audit", (exception as PostgresException ?? exception.InnerException as PostgresException)?.SqlState ?? exception.GetType().Name);

    private void LogGap(Exception exception, AuditEntry gap) =>
        _logger.LogError(exception, "Audit capture failed for the fail-open entity {EntityType} {EntityId} ({Action}); the change proceeds with a gap record.", gap.EntityType, gap.EntityId, gap.Action);

    private static void Count(AuditEntry gap, bool recorded) => Gaps.Add(1,
        new("module", gap.Module), new("entity_type", gap.EntityType), new("recorded", recorded));

    private AuditEntry Build(EntityEntry entry, AuditEntityPolicy policy)
    {
        var changes = new List<AuditFieldChange>();
        foreach (var (name, mask) in policy.Properties)
        {
            var property = entry.Metadata.FindProperty(name);
            if (property is null)
            {
                throw new InvalidOperationException($"Audited property '{name}' does not exist on {entry.Metadata.ClrType.Name}.");
            }

            var tracked = entry.Property(name);
            string? before = null, after = null;
            switch (entry.State)
            {
                case EntityState.Added:
                    after = Text(tracked.CurrentValue);
                    break;
                case EntityState.Deleted:
                    before = Text(tracked.OriginalValue);
                    break;
                case EntityState.Modified when tracked.IsModified:
                    before = Text(tracked.OriginalValue);
                    after = Text(tracked.CurrentValue);
                    break;
                default:
                    continue;
            }

            changes.Add(new AuditFieldChange(name, AuditMasking.Apply(before, mask), AuditMasking.Apply(after, mask)));
        }

        return Describe(entry, policy) with
        {
            Changes = changes,
            RecordVersion = policy.VersionProperty is null || !_enrichment.Collected ? null : VersionOf(entry, policy.VersionProperty),
        };
    }

    private static long VersionOf(EntityEntry entry, string name) =>
        entry.Metadata.FindProperty(name) is null
            ? throw new InvalidOperationException($"Version property '{name}' does not exist on {entry.Metadata.ClrType.Name}.")
            : (long)entry.Property(name).CurrentValue!;

    /// <summary>What happened to which record, by whom and when, without any value.</summary>
    private AuditEntry Describe(EntityEntry entry, AuditEntityPolicy policy) => new()
    {
        OccurredAtUtc = _clock.GetUtcNow(),
        Actor = _context.Actor,
        TenantId = _context.TenantId,
        Module = policy.Module,
        Category = AuditCategory.EntityChange,
        EntityType = entry.Metadata.ClrType.Name,
        EntityId = EntityKey(entry),
        Action = entry.State switch
        {
            EntityState.Added => "Created",
            EntityState.Deleted => "Deleted",
            _ => "Updated",
        },
        Outcome = AuditOutcome.Succeeded,
        CorrelationId = _context.CorrelationId,
        OperationId = _context.OperationId,
    };

    private static string? EntityKey(EntityEntry entry)
    {
        var key = entry.Metadata.FindPrimaryKey();
        if (key is null)
        {
            return null;
        }

        var parts = key.Properties.Select(property => Text(entry.Property(property.Name).CurrentValue)).ToArray();
        return string.Join("|", parts);
    }

    private static string? Text(object? value) => value switch
    {
        null => null,
        IFormattable formattable => formattable.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
        _ => value.ToString(),
    };
}
