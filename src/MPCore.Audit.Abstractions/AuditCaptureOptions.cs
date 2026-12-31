namespace MPCore.Audit;

/// <summary>
/// What a host must decide before its records can be collected into one audit log with those of other services.
/// Registering these options makes every record carry an identity, a scope, a retention class and its access
/// attributes, and makes fail-open entities leave a gap record. A host that registers none keeps the behaviour
/// and the table it had.
/// </summary>
public sealed class AuditCaptureOptions
{
    /// <summary>
    /// Tenant recorded when the operation names none. Set it in a single-tenant product. Leave it null in a
    /// multi-tenant one, where a record without a tenant is then refused outside an <see cref="AuditPlatformScope"/>.
    /// </summary>
    public string? DefaultTenantId { get; set; }

    /// <summary>Retention class of a record whose entity names none. Required.</summary>
    public string? DefaultRetentionClass { get; set; }

    /// <summary>
    /// Entity type names approved to be fail-open. Must be exactly the entities the audit list declares fail-open:
    /// one side alone stops the host from starting.
    /// </summary>
    public ISet<string> FailOpenAllowed { get; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Entity type names that may never be fail-open, such as users, roles and payments.</summary>
    public ISet<string> AlwaysClosed { get; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>Throws when the options are incomplete or disagree with the audit list.</summary>
    internal void Validate(AuditPolicy policy)
    {
        var problems = new List<string>();
        if (string.IsNullOrWhiteSpace(DefaultRetentionClass))
        {
            problems.Add($"{nameof(DefaultRetentionClass)} is not set");
        }

        var declared = policy.Entities.Values.Where(entity => !entity.Required).Select(entity => entity.EntityType.Name).ToHashSet(StringComparer.Ordinal);
        problems.AddRange(declared.Where(name => AlwaysClosed.Contains(name)).Select(name => $"{name} is fail-open in the audit list and listed in {nameof(AlwaysClosed)}"));
        problems.AddRange(declared.Where(name => !FailOpenAllowed.Contains(name)).Select(name => $"{name} is fail-open in the audit list and not approved in {nameof(FailOpenAllowed)}"));
        problems.AddRange(FailOpenAllowed.Where(name => !declared.Contains(name)).Select(name => $"{name} is approved in {nameof(FailOpenAllowed)} and not fail-open in the audit list"));
        if (problems.Count > 0)
        {
            throw new InvalidOperationException("The audit configuration is refused: " + string.Join("; ", problems.Order(StringComparer.Ordinal)) + ".");
        }
    }
}
