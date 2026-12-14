using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Quaymaster.Application.Maintenance;
using Quaymaster.Infrastructure.Persistence;
using Quaymaster.Infrastructure.Persistence.Repositories;
using System.Text.Json.Nodes;

namespace Quaymaster.UnitTests.Maintenance;

public sealed class RunStoreHostIsolationTests
{
    [Fact]
    public async Task Reads_mutations_lists_and_recovery_are_limited_to_the_requested_host()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using (var context = new AppDbContext(options))
        {
            await context.Database.ExecuteSqlRawAsync(
                "CREATE TABLE runs (id TEXT PRIMARY KEY, kind TEXT NOT NULL, trigger TEXT NOT NULL, schedule_id TEXT, occurrence_utc INTEGER, window_id TEXT, window_end_utc INTEGER, target TEXT NOT NULL, status TEXT NOT NULL, reason TEXT, plan TEXT, plan_hash TEXT, requested_by TEXT NOT NULL, approval_expires_at INTEGER, approved_by TEXT, approved_at INTEGER, approved_plan_hash TEXT, result TEXT, guidance TEXT, created_at INTEGER NOT NULL, started_at INTEGER, finished_at INTEGER, options TEXT NOT NULL DEFAULT '{{}}', host TEXT NOT NULL DEFAULT 'local')");
            await context.Database.ExecuteSqlRawAsync(
                "CREATE TABLE run_steps (id INTEGER PRIMARY KEY AUTOINCREMENT, run_id TEXT NOT NULL, seq INTEGER NOT NULL, service TEXT, step TEXT NOT NULL, status TEXT NOT NULL, started_at INTEGER NOT NULL, finished_at INTEGER, detail TEXT)");
            await context.Database.ExecuteSqlRawAsync(
                "CREATE TABLE intents (id INTEGER PRIMARY KEY AUTOINCREMENT, operation_id TEXT NOT NULL, service TEXT, action TEXT NOT NULL, from_image TEXT, to_image TEXT, container_ids_before TEXT NOT NULL DEFAULT '{{}}', created_at INTEGER NOT NULL, completed_at INTEGER)");
            await context.Database.ExecuteSqlRawAsync("CREATE INDEX IF NOT EXISTS runs_host ON runs(host)");
        }

        var store = new RunStore(new ContextFactory(options));
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var hostA = "alpha";
        var hostB = "beta";

        // Insert runs on different hosts
        await store.InsertAsync(hostA, new NewRun("run-a", "update", "manual", "project-a", "awaiting_approval", null, null, "admin", new JsonObject(), now, null, null, null, now + 3_600_000), CancellationToken.None);
        await store.InsertAsync(hostB, new NewRun("run-b", "update", "manual", "project-b", "awaiting_approval", null, null, "admin", new JsonObject(), now, null, null, null, now + 3_600_000), CancellationToken.None);

        // Get: host A's run not visible from host B
        (await store.GetAsync(hostB, "run-a", CancellationToken.None)).Should().BeNull();
        (await store.GetAsync(hostA, "run-a", CancellationToken.None)).Should().NotBeNull();

        // GetMeta: host A's run not visible from host B
        (await store.GetMetaAsync(hostB, "run-a", CancellationToken.None)).Should().BeNull();
        (await store.GetMetaAsync(hostA, "run-a", CancellationToken.None)).Should().NotBeNull();

        // List: filtered by host
        var listA = await store.ListAsync(hostA, 10, null, null, CancellationToken.None);
        listA.Should().ContainSingle().Which.Id.Should().Be("run-a");
        var listB = await store.ListAsync(hostB, 10, null, null, CancellationToken.None);
        listB.Should().ContainSingle().Which.Id.Should().Be("run-b");

        // Approve: only works on correct host
        (await store.ApproveAsync(hostB, "run-a", "admin", "hash", now, CancellationToken.None)).Should().BeFalse();
        (await store.ApproveAsync(hostA, "run-a", "admin", "hash", now, CancellationToken.None)).Should().BeTrue();

        // MarkRunning: only works on correct host
        (await store.MarkRunningAsync(hostB, "run-a", now, CancellationToken.None)).Should().BeFalse();
        (await store.MarkRunningAsync(hostA, "run-a", now, CancellationToken.None)).Should().BeTrue();

        // Finish: only works on correct host
        await store.FinishAsync(hostB, "run-a", "completed", null, null, null, now, CancellationToken.None);
        var runA = await store.GetAsync(hostA, "run-a", CancellationToken.None);
        runA!.Info.Status.Should().Be("running"); // not finished because host was wrong

        await store.FinishAsync(hostA, "run-a", "completed", null, null, null, now, CancellationToken.None);
        runA = await store.GetAsync(hostA, "run-a", CancellationToken.None);
        runA!.Info.Status.Should().Be("completed");

        // ExpireApprovals: only affects runs on that host
        await store.InsertAsync(hostA, new NewRun("run-a2", "update", "manual", "project-a", "awaiting_approval", null, null, "admin", new JsonObject(), now, null, null, null, now - 1000), CancellationToken.None);
        await store.InsertAsync(hostB, new NewRun("run-b2", "update", "manual", "project-b", "awaiting_approval", null, null, "admin", new JsonObject(), now, null, null, null, now - 1000), CancellationToken.None);
        var expiredA = await store.ExpireApprovalsAsync(hostA, now, CancellationToken.None);
        expiredA.Should().ContainSingle().Which.Id.Should().Be("run-a2");
        (await store.GetAsync(hostA, "run-a2", CancellationToken.None))!.Info.Status.Should().Be("skipped");
        (await store.GetAsync(hostB, "run-b2", CancellationToken.None))!.Info.Status.Should().Be("awaiting_approval");

        // InterruptRunning: only affects runs on that host
        await store.InsertAsync(hostA, new NewRun("run-a3", "update", "manual", "project-a", "running", null, null, "admin", new JsonObject(), now), CancellationToken.None);
        await store.InsertAsync(hostB, new NewRun("run-b3", "update", "manual", "project-b", "running", null, null, "admin", new JsonObject(), now), CancellationToken.None);
        var interruptedA = await store.InterruptRunningAsync(hostA, now, CancellationToken.None);
        interruptedA.Should().ContainSingle().Which.Id.Should().Be("run-a3");
        (await store.GetAsync(hostA, "run-a3", CancellationToken.None))!.Info.Status.Should().Be("interrupted");
        (await store.GetAsync(hostB, "run-b3", CancellationToken.None))!.Info.Status.Should().Be("running");

        // InterruptApproved: only affects runs on that host
        await store.InsertAsync(hostA, new NewRun("run-a4", "update", "manual", "project-a", "approved", null, null, "admin", new JsonObject(), now), CancellationToken.None);
        await store.InsertAsync(hostB, new NewRun("run-b4", "update", "manual", "project-b", "approved", null, null, "admin", new JsonObject(), now), CancellationToken.None);
        (await store.InterruptApprovedAsync(hostA, now, CancellationToken.None)).Should().Be(1);
        (await store.GetAsync(hostA, "run-a4", CancellationToken.None))!.Info.Status.Should().Be("interrupted");
        (await store.GetAsync(hostB, "run-b4", CancellationToken.None))!.Info.Status.Should().Be("approved");

        // Steps: scoped by host via runId
        var stepId = await store.StartStepAsync(hostA, "run-a", 1, "svc", "deploy", now, CancellationToken.None);
        await store.FinishStepAsync(hostA, stepId, "succeeded", null, now, CancellationToken.None);
        var runDetail = await store.GetAsync(hostA, "run-a", CancellationToken.None);
        runDetail!.Steps.Should().ContainSingle(s => s.Step == "deploy" && s.Status == "succeeded");

        // FailOpenSteps: scoped by host via runId
        await store.StartStepAsync(hostA, "run-a", 2, "svc", "health", now, CancellationToken.None);
        await store.FailOpenStepsAsync(hostA, "run-a", now, CancellationToken.None);
        runDetail = await store.GetAsync(hostA, "run-a", CancellationToken.None);
        runDetail!.Steps.Should().Contain(s => s.Step == "health" && s.Status == "failed");

        // Intents: scoped by host
        var intentId = await store.AddIntentAsync(hostA, new NewIntent("run-a", "svc", "deploy", "from", "to", ["cid"]), now, CancellationToken.None);
        var openA = await store.OpenIntentsAsync(hostA, "run-a", CancellationToken.None);
        openA.Should().ContainSingle().Which.Id.Should().Be(intentId);
        var openB = await store.OpenIntentsAsync(hostB, "run-a", CancellationToken.None);
        openB.Should().BeEmpty();

        await store.CompleteIntentAsync(hostA, intentId, now, CancellationToken.None);
        (await store.OpenIntentsAsync(hostA, "run-a", CancellationToken.None)).Should().BeEmpty();
    }

    private sealed class ContextFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);

        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(new AppDbContext(options));
    }
}