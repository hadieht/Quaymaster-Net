using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Quaymaster.Infrastructure.Persistence.Migrations;

/// <summary>
/// Dynamic host registration: <c>host_configs</c> holds every registered Docker host (seeded from <c>QM_HOSTS</c> on
/// the first start after this migration; the database is the source of truth afterwards). Safety columns are
/// <c>NULL</c> when the host inherits the global setting; list columns hold a JSON string array.
/// </summary>
public partial class HostConfigs : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(@"
CREATE TABLE IF NOT EXISTS host_configs (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  name TEXT NOT NULL COLLATE NOCASE UNIQUE,
  endpoint TEXT NOT NULL,
  safety_read_only INTEGER NULL CHECK (safety_read_only IS NULL OR safety_read_only IN (0, 1)),
  safety_managed_scope TEXT NULL,
  safety_visible_scope TEXT NULL,
  safety_protected_names TEXT NULL,
  safety_self_container TEXT NULL,
  created_at INTEGER NOT NULL
);
");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP TABLE IF EXISTS host_configs;");
    }
}
