using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Quaymaster.Infrastructure.Persistence;
using Quaymaster.Infrastructure.Persistence.Repositories;

namespace Quaymaster.UnitTests.Docker;

/// <summary>
/// <c>ignored_targets</c> is per host. These tests run against the real, migrated schema (with its UNIQUE constraint),
/// not a hand-written table, so a constraint that ignores the host column fails here exactly as it does at runtime.
/// </summary>
public sealed class IgnoreStoreHostIsolationTests : IAsyncLifetime
{
    private const string HostConfigsMigration = "20261215230000_HostConfigs";

    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private DbContextOptions<AppDbContext> _options = null!;

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync();
        _options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(_connection).Options;
    }

    public async Task DisposeAsync() => await _connection.DisposeAsync();

    [Fact]
    public async Task The_same_target_can_be_ignored_on_two_hosts_and_each_host_lists_only_its_own()
    {
        await MigrateAsync();
        var store = new IgnoreStore(new ContextFactory(_options));

        var localEntry = await store.AddAsync("local", "container", "solo", "/app", "admin", CancellationToken.None);
        var otherEntry = await store.AddAsync("other", "container", "solo", "/app", "admin", CancellationToken.None);

        otherEntry.Id.Should().NotBe(localEntry.Id);
        var local = await store.ListAsync("local", CancellationToken.None);
        local.Should().ContainSingle();
        local[0].Host.Should().Be("local");
        local[0].Name.Should().Be("solo");
        local[0].Id.Should().Be(localEntry.Id);

        var other = await store.ListAsync("other", CancellationToken.None);
        other.Should().ContainSingle();
        other[0].Host.Should().Be("other");
        other[0].Id.Should().Be(otherEntry.Id);
    }

    [Fact]
    public async Task Re_ignoring_on_the_same_host_is_idempotent()
    {
        await MigrateAsync();
        var store = new IgnoreStore(new ContextFactory(_options));

        var first = await store.AddAsync("other", "project", "web", "/srv/web", "admin", CancellationToken.None);
        var again = await store.AddAsync("other", "project", "web", "/srv/web", "someone-else", CancellationToken.None);

        again.Id.Should().Be(first.Id);
        again.IgnoredBy.Should().Be("admin");
        (await store.ListAsync("other", CancellationToken.None)).Should().ContainSingle();
    }

    [Fact]
    public async Task Get_and_remove_are_scoped_to_the_requested_host()
    {
        await MigrateAsync();
        var store = new IgnoreStore(new ContextFactory(_options));

        var entry = await store.AddAsync("local", "container", "solo", "/app", "admin", CancellationToken.None);

        (await store.GetAsync("local", entry.Id, CancellationToken.None)).Should().NotBeNull();
        (await store.GetAsync("other", entry.Id, CancellationToken.None)).Should().BeNull();

        await store.RemoveAsync("other", entry.Id, CancellationToken.None);
        (await store.GetAsync("local", entry.Id, CancellationToken.None)).Should().NotBeNull();

        await store.RemoveAsync("local", entry.Id, CancellationToken.None);
        (await store.GetAsync("local", entry.Id, CancellationToken.None)).Should().BeNull();
        (await store.ListAsync("local", CancellationToken.None)).Should().BeEmpty();
    }

    [Fact]
    public async Task Upgrading_keeps_every_existing_row_with_its_id_and_continues_the_id_sequence()
    {
        // A database as the previous build left it: host-less UNIQUE (kind, name, working_dir).
        await MigrateAsync(HostConfigsMigration);
        await using (var db = new AppDbContext(_options))
        {
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO ignored_targets (id, kind, name, working_dir, ignored_at, ignored_by, host) VALUES " +
                "(7, 'container', 'solo', '/app', 1000, 'admin', 'local'), (9, 'project', 'web', '/srv/web', 2000, 'ops', 'remote')");
        }

        await MigrateAsync();

        var store = new IgnoreStore(new ContextFactory(_options));
        var local = await store.ListAsync("local", CancellationToken.None);
        local.Should().ContainSingle();
        local[0].Should().BeEquivalentTo(new { Id = 7L, Kind = "container", Name = "solo", WorkingDir = "/app", IgnoredBy = "admin", Host = "local" });
        var remote = await store.ListAsync("remote", CancellationToken.None);
        remote.Should().ContainSingle();
        remote[0].Should().BeEquivalentTo(new { Id = 9L, Kind = "project", Name = "web", Host = "remote" });

        // The same target on another host is now allowed and gets a fresh id after the carried-over ones.
        var added = await store.AddAsync("remote", "container", "solo", "/app", "admin", CancellationToken.None);
        added.Id.Should().BeGreaterThan(9);
    }

    [Fact]
    public async Task The_migrated_unique_constraint_includes_the_host_column()
    {
        await MigrateAsync();
        await using var db = new AppDbContext(_options);

        var insert = "INSERT INTO ignored_targets (kind, name, working_dir, ignored_at, ignored_by, host) VALUES ('container', 'x', '', 1, 'a', {0})";
        await db.Database.ExecuteSqlRawAsync(insert, "h1");
        await db.Database.ExecuteSqlRawAsync(insert, "h2");
        var duplicate = () => db.Database.ExecuteSqlRawAsync(insert, "h1");

        await duplicate.Should().ThrowAsync<SqliteException>().WithMessage("*UNIQUE constraint failed*");
    }

    private async Task MigrateAsync(string? target = null)
    {
        await using var db = new AppDbContext(_options);
        await db.Database.GetService<IMigrator>().MigrateAsync(target);
    }

    private sealed class ContextFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);

        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new AppDbContext(options));
    }
}
