using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using MPCore.Domain.Events;
using MPCore.Domain.Model;
using MPCore.Persistence.EntityFrameworkCore.PostgreSql;
using Xunit;

namespace MPCore.Persistence.Tests;

/// <summary>
/// Entity Framework Core has four ways to save. Each of them must stamp the instants, raise the version and hand over
/// the events, or a change is written without them and nobody notices.
/// </summary>
public sealed class EveryWayToSaveTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);

    public static TheoryData<string> Ways => ["SaveChanges()", "SaveChanges(bool)", "SaveChangesAsync()", "SaveChangesAsync(bool)"];

    private static Task<int> SaveAsync(DbContext context, string way) => way switch
    {
        "SaveChanges()" => Task.FromResult(context.SaveChanges()),
        "SaveChanges(bool)" => Task.FromResult(context.SaveChanges(true)),
        "SaveChangesAsync()" => context.SaveChangesAsync(),
        _ => context.SaveChangesAsync(true),
    };

    [Theory]
    [MemberData(nameof(Ways))]
    public async Task Stamps_raises_the_version_and_hands_over_the_events_once(string way)
    {
        var sink = new Sink();
        await using var context = new ParcelContext(new DbContextOptionsBuilder<ParcelContext>().UseNpgsql("Host=nowhere.invalid").AddInterceptors(new NoDatabase()).Options, new Clock(), sink);
        var (added, changed) = (new Parcel(Guid.NewGuid()), new Parcel(Guid.NewGuid()));
        added.Record();
        context.Add(added);
        context.Attach(changed);
        changed.Weight = 2;

        await SaveAsync(context, way);

        Assert.Equal((1L, 1L), (added.Version, changed.Version));
        Assert.Equal((Now, Now), (added.CreatedOnUtc, changed.ModifiedOnUtc));
        Assert.Equal(added.Id, Assert.IsType<ParcelRecorded>(Assert.Single(sink.Events)).ParcelId);
        Assert.Empty(added.DomainEvents);
    }

    private sealed record ParcelRecorded(Guid ParcelId) : DomainEvent;

    private sealed class Parcel : AggregateRoot<Guid>, IVersionedEntity
    {
        public Parcel(Guid id) : base(id) { }
        public int Weight { get; set; }
        public long Version { get; private set; }
        public void Record() => Raise(new ParcelRecorded(Id));
    }

    private sealed class ParcelContext(DbContextOptions<ParcelContext> options, TimeProvider clock, IAggregateEventSink sink) : MPCoreDbContext(options, clock, sink)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.Entity<Parcel>(parcel =>
        {
            parcel.Ignore(p => p.DomainEvents);
            parcel.Ignore(p => p.IntegrationEvents);
        });
    }

    private sealed class Sink : IAggregateEventSink
    {
        public List<IDomainEvent> Events { get; } = [];

        public ValueTask CollectAsync(IReadOnlyList<IDomainEvent> domainEvents, IReadOnlyList<IIntegrationEvent> integrationEvents, CancellationToken cancellationToken = default)
        {
            Events.AddRange(domainEvents);
            return ValueTask.CompletedTask;
        }
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;
    }

    /// <summary>Ends the save where the database would be asked. What the context does before that is what is tested.</summary>
    private sealed class NoDatabase : SaveChangesInterceptor
    {
        public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) => InterceptionResult<int>.SuppressWithResult(0);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(0));
    }
}
