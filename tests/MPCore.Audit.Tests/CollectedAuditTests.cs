using System.Diagnostics.Metrics;
using System.Transactions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MPCore.Audit.EntityFrameworkCore;
using MPCore.Domain.Model;
using MPCore.Persistence.EntityFrameworkCore.PostgreSql;
using MPCore.Security;
using MPCore.Tenancy;
using Npgsql;
using Xunit;

namespace MPCore.Audit.Tests;

public sealed class Invoice : IVersionedEntity
{
    public Guid Id { get; set; }
    public decimal Amount { get; set; }
    public string City { get; set; } = "";
    public string Internal { get; set; } = "";
    public long Version { get; private set; }
}

public sealed class Layout
{
    public Guid Id { get; set; }
    public string Theme { get; set; } = "";
}

public sealed class CollectedContext(DbContextOptions<CollectedContext> options, TimeProvider clock) : MPCoreDbContext(options, clock)
{
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<Layout> Layouts => Set<Layout>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Invoice>().ToTable("invoices").Property(i => i.Version).IsConcurrencyToken();
        modelBuilder.Entity<Layout>().ToTable("layouts");
        modelBuilder.ApplyMPCoreAudit(AuditTableShape.Collected);
    }
}

/// <summary>Records that can be collected across services, against a PostgreSQL database of their own.</summary>
public sealed class CollectedAuditTests : IAsyncLifetime
{
    private const string FaultTrigger = """
        CREATE TABLE fault (entity_id text, category int, code text);
        CREATE FUNCTION inject_fault() RETURNS trigger LANGUAGE plpgsql AS $$ DECLARE c text; BEGIN
            SELECT code INTO c FROM fault f WHERE f.entity_id = NEW."EntityId" AND f.category = NEW."Category";
            IF FOUND THEN RAISE EXCEPTION 'injected' USING ERRCODE = c; END IF; RETURN NEW; END $$;
        CREATE TRIGGER inject_fault BEFORE INSERT ON audit.entries FOR EACH ROW EXECUTE FUNCTION inject_fault();
        """;

    private static readonly string? Server = Environment.GetEnvironmentVariable("MPCORE_TEST_POSTGRESQL");
    private readonly string _database = "audit_" + Guid.NewGuid().ToString("N");
    private readonly Tenant _tenant = new();
    private readonly Capacity _capacity = new();
    private ServiceProvider _provider = null!;

    private sealed class Tenant : ITenantContext
    {
        public string? TenantId { get; set; } = "t-1";
    }

    private sealed class Capacity : IAuditCapacity
    {
        public AuditCapacity Current { get; set; }
    }

    private sealed class Resolver : IAuditAccessAttributeResolver
    {
        public IReadOnlyDictionary<string, string?> Resolve(AuditEntry entry, object? entity) => entity switch
        {
            _ when entry.Category == AuditCategory.CaptureGap => throw new InvalidOperationException("the resolver may be what failed"),
            Invoice invoice => new Dictionary<string, string?> { ["city"] = invoice.City },
            Layout { Theme: "mapping-bug" } => throw new FormatException("a message that quotes mapping-bug"),
            _ => new Dictionary<string, string?>(),
        };
    }

    private string Connection => new NpgsqlConnectionStringBuilder(Server) { Database = _database }.ConnectionString;

    public async Task InitializeAsync()
    {
        if (Server is null) return;
        _provider = Build();
        await using var scope = _provider.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<CollectedContext>();
        await context.Database.EnsureCreatedAsync();
        await context.Database.ExecuteSqlRawAsync(FaultTrigger);
    }

    public async Task DisposeAsync()
    {
        if (_provider is null) return;
        await using (var scope = _provider.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<CollectedContext>().Database.EnsureDeletedAsync();
        }

        await _provider.DisposeAsync();
    }

    private ServiceProvider Build(string? defaultTenant = null, bool retry = false)
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ICurrentActorAccessor>(new FakeActorAccessor());
        services.AddSingleton<ITenantContext>(_tenant);
        services.AddSingleton<IAuditAccessAttributeResolver, Resolver>();
        services.AddSingleton<IAuditCapacity>(_capacity);
        services.AddMPCorePostgreSql<CollectedContext>(Connection, (sp, options) =>
        {
            options.UseMPCoreAudit(sp);
            if (retry) options.UseNpgsql(npgsql => npgsql.EnableRetryOnFailure());
        });
        services.AddMPCoreAudit<CollectedContext>(
            policy =>
            {
                policy.Actions("invoice.approve", "invoice.export");
                policy.Entity<Invoice>("Billing").Include(i => i.Amount).Include(i => i.City).NotAudited(i => i.Internal).Version(i => i.Version).Retention("financial");
                policy.Entity<Layout>("Billing").Include(l => l.Theme).FailurePolicy(AuditFailurePolicy.FailOpen);
            },
            capture =>
            {
                capture.DefaultTenantId = defaultTenant;
                capture.DefaultRetentionClass = "standard";
                capture.FailOpenAllowed.Add(nameof(Layout));
                capture.AlwaysClosed.Add(nameof(Invoice));
            });
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    private async Task<T> With<T>(Func<IServiceProvider, CollectedContext, Task<T>> work, ServiceProvider? provider = null)
    {
        await using var scope = (provider ?? _provider).CreateAsyncScope();
        return await work(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<CollectedContext>());
    }

    /// <summary>Oldest first.</summary>
    private Task<List<AuditEntry>> Entries() => With(async (services, _) =>
        (await services.GetRequiredService<IAuditQuery>().QueryAsync(new AuditQueryFilter(), new AuditPageRequest(1, 100))).Items.Reverse().ToList());

    private Task<int> Save(object entity) => With((_, context) => { context.Add(entity); return context.SaveChangesAsync(); });

    private Task<int> Fault(Guid id, AuditCategory category, string code) => With((_, context) =>
        context.Database.ExecuteSqlAsync($"INSERT INTO fault VALUES ({id.ToString()}, {(int)category}, {code})"));

    [PostgreSqlFact]
    public async Task A_record_carries_identity_scope_retention_attributes_version_and_position()
    {
        var invoice = new Invoice { Id = Guid.NewGuid(), Amount = 5, City = "izmir" };
        await With(async (services, context) =>
        {
            await services.GetRequiredService<IBusinessAuditRecorder>().RecordAsync("Billing", "invoice.approve");
            context.Add(invoice);
            return await context.SaveChangesAsync();
        });

        var entries = await Entries();
        Assert.Equal(2, entries.Select(e => e.EventId).Distinct().Count());
        Assert.All(entries, e => Assert.Equal((AuditScopeKind.Tenant, "t-1"), (e.Scope!.Value, e.TenantId)));
        Assert.Equal([0, 1], entries.Select(e => e.Position!.Value).Order());
        var action = entries.Single(e => e.Category == AuditCategory.BusinessAction);
        Assert.Equal(("standard", null), (action.RetentionClass, action.RecordVersion));
        var change = entries.Single(e => e.Category == AuditCategory.EntityChange);
        Assert.Equal(("financial", 1L, "izmir"), (change.RetentionClass, change.RecordVersion, change.AccessAttributes["city"]));
    }

    [PostgreSqlFact]
    public async Task The_version_rises_with_every_save_orders_the_history_and_leaves_no_hole_after_a_failed_save()
    {
        var id = Guid.NewGuid();
        await Save(new Invoice { Id = id, Amount = 1 });
        await With(async (_, context) =>
        {
            var invoice = await context.Invoices.SingleAsync(i => i.Id == id);
            var duplicate = new Layout { Id = Guid.NewGuid() };
            await Save(new Layout { Id = duplicate.Id });
            invoice.Amount = 2;
            context.Add(duplicate);
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            context.Entry(duplicate).State = EntityState.Detached;
            await context.SaveChangesAsync();
            context.Remove(invoice);
            return await context.SaveChangesAsync();
        });

        var history = (await Entries()).Where(e => e.EntityId == id.ToString()).ToList();
        Assert.Equal([("Created", 1L), ("Updated", 2L), ("Deleted", 3L)], history.Select(e => (e.Action, e.RecordVersion!.Value)));
    }

    [PostgreSqlFact]
    public async Task The_version_rises_with_a_synchronous_save_too()
    {
        var invoice = new Invoice { Id = Guid.NewGuid(), Amount = 1 };
        await With((_, context) =>
        {
            context.Add(invoice);
            context.SaveChanges();
            invoice.Amount = 2;
            context.SaveChanges();
            context.Remove(invoice);
            return Task.FromResult(context.SaveChanges());
        });

        Assert.Equal([("Created", 1L), ("Updated", 2L), ("Deleted", 3L)], (await Entries()).Select(e => (e.Action, e.RecordVersion!.Value)));
    }

    [PostgreSqlFact]
    public async Task The_version_serves_as_a_concurrency_token()
    {
        var id = Guid.NewGuid();
        await Save(new Invoice { Id = id, Amount = 1 });
        await With(async (_, first) =>
        {
            var stale = await first.Invoices.SingleAsync(i => i.Id == id);
            await With(async (_, second) => { (await second.Invoices.SingleAsync(i => i.Id == id)).Amount = 2; return await second.SaveChangesAsync(); });
            stale.Amount = 3;
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => first.SaveChangesAsync());
            return 0;
        });
        Assert.Equal(2, (await Entries()).Count);
    }

    [PostgreSqlFact]
    public async Task A_save_tried_again_after_a_conflict_records_the_change_once_and_keeps_the_recorded_action()
    {
        var id = Guid.NewGuid();
        await Save(new Invoice { Id = id, Amount = 1 });
        await With(async (services, first) =>
        {
            var invoice = await first.Invoices.SingleAsync(i => i.Id == id);
            await With(async (_, second) => { (await second.Invoices.SingleAsync(i => i.Id == id)).Amount = 2; return await second.SaveChangesAsync(); });
            await services.GetRequiredService<IBusinessAuditRecorder>().RecordAsync("Billing", "invoice.approve");
            invoice.Amount = 3;
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => first.SaveChangesAsync());
            await first.Entry(invoice).ReloadAsync();
            invoice.Amount = 3;
            return await first.SaveChangesAsync();
        });

        var entries = await Entries();
        Assert.Equal([1L, 2L, 3L], entries.Where(e => e.Category == AuditCategory.EntityChange).Select(e => e.RecordVersion!.Value));
        Assert.Single(entries, e => e.Category == AuditCategory.BusinessAction);
    }

    [PostgreSqlFact]
    public async Task A_missing_tenant_is_refused_and_never_recorded_as_the_platform()
    {
        _tenant.TenantId = null;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Save(new Invoice { Id = Guid.NewGuid() }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => Save(new Layout { Id = Guid.NewGuid() }));
        Assert.Empty(await Entries());

        using (AuditPlatformScope.Enter())
        {
            await Save(new Invoice { Id = Guid.NewGuid() });
        }

        Assert.False(AuditPlatformScope.IsActive);
        await using var single = Build(defaultTenant: "only");
        await With((_, context) => { context.Add(new Invoice { Id = Guid.NewGuid() }); return context.SaveChangesAsync(); }, single);
        Assert.Equal([(AuditScopeKind.Platform, null), (AuditScopeKind.Tenant, "only")], (await Entries()).Select(e => (e.Scope!.Value, e.TenantId)));
    }

    [PostgreSqlTheory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task A_fail_open_change_whose_record_cannot_be_built_or_written_commits_with_one_gap(bool write, bool async)
    {
        using var gaps = new GapCounter();
        var layout = new Layout { Id = Guid.NewGuid(), Theme = write ? "dark" : "mapping-bug" };
        if (write) await Fault(layout.Id, AuditCategory.EntityChange, "22001");

        await With(async (_, context) => { context.Add(layout); return async ? await context.SaveChangesAsync() : context.SaveChanges(); });

        Assert.Equal(1, await With((_, context) => context.Layouts.CountAsync()));
        var gap = Assert.Single(await Entries());
        Assert.Equal((AuditCategory.CaptureGap, "Created", layout.Id.ToString(), "t-1"), (gap.Category, gap.Action, gap.EntityId, gap.TenantId));
        Assert.Equal(new AuditFailure("audit", write ? "22001" : nameof(FormatException)), gap.Failure);
        Assert.Empty(gap.Changes);
        Assert.DoesNotContain("mapping-bug", System.Text.Json.JsonSerializer.Serialize(gap));
        Assert.Equal((1, 0), (gaps.Recorded, gaps.Lost));
    }

    [PostgreSqlFact]
    public async Task A_gap_record_that_cannot_be_written_either_is_counted_and_the_change_commits()
    {
        using var gaps = new GapCounter();
        var layout = new Layout { Id = Guid.NewGuid() };
        await Fault(layout.Id, AuditCategory.EntityChange, "22001");
        await Fault(layout.Id, AuditCategory.CaptureGap, "22001");
        await Save(layout);
        Assert.Equal(1, await With((_, context) => context.Layouts.CountAsync()));
        Assert.Empty(await Entries());
        Assert.Equal((0, 1), (gaps.Recorded, gaps.Lost));
    }

    [PostgreSqlFact]
    public async Task A_fail_open_record_that_can_be_written_is_written_and_rolls_back_with_the_callers_transaction()
    {
        await With(async (_, context) =>
        {
            await using var transaction = await context.Database.BeginTransactionAsync();
            context.Add(new Layout { Id = Guid.NewGuid() });
            await context.SaveChangesAsync();
            await transaction.RollbackAsync();
            return 0;
        });
        Assert.Empty(await Entries());

        await Save(new Layout { Id = Guid.NewGuid(), Theme = "dark" });
        Assert.Equal("dark", Assert.Single(Assert.Single(await Entries()).Changes).After);
    }

    [PostgreSqlFact]
    public async Task A_business_save_that_fails_leaves_no_record_no_gap_and_a_usable_context()
    {
        var existing = new Layout { Id = Guid.NewGuid() };
        await Save(existing);
        await With(async (_, context) =>
        {
            var duplicate = new Layout { Id = existing.Id };
            context.Add(duplicate);
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            Assert.Null(context.Database.CurrentTransaction);
            context.Entry(duplicate).State = EntityState.Detached;
            context.Add(new Layout { Id = Guid.NewGuid() });
            await context.SaveChangesAsync();
            Assert.Null(context.Database.CurrentTransaction);
            return 0;
        });
        Assert.Equal(2, (await Entries()).Count);
    }

    /// <summary>No savepoint of ours is possible in either case, so a fail-open record shares the fate of its change.</summary>
    [PostgreSqlTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Without_a_savepoint_a_fail_open_record_is_written_with_its_change_or_fails_it(bool ambient)
    {
        await using var retrying = ambient ? null : Build(retry: true);
        var provider = retrying ?? _provider;
        async Task SaveOne(Layout layout)
        {
            using var scope = ambient ? new TransactionScope(TransactionScopeAsyncFlowOption.Enabled) : null;
            await With((_, context) => { context.Add(layout); return context.SaveChangesAsync(); }, provider);
            scope?.Complete();
        }

        await SaveOne(new Layout { Id = Guid.NewGuid(), Theme = "dark" });
        await SaveOne(new Layout { Id = Guid.NewGuid(), Theme = "mapping-bug" });
        Assert.Equal([AuditCategory.EntityChange, AuditCategory.CaptureGap], (await Entries()).Select(e => e.Category));

        var refused = new Layout { Id = Guid.NewGuid() };
        await Fault(refused.Id, AuditCategory.EntityChange, "22001");
        await Assert.ThrowsAsync<DbUpdateException>(() => SaveOne(refused));
        Assert.Equal(2, await With((_, context) => context.Layouts.CountAsync()));
    }

    [PostgreSqlFact]
    public async Task A_fail_closed_change_whose_record_cannot_be_written_does_not_commit()
    {
        var invoice = new Invoice { Id = Guid.NewGuid() };
        await Fault(invoice.Id, AuditCategory.EntityChange, "22001");
        await Assert.ThrowsAsync<DbUpdateException>(() => Save(invoice));
        Assert.Equal(0, await With((_, context) => context.Invoices.CountAsync()));
        Assert.Empty(await Entries());
    }

    /// <summary>
    /// Npgsql closes the connection on SQLSTATE class 53, so no savepoint is left to return to. The documented
    /// limit of fail-open: the change fails, and nothing half-written stays.
    /// </summary>
    [PostgreSqlFact]
    public async Task Fail_open_does_not_survive_a_full_disk()
    {
        var layout = new Layout { Id = Guid.NewGuid() };
        await Fault(layout.Id, AuditCategory.EntityChange, "53100");
        await Assert.ThrowsAnyAsync<Exception>(() => Save(layout));
        Assert.Equal(0, await With((_, context) => context.Layouts.CountAsync()));
        Assert.Empty(await Entries());
    }

    [PostgreSqlFact]
    public async Task A_read_is_committed_when_the_call_returns_and_its_failure_reaches_the_caller()
    {
        var broken = Guid.NewGuid();
        await Fault(broken, AuditCategory.Read, "22001");
        await With(async (services, context) =>
        {
            var reads = services.GetRequiredService<IAuditReadRecorder>();
            await using var transaction = await context.Database.BeginTransactionAsync();
            var attempt = await reads.StartReadAsync("Billing", "invoice.export");
            Assert.Equal(AuditOutcome.Started, Assert.Single(await Entries()).Outcome);
            await reads.CompleteReadAsync(attempt, AuditOutcome.Succeeded);
            await Assert.ThrowsAsync<DbUpdateException>(() => reads.RecordReadAsync("Billing", "invoice.export", nameof(Invoice), broken.ToString()).AsTask());
            await transaction.RollbackAsync();
            return 0;
        });

        var entries = await Entries();
        Assert.Equal([AuditOutcome.Started, AuditOutcome.Succeeded], entries.Select(e => e.Outcome));
        Assert.Single(entries.Select(e => e.Metadata[AuditReadAttempt.MetadataKey]).Distinct());
        Assert.All(entries, e => Assert.Equal(AuditCategory.Read, e.Category));
    }

    [PostgreSqlFact]
    public async Task An_action_outside_the_catalogue_is_refused()
    {
        await With(async (services, _) =>
        {
            var recorder = services.GetRequiredService<IBusinessAuditRecorder>();
            await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.RecordAsync("Billing", "invoice.aprove").AsTask());
            await Assert.ThrowsAsync<InvalidOperationException>(() => recorder.RecordAttemptAsync("Billing", "invoice.aprove", AuditOutcome.Rejected).AsTask());
            return 0;
        });
        Assert.Empty(await Entries());
    }

    [PostgreSqlFact]
    public async Task Options_without_the_table_and_the_table_without_options_are_refused()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton<ICurrentActorAccessor>(new FakeActorAccessor());
        services.AddMPCorePostgreSql<CollectedContext>(Connection, (sp, options) => options.UseMPCoreAudit(sp));
        services.AddMPCoreAudit<CollectedContext>(policy => policy.Entity<Layout>("Billing").Include(l => l.Theme));
        await using var withoutOptions = services.BuildServiceProvider();
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            With((_, context) => { context.Add(new Layout { Id = Guid.NewGuid() }); return context.SaveChangesAsync(); }, withoutOptions));
        Assert.Contains("AuditCaptureOptions", refused.Message);
    }

    [Fact]
    public void Coverage_names_every_stored_property_without_a_decision()
    {
        using var context = new CollectedContext(new DbContextOptionsBuilder<CollectedContext>().UseNpgsql("Host=model-only").Options, TimeProvider.System);
        var policy = new AuditPolicy();
        policy.Entity<Invoice>("Billing").Include(i => i.Amount).Version(i => i.Version);
        Assert.Equal(["Invoice.City", "Invoice.Internal", "Layout"], AuditCoverage.FindUndecided(context.Model, policy));

        policy.Entity<Invoice>("Billing").Include(i => i.City).NotAudited(i => i.Internal);
        policy.NotAudited<Layout>();
        Assert.Empty(AuditCoverage.FindUndecided(context.Model, policy));
    }

    /// <summary>A product that moves an existing table to the collected shape keeps its old rows, each with an identity.</summary>
    [PostgreSqlFact]
    public async Task Rows_written_before_the_migration_stay_readable_and_get_an_identity()
    {
        await With((_, context) => context.Database.ExecuteSqlRawAsync("""
            INSERT INTO audit.entries ("OccurredAtUtc","ActorKind","Module","Category","Action","Outcome","Changes","Metadata")
            SELECT now(), 1, 'Billing', 1, 'old', 0, '[]', '{{}}' FROM generate_series(1, 2)
            """));
        var entries = await Entries();
        Assert.Equal(2, entries.Select(e => e.EventId).Distinct().Count());
        Assert.All(entries, e => { Assert.NotNull(e.EventId); Assert.Null(e.Scope); });
    }

    private Task<int> HandOver(Func<IReadOnlyList<AuditEntry>, System.Data.Common.DbTransaction, CancellationToken, Task> handOver, int max = 100) =>
        With((services, _) => services.GetRequiredService<IAuditUnsentRecords>().HandOverAsync(max, handOver));

    private async Task<List<Guid>> Take(int max = 100)
    {
        List<Guid> taken = [];
        await HandOver((entries, _, _) => { taken.AddRange(entries.Select(e => e.EventId!.Value)); return Task.CompletedTask; }, max);
        return taken;
    }

    [PostgreSqlFact]
    public async Task Unsent_records_are_handed_over_once_oldest_first_and_complete()
    {
        for (var i = 0; i < 3; i++) await Save(new Invoice { Id = Guid.NewGuid(), Amount = i, City = "izmir" });
        var stored = await Entries();
        AuditEntry? first = null;
        Assert.Equal(1, await HandOver((entries, _, _) => { first = entries.Single(); return Task.CompletedTask; }, max: 1));
        Assert.Equivalent(stored[0], first, strict: true);
        Assert.Equal(stored.Skip(1).Select(e => e.EventId!.Value), await Take());
        Assert.Equal(0, await HandOver((_, _, _) => throw new InvalidOperationException("nothing is left to hand over")));
    }

    [PostgreSqlFact]
    public async Task A_message_and_its_sent_mark_commit_together_or_not_at_all()
    {
        await With((_, context) => context.Database.ExecuteSqlRawAsync("CREATE TABLE outgoing (id uuid)"));
        await Save(new Invoice { Id = Guid.NewGuid() });
        async Task Store(IReadOnlyList<AuditEntry> entries, System.Data.Common.DbTransaction transaction, bool fail)
        {
            await using var command = transaction.Connection!.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"INSERT INTO outgoing VALUES ('{entries.Single().EventId}')";
            await command.ExecuteNonQueryAsync();
            if (fail) throw new InvalidOperationException("after the message");
        }

        Task<int> Outgoing() => With((_, context) => context.Database.SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM outgoing").SingleAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => HandOver((entries, transaction, _) => Store(entries, transaction, fail: true)));
        Assert.Equal(0, await Outgoing());
        Assert.Equal(1, await HandOver((entries, transaction, _) => Store(entries, transaction, fail: false)));
        Assert.Equal(1, await Outgoing());
        Assert.Empty(await Take());
    }

    [PostgreSqlFact]
    public async Task Two_relays_at_the_same_time_never_get_the_same_record_and_never_wait_for_each_other()
    {
        for (var i = 0; i < 4; i++) await Save(new Invoice { Id = Guid.NewGuid() });
        List<Guid> first = [], second = [];
        await HandOver(async (entries, _, _) =>
        {
            first.AddRange(entries.Select(e => e.EventId!.Value));
            second.AddRange(await Take(2).WaitAsync(TimeSpan.FromSeconds(10)));
        }, max: 2);
        Assert.Equal((await Entries()).Select(e => e.EventId!.Value), first.Concat(second));
    }

    [PostgreSqlFact]
    public async Task A_change_not_yet_committed_and_a_row_older_than_the_migration_are_not_handed_over()
    {
        await With((_, context) => context.Database.ExecuteSqlRawAsync("""
            INSERT INTO audit.entries ("OccurredAtUtc","ActorKind","Module","Category","Action","Outcome","Changes","Metadata") VALUES (now(), 1, 'Billing', 1, 'old', 0, '[]', '{{}}')
            """));
        await With(async (_, context) =>
        {
            await using var transaction = await context.Database.BeginTransactionAsync();
            context.Add(new Invoice { Id = Guid.NewGuid() });
            await context.SaveChangesAsync();
            Assert.Empty(await Take());
            // A record with a higher number commits first: the late one must still be found afterwards.
            await Save(new Invoice { Id = Guid.NewGuid() });
            Assert.Single(await Take());
            await transaction.CommitAsync();
            return 0;
        });
        Assert.Single(await Take());
    }

    /// <summary>Without the index, every look for unsent records would read the whole audit table.</summary>
    [PostgreSqlFact]
    public async Task Looking_for_unsent_records_uses_the_index_that_holds_only_those()
    {
        await With((_, context) => context.Database.ExecuteSqlRawAsync("""
            INSERT INTO audit.entries ("OccurredAtUtc","ActorKind","Module","Category","Action","Outcome","Changes","Metadata","Scope","SentAtUtc")
            SELECT now(), 1, 'Billing', 1, 'sent', 0, '[]', '{{}}', 0, now() FROM generate_series(1, 5000);
            ANALYZE audit.entries;
            """));
        var explain = "EXPLAIN " + EntityFrameworkUnsentAuditRecords.Take.Replace("{0}", "200");
        var plan = await With((_, context) => context.Database.SqlQueryRaw<string>(explain).ToListAsync());
        Assert.Contains(plan, line => line.Contains("IX_entries_unsent"));
    }

    /// <summary>
    /// Whatever needs its record is refused and leaves nothing behind. A fail-open change proceeds, with a gap record
    /// while there is room for that. "retry" is a connection on which no savepoint is possible.
    /// </summary>
    [PostgreSqlTheory]
    [InlineData(AuditCapacity.GapRecordsOnly, false)]
    [InlineData(AuditCapacity.GapRecordsOnly, true)]
    [InlineData(AuditCapacity.Exhausted, false)]
    [InlineData(AuditCapacity.Exhausted, true)]
    public async Task Without_room_a_change_that_needs_its_record_is_refused_and_a_fail_open_one_proceeds(AuditCapacity capacity, bool retry)
    {
        await using var provider = Build(retry: retry);
        using var gaps = new GapCounter();
        _capacity.Current = capacity;
        var invoice = new Invoice { Id = Guid.NewGuid() };
        await With(async (services, context) =>
        {
            context.Add(invoice);
            await Assert.ThrowsAsync<AuditCapacityExceededException>(() => context.SaveChangesAsync());
            await Assert.ThrowsAsync<AuditCapacityExceededException>(async () => await services.GetRequiredService<IBusinessAuditRecorder>().RecordAsync("Billing", "invoice.approve"));
            await Assert.ThrowsAsync<AuditCapacityExceededException>(async () => await services.GetRequiredService<IBusinessAuditRecorder>().RecordAttemptAsync("Billing", "invoice.approve", AuditOutcome.Rejected));
            await Assert.ThrowsAsync<AuditCapacityExceededException>(async () => await services.GetRequiredService<IAuditReadRecorder>().RecordReadAsync("Billing", "invoice.export"));
            return 0;
        }, provider);
        Assert.Equal(0, await With((_, context) => context.Set<Invoice>().CountAsync()));
        Assert.Empty(await Entries());

        var layout = new Layout { Id = Guid.NewGuid(), Theme = "dark" };
        await With((_, context) => { context.Add(layout); return context.SaveChangesAsync(); }, provider);
        Assert.Equal(1, await With((_, context) => context.Layouts.CountAsync()));
        var left = await Entries();
        if (capacity == AuditCapacity.GapRecordsOnly)
        {
            var gap = Assert.Single(left);
            Assert.Equal((AuditCategory.CaptureGap, layout.Id.ToString(), new AuditFailure("audit", nameof(AuditCapacityExceededException))), (gap.Category, gap.EntityId, gap.Failure));
            Assert.Empty(gap.Changes);
        }
        else
        {
            Assert.Empty(left);
        }

        Assert.Equal(capacity == AuditCapacity.GapRecordsOnly ? (1, 0) : (0, 1), (gaps.Recorded, gaps.Lost));

        // The same save works as soon as there is room again.
        _capacity.Current = AuditCapacity.Available;
        await With((_, context) => { context.Add(invoice); return context.SaveChangesAsync(); }, provider);
        Assert.Equal(invoice.Id.ToString(), (await Entries())[^1].EntityId);
    }

    private sealed class GapCounter : IDisposable
    {
        private readonly MeterListener _listener = new();
        public int Recorded, Lost;

        public GapCounter()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Name == "mpcore.audit.capture_gaps") listener.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((_, value, tags, _) =>
            {
                foreach (var tag in tags)
                {
                    if (tag.Key == "recorded") _ = (bool)tag.Value! ? Recorded += (int)value : Lost += (int)value;
                }
            });
            _listener.Start();
        }

        public void Dispose() => _listener.Dispose();
    }
}

/// <summary>Like <see cref="PostgreSqlFactAttribute"/>, for a theory.</summary>
public sealed class PostgreSqlTheoryAttribute : TheoryAttribute
{
    public PostgreSqlTheoryAttribute() => Skip = new PostgreSqlFactAttribute().Skip;
}
