using Quaymaster.Application.Configuration;
using Quaymaster.Application.Docker;
using Quaymaster.Application.Operations;
using Quaymaster.Application.Compose;
using Quaymaster.Application.Events;
using Quaymaster.Application.Stats;
using Quaymaster.Application.Updates;
using Quaymaster.Application.Storage;
using Quaymaster.Application.Streaming;
using Quaymaster.Application.Background;
using Quaymaster.Application.Monitoring;
using Quaymaster.Application.Maintenance;
using Quaymaster.Domain.Safety;

namespace Quaymaster.Application.Abstractions;

/// <summary>
/// Resolves per-host services from the aggregate context.
/// </summary>
public interface IHostServiceResolver
{
    HostConfig GetHost(string name);
    HostServices GetServices(string name);
    IServiceProvider GetHostProvider(string name);
    IReadOnlyDictionary<string, HostConfig> GetHosts();
    string DefaultHost { get; }
}

/// <summary>
/// Configuration and connection for a single Docker host.
/// </summary>
public sealed class HostConfig
{
    public required string Name { get; init; }
    public required string Endpoint { get; init; }
    public required IDockerEngine Engine { get; init; }
    public required SafetyPolicy SafetyPolicy { get; init; }
    public string? SelfContainerId { get; set; }
    public string? SelfProject { get; set; }
    public IReadOnlyList<string> MountRoots { get; init; } = [];
}

/// <summary>
/// All per-host services for a single Docker host.
/// </summary>
public sealed class HostServices
{
    public required IContainerService Containers { get; init; }
    public required IComposeService Compose { get; init; }
    public required IInventoryService Inventory { get; init; }
    public required IDiskUsageService DiskUsage { get; init; }
    public required IStatsSampler StatsSampler { get; init; }
    public required IImageOps ImageOps { get; init; }
    public required IUpdateService UpdateService { get; init; }
    public required IImageCleanupService ImageCleanup { get; init; }
    public required IStorageCleanupService StorageCleanup { get; init; }
    public required IContainerQueries Queries { get; init; }
    public required IEventQueries EventQueries { get; init; }
    public required ISystemService System { get; init; }
    public required IOperationManager Operations { get; init; }
    public required IIgnoreService Ignore { get; init; }
    public required IMonitorSettingsService Monitors { get; init; }
    public required Broadcaster<DockerEventRecord> EventFeed { get; init; }
    public required Broadcaster<StatsSampleEvent> StatsFeed { get; init; }

    /// <summary>Background tasks to run for this host (EventWatcher, StatsSampler).</summary>
    public required IReadOnlyList<IQMBackgroundTask> BackgroundTasks { get; init; }

    // Maintenance services (T4b)
    public required IRunService RunService { get; init; }
    public required IRunExecutor RunExecutor { get; init; }
    public required IRunRecoveryService RunRecovery { get; init; }
    public required IStandaloneService StandaloneService { get; init; }
    public required IMaintenanceStreamFeed MaintenanceFeed { get; init; }
}

/// <summary>
/// Aggregate context holding all host configurations and services.
/// </summary>
public sealed class QmContext
{
    public required QmConfig Config { get; init; }
    public required Dictionary<string, HostConfig> Hosts { get; init; }
    public required Dictionary<string, HostServices> HostServices { get; init; }
    public required Dictionary<string, IServiceProvider> HostProviders { get; init; }
    public required string DefaultHost { get; init; }
}