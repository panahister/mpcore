using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MPCore.Audit.EntityFrameworkCore;

/// <summary>
/// Appends entries through the host's DbContext, stored exactly as they are given. A host registers
/// <see cref="CompletingAuditSink{TContext}"/> instead; this type stays for code that creates a sink itself, and
/// refuses a table of <see cref="AuditTableShape.Collected"/>, whose records it could not complete.
/// </summary>
public sealed class EntityFrameworkAuditSink<TContext> : IAuditSink
    where TContext : DbContext
{
    private readonly TContext _context;

    /// <summary>Creates the sink.</summary>
    public EntityFrameworkAuditSink(TContext context)
    {
        _context = context;
    }

    /// <inheritdoc />
    public ValueTask AppendAsync(AuditEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        RequireBasicTable();
        AuditAppend.Attached(_context, entry);
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask AppendDetachedAsync(AuditEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        RequireBasicTable();
        return AuditAppend.DetachedAsync(_context, entry, cancellationToken);
    }

    private void RequireBasicTable()
    {
        if (_context.AuditShape() == AuditTableShape.Collected)
        {
            throw new InvalidOperationException($"{typeof(TContext).Name} maps the collected audit table, whose records EntityFrameworkAuditSink cannot complete. Resolve IAuditSink from a host that calls AddMPCoreAudit with AuditCaptureOptions.");
        }
    }
}

/// <summary>
/// Appends entries through the host's DbContext, after <see cref="AuditEnrichment"/> has checked and completed them.
/// </summary>
/// <remarks>
/// This type sits in the dependency graph of every handler that declares <see cref="IBusinessAuditRecorder"/>, and
/// Wolverine generates that code without service location (ADR-011 §7). It therefore takes no
/// <see cref="IServiceProvider"/> and no scope factory: a detached write clones the business context's PostgreSQL
/// connection instead of asking a container for a second context.
/// It has one constructor on purpose. Given a choice, the code Wolverine generates for a handler does not choose as
/// the container does, and a sink built without the enrichment would store incomplete records in silence.
/// </remarks>
public sealed class CompletingAuditSink<TContext> : IAuditSink
    where TContext : DbContext
{
    private readonly TContext _context;
    private readonly AuditEnrichment _enrichment;

    /// <summary>Creates the sink.</summary>
    public CompletingAuditSink(TContext context, AuditEnrichment enrichment)
    {
        _context = context;
        _enrichment = enrichment;
    }

    /// <inheritdoc />
    public ValueTask AppendAsync(AuditEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _enrichment.RequireShape(_context);
        AuditAppend.Attached(_context, _enrichment.Complete(entry, null, null));
        return ValueTask.CompletedTask;
    }

    /// <inheritdoc />
    public ValueTask AppendDetachedAsync(AuditEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);
        _enrichment.RequireShape(_context);
        var complete = _enrichment.Complete(entry, null, null);
        return AuditAppend.DetachedAsync(_context, _enrichment.Collected ? complete with { Position = 0 } : complete, cancellationToken);
    }
}

/// <summary>The two ways an entry reaches the table: with the business transaction, or committed apart from it.</summary>
internal static class AuditAppend
{
    public static void Attached(DbContext context, AuditEntry entry) => context.Set<AuditRecord>().Add(AuditRecord.From(entry));

    public static async ValueTask DetachedAsync(DbContext context, AuditEntry entry, CancellationToken cancellationToken)
    {
        await using var connection = OwnConnection(context);
        await using var writer = AuditWriter.For(context, connection);
        writer.Set<AuditRecord>().Add(AuditRecord.From(entry));
        await writer.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// A connection of its own — same server, same credentials, never enlisted in the business transaction — so
    /// what it writes is committed whatever that transaction does, including roll back.
    /// </summary>
    public static NpgsqlConnection OwnConnection(DbContext context) =>
        context.Database.GetDbConnection() is NpgsqlConnection business
            ? business.CloneWith(business.ConnectionString)
            : throw new InvalidOperationException("Audit records on a connection of their own need the PostgreSQL provider: the audit context must use UseNpgsql.");
}

/// <summary>
/// A context that maps the audit table and nothing else. It writes on the connection it is given: a connection of
/// its own for a detached record, or the business connection for a record that must not touch the business
/// context's change tracker.
/// </summary>
internal abstract class AuditWriter(DbContextOptions options) : DbContext(options)
{
    public static AuditWriter For(DbContext business, NpgsqlConnection connection) => business.AuditShape() == AuditTableShape.Collected
        ? new CollectedAuditWriter(new DbContextOptionsBuilder<CollectedAuditWriter>().UseNpgsql(connection).Options)
        : new BasicAuditWriter(new DbContextOptionsBuilder<BasicAuditWriter>().UseNpgsql(connection).Options);
}

// One type for each shape: EF Core caches a model by the type of its context.
internal sealed class BasicAuditWriter(DbContextOptions<BasicAuditWriter> options) : AuditWriter(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyMPCoreAudit(AuditTableShape.Basic);
}

internal sealed class CollectedAuditWriter(DbContextOptions<CollectedAuditWriter> options) : AuditWriter(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ApplyMPCoreAudit(AuditTableShape.Collected);
}

/// <summary>Records business actions with the current actor and correlation.</summary>
public sealed class BusinessAuditRecorder : IBusinessAuditRecorder
{
    private readonly IAuditSink _sink;
    private readonly IAuditContext _context;
    private readonly TimeProvider _clock;

    /// <summary>Creates the recorder.</summary>
    public BusinessAuditRecorder(IAuditSink sink, IAuditContext context, TimeProvider clock)
    {
        _sink = sink;
        _context = context;
        _clock = clock;
    }

    /// <inheritdoc />
    public ValueTask RecordAsync(string module, string action, string? entityType = null, string? entityId = null,
        IReadOnlyDictionary<string, string>? metadata = null, CancellationToken cancellationToken = default) =>
        _sink.AppendAsync(Entry(module, action, AuditOutcome.Succeeded, null, null, entityType, entityId, metadata), cancellationToken);

    /// <inheritdoc />
    public ValueTask RecordAttemptAsync(string module, string action, AuditOutcome outcome, AuditFailure? failure = null,
        string? reason = null, string? entityType = null, string? entityId = null,
        IReadOnlyDictionary<string, string>? metadata = null, CancellationToken cancellationToken = default)
    {
        if (outcome == AuditOutcome.Succeeded)
        {
            throw new ArgumentException("Use RecordAsync for successful actions; attempts are rejected or failed.", nameof(outcome));
        }

        return _sink.AppendDetachedAsync(Entry(module, action, outcome, failure, reason, entityType, entityId, metadata), cancellationToken);
    }

    private AuditEntry Entry(string module, string action, AuditOutcome outcome, AuditFailure? failure, string? reason,
        string? entityType, string? entityId, IReadOnlyDictionary<string, string>? metadata) => new()
    {
        OccurredAtUtc = _clock.GetUtcNow(),
        Actor = _context.Actor,
        TenantId = _context.TenantId,
        Module = module,
        Category = AuditCategory.BusinessAction,
        EntityType = entityType,
        EntityId = entityId,
        Action = action,
        Outcome = outcome,
        Failure = failure,
        Reason = reason,
        CorrelationId = _context.CorrelationId,
        OperationId = _context.OperationId,
        Metadata = metadata ?? new Dictionary<string, string>(),
    };
}

/// <summary>Records audited reads, each committed on a connection of its own before the call returns.</summary>
public sealed class AuditReadRecorder : IAuditReadRecorder
{
    private readonly IAuditSink _sink;
    private readonly IAuditContext _context;
    private readonly TimeProvider _clock;

    /// <summary>Creates the recorder.</summary>
    public AuditReadRecorder(IAuditSink sink, IAuditContext context, TimeProvider clock)
    {
        _sink = sink;
        _context = context;
        _clock = clock;
    }

    /// <inheritdoc />
    public ValueTask RecordReadAsync(string module, string action, string? entityType = null, string? entityId = null,
        IReadOnlyDictionary<string, string>? metadata = null, CancellationToken cancellationToken = default) =>
        _sink.AppendDetachedAsync(Entry(module, action, entityType, entityId, AuditOutcome.Succeeded, null, metadata, null), cancellationToken);

    /// <inheritdoc />
    public async ValueTask<AuditReadAttempt> StartReadAsync(string module, string action, string? entityType = null, string? entityId = null,
        IReadOnlyDictionary<string, string>? metadata = null, CancellationToken cancellationToken = default)
    {
        var attempt = new AuditReadAttempt(Guid.CreateVersion7(), module, action, entityType, entityId);
        await _sink.AppendDetachedAsync(Entry(module, action, entityType, entityId, AuditOutcome.Started, null, metadata, attempt), cancellationToken).ConfigureAwait(false);
        return attempt;
    }

    /// <inheritdoc />
    public ValueTask CompleteReadAsync(AuditReadAttempt attempt, AuditOutcome outcome, AuditFailure? failure = null,
        IReadOnlyDictionary<string, string>? metadata = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(attempt);
        if (outcome == AuditOutcome.Started)
        {
            throw new ArgumentException("A completed read has an outcome: succeeded, rejected or failed.", nameof(outcome));
        }

        return _sink.AppendDetachedAsync(Entry(attempt.Module, attempt.Action, attempt.EntityType, attempt.EntityId, outcome, failure, metadata, attempt), cancellationToken);
    }

    private AuditEntry Entry(string module, string action, string? entityType, string? entityId, AuditOutcome outcome,
        AuditFailure? failure, IReadOnlyDictionary<string, string>? metadata, AuditReadAttempt? attempt)
    {
        var context = metadata is null ? [] : new Dictionary<string, string>(metadata);
        if (attempt is not null)
        {
            context[AuditReadAttempt.MetadataKey] = attempt.AttemptId.ToString();
        }

        return new AuditEntry
        {
            OccurredAtUtc = _clock.GetUtcNow(),
            Actor = _context.Actor,
            TenantId = _context.TenantId,
            Module = module,
            Category = AuditCategory.Read,
            EntityType = entityType,
            EntityId = entityId,
            Action = action,
            Outcome = outcome,
            Failure = failure,
            CorrelationId = _context.CorrelationId,
            OperationId = _context.OperationId,
            Metadata = context,
        };
    }
}

/// <summary>Paged, filtered reads. Page size is capped at <see cref="MaxPageSize"/>.</summary>
public sealed class EntityFrameworkAuditQuery<TContext> : IAuditQuery where TContext : DbContext
{
    /// <summary>Largest page size served.</summary>
    public const int MaxPageSize = 500;
    private readonly TContext _context;

    /// <summary>Creates the query.</summary>
    public EntityFrameworkAuditQuery(TContext context) => _context = context;

    /// <inheritdoc />
    public async Task<AuditPage> QueryAsync(AuditQueryFilter filter, AuditPageRequest page, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filter);
        ArgumentNullException.ThrowIfNull(page);
        var number = Math.Max(1, page.Page);
        var size = Math.Clamp(page.Size, 1, MaxPageSize);

        IQueryable<AuditRecord> query = _context.Set<AuditRecord>().AsNoTracking();
        if (filter.Module is not null) query = query.Where(r => r.Module == filter.Module);
        if (filter.EntityType is not null) query = query.Where(r => r.EntityType == filter.EntityType);
        if (filter.EntityId is not null) query = query.Where(r => r.EntityId == filter.EntityId);
        if (filter.ActorSubjectId is not null) query = query.Where(r => r.ActorSubjectId == filter.ActorSubjectId);
        if (filter.CorrelationId is not null) query = query.Where(r => r.CorrelationId == filter.CorrelationId);
        if (filter.Category is { } category) query = query.Where(r => r.Category == (int)category);
        if (filter.Outcome is { } outcome) query = query.Where(r => r.Outcome == (int)outcome);
        if (filter.FromUtc is { } from) query = query.Where(r => r.OccurredAtUtc >= from);
        if (filter.ToUtc is { } to) query = query.Where(r => r.OccurredAtUtc < to);

        var total = await query.LongCountAsync(cancellationToken).ConfigureAwait(false);
        var items = await query
            .OrderByDescending(r => r.OccurredAtUtc).ThenByDescending(r => r.Id)
            .Skip((number - 1) * size).Take(size)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        return new AuditPage(items.Select(r => r.ToEntry()).ToList(), number, size, total);
    }
}

/// <summary>Correlation from the current <see cref="Activity"/>; nothing else is trusted for it.</summary>
internal static class AuditCorrelation
{
    public static string? Current => Activity.Current?.TraceId.ToString();
    public static string? Operation => Activity.Current?.SpanId.ToString();
}

/// <summary>Registration for business audit on an EF Core context.</summary>
public static class AuditServiceCollectionExtensions
{
    /// <summary>
    /// Registers business audit for <typeparamref name="TContext"/>. The context must call
    /// <see cref="AuditModelBuilderExtensions.ApplyMPCoreAudit(ModelBuilder)"/> and be registered with
    /// <c>UseMPCoreAudit</c> on its options so the interceptor runs.
    /// </summary>
    public static IServiceCollection AddMPCoreAudit<TContext>(this IServiceCollection services, Action<AuditPolicy> configurePolicy)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(configurePolicy);
        return services.AddAudit<TContext>(configurePolicy, null);
    }

    /// <summary>
    /// Registers business audit whose records can be collected into one audit log with those of other services:
    /// see <see cref="AuditCaptureOptions"/>. The context must map the table with
    /// <see cref="AuditTableShape.Collected"/>. Throws, and so stops the host from starting, when the options are
    /// incomplete or disagree with the audit list.
    /// </summary>
    public static IServiceCollection AddMPCoreAudit<TContext>(this IServiceCollection services, Action<AuditPolicy> configurePolicy,
        Action<AuditCaptureOptions> configureCapture)
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(configurePolicy);
        ArgumentNullException.ThrowIfNull(configureCapture);
        var capture = new AuditCaptureOptions();
        configureCapture(capture);
        return services.AddAudit<TContext>(configurePolicy, capture);
    }

    private static IServiceCollection AddAudit<TContext>(this IServiceCollection services, Action<AuditPolicy> configurePolicy, AuditCaptureOptions? capture)
        where TContext : DbContext
    {
        var policy = new AuditPolicy();
        configurePolicy(policy);
        capture?.Validate(policy);

        services.AddSingleton(policy);
        services.TryAddTimeProvider();
        // The audit context and the interceptor are singletons. The interceptor is attached to the context's
        // options, and Wolverine's EF Core integration makes those options a process-wide singleton so it can
        // generate handler code without service location; a scoped interceptor could not be resolved there.
        // Both read the actor and the tenant at the moment of each save, from accessors that are ambient.
        services.AddSingleton<IAuditContext, CurrentActorAuditContext>();
        services.AddSingleton(provider => new AuditEnrichment(policy, capture, provider.GetService<IAuditAccessAttributeResolver>(), provider.GetService<IAuditCapacity>()));
        services.AddSingleton<AuditSaveChangesInterceptor>();
        services.AddScoped<IAuditSink, CompletingAuditSink<TContext>>();
        services.AddScoped<IBusinessAuditRecorder, BusinessAuditRecorder>();
        services.AddScoped<IAuditReadRecorder, AuditReadRecorder>();
        services.AddScoped<IAuditQuery, EntityFrameworkAuditQuery<TContext>>();
        if (capture is not null)
        {
            services.AddScoped<IAuditUnsentRecords, EntityFrameworkUnsentAuditRecords<TContext>>();
        }

        return services;
    }

    /// <summary>Attaches the audit interceptor to a context. Use from the options callback of <c>AddMPCorePostgreSql</c>.</summary>
    public static DbContextOptionsBuilder UseMPCoreAudit(this DbContextOptionsBuilder options, IServiceProvider provider)
    {
        ArgumentNullException.ThrowIfNull(provider);
        return options.AddInterceptors(provider.GetRequiredService<AuditSaveChangesInterceptor>());
    }

    private static void TryAddTimeProvider(this IServiceCollection services)
    {
        if (!services.Any(descriptor => descriptor.ServiceType == typeof(TimeProvider)))
        {
            services.AddSingleton(TimeProvider.System);
        }
    }
}
