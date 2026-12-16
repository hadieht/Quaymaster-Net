using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Quaymaster.Infrastructure.Persistence;
using Quaymaster.UnitTests.Maintenance;

namespace Quaymaster.UnitTests.Infrastructure;

/// <summary>
/// Image-only rollback: an older build started on a database a newer build migrated. Startup must refuse loudly and
/// say exactly how to roll back (which backup to restore), instead of an opaque "newer than this build" refusal.
/// </summary>
public sealed class DatabaseRollbackGuardTests : IDisposable
{
    private const string FutureMigration = "29990101000000_FromANewerBuild";

    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "qm-rollback-guard-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_dataDir))
        {
            try
            {
                Directory.Delete(_dataDir, recursive: true);
            }
            catch (IOException)
            {
                // best effort: temp dir
            }
        }
    }

    [Fact]
    public async Task A_database_from_a_newer_build_is_refused_with_the_backup_to_restore()
    {
        var (initializer, options) = await MigratedByANewerBuildAsync();
        var backup = Path.Combine(_dataDir, $"backup-pre-{FutureMigration}.db");
        await File.WriteAllTextAsync(backup, "snapshot");

        var act = () => initializer.InitializeAsync(CancellationToken.None);

        var error = (await act.Should().ThrowAsync<DatabaseSchemaTooNewException>()).Which;
        error.Should().BeAssignableTo<InvalidOperationException>();
        error.Message.Should().Contain(FutureMigration)
            .And.Contain("20261216170000_IgnoredTargetsPerHost", "it names this build's newest migration")
            .And.Contain($"The matching backup exists: {backup}")
            .And.Contain("delete quaymaster.db-wal")
            .And.Contain("docs/OPERATIONS.md#rolling-back-to-an-older-build");

        // Refusing must not touch the newer schema.
        await using var db = new AppDbContext(options);
        (await db.Database.GetAppliedMigrationsAsync()).Should().Contain(FutureMigration);
    }

    [Fact]
    public async Task Without_the_matching_backup_the_message_says_so()
    {
        var (initializer, _) = await MigratedByANewerBuildAsync();

        var act = () => initializer.InitializeAsync(CancellationToken.None);

        (await act.Should().ThrowAsync<DatabaseSchemaTooNewException>()).Which.Message
            .Should().Contain($"backup-pre-{FutureMigration}.db was not found")
            .And.Contain("restore a backup taken while this build was running");
    }

    private async Task<(DatabaseInitializer Initializer, DbContextOptions<AppDbContext> Options)> MigratedByANewerBuildAsync()
    {
        Directory.CreateDirectory(_dataDir);
        var config = T4cConfig.Load() with { DataDir = _dataDir };
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={config.DatabaseFile}").Options;
        var factory = new ContextFactory(options);
        var initializer = new DatabaseInitializer(config, factory, NullLogger<DatabaseInitializer>.Instance);

        await initializer.InitializeAsync(CancellationToken.None);
        await using (var db = new AppDbContext(options))
        {
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO \"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES ({0}, '99.0.0')", FutureMigration);
        }

        return (initializer, options);
    }

    private sealed class ContextFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);

        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new AppDbContext(options));
    }
}
