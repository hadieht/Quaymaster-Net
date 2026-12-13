using Quaymaster.Application.Configuration;
using Quaymaster.Application.Docker;
using Quaymaster.Application.Compose;
using Quaymaster.Application.Events;
using Quaymaster.Application.Stats;
using Quaymaster.Application.Updates;
using Quaymaster.Application.Storage;
using Quaymaster.Domain.Safety;

namespace Quaymaster.Application.Abstractions;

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
}

/// <summary>
/// Aggregate context holding all host configurations and services.
/// </summary>
public sealed class QmContext
{
    public required QmConfig Config { get; init; }
    public required Dictionary<string, HostConfig> Hosts { get; init; }
    public required Dictionary<string, HostServices> HostServices { get; init; }
    public required string DefaultHost { get; init; }
}