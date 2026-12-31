using System.Linq.Expressions;

namespace MPCore.Audit;

/// <summary>How a captured value is reduced before it is stored.</summary>
public enum MaskStyle
{
    /// <summary>Replace the whole value with a fixed marker.</summary>
    Redact = 0,

    /// <summary>Keep the last four characters, redact the rest. For account and card style identifiers.</summary>
    KeepLastFour = 1,
}

/// <summary>What happens to a business change whose audit record cannot be captured.</summary>
public enum AuditFailurePolicy
{
    /// <summary>The change fails with it. The default.</summary>
    FailClosed = 0,

    /// <summary>
    /// The change goes on, and a gap record says that its detail is missing. A host that registers
    /// <see cref="AuditCaptureOptions"/> must also list the entity in <see cref="AuditCaptureOptions.FailOpenAllowed"/>.
    /// </summary>
    FailOpen = 1,
}

/// <summary>
/// Capture policy for one entity type. Default deny: a property is recorded only when it has been
/// allowlisted here. Some names can never be recorded at all, and some are recorded only masked.
/// </summary>
public sealed class AuditEntityPolicy
{
    private readonly Dictionary<string, MaskStyle?> _properties = new(StringComparer.Ordinal);
    private readonly HashSet<string> _notAudited = new(StringComparer.Ordinal);
    private readonly AuditMasking _masking;

    internal AuditEntityPolicy(Type entityType, string module, AuditMasking masking)
    {
        _masking = masking;
        EntityType = entityType;
        Module = module;
    }

    /// <summary>The audited entity type.</summary>
    public Type EntityType { get; }
    /// <summary>Module the entity belongs to.</summary>
    public string Module { get; }

    /// <summary>
    /// True by default: a failure to record the audit fails the operation. Set to false only for an
    /// entity whose history is informative rather than obligatory.
    /// </summary>
    public bool Required => FailurePolicy == AuditFailurePolicy.FailClosed;

    /// <summary>What a capture failure does to the change. Fail-closed unless the audit list says otherwise.</summary>
    public AuditFailurePolicy FailurePolicy { get; internal set; }

    /// <summary>Retention class of this entity's records, or null for the host's default.</summary>
    public string? RetentionClass { get; internal set; }

    /// <summary>Name of the property that holds the entity's version, or null when it has none.</summary>
    public string? VersionProperty { get; internal set; }

    /// <summary>Properties deliberately left out of the audit. Differs from a property nobody decided on.</summary>
    public IReadOnlySet<string> NotAuditedProperties => _notAudited;

    /// <summary>Allowlisted properties and how each is masked. Null means recorded verbatim.</summary>
    public IReadOnlyDictionary<string, MaskStyle?> Properties => _properties;

    internal void Include(string name, MaskStyle? mask)
    {
        if (_masking.IsHardExcluded(name))
        {
            // The builder refuses rather than silently dropping: a developer who allowlists a
            // password field should find out at startup, not by reading the audit table.
            throw new InvalidOperationException(
                $"'{name}' cannot be audited: credential-like properties are never recorded, masked or not.");
        }

        if (_notAudited.Contains(name))
        {
            throw new InvalidOperationException($"'{name}' of {EntityType.Name} is declared both audited and not audited.");
        }

        _properties[name] = mask ?? (_masking.RequiresMask(name) ? MaskStyle.Redact : null);
    }

    internal void Exclude(string name)
    {
        if (_properties.ContainsKey(name))
        {
            throw new InvalidOperationException($"'{name}' of {EntityType.Name} is declared both audited and not audited.");
        }

        _notAudited.Add(name);
    }
}

/// <summary>Fluent builder for one entity's policy.</summary>
public sealed class AuditEntityPolicyBuilder<TEntity>
{
    private readonly AuditEntityPolicy _policy;

    internal AuditEntityPolicyBuilder(AuditEntityPolicy policy) => _policy = policy;

    /// <summary>Record the property verbatim, unless its name is one that policy always masks.</summary>
    public AuditEntityPolicyBuilder<TEntity> Include(Expression<Func<TEntity, object?>> property)
    {
        _policy.Include(PropertyName(property), null);
        return this;
    }

    /// <summary>Record the property masked.</summary>
    public AuditEntityPolicyBuilder<TEntity> Mask(Expression<Func<TEntity, object?>> property, MaskStyle style = MaskStyle.Redact)
    {
        _policy.Include(PropertyName(property), style);
        return this;
    }

    /// <summary>Audit failures for this entity are logged, not raised. Use sparingly and deliberately.</summary>
    [Obsolete("Use FailurePolicy(AuditFailurePolicy.FailOpen), which means the same.")]
    public AuditEntityPolicyBuilder<TEntity> BestEffort() => FailurePolicy(AuditFailurePolicy.FailOpen);

    /// <summary>What a capture failure does to a change of this entity. Use fail-open sparingly and deliberately.</summary>
    public AuditEntityPolicyBuilder<TEntity> FailurePolicy(AuditFailurePolicy failurePolicy)
    {
        _policy.FailurePolicy = failurePolicy;
        return this;
    }

    /// <summary>Declares that the property is left out on purpose, so that a coverage check does not report it.</summary>
    public AuditEntityPolicyBuilder<TEntity> NotAudited(Expression<Func<TEntity, object?>> property)
    {
        _policy.Exclude(PropertyName(property));
        return this;
    }

    /// <summary>Retention class of this entity's records, instead of the host's default.</summary>
    public AuditEntityPolicyBuilder<TEntity> Retention(string retentionClass)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(retentionClass);
        _policy.RetentionClass = retentionClass;
        return this;
    }

    /// <summary>Names the property that holds the entity's version, which orders its history.</summary>
    public AuditEntityPolicyBuilder<TEntity> Version(Expression<Func<TEntity, long>> property)
    {
        ArgumentNullException.ThrowIfNull(property);
        _policy.VersionProperty = property.Body is MemberExpression member
            ? member.Member.Name
            : throw new ArgumentException("Expression must select a property.", nameof(property));
        return this;
    }

    private static string PropertyName(Expression<Func<TEntity, object?>> property)
    {
        var body = property.Body is UnaryExpression { NodeType: ExpressionType.Convert } unary ? unary.Operand : property.Body;
        return body is MemberExpression member
            ? member.Member.Name
            : throw new ArgumentException("Expression must select a property.", nameof(property));
    }
}

/// <summary>The complete capture policy of an application: which entities, which properties, which module.</summary>
public sealed class AuditPolicy
{
    private readonly Dictionary<Type, AuditEntityPolicy> _entities = [];
    private readonly HashSet<Type> _notAudited = [];
    private readonly HashSet<string> _actions = new(StringComparer.Ordinal);
    private AuditMasking _masking = AuditMasking.ByFragment;

    /// <summary>All entity policies, keyed by entity type.</summary>
    public IReadOnlyDictionary<Type, AuditEntityPolicy> Entities => _entities;

    /// <summary>Entity types deliberately left out of the audit.</summary>
    public IReadOnlySet<Type> NotAuditedEntities => _notAudited;

    /// <summary>The product's action names, or empty when it declares none and any name is accepted.</summary>
    public IReadOnlySet<string> ActionCatalogue => _actions;

    /// <summary>
    /// Matches the built-in lists of credential and personal words against whole words of a property name, and not
    /// against any fragment of it: <c>CompanyName</c> is no longer masked for the letters <c>pan</c>, and
    /// <c>ShippingAddress</c> no longer refused for <c>pin</c>. Call it before the first <see cref="Entity{TEntity}"/>.
    /// A name written as one word, such as <c>Homephone</c>, is no longer recognised: mask it explicitly, or add the word.
    /// </summary>
    /// <param name="additionalMaskedWords">Words of the product that are recorded only masked, such as <c>plate</c>.</param>
    public AuditPolicy MaskByWholeWords(params string[] additionalMaskedWords)
    {
        ArgumentNullException.ThrowIfNull(additionalMaskedWords);
        if (_entities.Count > 0)
        {
            throw new InvalidOperationException("Call MaskByWholeWords before the first entity is declared: a declared property has already been matched.");
        }

        _masking = AuditMasking.ByWholeWord(additionalMaskedWords);
        return this;
    }

    /// <summary>
    /// Declares the product's action names. Once any is declared, recording an action or a read under another name
    /// is refused, so that a misspelled name fails in a test and not in a search of the history.
    /// </summary>
    public AuditPolicy Actions(params string[] actions)
    {
        ArgumentNullException.ThrowIfNull(actions);
        foreach (var action in actions)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(action);
            _actions.Add(action);
        }

        return this;
    }

    /// <summary>Declares that an entity type is left out on purpose, so that a coverage check does not report it.</summary>
    public AuditPolicy NotAudited<TEntity>()
    {
        _notAudited.Add(typeof(TEntity));
        return this;
    }

    /// <summary>Declare an entity as audited. Nothing is captured for it until properties are included.</summary>
    public AuditEntityPolicyBuilder<TEntity> Entity<TEntity>(string module)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(module);
        if (!_entities.TryGetValue(typeof(TEntity), out var policy))
        {
            policy = new AuditEntityPolicy(typeof(TEntity), module, _masking);
            _entities[typeof(TEntity)] = policy;
        }

        return new AuditEntityPolicyBuilder<TEntity>(policy);
    }

    /// <summary>Finds the policy for a type or any of its base types.</summary>
    public AuditEntityPolicy? Find(Type entityType)
    {
        for (var type = entityType; type is not null; type = type.BaseType)
        {
            if (_entities.TryGetValue(type, out var policy))
            {
                return policy;
            }
        }

        return null;
    }
}

/// <summary>Name-based safety net. Applies regardless of what a policy says.</summary>
internal sealed class AuditMasking
{
    private static readonly string[] HardExcluded =
        ["password", "passwd", "pwd", "secret", "token", "apikey", "api_key", "clientsecret", "cvv", "cvc", "pin", "otp", "privatekey"];

    private static readonly string[] AlwaysMasked =
        ["iban", "cardnumber", "card_number", "pan", "accountnumber", "account_number", "nationalid", "national_id", "nationalcode", "ssn", "passport", "phone", "mobile", "email"];

    private readonly bool _wholeWords;
    private readonly HashSet<string> _excluded;
    private readonly HashSet<string> _masked;

    private AuditMasking(bool wholeWords, IEnumerable<string> additionalMasked)
    {
        _wholeWords = wholeWords;
        _excluded = HardExcluded.Select(Key).ToHashSet(StringComparer.Ordinal);
        _masked = AlwaysMasked.Concat(additionalMasked).Select(Key).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>A listed word matches anywhere inside a name. The rule of every 1.x version unless the policy opts out.</summary>
    public static AuditMasking ByFragment { get; } = new(false, []);

    /// <summary>A listed word matches one word of a name, its plural, or several adjacent words written together.</summary>
    public static AuditMasking ByWholeWord(IEnumerable<string> additionalMasked) => new(true, additionalMasked);

    /// <summary>Never recorded, masked or not. A policy that includes one throws at build time.</summary>
    public bool IsHardExcluded(string propertyName) => Matches(propertyName, _excluded, HardExcluded);

    /// <summary>Recorded only masked, even when included verbatim by policy.</summary>
    public bool RequiresMask(string propertyName) => Matches(propertyName, _masked, AlwaysMasked);

    private bool Matches(string name, HashSet<string> words, string[] fragments)
    {
        if (!_wholeWords)
        {
            return fragments.Any(fragment => name.Contains(fragment, StringComparison.OrdinalIgnoreCase));
        }

        var parts = Words(name);
        for (var start = 0; start < parts.Count; start++)
        {
            var joined = string.Empty;
            for (var end = start; end < parts.Count; end++)
            {
                joined += parts[end];
                if (words.Contains(joined) || (joined.EndsWith('s') && words.Contains(joined[..^1])))
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>Splits at a case change, a digit or a separator: <c>IBANCode2</c> is <c>iban</c>, <c>code</c>.</summary>
    private static List<string> Words(string name)
    {
        var words = new List<string>();
        var start = -1;
        for (var i = 0; i <= name.Length; i++)
        {
            var letter = i < name.Length && char.IsLetter(name[i]);
            var boundary = letter && start >= 0 && char.IsUpper(name[i])
                && (!char.IsUpper(name[i - 1]) || (i + 1 < name.Length && char.IsLower(name[i + 1])));
            if (start >= 0 && (!letter || boundary))
            {
                words.Add(name[start..i].ToLowerInvariant());
                start = -1;
            }

            if (letter && start < 0)
            {
                start = i;
            }
        }

        return words;
    }

    private static string Key(string word)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(word);
        return string.Concat(word.Where(char.IsLetter)).ToLowerInvariant();
    }

    /// <summary>Applies a mask style to a value. Null values and null styles pass through.</summary>
    public static string? Apply(string? value, MaskStyle? style)
    {
        if (value is null || style is null)
        {
            return value;
        }

        return style switch
        {
            MaskStyle.KeepLastFour when value.Length > 4 => new string('*', value.Length - 4) + value[^4..],
            MaskStyle.KeepLastFour => new string('*', value.Length),
            _ => "***",
        };
    }
}
