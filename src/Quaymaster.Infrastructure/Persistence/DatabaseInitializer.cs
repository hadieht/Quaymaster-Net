using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Quaymaster.Application.Abstractions;
using Quaymaster.Application.Configuration;
using Quaymaster.Infrastructure.Files;

namespace Quaymaster.Infrastructure.Persistence;

/// <summary>
/// Prepares the data directory (0700), the database file (0600, WAL) and applies pending migrations. Refuses to start
/// on a database whose schema is newer than this build, and takes a <c>VACUUM INTO</c> backup before upgrading an
/// existing database.
/// </summary>
internal sealed class DatabaseInitializer(
    QmConfig config,
    IDbContextFactory<AppDbContext> factory,
    ILogger<DatabaseInitializer> log) : IDatabaseInitializer
{
    public async Task InitializeAsync(CancellationToken ct)
    {
        FilePermissions.EnsureDirectory(config.DataDir);
        EnsureDatabaseFile(config.DatabaseFile);

        await using var db = await factory.CreateDbContextAsync(ct);
        var all = db.Database.GetMigrations().ToList();
        var known = all.ToHashSet(StringComparer.Ordinal);
        var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToList();
        var newer = applied.Where(m => !known.Contains(m)).Order(StringComparer.Ordinal).ToList();
        if (newer.Count > 0)
        {
            var message = NewerSchemaMessage(config.DataDir, config.DatabaseFile, newer, all.Count > 0 ? all[^1] : "(none)");
            Log.DatabaseSchemaNewer(log, message);
            throw new DatabaseSchemaTooNewException(message);
        }

        var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToList();
        if (pending.Count == 0)
        {
            return;
        }

        if (applied.Count > 0)
        {
            var backup = Path.Combine(config.DataDir, $"backup-pre-{pending[0]}.db");
            await db.Database.ExecuteSqlRawAsync("VACUUM INTO {0}", [backup], ct);
            FilePermissions.Restrict(backup);
            Log.DatabaseBackedUp(log, backup);
        }

        await db.Database.MigrateAsync(ct);
        Log.MigrationsApplied(log, pending.Count, pending[^1]);
    }

    /// <summary>
    /// The refusal for a database migrated by a newer build (typically an image-only rollback). Names the migrations
    /// this build does not know, the backup the newer build took right before applying the first of them
    /// (<c>backup-pre-&lt;migration&gt;.db</c>, the snapshot that matches this build) and the two ways out.
    /// </summary>
    internal static string NewerSchemaMessage(string dataDir, string databaseFile, IReadOnlyList<string> newer, string newestKnown)
    {
        var backup = Path.Combine(dataDir, $"backup-pre-{newer[0]}.db");
        var backupState = File.Exists(backup)
            ? $"The matching backup exists: {backup}."
            : $"The matching backup {backup} was not found; restore a backup taken while this build was running instead.";
        return
            $"Database schema is newer than this build: {newer.Count} migration(s) applied by a newer Quaymaster are unknown here " +
            $"({string.Join(", ", newer)}; this build's newest is {newestKnown}). Refusing to start so the newer schema is not " +
            $"misread or damaged. To roll back to this build: stop Quaymaster, keep a copy of {databaseFile}, replace it with the " +
            $"backup taken before the upgrade, delete quaymaster.db-wal / quaymaster.db-shm, then start this build. {backupState} " +
            "Anything recorded since that backup is lost; to keep it, run the newer build instead. Runbook: docs/OPERATIONS.md#rolling-back-to-an-older-build.";
    }

    private static void EnsureDatabaseFile(string file)
    {
        if (File.Exists(file))
        {
            FilePermissions.Restrict(file);
            return;
        }

        // Create it ourselves with 0600 so SQLite (and its -wal/-shm companions, which inherit the mode) never
        // exists with looser permissions, not even for a moment.
        using var stream = new FileStream(file, FilePermissions.Options(FileMode.CreateNew, FileAccess.Write));
    }
}

/// <summary>
/// The database was migrated by a newer Quaymaster build (e.g. after an image-only rollback). Startup is refused; the
/// message says which backup to restore. Derives from <see cref="InvalidOperationException"/> like the refusal it replaces.
/// </summary>
public sealed class DatabaseSchemaTooNewException(string message) : InvalidOperationException(message);
