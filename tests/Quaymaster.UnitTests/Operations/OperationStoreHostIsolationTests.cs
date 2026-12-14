using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Quaymaster.Application.Operations;
using Quaymaster.Infrastructure.Persistence;
using Quaymaster.Infrastructure.Persistence.Repositories;

namespace Quaymaster.UnitTests.Operations;

public sealed class OperationStoreHostIsolationTests
{
    [Fact]
    public async Task Reads_mutations_lists_and_recovery_are_limited_to_the_requested_host()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using (var context = new AppDbContext(options))
        {
            await context.Database.ExecuteSqlRawAsync("CREATE TABLE operations (id TEXT PRIMARY KEY, kind TEXT NOT NULL, target TEXT NOT NULL, status TEXT NOT NULL, actor TEXT NOT NULL, started_at INTEGER NOT NULL, finished_at INTEGER, compose_version TEXT, params TEXT, output TEXT NOT NULL DEFAULT '', error TEXT, host TEXT NOT NULL DEFAULT 'local')");
        }

        var store = new OperationStore(new ContextFactory(options));
        await store.CreateAsync("alpha", new NewOperation("alpha-id", "test", "target-a", "actor", null, null), CancellationToken.None);
        await store.CreateAsync("beta", new NewOperation("beta-id", "test", "target-b", "actor", null, null), CancellationToken.None);

        (await store.GetAsync("beta", "alpha-id", CancellationToken.None)).Should().BeNull();
        await store.AppendOutputAsync("beta", "alpha-id", "wrong-host", CancellationToken.None);
        await store.FinishAsync("beta", "alpha-id", "failed", "wrong-host", CancellationToken.None);
        var alphaList = await store.ListAsync("alpha", 10, CancellationToken.None);
        alphaList.Should().ContainSingle().Which.Id.Should().Be("alpha-id");
        (await store.ListAsync("beta", 10, CancellationToken.None)).Should().ContainSingle().Which.Id.Should().Be("beta-id");
        (await store.MarkInterruptedAsync("beta", CancellationToken.None)).Should().Be(1);

        var alpha = await store.GetAsync("alpha", "alpha-id", CancellationToken.None);
        alpha.Should().NotBeNull();
        alpha!.Status.Should().Be("running");
        alpha.Output.Should().BeEmpty();
        (await store.MarkInterruptedAsync("alpha", CancellationToken.None)).Should().Be(1);
        (await store.GetAsync("alpha", "alpha-id", CancellationToken.None))!.Status.Should().Be("failed");
    }

    private sealed class ContextFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);

        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(new AppDbContext(options));
    }
}
