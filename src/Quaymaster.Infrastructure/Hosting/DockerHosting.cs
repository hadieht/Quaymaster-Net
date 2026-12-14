using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Quaymaster.Application.Abstractions;
using Quaymaster.Application.Background;
using Quaymaster.Application.Configuration;
using Quaymaster.Application.Docker;
using Quaymaster.Application.Maintenance;
using Quaymaster.Application.Errors;
using Quaymaster.Application.Operations;
using Quaymaster.Application.Safety;
using Quaymaster.Infrastructure;
using Quaymaster.Infrastructure.Streaming;

namespace Quaymaster.Infrastructure.Hosting;

/// <summary>
/// Runs after the database is ready: operations a crash left <c>running</c> are marked interrupted (never resumed), the
/// Docker bootstrap (version, self-detection) is attempted without blocking start-up - a
/// daemon that is down must not stop Quaymaster (reads then answer <c>docker_unavailable</c>). On stop, running operations
/// get a grace period and live streams are closed.
/// </summary>
internal sealed partial class DockerStartupService(
    IOperationManager operations,
    IRunRecoveryService runRecovery,
    IHostServiceResolver resolver,
    SseHub hub,
    QmConfig config,
    ILogger<DockerStartupService> log) : IHostedService
{
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var interrupted = 0;
        foreach (var hostName in config.Hosts.Keys)
        {
            interrupted += await operations.RecoverAsync(hostName, cancellationToken);
        }
        if (interrupted > 0)
        {
            Log.Interrupted(log, interrupted);
        }

        var runsInterrupted = await runRecovery.RecoverAsync(cancellationToken);
        if (runsInterrupted > 0)
        {
            Log.RunsInterrupted(log, runsInterrupted);
        }

        // Ignore lists are now per-host and loaded on demand via RefreshAsync in IgnoreList.
        // No need to pre-load them here.

        if (!config.DisableBackground)
        {
            // Run bootstrap for each host
            foreach (var hostName in config.Hosts.Keys)
            {
                var hostConfig = resolver.GetHost(hostName);
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var hostProvider = resolver.GetHostProvider(hostName);
                        var bootstrap = hostProvider.GetRequiredService<DockerBootstrap>();
                        await bootstrap.EnsureReadyAsync(CancellationToken.None);
                        
                        // Update HostConfig with self-detection results
                        var safetyPolicy = hostConfig.SafetyPolicy;
                        var self = safetyPolicy.Self;
                        if (self.ContainerId is not null)
                        {
                            hostConfig.SelfContainerId = self.ContainerId;
                        }
                        if (self.Project is not null)
                        {
                            hostConfig.SelfProject = self.Project;
                        }
                    }
                    catch (AppException e)
                    {
                        Log.DockerNotReady(log, $"Host {hostName}: {e.Message}");
                    }
                }, CancellationToken.None);
            }
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        hub.CloseAll("server stopping");
        await operations.DrainAsync(TimeSpan.FromSeconds(10));
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 150, Level = LogLevel.Warning, Message = "{Count} operation(s) left running by a previous crash were marked failed (interrupted)")]
        public static partial void Interrupted(ILogger logger, int count);

        [LoggerMessage(EventId = 152, Level = LogLevel.Error, Message = "{Count} maintenance run(s) were in progress when Quaymaster stopped; they are interrupted, never resumed (see the run guidance)")]
        public static partial void RunsInterrupted(ILogger logger, int count);

        [LoggerMessage(EventId = 151, Level = LogLevel.Warning, Message = "Docker is not available yet ({Reason}); requests answer docker_unavailable until it is")]
        public static partial void DockerNotReady(ILogger logger, string reason);
    }
}

/// <summary>Retention for the event history (QM_EVENT_RETENTION_DAYS) and stats roll-ups (QM_STATS_RETENTION_HOURS).</summary>
internal sealed class RetentionTask(
    IHostServiceResolver resolver,
    QmConfig config,
    TimeProvider time) : IQMBackgroundTask
{
    public string Name => "retention";

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(5), time);
        do
        {
            await RunOnceAsync(stoppingToken);
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    internal async Task RunOnceAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        foreach (var host in config.Hosts.Keys)
        {
            var services = resolver.GetServices(host);
            _ = await services.EventQueries.PruneAsync(host, now.AddDays(-config.EventRetentionDays).ToUnixTimeMilliseconds(), ct);
            _ = await services.StatsSampler.PruneAsync(now.AddHours(-config.Stats.RetentionHours).ToUnixTimeMilliseconds() / 60_000, ct);
        }
    }
}
