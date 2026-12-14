using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Quaymaster.Application.Maintenance;
using Quaymaster.Application.Operations;
using Quaymaster.Application.Configuration;
using Quaymaster.Application.Abstractions;
using Quaymaster.Application.Monitoring;
using Quaymaster.Application.Safety;
using Quaymaster.Application.Updates;
using Quaymaster.Application.Auth;
using Quaymaster.Domain.Maintenance;
using Quaymaster.Domain.Registry;
using Quaymaster.Domain.Updates;
using Quaymaster.Domain.Safety;

namespace Quaymaster.UnitTests.Maintenance;

public sealed class RunExecutorHostIsolationTests
{
    [Fact]
    public async Task Run_execution_is_scoped_to_host_via_operation_context()
    {
        var runs = new FakeRunStore();
        var rollback = new FakeRollbackStore();
        var images = new FakeImages();
        var env = new FakeEnv(images);
        var notes = new CollectingSink();
        var gateway = Substitute.For<IMutationGateway>();
        gateway.Policy.Returns(new SafetyPolicy(new SafetyOptions(false, [], [], [])));
        var gate = new MaintenanceGate();
        var windows = Substitute.For<IWindowStore>();
        var planner = Substitute.For<IPlanService>();
        var quarantine = Substitute.For<IQuarantineService>();
        var staged = Substitute.For<IStagedStore>();
        var updates = Substitute.For<IUpdateService>();
        var hooks = new RunHooks();
        var config = QmConfigLoader.Load(
            new Dictionary<string, string?> { ["QM_SECRET_KEY"] = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)(i * 7)).ToArray()), ["QM_DEFAULT_HOST"] = "alpha" },
            new NoFiles());

        // Shared fake time provider with sleep that advances time for health checks
        var clock = new FakeTimeProvider();
        
        // Configure health probe to return healthy (200) for multiple polls
        var probe = new FakeProbe();
        for (int i = 0; i < 10; i++)
        {
            probe.Answers.Enqueue(200);
        }
        var health = new HealthGate(env, probe, new HealthTimings { PollMs = 100, Sleep = (ms, _) => { clock.Advance(TimeSpan.FromMilliseconds(ms)); return Task.CompletedTask; } }, clock);

        var executor = new RunExecutor(runs, rollback, staged, quarantine, images, planner, env, health, windows, notes, gateway, gate, updates, hooks, config, clock);

        // Set up a run on host "alpha"
        var runId = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var plan = RunWorld.BuildPlan(new RunWorld.SvcSpec("web", "cid1", "nginx:1.27"));
        await runs.InsertAsync("alpha", new NewRun(runId, "update", "manual", "shop", RunStatuses.AwaitingApproval, null, plan, "admin", new JsonObject(), now, ApprovalExpiresAt: now + 3_600_000), CancellationToken.None);
        await runs.ApproveAsync("alpha", runId, "admin", plan.PlanHash, now, CancellationToken.None);
        
        // Configure the env with the "web" service for execution (matching RunWorld constants)
        const string Old = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        const string New = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
        images.Tags["nginx:1.27"] = Old;
        images.Tags[Old] = Old;
        images.Tags[RunWorld.Digest] = New; // Use RunWorld.Digest for the pull result
        images.PullResults[RunWorld.Digest] = New;
        env.Services["web"] = new FakeEnv.Svc { Ref = "nginx:1.27", Image = Old, Ids = ["cid1"], State = "running", Healthy = true };

        // Set up the planner to return the same plan
        planner.PlanProjectAsync(Arg.Any<PlanRequest>(), Arg.Any<CancellationToken>()).Returns(plan);

        // Execute with host "beta" context - this must fail closed before the shared planner is consulted.
        await runs.InsertAsync("beta", new NewRun(runId, "update", "manual", "shop", RunStatuses.AwaitingApproval, null, plan, "admin", new JsonObject(), now, ApprovalExpiresAt: now + 3_600_000), CancellationToken.None);
        await runs.ApproveAsync("beta", runId, "admin", plan.PlanHash, now, CancellationToken.None);
        planner.ClearReceivedCalls();
        var betaExecution = () => executor.ExecuteAsync(runId, new FakeOperationContext { Host = "beta" }, CancellationToken.None);
        await betaExecution.Should().ThrowAsync<Quaymaster.Application.Errors.AppException>();
        await planner.DidNotReceive().PlanProjectAsync(Arg.Any<PlanRequest>(), Arg.Any<CancellationToken>());

        // Execute with host "alpha" context - should work
        var ctxAlpha = new FakeOperationContext { Host = "alpha" };
        var statusAlpha = await executor.ExecuteAsync(runId, ctxAlpha, CancellationToken.None);
        statusAlpha.Should().Be(RunStatuses.Completed);

        // Verify run was updated on host "alpha"
        var runAlpha = await runs.GetAsync("alpha", runId, CancellationToken.None);
        runAlpha!.Info.Status.Should().Be(RunStatuses.Completed);

        // Verify the run on host "beta" remains approved and untouched.
        var runBeta = await runs.GetAsync("beta", runId, CancellationToken.None);
        runBeta!.Info.Status.Should().Be(RunStatuses.Approved);
    }

    [Fact]
    public async Task Restore_is_scoped_to_host_via_operation_context()
    {
        var runs = new FakeRunStore();
        var rollback = new FakeRollbackStore();
        var images = new FakeImages();
        var env = new FakeEnv(images);
        var notes = new CollectingSink();
        var gateway = Substitute.For<IMutationGateway>();
        var gate = new MaintenanceGate();
        var health = new HealthGate(env, new FakeProbe(), new HealthTimings { PollMs = 100, Sleep = (ms, _) => Task.CompletedTask }, new FakeTimeProvider());
        var windows = Substitute.For<IWindowStore>();
        var planner = Substitute.For<IPlanService>();
        var quarantine = Substitute.For<IQuarantineService>();
        var staged = Substitute.For<IStagedStore>();
        var updates = Substitute.For<IUpdateService>();
        var hooks = new RunHooks();
        var config = QmConfigLoader.Load(
            new Dictionary<string, string?> { ["QM_SECRET_KEY"] = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)(i * 7)).ToArray()), ["QM_DEFAULT_HOST"] = "alpha" },
            new NoFiles());

        var executor = new RunExecutor(runs, rollback, staged, quarantine, images, planner, env, health, windows, notes, gateway, gate, updates, hooks, config, new FakeTimeProvider());

        // Set up a completed run on host "alpha" with a recovery point
        var runId = Guid.NewGuid().ToString();
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var plan = RunWorld.BuildPlan(new RunWorld.SvcSpec("web", "cid1", "nginx:1.27"));
        await runs.InsertAsync("alpha", new NewRun(runId, "update", "manual", "shop", RunStatuses.Completed, null, plan, "admin", new JsonObject(), now), CancellationToken.None);
        await runs.FinishAsync("alpha", runId, RunStatuses.Completed, new RunResult([new ServiceResult("web", "updated", "done")], "done"), null, "done", now, CancellationToken.None);
        var rbTag = ImageReferences.RollbackTag("shop", "web", runId);
        var oldImageId = "sha256:old-image-id";
        images.Tags["nginx:1.27"] = oldImageId;
        await rollback.PutAsync(new RollbackPoint(rbTag, runId, "shop", "web", "web-1", "nginx:1.27", oldImageId, now, now + 86400000, false), CancellationToken.None);
        images.Tags[rbTag] = oldImageId;
        
        // Configure the env with the "web" service for the restore
        env.Services["web"] = new FakeEnv.Svc { Ref = "nginx:1.27", Image = oldImageId, Ids = ["cid1"], State = "running", Healthy = true };

        // Restore with host "alpha" context - should work
        var ctxAlpha = new FakeOperationContext { Host = "alpha" };
        await executor.RestoreAsync(runId, null, new Actor("admin", null), ctxAlpha, CancellationToken.None);

        // Verify run steps were recorded on host "alpha"
        var runAlpha = await runs.GetAsync("alpha", runId, CancellationToken.None);
        runAlpha!.Steps.Should().Contain(s => s.Step == "restore");

        // Verify run on host "beta" is untouched
        var runBeta = await runs.GetAsync("beta", runId, CancellationToken.None);
        runBeta.Should().BeNull();
    }

    private sealed class NoFiles : IFileReader
    {
        public string ReadAllText(string path) => throw new FileNotFoundException(path);
    }
}