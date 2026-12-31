using System.Data.Common;

namespace MPCore.Audit;

/// <summary>Where audit entries go. Implemented by a provider package.</summary>
public interface IAuditSink
{
    /// <summary>
    /// Records an entry inside the caller's current unit of work, so it commits — or rolls back —
    /// with the business change it describes. A rolled-back change leaves no record of success.
    /// </summary>
    ValueTask AppendAsync(AuditEntry entry, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records an entry outside any business transaction. For rejected or failed attempts, whose
    /// record must survive precisely because the business change did not happen.
    /// </summary>
    ValueTask AppendDetachedAsync(AuditEntry entry, CancellationToken cancellationToken = default);
}

/// <summary>Records business actions and their outcomes. Entity changes are captured by the persistence provider without calling this.</summary>
public interface IBusinessAuditRecorder
{
    /// <summary>A successful action, recorded within the ambient unit of work.</summary>
    ValueTask RecordAsync(string module, string action, string? entityType = null, string? entityId = null,
        IReadOnlyDictionary<string, string>? metadata = null, CancellationToken cancellationToken = default);

    /// <summary>A rejected or failed attempt, recorded detached from the business transaction.</summary>
    ValueTask RecordAttemptAsync(string module, string action, AuditOutcome outcome, AuditFailure? failure = null,
        string? reason = null, string? entityType = null, string? entityId = null,
        IReadOnlyDictionary<string, string>? metadata = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// Records reads that are themselves audited. A record is committed before the call returns, and a failure to
/// write it reaches the caller: await the record first and return the data after it, so that no data leaves
/// without its record.
/// </summary>
public interface IAuditReadRecorder
{
    /// <summary>One completed read, such as opening a record that holds personal data.</summary>
    ValueTask RecordReadAsync(string module, string action, string? entityType = null, string? entityId = null,
        IReadOnlyDictionary<string, string>? metadata = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// The start of a long read, such as an export. Returns the attempt, to pass to <see cref="CompleteReadAsync"/>.
    /// </summary>
    ValueTask<AuditReadAttempt> StartReadAsync(string module, string action, string? entityType = null, string? entityId = null,
        IReadOnlyDictionary<string, string>? metadata = null, CancellationToken cancellationToken = default);

    /// <summary>The end of a read begun with <see cref="StartReadAsync"/>, linked to it by the attempt id.</summary>
    ValueTask CompleteReadAsync(AuditReadAttempt attempt, AuditOutcome outcome, AuditFailure? failure = null,
        IReadOnlyDictionary<string, string>? metadata = null, CancellationToken cancellationToken = default);
}

/// <summary>A read that has started. Both of its records carry <see cref="AttemptId"/> in their metadata, under <see cref="MetadataKey"/>.</summary>
public sealed record AuditReadAttempt(Guid AttemptId, string Module, string Action, string? EntityType, string? EntityId)
{
    /// <summary>The metadata key that links the start of an attempt with its outcome.</summary>
    public const string MetadataKey = "attemptId";
}

/// <summary>
/// Supplies the access dimensions of a record, such as a city or a business unit, which only the product knows.
/// Implemented by the product and registered as a singleton. A failure is a capture failure.
/// </summary>
public interface IAuditAccessAttributeResolver
{
    /// <summary>The dimensions of one record.</summary>
    /// <param name="entry">The record, complete but for its access attributes.</param>
    /// <param name="entity">The changed entity, or null for an action or a read.</param>
    IReadOnlyDictionary<string, string?> Resolve(AuditEntry entry, object? entity);
}

/// <summary>
/// Marks a stretch of code whose audit records belong to the platform and to no tenant. Flows with the async
/// context and ends with the scope. Without it, a record with no tenant is refused: a tenant that is missing
/// by mistake must never look like a platform event.
/// </summary>
public static class AuditPlatformScope
{
    private static readonly AsyncLocal<bool> Ambient = new();

    /// <summary>Whether a scope is open.</summary>
    public static bool IsActive => Ambient.Value;

    /// <summary>Opens a scope. Dispose to leave it.</summary>
    public static IDisposable Enter()
    {
        var previous = Ambient.Value;
        Ambient.Value = true;
        return new Exit(previous);
    }

    private sealed class Exit(bool previous) : IDisposable
    {
        public void Dispose() => Ambient.Value = previous;
    }
}

/// <summary>
/// Committed records that have not left the service yet, for a relay that sends them to the audit log of the
/// product. Registered for a host that uses <see cref="AuditCaptureOptions"/>.
/// </summary>
public interface IAuditUnsentRecords
{
    /// <summary>
    /// Takes up to <paramref name="maxRecords"/> unsent records, oldest first, gives them to
    /// <paramref name="handOver"/> and marks them sent, all in one transaction on a connection of its own. When
    /// <paramref name="handOver"/> throws, nothing is marked. Replicas may call it at the same time: no record is
    /// given to two of them. A record written before the host adopted <see cref="AuditCaptureOptions"/> has no
    /// scope and is never taken.
    /// </summary>
    /// <param name="maxRecords">The largest number of records to take. At least one.</param>
    /// <param name="handOver">
    /// Stores the outgoing messages with the transaction it is given, so that a mark and its message commit
    /// together. It must not commit, and must not send anything itself. Not called when nothing is unsent.
    /// </param>
    /// <param name="cancellationToken">Cancels the call; nothing is then marked.</param>
    /// <returns>How many records were marked. The transaction has committed when this returns.</returns>
    Task<int> HandOverAsync(int maxRecords, Func<IReadOnlyList<AuditEntry>, DbTransaction, CancellationToken, Task> handOver,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Says whether there is room for more records. Registered as a singleton by whoever sends the records away and so
/// knows how many are waiting, for a host that uses <see cref="AuditCaptureOptions"/>. Without one there is always room.
/// </summary>
/// <remarks>It is asked for each record, on the path of every save: answer from memory, and do not throw.</remarks>
public interface IAuditCapacity
{
    /// <summary>What may be recorded at this moment.</summary>
    AuditCapacity Current { get; }
}

/// <summary>What may be recorded.</summary>
public enum AuditCapacity
{
    /// <summary>Every record.</summary>
    Available = 0,

    /// <summary>
    /// Gap records only. A change that needs its record is refused with <see cref="AuditCapacityExceededException"/>,
    /// and so are actions, attempts and reads. A change of a fail-open entity proceeds and leaves a gap record.
    /// </summary>
    GapRecordsOnly = 1,

    /// <summary>Nothing. A change of a fail-open entity proceeds, and its lost gap record is only counted.</summary>
    Exhausted = 2,
}

/// <summary>
/// An audit record was refused because too many are waiting to be sent, so what needed it did not happen. It can be
/// tried again later. A host may answer it as "temporarily unavailable".
/// </summary>
public sealed class AuditCapacityExceededException : InvalidOperationException
{
    /// <summary>Creates the exception.</summary>
    public AuditCapacityExceededException()
        : base("There is no room for another audit record: too many are waiting to be sent to the audit log. What needs a record is refused until fewer are waiting.")
    {
    }
}

/// <summary>Filter for reading the trail. Every member is optional; the page is never unbounded.</summary>
public sealed record AuditQueryFilter
{
    /// <summary>Match on module.</summary>
    public string? Module { get; init; }
    /// <summary>Match on entity type name.</summary>
    public string? EntityType { get; init; }
    /// <summary>Match on entity identifier.</summary>
    public string? EntityId { get; init; }
    /// <summary>Match on actor subject.</summary>
    public string? ActorSubjectId { get; init; }
    /// <summary>Match on correlation identifier.</summary>
    public string? CorrelationId { get; init; }
    /// <summary>Match on category.</summary>
    public AuditCategory? Category { get; init; }
    /// <summary>Match on outcome.</summary>
    public AuditOutcome? Outcome { get; init; }
    /// <summary>Inclusive lower bound on occurrence time.</summary>
    public DateTimeOffset? FromUtc { get; init; }
    /// <summary>Exclusive upper bound on occurrence time.</summary>
    public DateTimeOffset? ToUtc { get; init; }
}

/// <summary>Keyset-free page request. Size is capped by the provider.</summary>
public sealed record AuditPageRequest(int Page = 1, int Size = 50);

/// <summary>One page of results.</summary>
/// <param name="Items">Entries, newest first.</param>
/// <param name="Page">Page number served.</param>
/// <param name="Size">Page size applied.</param>
/// <param name="Total">Total entries matching the filter.</param>
public sealed record AuditPage(IReadOnlyList<AuditEntry> Items, int Page, int Size, long Total);

/// <summary>
/// Read access to the trail. Authorization for who may read it is the application's decision; no
/// endpoint is generated for this port.
/// </summary>
public interface IAuditQuery
{
    /// <summary>Returns one page of entries matching the filter, newest first.</summary>
    Task<AuditPage> QueryAsync(AuditQueryFilter filter, AuditPageRequest page, CancellationToken cancellationToken = default);
}

/// <summary>Resolves the actor and correlation for the current operation. Implemented by the host integration.</summary>
public interface IAuditContext
{
    /// <summary>The current actor.</summary>
    AuditActor Actor { get; }
    /// <summary>The current tenant, when modelled.</summary>
    string? TenantId { get; }
    /// <summary>The current trace identifier.</summary>
    string? CorrelationId { get; }
    /// <summary>The current span identifier.</summary>
    string? OperationId { get; }
}
