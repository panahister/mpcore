using MPCore.Audit;
using Xunit;

namespace MPCore.Audit.Tests;

public class AuditPolicyTests
{
    private class Account
    {
        public Guid Id { get; set; }
        public string HolderName { get; set; } = "";
        public string Iban { get; set; } = "";
        public string PasswordHash { get; set; } = "";
        public string ApiToken { get; set; } = "";
    }

    private sealed class SpecialAccount : Account { }

    [Theory]
    [InlineData("PasswordHash")]
    [InlineData("ApiToken")]
    public void Credential_like_properties_cannot_be_allowlisted_even_masked(string name)
    {
        var policy = new AuditPolicy();
        var builder = policy.Entity<Account>("Banking");
        var exception = Assert.Throws<InvalidOperationException>(() =>
            name == "PasswordHash" ? builder.Mask(a => a.PasswordHash) : builder.Include(a => a.ApiToken));
        Assert.Contains("never recorded", exception.Message);
        Assert.Empty(policy.Entities[typeof(Account)].Properties);
    }

    [Fact]
    public void Banking_identifiers_are_masked_even_when_included_verbatim()
    {
        var policy = new AuditPolicy();
        policy.Entity<Account>("Banking").Include(a => a.Iban).Include(a => a.HolderName);
        var entity = policy.Entities[typeof(Account)];
        Assert.Equal(MaskStyle.Redact, entity.Properties["Iban"]);
        Assert.Null(entity.Properties["HolderName"]);
        Assert.True(entity.Required);
    }

    [Fact]
    public void Explicit_mask_style_wins_and_best_effort_is_opt_in()
    {
        var policy = new AuditPolicy();
#pragma warning disable CS0618 // The obsolete alias must keep its meaning until the next major version.
        policy.Entity<Account>("Banking").Mask(a => a.Iban, MaskStyle.KeepLastFour).BestEffort();
#pragma warning restore CS0618
        var entity = policy.Entities[typeof(Account)];
        Assert.Equal(MaskStyle.KeepLastFour, entity.Properties["Iban"]);
        Assert.False(entity.Required);
    }

    [Theory]
    [InlineData("IR820540102680020817909002", MaskStyle.KeepLastFour, "**********************9002")]
    [InlineData("1234", MaskStyle.KeepLastFour, "****")]
    [InlineData("anything", MaskStyle.Redact, "***")]
    [InlineData(null, MaskStyle.Redact, null)]
    public void Masking_reduces_values_without_leaking_length_beyond_style(string? value, MaskStyle style, string? expected)
    {
        Assert.Equal(expected, AuditMasking.Apply(value, style));
        Assert.Equal(value, AuditMasking.Apply(value, null));
    }

    [Fact]
    public void Policy_resolves_through_base_types_and_is_absent_for_unknown()
    {
        var policy = new AuditPolicy();
        policy.Entity<Account>("Banking").Include(a => a.HolderName);
        Assert.Same(policy.Entities[typeof(Account)], policy.Find(typeof(SpecialAccount)));
        Assert.Null(policy.Find(typeof(string)));
    }

    [Theory]
    [InlineData("CompanyName", true, false)]     // pan
    [InlineData("SpanCount", true, false)]       // pan
    [InlineData("Iban", true, true)]
    [InlineData("IBANCode", true, true)]
    [InlineData("HomePhone2", true, true)]
    [InlineData("card_number", true, true)]
    [InlineData("CardNumbers", true, true)]
    [InlineData("PlateNumber", false, true)]     // the product's own word
    public void Whole_word_masking_masks_words_and_not_fragments(string name, bool byFragment, bool byWord)
    {
        Assert.Equal(byFragment, AuditMasking.ByFragment.RequiresMask(name));
        Assert.Equal(byWord, AuditMasking.ByWholeWord(["plate"]).RequiresMask(name));
    }

    [Theory]
    [InlineData("ShippingAddress", true, false)] // pin
    [InlineData("PasswordHash", true, true)]
    [InlineData("ApiTokens", true, true)]
    [InlineData("ApiKey", true, true)]
    [InlineData("api_key", true, true)]
    [InlineData("CardPin", true, true)]
    [InlineData("ClientSecretHash", true, true)]
    public void Whole_word_masking_still_refuses_credentials(string name, bool byFragment, bool byWord)
    {
        Assert.Equal(byFragment, AuditMasking.ByFragment.IsHardExcluded(name));
        Assert.Equal(byWord, AuditMasking.ByWholeWord([]).IsHardExcluded(name));
    }

    [Fact]
    public void Whole_word_masking_is_chosen_before_the_first_entity()
    {
        var policy = new AuditPolicy();
        policy.Entity<Account>("Banking");
        Assert.Throws<InvalidOperationException>(() => policy.MaskByWholeWords());
    }

    [Fact]
    public void A_property_cannot_be_both_audited_and_not_audited()
    {
        var policy = new AuditPolicy();
        Assert.Throws<InvalidOperationException>(() => policy.Entity<Account>("Banking").Include(a => a.HolderName).NotAudited(a => a.HolderName));
        Assert.Throws<InvalidOperationException>(() => policy.Entity<SpecialAccount>("Banking").NotAudited(a => a.HolderName).Include(a => a.HolderName));
    }

    [Theory]
    [InlineData("standard", true, "Account", null, null)]
    [InlineData(null, true, "Account", null, "DefaultRetentionClass is not set")]
    [InlineData("standard", true, null, null, "Account is fail-open in the audit list and not approved")]
    [InlineData("standard", false, "Account", null, "Account is approved in FailOpenAllowed and not fail-open")]
    [InlineData("standard", true, "Account", "Account", "listed in AlwaysClosed")]
    public void Capture_options_that_disagree_with_the_audit_list_are_refused(string? retention, bool failOpen, string? allowed, string? closed, string? problem)
    {
        var policy = new AuditPolicy();
        policy.Entity<Account>("Banking").FailurePolicy(failOpen ? AuditFailurePolicy.FailOpen : AuditFailurePolicy.FailClosed);
        var options = new AuditCaptureOptions { DefaultRetentionClass = retention };
        if (allowed is not null) options.FailOpenAllowed.Add(allowed);
        if (closed is not null) options.AlwaysClosed.Add(closed);

        if (problem is null) options.Validate(policy);
        else Assert.Contains(problem, Assert.Throws<InvalidOperationException>(() => options.Validate(policy)).Message);
    }

    [Fact]
    public void Builder_rejects_non_property_expressions()
    {
        var policy = new AuditPolicy();
        Assert.Throws<ArgumentException>(() => policy.Entity<Account>("Banking").Include(a => a.HolderName.ToUpperInvariant()));
    }
}
