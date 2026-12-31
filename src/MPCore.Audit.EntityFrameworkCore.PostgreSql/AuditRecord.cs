using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace MPCore.Audit.EntityFrameworkCore;

/// <summary>The stored shape of an <see cref="AuditEntry"/>. Append-only: no update or delete path is exposed.</summary>
public sealed class AuditRecord
{
    /// <summary>Surrogate key; ordering within one instant.</summary>
    public long Id { get; set; }
    /// <summary>Stored form of <see cref="AuditEntry"/> OccurredAtUtc.</summary>
    public DateTimeOffset OccurredAtUtc { get; set; }
    /// <summary>Stored form of <see cref="AuditEntry"/> Actor.Kind.</summary>
    public int ActorKind { get; set; }
    /// <summary>Stored form of <see cref="AuditEntry"/> Actor.SubjectId.</summary>
    public string? ActorSubjectId { get; set; }
    /// <summary>Stored form of <see cref="AuditEntry"/> Actor.ClientId.</summary>
    public string? ActorClientId { get; set; }
    /// <summary>Stored form of <see cref="AuditEntry"/> Actor.UserName.</summary>
    public string? ActorUserName { get; set; }
    /// <summary>Stored form of <see cref="AuditEntry"/> TenantId.</summary>
    public string? TenantId { get; set; }
    /// <summary>Stored form of <see cref="AuditEntry"/> Module.</summary>
    public string Module { get; set; } = string.Empty;
    /// <summary>Stored form of <see cref="AuditEntry"/> Category.</summary>
    public int Category { get; set; }
    /// <summary>Stored form of <see cref="AuditEntry"/> EntityType.</summary>
    public string? EntityType { get; set; }
    /// <summary>Stored form of <see cref="AuditEntry"/> EntityId.</summary>
    public string? EntityId { get; set; }
    /// <summary>Stored form of <see cref="AuditEntry"/> Action.</summary>
    public string Action { get; set; } = string.Empty;
    /// <summary>Stored form of <see cref="AuditEntry"/> Outcome.</summary>
    public int Outcome { get; set; }
    /// <summary>Stored form of <see cref="AuditEntry"/> Failure.Domain.</summary>
    public string? FailureDomain { get; set; }
    /// <summary>Stored form of <see cref="AuditEntry"/> Failure.Code.</summary>
    public string? FailureCode { get; set; }
    /// <summary>Stored form of <see cref="AuditEntry"/> Reason.</summary>
    public string? Reason { get; set; }
    /// <summary>Stored form of <see cref="AuditEntry"/> CorrelationId.</summary>
    public string? CorrelationId { get; set; }
    /// <summary>Stored form of <see cref="AuditEntry"/> OperationId.</summary>
    public string? OperationId { get; set; }
    /// <summary>Changes, as JSON.</summary>
    public string Changes { get; set; } = "[]";
    /// <summary>Metadata, as JSON.</summary>
    public string Metadata { get; set; } = "{}";
    /// <summary>Stored form of <see cref="AuditEntry"/> EventId. Mapped in <see cref="AuditTableShape.Collected"/> only, like every member below.</summary>
    public Guid EventId { get; set; }
    /// <summary>Stored form of <see cref="AuditEntry"/> Scope.</summary>
    public int? Scope { get; set; }
    /// <summary>Stored form of <see cref="AuditEntry"/> RetentionClass.</summary>
    public string? RetentionClass { get; set; }
    /// <summary>Access attributes, as JSON.</summary>
    public string AccessAttributes { get; set; } = "{}";
    /// <summary>Stored form of <see cref="AuditEntry"/> RecordVersion.</summary>
    public long? RecordVersion { get; set; }
    /// <summary>Stored form of <see cref="AuditEntry"/> Position.</summary>
    public int? Position { get; set; }
    /// <summary>When the record was handed over by <see cref="IAuditUnsentRecords"/>. Null until then.</summary>
    public DateTimeOffset? SentAtUtc { get; set; }

    internal static AuditRecord From(AuditEntry entry) => new()
    {
        OccurredAtUtc = entry.OccurredAtUtc,
        ActorKind = (int)entry.Actor.Kind,
        ActorSubjectId = entry.Actor.SubjectId,
        ActorClientId = entry.Actor.ClientId,
        ActorUserName = entry.Actor.UserName,
        TenantId = entry.TenantId,
        Module = entry.Module,
        Category = (int)entry.Category,
        EntityType = entry.EntityType,
        EntityId = entry.EntityId,
        Action = entry.Action,
        Outcome = (int)entry.Outcome,
        FailureDomain = entry.Failure?.Domain,
        FailureCode = entry.Failure?.Code,
        Reason = entry.Reason,
        CorrelationId = entry.CorrelationId,
        OperationId = entry.OperationId,
        Changes = JsonSerializer.Serialize(entry.Changes, AuditJson.Options),
        Metadata = JsonSerializer.Serialize(entry.Metadata, AuditJson.Options),
        EventId = entry.EventId ?? Guid.Empty,
        Scope = (int?)entry.Scope,
        RetentionClass = entry.RetentionClass,
        AccessAttributes = JsonSerializer.Serialize(entry.AccessAttributes, AuditJson.Options),
        RecordVersion = entry.RecordVersion,
        Position = entry.Position,
    };

    internal AuditEntry ToEntry() => new()
    {
        OccurredAtUtc = OccurredAtUtc,
        Actor = new AuditActor((AuditActorKind)ActorKind, ActorSubjectId, ActorClientId, ActorUserName),
        TenantId = TenantId,
        Module = Module,
        Category = (AuditCategory)Category,
        EntityType = EntityType,
        EntityId = EntityId,
        Action = Action,
        Outcome = (AuditOutcome)Outcome,
        Failure = FailureDomain is null || FailureCode is null ? null : new AuditFailure(FailureDomain, FailureCode),
        Reason = Reason,
        CorrelationId = CorrelationId,
        OperationId = OperationId,
        Changes = JsonSerializer.Deserialize<List<AuditFieldChange>>(Changes, AuditJson.Options) ?? [],
        Metadata = JsonSerializer.Deserialize<Dictionary<string, string>>(Metadata, AuditJson.Options) ?? [],
        EventId = EventId == Guid.Empty ? null : EventId,
        Scope = (AuditScopeKind?)Scope,
        RetentionClass = RetentionClass,
        AccessAttributes = JsonSerializer.Deserialize<Dictionary<string, string?>>(AccessAttributes, AuditJson.Options) ?? [],
        RecordVersion = RecordVersion,
        Position = Position,
    };
}

internal static class AuditJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
}

/// <summary>Which columns the audit table has.</summary>
public enum AuditTableShape
{
    /// <summary>The table of MP Core 1.0. For a host that keeps its audit records to itself.</summary>
    Basic = 0,

    /// <summary>
    /// Adds identity, scope, retention class, access attributes, version, position and a sent mark. Goes with
    /// <see cref="AuditCaptureOptions"/>: each requires the other. An existing table needs a migration.
    /// </summary>
    Collected = 1,
}

/// <summary>Model configuration for the audit table. Schema <c>audit</c>, table <c>entries</c>.</summary>
public static class AuditModelBuilderExtensions
{
    /// <summary>Database schema of the audit table.</summary>
    public const string Schema = "audit";
    /// <summary>Name of the audit table.</summary>
    public const string Table = "entries";

    /// <summary>
    /// Adds the audit table to the model. Call from <c>OnModelCreating</c> of the context that owns
    /// the audited entities, so that entries share the context's transaction.
    /// </summary>
    public static ModelBuilder ApplyMPCoreAudit(this ModelBuilder modelBuilder) =>
        modelBuilder.ApplyMPCoreAudit(AuditTableShape.Basic);

    /// <summary>Adds the audit table to the model, in the given shape.</summary>
    /// <param name="modelBuilder">The model of the context that owns the audited entities.</param>
    /// <param name="shape">Which columns the table has.</param>
    public static ModelBuilder ApplyMPCoreAudit(this ModelBuilder modelBuilder, AuditTableShape shape)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.Entity<AuditRecord>(entity =>
        {
            Configure(entity);
            if (shape == AuditTableShape.Collected)
            {
                ConfigureCollected(entity);
            }
            else
            {
                entity.Ignore(record => record.EventId);
                entity.Ignore(record => record.Scope);
                entity.Ignore(record => record.RetentionClass);
                entity.Ignore(record => record.AccessAttributes);
                entity.Ignore(record => record.RecordVersion);
                entity.Ignore(record => record.Position);
                entity.Ignore(record => record.SentAtUtc);
            }
        });
        return modelBuilder;
    }

    /// <summary>The shape a context maps, or null when it maps no audit table.</summary>
    internal static AuditTableShape? AuditShape(this DbContext context) =>
        context.Model.FindEntityType(typeof(AuditRecord)) is not { } entity ? null
        : entity.FindProperty(nameof(AuditRecord.EventId)) is null ? AuditTableShape.Basic : AuditTableShape.Collected;

    // The columns that rows written before the migration cannot have are nullable: null says "not known", and an
    // old row never passes for a platform event. Those rows still get an identity, from the database.
    private static void ConfigureCollected(EntityTypeBuilder<AuditRecord> entity)
    {
        entity.Property(record => record.EventId).HasDefaultValueSql("gen_random_uuid()").IsRequired();
        entity.Property(record => record.RetentionClass).HasMaxLength(64);
        entity.Property(record => record.AccessAttributes).HasColumnType("jsonb").HasDefaultValueSql("'{}'::jsonb").IsRequired();
        entity.HasIndex(record => record.EventId).IsUnique();
        // Holds the unsent records only, so that finding them costs the same however long the table grows.
        entity.HasIndex(record => record.Id, "IX_entries_unsent").HasFilter(EntityFrameworkUnsentAuditRecords.Unsent);
    }

    private static void Configure(EntityTypeBuilder<AuditRecord> entity)
    {
        entity.ToTable(Table, Schema);
        entity.HasKey(record => record.Id);
        entity.Property(record => record.Id).ValueGeneratedOnAdd();
        entity.Property(record => record.Module).HasMaxLength(128).IsRequired();
        entity.Property(record => record.Action).HasMaxLength(128).IsRequired();
        entity.Property(record => record.EntityType).HasMaxLength(256);
        entity.Property(record => record.EntityId).HasMaxLength(128);
        entity.Property(record => record.ActorSubjectId).HasMaxLength(256);
        entity.Property(record => record.ActorClientId).HasMaxLength(256);
        entity.Property(record => record.ActorUserName).HasMaxLength(256);
        entity.Property(record => record.TenantId).HasMaxLength(128);
        entity.Property(record => record.FailureDomain).HasMaxLength(128);
        entity.Property(record => record.FailureCode).HasMaxLength(128);
        entity.Property(record => record.Reason).HasMaxLength(1024);
        entity.Property(record => record.CorrelationId).HasMaxLength(128);
        entity.Property(record => record.OperationId).HasMaxLength(128);
        entity.Property(record => record.Changes).HasColumnType("jsonb").IsRequired();
        entity.Property(record => record.Metadata).HasColumnType("jsonb").IsRequired();
        entity.HasIndex(record => record.OccurredAtUtc);
        entity.HasIndex(record => new { record.EntityType, record.EntityId });
        entity.HasIndex(record => record.ActorSubjectId);
        entity.HasIndex(record => record.CorrelationId);
    }
}
