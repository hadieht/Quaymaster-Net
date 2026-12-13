using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Quaymaster.Infrastructure.Persistence.Migrations;

/// <summary>
/// Multi-host support: hosts table + host column on per-host tables.
/// </summary>
public partial class MultiHost : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Hosts table
        migrationBuilder.Sql(@"
CREATE TABLE IF NOT EXISTS hosts (
  name TEXT PRIMARY KEY,
  endpoint TEXT NOT NULL,
  labels TEXT NOT NULL DEFAULT '{}',
  enabled INTEGER NOT NULL DEFAULT 1,
  created_at INTEGER NOT NULL
);
CREATE INDEX IF NOT EXISTS hosts_enabled ON hosts(enabled);
");

        // Add host column to events
        migrationBuilder.Sql("ALTER TABLE events ADD COLUMN host TEXT NOT NULL DEFAULT 'local';");
        migrationBuilder.Sql("CREATE INDEX IF NOT EXISTS events_host ON events(host);");

        // Recreate stats_rollups with host in PK (WITHOUT ROWID)
        migrationBuilder.Sql(@"
CREATE TABLE stats_rollups_new (
  host TEXT NOT NULL,
  container_id TEXT NOT NULL,
  minute INTEGER NOT NULL,
  name TEXT NOT NULL,
  samples INTEGER NOT NULL,
  cpu_avg REAL NOT NULL, cpu_max REAL NOT NULL,
  mem_avg REAL NOT NULL, mem_max REAL NOT NULL,
  net_rx INTEGER NOT NULL, net_tx INTEGER NOT NULL,
  blk_read INTEGER NOT NULL, blk_write INTEGER NOT NULL,
  PRIMARY KEY (host, container_id, minute)
) WITHOUT ROWID;
INSERT INTO stats_rollups_new (host, container_id, minute, name, samples, cpu_avg, cpu_max, mem_avg, mem_max, net_rx, net_tx, blk_read, blk_write)
SELECT 'local', container_id, minute, name, samples, cpu_avg, cpu_max, mem_avg, mem_max, net_rx, net_tx, blk_read, blk_write
FROM stats_rollups;
DROP TABLE stats_rollups;
ALTER TABLE stats_rollups_new RENAME TO stats_rollups;
CREATE INDEX IF NOT EXISTS stats_minute ON stats_rollups(minute);
");

        // Add host column to ignored_targets
        migrationBuilder.Sql("ALTER TABLE ignored_targets ADD COLUMN host TEXT NOT NULL DEFAULT 'local';");
        migrationBuilder.Sql("CREATE INDEX IF NOT EXISTS ignored_targets_host ON ignored_targets(host);");

        // Add host column to operations
        migrationBuilder.Sql("ALTER TABLE operations ADD COLUMN host TEXT NOT NULL DEFAULT 'local';");
        migrationBuilder.Sql("CREATE INDEX IF NOT EXISTS operations_host ON operations(host);");

        // Add host column to runs
        migrationBuilder.Sql("ALTER TABLE runs ADD COLUMN host TEXT NOT NULL DEFAULT 'local';");
        migrationBuilder.Sql("CREATE INDEX IF NOT EXISTS runs_host ON runs(host);");

        // Add host column to notification_deliveries
        migrationBuilder.Sql("ALTER TABLE notification_deliveries ADD COLUMN host TEXT;");
        migrationBuilder.Sql("CREATE INDEX IF NOT EXISTS notification_deliveries_host ON notification_deliveries(host);");

        // Add host column to schedule_occurrences
        migrationBuilder.Sql("ALTER TABLE schedule_occurrences ADD COLUMN host TEXT NOT NULL DEFAULT 'local';");
        migrationBuilder.Sql("CREATE INDEX IF NOT EXISTS schedule_occurrences_host ON schedule_occurrences(host);");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP TABLE IF EXISTS hosts;");
        
        // Note: Reverting the stats_rollups table requires the original schema
        // This is a one-way migration for simplicity
    }
}
