using Microsoft.EntityFrameworkCore.Metadata;

namespace MPCore.Audit.EntityFrameworkCore;

/// <summary>Finds stored properties nobody has decided on. For a test of the product, so that a new column cannot slip past the audit.</summary>
public static class AuditCoverage
{
    /// <summary>
    /// The properties of the model that the audit list neither records nor declares not audited, as
    /// <c>Entity.Property</c>, and the entities it does not mention, as <c>Entity</c>. Empty when every stored
    /// property has a decision. Keys and version properties are recorded with every entry and need none. A shadow
    /// property is not reported, because an audit list selects properties of the class.
    /// </summary>
    public static IReadOnlyList<string> FindUndecided(IReadOnlyModel model, AuditPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(policy);
        var undecided = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var entity in model.GetEntityTypes())
        {
            var type = entity.ClrType;
            if (type == typeof(AuditRecord) || policy.NotAuditedEntities.Contains(type))
            {
                continue;
            }

            if (policy.Find(type) is not { } decided)
            {
                undecided.Add(type.Name);
                continue;
            }

            foreach (var property in entity.GetProperties())
            {
                if (!property.IsShadowProperty() && !property.IsPrimaryKey() && property.Name != decided.VersionProperty
                    && !decided.Properties.ContainsKey(property.Name) && !decided.NotAuditedProperties.Contains(property.Name))
                {
                    undecided.Add($"{type.Name}.{property.Name}");
                }
            }
        }

        return [.. undecided];
    }
}
