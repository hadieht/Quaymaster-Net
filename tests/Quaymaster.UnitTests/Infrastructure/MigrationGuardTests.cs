using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Quaymaster.Infrastructure.Persistence;
using System.Data;
using System.Reflection;

namespace Quaymaster.UnitTests.Infrastructure;

/// <summary>
/// Guards the multi-host migration (sha-3845689): every migration class must be discoverable by EF Core
/// (it needs the <see cref="MigrationAttribute"/>), and a freshly migrated database must contain the
/// <c>host</c> columns the MultiHost migration adds. This is a regression test for the missing
/// <c>MultiHost.Designer.cs</c> file that let EF silently skip the migration.
/// </summary>
public class MigrationGuardTests : IDisposable
{
    private readonly List<string> _tempFiles = new();

    private static readonly string[] HostColumnTables =
    [
        "events", "operations", "runs", "stats_rollups", "ignored_targets",
        "schedule_occurrences", "notification_deliveries",
    ];

    [Fact]
    public void Every_Migration_Subclass_Has_Migration_Attribute()
    {
        var assembly = typeof(AppDbContext).Assembly;
        var migrationTypes = assembly
            .GetTypes()
            .Where(t => typeof(Migration).IsAssignableFrom(t) && t.IsClass && !t.IsAbstract)
            .ToList();

        migrationTypes.Should().NotBeEmpty("the Infrastructure assembly must contain migrations");

        foreach (var type in migrationTypes)
        {
            type.GetCustomAttribute<MigrationAttribute>()
                .Should().NotBeNull(
                    $"type {type.FullName} is missing the [Migration] attribute, so EF Core cannot discover it");
        }
    }

    [Fact]
    public async Task Fresh_Migrated_Sqlite_DB_Contains_MultiHost_And_Host_Columns()
    {
        var dbFile = Path.Combine(Path.GetTempPath(), $"qm-migration-guard-{Guid.NewGuid():N}.db");
        _tempFiles.Add(dbFile);
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseSqlite($"Data Source={dbFile}")
            .Options;

        await using var context = new AppDbContext(options);
        await context.Database.MigrateAsync();

        var applied = context.Database.GetMigrations().ToList();
        applied.Should().Contain("20261213120000_MultiHost",
            "the MultiHost migration must be applied to a fresh database");

        await using var connection = context.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync();
        }

        foreach (var table in HostColumnTables)
        {
            using var cmd = connection.CreateCommand();
            cmd.CommandText = $"SELECT COUNT(*) FROM pragma_table_info('{table}') WHERE name = 'host'";
            var result = await cmd.ExecuteScalarAsync();
            var count = result == null ? 0L : (long)result;
            count.Should().Be(1, $"table {table} must have a host column after the MultiHost migration");
        }
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        foreach (var file in _tempFiles)
        {
            try
            {
                File.Delete(file);
            }
            catch
            {
                // best-effort cleanup of the temp database
            }
        }
    }
}
