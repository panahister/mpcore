using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MPCore.Audit.EntityFrameworkCore;
using MPCore.Messaging.Wolverine;
using MPCore.Persistence.EntityFrameworkCore.PostgreSql;
using MPCore.Security;
using Npgsql;
using Wolverine;
using Xunit;

namespace MPCore.Audit.Tests;

public sealed record ChangeLayout(Guid Id, bool Fail = false);

public static class ChangeLayoutHandler
{
    public static async Task Handle(ChangeLayout command, CollectedContext context, IBusinessAuditRecorder audit, IAuditReadRecorder reads, CancellationToken cancellationToken)
    {
        context.Add(new Layout { Id = command.Id, Theme = "dark" });
        await audit.RecordAsync("Billing", "layout.change", cancellationToken: cancellationToken);
        await reads.RecordReadAsync("Billing", "layout.read", cancellationToken: cancellationToken);
        if (command.Fail)
        {
            await context.SaveChangesAsync(cancellationToken);
            throw new InvalidOperationException("after the save");
        }
    }
}

/// <summary>
/// The recorders inside a real Wolverine handler. The code Wolverine generates builds the dependencies of a handler
/// itself, and once built the sink through a constructor without the enrichment: action and read records were stored
/// without a scope, while every test that used the container passed.
/// </summary>
public sealed class AuditInHandlerTests : IAsyncLifetime
{
    private static readonly string? Server = Environment.GetEnvironmentVariable("MPCORE_TEST_POSTGRESQL");
    private readonly string _database = "audit_" + Guid.NewGuid().ToString("N");
    private IHost _host = null!;

    public async Task InitializeAsync()
    {
        if (Server is null) return;
        await ExecuteAsync(Server, $"CREATE DATABASE {_database}");
        var connection = new NpgsqlConnectionStringBuilder(Server) { Database = _database }.ConnectionString;
        _host = Host.CreateDefaultBuilder()
            .ConfigureLogging(static logging => logging.ClearProviders())
            .UseMPCoreWolverine<CollectedContext>(
                new WolverineFoundationOptions { ServiceName = "audit-tests", PersistenceConnectionString = connection, PersistenceSchemaName = "wolverine" },
                options =>
                {
                    options.DiscoverHandlersIn(typeof(AuditInHandlerTests).Assembly);
                    options.Durability.Mode = DurabilityMode.Solo;
                })
            .ConfigureServices(services =>
            {
                services.AddSingleton(TimeProvider.System);
                services.AddSingleton<ICurrentActorAccessor>(new FakeActorAccessor());
                services.AddMPCoreWolverineDbContext<CollectedContext>((provider, options) => options.UseNpgsql(connection).UseMPCoreAudit(provider));
                services.AddMPCoreAudit<CollectedContext>(
                    policy => policy.Entity<Layout>("Billing").Include(l => l.Theme).FailurePolicy(AuditFailurePolicy.FailOpen),
                    capture =>
                    {
                        capture.DefaultTenantId = "only";
                        capture.DefaultRetentionClass = "standard";
                        capture.FailOpenAllowed.Add(nameof(Layout));
                    });
            })
            .Build();
        await using (var scope = _host.Services.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<CollectedContext>();
            await ExecuteAsync(connection, context.Database.GenerateCreateScript());
        }

        await _host.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_host is null) return;
        await _host.StopAsync();
        _host.Dispose();
        await ExecuteAsync(Server!, $"DROP DATABASE {_database} WITH (FORCE)");
    }

    [PostgreSqlFact]
    public async Task Every_record_of_a_handler_is_complete_and_only_the_read_survives_its_failure()
    {
        await SendAsync(new ChangeLayout(Guid.NewGuid()));
        var entries = await EntriesAsync();
        Assert.Equal([AuditCategory.EntityChange, AuditCategory.BusinessAction, AuditCategory.Read], entries.Select(e => e.Category).Order());
        Assert.All(entries, e => Assert.Equal((AuditScopeKind.Tenant, "only", "standard", true, true),
            (e.Scope!.Value, e.TenantId, e.RetentionClass, e.EventId is not null, e.Position is not null)));

        await Assert.ThrowsAsync<InvalidOperationException>(() => SendAsync(new ChangeLayout(Guid.NewGuid(), Fail: true)));
        var added = (await EntriesAsync()).ExceptBy(entries.Select(e => e.EventId), e => e.EventId);
        Assert.Equal(AuditCategory.Read, Assert.Single(added).Category);
    }

    private async Task SendAsync(ChangeLayout command)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMessageBus>().InvokeAsync(command);
    }

    private async Task<IReadOnlyList<AuditEntry>> EntriesAsync()
    {
        await using var scope = _host.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<IAuditQuery>().QueryAsync(new AuditQueryFilter(), new AuditPageRequest(1, 50))).Items;
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
