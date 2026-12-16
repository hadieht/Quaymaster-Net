using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Quaymaster.Infrastructure.Persistence.Migrations;

/// <summary>
/// Ignored targets are per host: the Baseline <c>UNIQUE (kind, name, working_dir)</c> constraint predates the
/// <c>host</c> column (added by MultiHost), so ignoring a same-named target on a second host violated it. SQLite cannot
/// alter a table constraint, so the table is rebuilt with <c>UNIQUE (host, kind, name, working_dir)</c>. Every row is
/// copied with its id (ids are referenced by <c>DELETE /ignored/{id}</c>), the <c>AUTOINCREMENT</c> sequence carries
/// over, and the whole migration runs in EF's migration transaction, so a failure leaves the old table untouched.
/// </summary>
public partial class IgnoredTargetsPerHost : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(@"
CREATE TABLE ignored_targets_new (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  kind TEXT NOT NULL CHECK (kind IN ('project','container')),
  name TEXT NOT NULL,
  working_dir TEXT NOT NULL DEFAULT '',
  ignored_at INTEGER NOT NULL,
  ignored_by TEXT NOT NULL,
  host TEXT NOT NULL DEFAULT 'local',
  UNIQUE (host, kind, name, working_dir)
);
INSERT INTO ignored_targets_new (id, kind, name, working_dir, ignored_at, ignored_by, host)
SELECT id, kind, name, working_dir, ignored_at, ignored_by, host FROM ignored_targets;
DROP TABLE ignored_targets;
ALTER TABLE ignored_targets_new RENAME TO ignored_targets;
CREATE INDEX IF NOT EXISTS ignored_targets_host ON ignored_targets(host);
");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Back to the host-less constraint. A target ignored on several hosts keeps only its oldest row (lowest id),
        // which is all the old constraint can represent.
        migrationBuilder.Sql(@"
CREATE TABLE ignored_targets_old (
  id INTEGER PRIMARY KEY AUTOINCREMENT,
  kind TEXT NOT NULL CHECK (kind IN ('project','container')),
  name TEXT NOT NULL,
  working_dir TEXT NOT NULL DEFAULT '',
  ignored_at INTEGER NOT NULL,
  ignored_by TEXT NOT NULL,
  host TEXT NOT NULL DEFAULT 'local',
  UNIQUE (kind, name, working_dir)
);
INSERT OR IGNORE INTO ignored_targets_old (id, kind, name, working_dir, ignored_at, ignored_by, host)
SELECT id, kind, name, working_dir, ignored_at, ignored_by, host FROM ignored_targets ORDER BY id;
DROP TABLE ignored_targets;
ALTER TABLE ignored_targets_old RENAME TO ignored_targets;
CREATE INDEX IF NOT EXISTS ignored_targets_host ON ignored_targets(host);
");
    }
}
