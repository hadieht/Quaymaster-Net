using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Quaymaster.Infrastructure.Persistence;
using Quaymaster.Infrastructure.Persistence.Repositories;

namespace Quaymaster.UnitTests.Docker;

public sealed class IgnoreStoreHostIsolationTests
{
    [Fact]
    public async Task Added_entries_are_listed_only_for_their_host_without_sql_error()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using (var context = new AppDbContext(options))
        {
            await context.Database.ExecuteSqlRawAsync(
                "CREATE TABLE ignored_targets (id INTEGER PRIMARY KEY AUTOINCREMENT, kind TEXT NOT NULL, name TEXT NOT NULL, working_dir TEXT NOT NULL, ignored_at INTEGER NOT NULL, ignored_by TEXT NOT NULL, host TEXT NOT NULL DEFAULT 'local')");
        }

        var store = new IgnoreStore(new ContextFactory(options));

        var localEntry = await store.AddAsync("local", "container", "solo", "/app", "admin", CancellationToken.None);
        await store.AddAsync("other", "container", "solo", "/app", "admin", CancellationToken.None);

        var local = await store.ListAsync("local", CancellationToken.None);
        local.Should().HaveCount(1);
        local[0].Host.Should().Be("local");
        local[0].Name.Should().Be("solo");
        local[0].Id.Should().Be(localEntry.Id);

        var other = await store.ListAsync("other", CancellationToken.None);
        other.Should().HaveCount(1);
        other[0].Host.Should().Be("other");
    }

    [Fact]
    public async Task Get_and_remove_are_scoped_to_the_requested_host()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using (var context = new AppDbContext(options))
        {
            await context.Database.ExecuteSqlRawAsync(
                "CREATE TABLE ignored_targets (id INTEGER PRIMARY KEY AUTOINCREMENT, kind TEXT NOT NULL, name TEXT NOT NULL, working_dir TEXT NOT NULL, ignored_at INTEGER NOT NULL, ignored_by TEXT NOT NULL, host TEXT NOT NULL DEFAULT 'local')");
        }

        var store = new IgnoreStore(new ContextFactory(options));

        var entry = await store.AddAsync("local", "container", "solo", "/app", "admin", CancellationToken.None);

        (await store.GetAsync("local", entry.Id, CancellationToken.None)).Should().NotBeNull();
        (await store.GetAsync("other", entry.Id, CancellationToken.None)).Should().BeNull();

        await store.RemoveAsync("other", entry.Id, CancellationToken.None);
        (await store.GetAsync("local", entry.Id, CancellationToken.None)).Should().NotBeNull();

        await store.RemoveAsync("local", entry.Id, CancellationToken.None);
        (await store.GetAsync("local", entry.Id, CancellationToken.None)).Should().BeNull();
        (await store.ListAsync("local", CancellationToken.None)).Should().BeEmpty();
    }

    private sealed class ContextFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);

        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new AppDbContext(options));
    }
}
