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

    /// <summary>
    /// The registered hosts, in registration order. Backed by the <c>host_configs</c> table (seeded from
    /// <c>QM_HOSTS</c> on first start) plus every host added at runtime through <see cref="AddHostAsync"/>.
    /// </summary>
    IReadOnlyDictionary<string, HostConfig> GetHosts();
    string DefaultHost { get; }

    /// <summary>
    /// Persists a new host and builds its services so it is usable immediately. Throws <c>409 conflict</c> when a host
    /// with the same name (case-insensitive) already exists. Background collectors for the new host start on the next
    /// restart.
    /// </summary>
    Task<HostConfig> AddHostAsync(HostRegistration registration, CancellationToken ct);
}

/// <summary>
/// Which host a per-host service instance belongs to. <see cref="IsDefault"/> matters for state that is NOT stored per
/// host yet: <c>rollback_points</c> and <c>staged_images</c> have no host column (rows are keyed by tag only, and the same
/// pull on two hosts yields the same staged tag), so their retention cannot be attributed to a host. Only the default
/// host, where maintenance runs, acts on those rows; services on any other host must never write them.
/// </summary>
public sealed record HostIdentity(string Name, bool IsDefault)
{
    /// <summary>Services built without a host (unit tests, single-host wiring) behave as the default host.</summary>
    public static readonly HostIdentity DefaultHost = new("local", true);
}

/// <summary>A host to register at runtime (<c>POST /system/hosts</c>).</summary>
public sealed record HostRegistration(string Name, string Endpoint, HostSafetyOverrides Safety);

/// <summary>
/// Per-host safety overrides as stored in <c>host_configs</c>. A <c>null</c> member inherits the global setting.
/// <para>
/// The global settings (<c>QM_READ_ONLY</c>, <c>QM_MANAGED_SCOPE</c>, <c>QM_VISIBLE_SCOPE</c>, <c>QM_PROTECTED</c>) are a
/// hard ceiling: an override may only <em>tighten</em> them. <see cref="Loosenings"/> lists what would loosen them (the
/// API rejects such a registration with 400) and <see cref="Resolve"/> fails closed for rows that were stored before
/// that rule existed: a loosening member is ignored and the global value applies.
/// </para>
/// </summary>
public sealed record HostSafetyOverrides(
    bool? ReadOnly = null,
    IReadOnlyList<string>? ManagedScope = null,
    IReadOnlyList<string>? VisibleScope = null,
    IReadOnlyList<string>? ProtectedNames = null,
    string? SelfContainer = null)
{
    public static readonly HostSafetyOverrides None = new();

    /// <summary>
    /// The effective safety configuration: overrides on top of the global settings, never looser than them.
    /// Read-only is on when either side turns it on; a scope override applies only when it narrows the global scope;
    /// protected names are the union of both lists.
    /// </summary>
    public HostSafetyConfig Resolve(QmConfig global)
    {
        ArgumentNullException.ThrowIfNull(global);
        return new HostSafetyConfig(
            global.ReadOnly || ReadOnly == true,
            ManagedScope is { } managed && HostSafetyRules.NarrowsScope(managed, global.ManagedScope) ? managed : global.ManagedScope,
            VisibleScope is { } visible && HostSafetyRules.NarrowsScope(visible, global.VisibleScope) ? visible : global.VisibleScope,
            HostSafetyRules.Union(global.ProtectedNames, ProtectedNames),
            SelfContainer);
    }

    /// <summary>Every member that would loosen the global safety settings; empty when the overrides only tighten them.</summary>
    public IReadOnlyList<HostSafetyLoosening> Loosenings(QmConfig global)
    {
        ArgumentNullException.ThrowIfNull(global);
        var found = new List<HostSafetyLoosening>();
        if (ReadOnly == false && global.ReadOnly)
        {
            found.Add(new HostSafetyLoosening("readOnly", "QM_READ_ONLY is on for this instance; a host override cannot turn read-only off"));
        }

        if (ManagedScope is { } managed && !HostSafetyRules.NarrowsScope(managed, global.ManagedScope))
        {
            found.Add(new HostSafetyLoosening("managedScope", $"Every pattern must lie within QM_MANAGED_SCOPE ({string.Join(", ", global.ManagedScope)}) and the list must not be empty; a host override cannot widen it"));
        }

        if (VisibleScope is { } visible && !HostSafetyRules.NarrowsScope(visible, global.VisibleScope))
        {
            found.Add(new HostSafetyLoosening("visibleScope", $"Every pattern must lie within QM_VISIBLE_SCOPE ({string.Join(", ", global.VisibleScope)}) and the list must not be empty; a host override cannot widen it"));
        }

        if (ProtectedNames is { } names && HostSafetyRules.Missing(global.ProtectedNames, names) is { Count: > 0 } missing)
        {
            found.Add(new HostSafetyLoosening("protectedNames", $"Must keep every QM_PROTECTED entry; missing: {string.Join(", ", missing)}"));
        }

        return found;
    }

    /// <summary>The overrides that make <paramref name="effective"/> differ from the global settings (seeding).</summary>
    public static HostSafetyOverrides Diff(HostSafetyConfig effective, QmConfig global)
    {
        ArgumentNullException.ThrowIfNull(effective);
        ArgumentNullException.ThrowIfNull(global);
        return new HostSafetyOverrides(
            effective.ReadOnly == global.ReadOnly ? null : effective.ReadOnly,
            effective.ManagedScope.SequenceEqual(global.ManagedScope, StringComparer.Ordinal) ? null : effective.ManagedScope,
            effective.VisibleScope.SequenceEqual(global.VisibleScope, StringComparer.Ordinal) ? null : effective.VisibleScope,
            effective.ProtectedNames.SequenceEqual(global.ProtectedNames, StringComparer.Ordinal) ? null : effective.ProtectedNames,
            effective.SelfContainer is { } sc && !string.Equals(sc, global.SelfContainer, StringComparison.Ordinal) ? sc : null);
    }
}

/// <summary>One per-host safety override member that would loosen the global settings.</summary>
public sealed record HostSafetyLoosening(string Field, string Message);

/// <summary>Set rules behind "a host override may only tighten the global safety settings".</summary>
public static class HostSafetyRules
{
    /// <summary>
    /// A scope override narrows the global scope when the global scope is unrestricted (empty) or when every override
    /// pattern is provably covered by a global pattern (see <see cref="Covers"/>). An empty override means
    /// "unrestricted" and so never narrows a restricted global scope.
    /// </summary>
    public static bool NarrowsScope(IReadOnlyList<string> overrideScope, IReadOnlyList<string> globalScope)
    {
        ArgumentNullException.ThrowIfNull(overrideScope);
        ArgumentNullException.ThrowIfNull(globalScope);
        if (globalScope.Count == 0)
        {
            return true;
        }

        return overrideScope.Count > 0 && overrideScope.All(p => globalScope.Any(g => Covers(g, p)));
    }

    /// <summary>
    /// Whether every name the glob <paramref name="pattern"/> matches is also matched by the global glob
    /// <paramref name="global"/> (case-insensitive, like the policy). Decided conservatively: the same pattern, or a
    /// global <c>prefix*</c> (no other wildcard) whose prefix the pattern's literal start begins with - so
    /// <c>web-*</c> and <c>web-api</c> are covered by <c>web*</c> or <c>*</c>, while <c>w*</c> is not. Anything else
    /// counts as not covered (fail closed).
    /// </summary>
    public static bool Covers(string global, string pattern)
    {
        ArgumentNullException.ThrowIfNull(global);
        ArgumentNullException.ThrowIfNull(pattern);
        if (string.Equals(global, pattern, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!global.EndsWith('*'))
        {
            return false;
        }

        var prefix = global[..^1];
        if (prefix.IndexOfAny(['*', '?']) >= 0)
        {
            return false;
        }

        var firstWildcard = pattern.IndexOfAny(['*', '?']);
        var literalStart = firstWildcard < 0 ? pattern : pattern[..firstWildcard];
        return literalStart.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The global entries that <paramref name="overrideList"/> does not keep (case-insensitive).</summary>
    public static IReadOnlyList<string> Missing(IReadOnlyList<string> globalList, IReadOnlyList<string> overrideList)
    {
        ArgumentNullException.ThrowIfNull(globalList);
        ArgumentNullException.ThrowIfNull(overrideList);
        return [.. globalList.Where(g => !overrideList.Contains(g, StringComparer.OrdinalIgnoreCase))];
    }

    /// <summary>Global entries first, then the override's additional entries (case-insensitive de-duplication).</summary>
    public static IReadOnlyList<string> Union(IReadOnlyList<string> globalList, IReadOnlyList<string>? overrideList)
    {
        ArgumentNullException.ThrowIfNull(globalList);
        if (overrideList is null || overrideList.Count == 0)
        {
            return globalList;
        }

        return [.. globalList.Concat(overrideList).Distinct(StringComparer.OrdinalIgnoreCase)];
    }
}

/// <summary>A row of the <c>host_configs</c> table.</summary>
public sealed record StoredHost(string Name, string Endpoint, HostSafetyOverrides Safety, DateTimeOffset CreatedAt);

/// <summary>
/// Persistence of the registered Docker hosts (<c>host_configs</c>). The database is the source of truth for every
/// stored host (endpoint and safety overrides); <c>QM_HOSTS</c> only adds hosts that are not stored yet, so the
/// configured default host is always registered and the two can never disagree about which hosts exist.
/// </summary>
public interface IHostConfigStore
{
    /// <summary>
    /// Inserts every host of <paramref name="configured"/> (the <c>QM_HOSTS</c> hosts) whose name (case-insensitive) is
    /// not stored yet - stored rows are never changed - and returns every stored host in registration order.
    /// Synchronous: it runs once while the host context is built.
    /// </summary>
    IReadOnlyList<StoredHost> LoadAndEnsure(IReadOnlyList<StoredHost> configured);

    /// <summary>Inserts a host; returns <c>false</c> when the name (case-insensitive) is already taken.</summary>
    Task<bool> TryAddAsync(StoredHost host, CancellationToken ct);
}

/// <summary>Validation rules for host names and Docker endpoints (shared by <c>QM_HOSTS</c> and the API).</summary>
public static class HostRules
{
    public const int MaxNameLength = 64;

    public const int MaxEndpointLength = 512;

    public static bool IsValidName(string? name) =>
        !string.IsNullOrEmpty(name) && name.Length <= MaxNameLength && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static bool IsValidEndpoint(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint) || endpoint.Length > MaxEndpointLength)
        {
            return false;
        }

        foreach (var scheme in (ReadOnlySpan<string>)["unix://", "tcp://", "docker://"])
        {
            if (endpoint.StartsWith(scheme, StringComparison.Ordinal))
            {
                var rest = endpoint[scheme.Length..];
                return rest.Length > 0 && !rest.Any(char.IsWhiteSpace) && !rest.Any(char.IsControl);
            }
        }

        return false;
    }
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
/// Aggregate context holding all host configurations and services. Hosts can be added at runtime; readers always see
/// a consistent, immutable snapshot (copy-on-write under a lock), so lookups never race a registration.
/// </summary>
public sealed class QmContext
{
    private readonly Lock _gate = new();
    private volatile Snapshot _snapshot = new([], [], []);

    public required QmConfig Config { get; init; }

    public required string DefaultHost { get; init; }

    public IReadOnlyDictionary<string, HostConfig> Hosts => _snapshot.Hosts;

    public IReadOnlyDictionary<string, HostServices> HostServices => _snapshot.Services;

    public IReadOnlyDictionary<string, IServiceProvider> HostProviders => _snapshot.Providers;

    /// <summary>Adds a host; returns <c>false</c> (and changes nothing) when the name is already registered.</summary>
    public bool TryAdd(HostConfig host, HostServices services, IServiceProvider provider)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(provider);
        lock (_gate)
        {
            var current = _snapshot;
            if (current.Hosts.Keys.Any(k => string.Equals(k, host.Name, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            // Dictionary keeps insertion order while nothing is removed: hosts list in registration order.
            _snapshot = new Snapshot(
                new Dictionary<string, HostConfig>(current.Hosts, StringComparer.Ordinal) { [host.Name] = host },
                new Dictionary<string, HostServices>(current.Services, StringComparer.Ordinal) { [host.Name] = services },
                new Dictionary<string, IServiceProvider>(current.Providers, StringComparer.Ordinal) { [host.Name] = provider });
            return true;
        }
    }

    private sealed record Snapshot(
        Dictionary<string, HostConfig> Hosts,
        Dictionary<string, HostServices> Services,
        Dictionary<string, IServiceProvider> Providers);
}