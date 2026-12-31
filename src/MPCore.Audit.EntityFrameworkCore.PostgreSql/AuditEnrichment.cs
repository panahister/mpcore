using Microsoft.EntityFrameworkCore;

namespace MPCore.Audit.EntityFrameworkCore;

/// <summary>
/// Completes an entry with its identity, scope, retention class and access attributes when the host registered
/// <see cref="AuditCaptureOptions"/>, and checks its action against the product's catalogue. Created by
/// <c>AddMPCoreAudit</c>.
/// </summary>
/// <remarks>Public because it is in the dependency graph of every handler that records a business action (ADR-011 §7).</remarks>
public sealed class AuditEnrichment
{
    private readonly AuditPolicy _policy;
    private readonly AuditCaptureOptions? _options;
    private readonly IAuditAccessAttributeResolver? _attributes;
    private readonly IAuditCapacity? _capacity;

    internal AuditEnrichment(AuditPolicy policy, AuditCaptureOptions? options, IAuditAccessAttributeResolver? attributes, IAuditCapacity? capacity)
    {
        _policy = policy;
        _options = options;
        _attributes = attributes;
        _capacity = capacity;
    }

    internal bool Collected => _options is not null;

    /// <summary>Whether not even a gap record may be written.</summary>
    internal bool Exhausted => Collected && _capacity?.Current == AuditCapacity.Exhausted;

    /// <summary>The options and the table go together: one without the other would lose fields in silence.</summary>
    internal void RequireShape(DbContext context)
    {
        var shape = context.AuditShape();
        if (shape is not null && shape != (Collected ? AuditTableShape.Collected : AuditTableShape.Basic))
        {
            throw new InvalidOperationException(Collected
                ? $"AddMPCoreAudit was given AuditCaptureOptions, and {context.GetType().Name} maps the basic audit table. Call ApplyMPCoreAudit(AuditTableShape.Collected) in OnModelCreating and add a migration."
                : $"{context.GetType().Name} maps the collected audit table, and AddMPCoreAudit was given no AuditCaptureOptions. Pass them, or call ApplyMPCoreAudit() without a shape.");
        }
    }

    internal AuditEntry Complete(AuditEntry entry, object? entity, AuditEntityPolicy? policy)
    {
        if (entry.Category is AuditCategory.BusinessAction or AuditCategory.Read
            && _policy.ActionCatalogue.Count > 0 && !_policy.ActionCatalogue.Contains(entry.Action))
        {
            throw new InvalidOperationException($"'{entry.Action}' is not in the action catalogue. Declare it with AuditPolicy.Actions, or correct the name.");
        }

        if (_options is null)
        {
            return entry;
        }

        if (entry.Category != AuditCategory.CaptureGap && _capacity is not null && _capacity.Current != AuditCapacity.Available)
        {
            throw new AuditCapacityExceededException();
        }

        entry = Scoped(entry) with
        {
            EventId = entry.EventId ?? Guid.CreateVersion7(),
            RetentionClass = entry.RetentionClass ?? policy?.RetentionClass ?? _options.DefaultRetentionClass,
        };

        // A gap record is what remains when capture failed, and the resolver may be what failed.
        return _attributes is null || entry.Category == AuditCategory.CaptureGap
            ? entry
            : entry with { AccessAttributes = _attributes.Resolve(entry, entity) };
    }

    /// <summary>Sets the scope, or throws when the entry has no tenant and no platform scope is open.</summary>
    internal AuditEntry Scoped(AuditEntry entry)
    {
        if (AuditPlatformScope.IsActive)
        {
            return entry with { Scope = AuditScopeKind.Platform, TenantId = null };
        }

        var tenant = string.IsNullOrWhiteSpace(entry.TenantId) ? _options!.DefaultTenantId : entry.TenantId;
        return string.IsNullOrWhiteSpace(tenant)
            ? throw new InvalidOperationException(
                "The audit record has no tenant. Set AuditCaptureOptions.DefaultTenantId in a single-tenant product, or open an AuditPlatformScope around work that belongs to no tenant.")
            : entry with { Scope = AuditScopeKind.Tenant, TenantId = tenant };
    }
}
