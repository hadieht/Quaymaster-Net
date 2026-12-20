using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Quaymaster.Application.Maintenance;
using Quaymaster.Application.Abstractions;
using Quaymaster.Application.Background;
using Quaymaster.Application.Compose;
using Quaymaster.Application.Configuration;
using Quaymaster.Application.Docker;
using Quaymaster.Application.Errors;
using Quaymaster.Application.Events;
using Quaymaster.Application.Monitoring;
using Quaymaster.Application.Notifications;
using Quaymaster.Application.Operations;
using Quaymaster.Application.Registry;
using Quaymaster.Application.Storage;
using Quaymaster.Application.Updates;
using Quaymaster.Application.Safety;
using Quaymaster.Application.Stats;
using Quaymaster.Application.Streaming;
using Quaymaster.Domain.Redaction;
using Quaymaster.Domain.Safety;
using Quaymaster.Infrastructure.Compose;
using Quaymaster.Infrastructure.Docker;
using Quaymaster.Infrastructure.Hosting;
using Quaymaster.Infrastructure.Host;
using Quaymaster.Infrastructure.Persistence.Repositories;
using Quaymaster.Infrastructure.Streaming;
using Quaymaster.Infrastructure.Registry;
using Quaymaster.Infrastructure.Notifications;
using Quaymaster.Infrastructure.Security;

namespace Quaymaster.Infrastructure;

public static class DockerDependencyInjection
{
    /// <summary>
    /// Docker core: engine adapter, the mutation gateway, services, background collectors and the SSE hub. Everything the
    /// tests need to fake sits behind an interface registered with <c>TryAdd</c> semantics where a seam is intended
    /// (<see cref="IDockerEngine"/>, <see cref="IDockerCommands"/>, <see cref="IComposeCli"/>, <see cref="IStackFiles"/>,
    /// <see cref="ISelfProbe"/>, <see cref="IHostProbe"/>).
    /// </summary>
    public static IServiceCollection AddQuaymasterDocker(this IServiceCollection services, QmConfig config)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(config);

        // Shared services (not per-host)
        services.AddSingleton<Scrubber>();
        services.AddSingleton(new SafetyPolicy(new SafetyOptions(config.ReadOnly, config.ManagedScope, config.VisibleScope, config.ProtectedNames)));

        // Shared adapters (fakeable seams)
        services.AddSingleton<IComposeCli, ComposeCli>();
        services.AddSingleton<ISelfProbe, SelfProbe>();
        services.AddSingleton<IHostProbe>(_ => new HostProbe());

        // Shared persistence
        services.AddSingleton<IEventStore, EventStore>();
        services.AddSingleton<IStatsStore, StatsStore>();
        services.AddSingleton<IOperationStore, OperationStore>();
        services.AddSingleton<IKvStore, KvStore>();
        services.AddSingleton<IIgnoreStore, IgnoreStore>();
        services.AddSingleton<IAuditReader, AuditReader>();

        // Shared application services
        services.AddSingleton<IOperationManager, OperationManager>();
        services.AddSingleton<Func<IRecreator>>(sp => () => sp.GetRequiredService<IRecreator>());
        // Maintenance policy resolver: NOT registered at root - PolicyService needs IMutationGateway
        // which is per-host only. PolicyService / IPolicyResolver are registered per host below and
        // endpoints resolve them via IHostServiceResolver for a validated host.

        // Notifications (T5): the sink the monitors / maintenance engine emit into is the real dispatcher
        services.AddSingleton<INotificationStore, Quaymaster.Infrastructure.Persistence.Repositories.NotificationStore>();
        services.AddSingleton<INotificationTransport, Quaymaster.Infrastructure.Notifications.OutboundHttpTransport>();
        services.AddSingleton<NotificationService>();
        services.AddSingleton<INotificationService>(sp => sp.GetRequiredService<NotificationService>());
        services.AddSingleton<INotificationSink>(sp => sp.GetRequiredService<NotificationService>());
        services.AddSingleton<IQMBackgroundTask, NotificationWorker>();

        // Updates, image / volume / network removal, storage cleanup, registry credentials (T3).
        // NOT registered at root: these services need per-host dependencies (IDockerEngine,
        // IMutationGateway, IContainerService, ...). They are registered per host below and
        // endpoints resolve them via IHostServiceResolver for a validated host.
        services.AddSingleton<ISecretBox>(_ => new Quaymaster.Infrastructure.Security.SecretBox(config.SecretKey.Bytes));
        services.AddSingleton<IImageChecksStore, ImageChecksStore>();
        services.AddSingleton<IStagedStore, StagedStore>();
        services.AddSingleton<IRollbackStore, RollbackStore>();
        services.AddSingleton<IQuarantineStore, QuarantineStore>();
        services.AddSingleton<IRegistryCredentialStore, RegistryCredentialStore>();
        services.AddSingleton<IRegistryClient>(sp => Quaymaster.Infrastructure.Registry.RegistryClientFactory.Create(config, sp.GetRequiredService<IRegistryCredentialStore>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IQuarantineService, QuarantineService>();

        // Maintenance configuration + dry-run planner (T4a)
        services.AddSingleton<IPolicyStore, PolicyStore>();
        services.AddSingleton<IWindowStore, WindowStore>();
        services.AddSingleton<IScheduleStore, ScheduleStore>();
        services.AddSingleton<IRunStore, RunStore>();
        services.AddSingleton<IProbeVerifier, HttpProbeVerifier>();

        // Run lifecycle: executor, approval, rollback, restore, crash recovery (T4b)
        services.AddSingleton<IMaintenanceGate, MaintenanceGate>();
        services.AddSingleton<IHttpProbe, HttpStatusProbe>();
        services.AddSingleton(new HealthTimings());
        services.AddSingleton<RunHooks>();

        // Background collectors (shared, host-aware)
        services.AddSingleton<MaintenanceMonitor>();
        services.AddSingleton<IMonitorEvaluator>(sp => sp.GetRequiredService<MaintenanceMonitor>());

        // SSE
        services.AddSingleton(config.Sse);
        services.AddSingleton<SseHub>();
        services.AddSingleton<ISseHub>(sp => sp.GetRequiredService<SseHub>());
        services.AddSingleton<IStreamCounter>(sp => sp.GetRequiredService<SseHub>());

        // Registered hosts live in the database (host_configs), seeded from QM_HOSTS on the first start.
        services.AddSingleton<IHostConfigStore, HostConfigStore>();

        // The aggregate context. It is resolved only after StartupInitializer has migrated the database (hosted
        // services and endpoints are the first consumers), so the stored hosts can be read here. Host providers are
        // built per host by BuildHost with the root provider (sp): shared services resolve from the root and per-host
        // services from each host provider - never from the host provider itself for root-registered services, which
        // used to self-reference and deadlock (see sha-3845689 startup hang).
        services.AddSingleton<QmContext>(sp =>
        {
            var store = sp.GetRequiredService<IHostConfigStore>();
            var now = sp.GetRequiredService<TimeProvider>().GetUtcNow();
            var seed = config.Hosts
                .Select(h => new StoredHost(h.Key, h.Value, HostSafetyOverrides.Diff(config.HostSafety[h.Key], config), now))
                .ToList();
            var stored = store.LoadAndEnsure(seed);
            var log = sp.GetRequiredService<ILoggerFactory>().CreateLogger("Quaymaster.Hosts");

            // The database is the source of truth for the host list. LoadAndEnsure adds every QM_HOSTS host that is not
            // stored yet, so the configured default (QM_DEFAULT_HOST / first QM_HOSTS entry) is always registered and
            // QmConfig.DefaultHost and QmContext.DefaultHost name the same host (canonical stored spelling here).
            var defaultMatch = stored.FirstOrDefault(h => string.Equals(h.Name, config.DefaultHost, StringComparison.OrdinalIgnoreCase));
            if (defaultMatch is null && stored.Count > 0)
            {
                HostLog.ConfiguredDefaultNotStored(log, config.DefaultHost, stored[0].Name);
            }

            var context = new QmContext
            {
                Config = config,
                DefaultHost = defaultMatch?.Name ?? (stored.Count > 0 ? stored[0].Name : config.DefaultHost),
            };
            foreach (var host in stored)
            {
                // Rows stored before the "overrides only tighten" rule may loosen the global settings: Resolve ignores
                // those members (fail closed); say so once at startup.
                foreach (var loosening in host.Safety.Loosenings(config))
                {
                    HostLog.LooseningOverrideIgnored(log, host.Name, loosening.Field, loosening.Message);
                }

                var built = BuildHost(host.Name, host.Endpoint, host.Safety.Resolve(config), config, sp);
                context.TryAdd(built.Config, built.Services, built.Provider);
            }

            return context;
        });

        // Register helper to get host-scoped services (and to register hosts at runtime)
        services.AddSingleton<IHostServiceResolver>(sp => new HostServiceResolver(
            sp.GetRequiredService<QmContext>(),
            sp.GetRequiredService<IHostConfigStore>(),
            sp.GetRequiredService<TimeProvider>(),
            (registration, safety) => BuildHost(registration.Name, registration.Endpoint, safety, config, sp)));

        // Per-host background tasks (event watcher, stats sampler) for every registered host, each isolated.
        services.AddSingleton<IQMBackgroundTask, HostBackgroundSupervisor>();

        // after StartupInitializer (database first)
        services.AddHostedService<DockerStartupService>();

        return services;
    }

    /// <summary>A fully built host: descriptor, services and its own service provider.</summary>
    internal sealed record BuiltHost(HostConfig Config, HostServices Services, IServiceProvider Provider);

    /// <summary>
    /// Builds the per-host service collection and provider for one Docker host. Root-registered shared services are
    /// resolved from <paramref name="root"/>; per-host services from the host provider.
    /// </summary>
    internal static BuiltHost BuildHost(string name, string endpoint, HostSafetyConfig hostSafety, QmConfig config, IServiceProvider root)
    {
        // Create a service collection for this host
        var hostServicesCollection = new ServiceCollection();

        // Copy shared services that are needed
        var hostConfig = config with
        {
            ReadOnly = hostSafety.ReadOnly,
            ManagedScope = hostSafety.ManagedScope,
            VisibleScope = hostSafety.VisibleScope,
            ProtectedNames = hostSafety.ProtectedNames,
            SelfContainer = hostSafety.SelfContainer
        };
        hostServicesCollection.AddSingleton(hostConfig);
        hostServicesCollection.AddSingleton(config.Sse);
        hostServicesCollection.AddSingleton(TimeProvider.System);
        // Configure logging for per-host services
        hostServicesCollection.AddLogging(logging =>
        {
            logging.ClearProviders();
            logging.AddConsole();
            logging.SetMinimumLevel(LogLevel.Information);
        });
        // Shared (root-registered) services: resolve from the captured root provider, not from this host's sp.
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<Scrubber>());
        // Compose runs against QmConfig.DockerSocket with Quaymaster's local files: only the host on that socket may use
        // it. Any other host gets a CLI that refuses (never falls through to the local daemon) and no stack folders.
        var composeHost = ComposeHostScope.IsComposeHost(endpoint, config.DockerSocket);
        hostServicesCollection.AddSingleton<IComposeCli>(_ => composeHost
            ? root.GetRequiredService<IComposeCli>()
            : new RemoteHostComposeCli(root.GetRequiredService<IComposeCli>(), name));
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<ISelfProbe>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IHostProbe>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IEventStore>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IStatsStore>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IStreamCounter>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IOperationStore>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IKvStore>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IIgnoreStore>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IAuditReader>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IAuditRepository>());
        // Which host this provider serves. Non-default hosts never act on the host-less rollback / staged rows, and
        // their audit entries carry the host name in params as "dockerHost" (audit_log has no host column).
        var identity = new HostIdentity(name, string.Equals(name, config.DefaultHost, StringComparison.OrdinalIgnoreCase));
        hostServicesCollection.AddSingleton(identity);
        hostServicesCollection.AddSingleton<IAuditLog>(sp => new Quaymaster.Application.Audit.AuditLog(
            root.GetRequiredService<IAuditRepository>(),
            sp.GetRequiredService<TimeProvider>(),
            hostConfig.AuditRetentionDays,
            root.GetRequiredService<Quaymaster.Domain.Redaction.Scrubber>(),
            identity.IsDefault ? null : identity.Name));
        hostServicesCollection.AddSingleton<IRunEnvironment, RunEnvironment>();
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IOperationManager>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<INotificationStore>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<INotificationTransport>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<NotificationService>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<INotificationService>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<INotificationSink>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<ISecretBox>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IImageChecksStore>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IStagedStore>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IRollbackStore>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IQuarantineStore>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IRegistryCredentialStore>());
        // Per-host: needs IMutationGateway (per-host), so cannot be a root-activated singleton.
        hostServicesCollection.AddSingleton<IRegistryCredentialService, RegistryCredentialService>();
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IRegistryClient>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IQuarantineService>());
        // Per-host: needs IDockerEngine, IMutationGateway, ISystemService, host QmConfig.
        hostServicesCollection.AddSingleton<IImageOps, ImageOps>();
        // Per-host: needs IDockerEngine, IContainerService, ISystemService, host QmConfig.
        hostServicesCollection.AddSingleton<IUpdateService, UpdateService>();
        // Per-host: needs IMutationGateway, IOperationManager, IContainerService, ISystemService, host QmConfig.
        hostServicesCollection.AddSingleton<IPullService, PullService>();
        // Per-host: needs IDockerEngine.
        hostServicesCollection.AddSingleton<IDfMeasurer, DfMeasurer>();
        // Per-host: needs ISystemService.
        hostServicesCollection.AddSingleton<IReclaimMeasurer, ReclaimMeasurer>();
        // Per-host: needs IComposeService.
        hostServicesCollection.AddSingleton<IComposeOwnershipProvider, ComposeOwnershipProvider>();
        // Per-host: needs IMutationGateway.
        hostServicesCollection.AddSingleton<IImageCleanupService, ImageCleanupService>();
        // Per-host: needs IDockerEngine, IMutationGateway, IComposeOwnershipProvider, IDfMeasurer, IReclaimMeasurer.
        hostServicesCollection.AddSingleton<IStorageCleanupService, StorageCleanupService>();
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IPolicyStore>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IWindowStore>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IScheduleStore>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IRunStore>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IProbeVerifier>());
        hostServicesCollection.AddSingleton<PolicyService>();
        hostServicesCollection.AddSingleton<IPolicyResolver>(sp => sp.GetRequiredService<PolicyService>());
        // Per-host: needs IMutationGateway (per-host) for auditing, plus root-shared stores.
        hostServicesCollection.AddSingleton<WindowService>();
        hostServicesCollection.AddSingleton<ScheduleService>();
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IMaintenanceGate>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<IHttpProbe>());
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<HealthTimings>());
        hostServicesCollection.AddSingleton<HealthGate>();
        hostServicesCollection.AddSingleton(_ => root.GetRequiredService<RunHooks>());

        // Per-host engine adapter
        var engine = new DockerEngineAdapter(endpoint);
        hostServicesCollection.AddSingleton<IDockerEngine>(engine);
        hostServicesCollection.AddSingleton<IDockerCommands>(engine);
        hostServicesCollection.AddSingleton(engine);

        // Per-host safety policy (same options but per-host guard)
        // A host that is read-only only through its own override says so, instead of blaming QM_READ_ONLY.
        var readOnlySource = hostSafety.ReadOnly && !config.ReadOnly ? $"read-only is set for host \"{name}\" (host safety override)" : null;
        var safetyPolicy = new SafetyPolicy(new SafetyOptions(hostSafety.ReadOnly, hostSafety.ManagedScope, hostSafety.VisibleScope, hostSafety.ProtectedNames, readOnlySource));
        hostServicesCollection.AddSingleton(safetyPolicy);

        // Per-host Docker bootstrap (self-detection, Docker root, mount roots)
        hostServicesCollection.AddSingleton<DockerBootstrap>();
        hostServicesCollection.AddSingleton<IMutationGateway, MutationGateway>();
        hostServicesCollection.AddSingleton<IStackFiles>(sp =>
        {
            if (!composeHost)
            {
                return new RemoteHostStackFiles(name);
            }

            var bootstrap = sp.GetRequiredService<DockerBootstrap>();
            return new StackFiles(hostConfig, () => bootstrap.DockerRoot, () => bootstrap.MountRoots);
        });

        // Per-host application services (host-local constructor injection via sp is intentional)
        hostServicesCollection.AddSingleton<IContainerService>(sp => new ContainerService(
            sp.GetRequiredService<IDockerEngine>(),
            sp.GetRequiredService<IMutationGateway>(),
            sp.GetRequiredService<IIgnoreList>(),
            root.GetRequiredService<Scrubber>(),
            sp.GetRequiredService<QmConfig>(),
            sp.GetRequiredService<Func<IRecreator>>(),
            sp.GetRequiredService<TimeProvider>(),
            name));
        hostServicesCollection.AddSingleton<ComposeService>();
        hostServicesCollection.AddSingleton<IComposeService>(sp => sp.GetRequiredService<ComposeService>());
        hostServicesCollection.AddSingleton<IRecreator>(sp => sp.GetRequiredService<ComposeService>());
        hostServicesCollection.AddSingleton<Func<IRecreator>>(sp => () => sp.GetRequiredService<IRecreator>());
        hostServicesCollection.AddSingleton<IContainerQueries, ContainerQueries>();
        hostServicesCollection.AddSingleton<IDiskUsageService, DiskUsageService>();
        hostServicesCollection.AddSingleton<IInventoryService, InventoryService>();
        hostServicesCollection.AddSingleton<ISystemService, SystemService>();

        // Per-host ignore list and service (each host gets its own instance with isolated cache)
        hostServicesCollection.AddSingleton<IIgnoreList, IgnoreList>();
        hostServicesCollection.AddSingleton<IIgnoreService, IgnoreService>();

        // Per-host EventQueries (needs host name for ignore list filtering)
        hostServicesCollection.AddSingleton<IEventQueries>(sp => new EventQueries(
            root.GetRequiredService<IEventStore>(),
            root.GetRequiredService<IStatsStore>(),
            sp.GetRequiredService<IIgnoreList>(),
            name));

        hostServicesCollection.AddSingleton<Monitors>();
        hostServicesCollection.AddSingleton<IMonitorSettingsService>(sp => sp.GetRequiredService<Monitors>());

        // Per-host broadcasters (for SSE feeds)
        hostServicesCollection.AddSingleton<Broadcaster<DockerEventRecord>>();
        hostServicesCollection.AddSingleton<Broadcaster<StatsSampleEvent>>();

        // Per-host background tasks (registered but NOT as IQMBackgroundTask in host container)
        // Register the host name string so EventWatcher and StatsSampler can resolve their 'string host' constructor parameter
        hostServicesCollection.AddSingleton(name);
        hostServicesCollection.AddSingleton<EventWatcher>();
        hostServicesCollection.AddSingleton<IEventStreamStatus>(sp => sp.GetRequiredService<EventWatcher>());
        hostServicesCollection.AddSingleton<StatsSampler>();
        hostServicesCollection.AddSingleton<IStatsSampler>(sp => sp.GetRequiredService<StatsSampler>());

        // Per-host maintenance services
        hostServicesCollection.AddSingleton<IRunExecutor, RunExecutor>();
        hostServicesCollection.AddSingleton<IRunService, RunService>();
        hostServicesCollection.AddSingleton<IRunRecoveryService, RunRecoveryService>();
        hostServicesCollection.AddSingleton<IStandaloneService, StandaloneExecutor>();
        hostServicesCollection.AddSingleton<Application.Streaming.IMaintenanceStreamFeed, Application.Streaming.MaintenanceStreamFeed>();

        // Per-host dry-run planner: per-host services (compose / containers / updates / system / gateway) come from sp,
        // root-shared services (registry / policies / quarantine / run store) come from the captured root provider.
        hostServicesCollection.AddSingleton<IPlanService>(sp => new PlannerService(
            sp.GetRequiredService<IComposeService>(),
            sp.GetRequiredService<IContainerService>(),
            sp.GetRequiredService<IUpdateService>(),
            root.GetRequiredService<IRegistryClient>(),
            sp.GetRequiredService<IPolicyResolver>(),
            root.GetRequiredService<IQuarantineStore>(),
            sp.GetRequiredService<ISystemService>(),
            root.GetRequiredService<IRunStore>(),
            sp.GetRequiredService<IMutationGateway>(),
            sp.GetRequiredService<QmConfig>(),
            sp.GetRequiredService<TimeProvider>()));

        // Build the host service provider. Root-registered shared services are resolved from the root provider
        // via the `root.GetRequiredService<T>()` factories above (no self-reference, so no deadlock).
        var hostProvider = hostServicesCollection.BuildServiceProvider();

        var hostDescriptor = new HostConfig
        {
            Name = name,
            Endpoint = endpoint,
            Engine = engine,
            SafetyPolicy = safetyPolicy,
            SelfContainerId = hostSafety.SelfContainer,
            MountRoots = hostProvider.GetRequiredService<IStackFiles>().AllowedRoots
        };

        var hostSvc = new HostServices
        {
            Containers = hostProvider.GetRequiredService<IContainerService>(),
            Compose = hostProvider.GetRequiredService<IComposeService>(),
            Inventory = hostProvider.GetRequiredService<IInventoryService>(),
            DiskUsage = hostProvider.GetRequiredService<IDiskUsageService>(),
            StatsSampler = hostProvider.GetRequiredService<IStatsSampler>(),
            ImageOps = hostProvider.GetRequiredService<IImageOps>(),
            UpdateService = hostProvider.GetRequiredService<IUpdateService>(),
            ImageCleanup = hostProvider.GetRequiredService<IImageCleanupService>(),
            StorageCleanup = hostProvider.GetRequiredService<IStorageCleanupService>(),
            Queries = hostProvider.GetRequiredService<IContainerQueries>(),
            EventQueries = hostProvider.GetRequiredService<IEventQueries>(),
            System = hostProvider.GetRequiredService<ISystemService>(),
            Operations = hostProvider.GetRequiredService<IOperationManager>(),
            Ignore = hostProvider.GetRequiredService<IIgnoreService>(),
            Monitors = hostProvider.GetRequiredService<IMonitorSettingsService>(),
            EventFeed = hostProvider.GetRequiredService<Broadcaster<DockerEventRecord>>(),
            StatsFeed = hostProvider.GetRequiredService<Broadcaster<StatsSampleEvent>>(),
            BackgroundTasks = new List<IQMBackgroundTask>
            {
                hostProvider.GetRequiredService<EventWatcher>(),
                hostProvider.GetRequiredService<StatsSampler>(),
                // Container/host alerts, evaluated against this host's own thresholds (monitor.settings:{host}).
                hostProvider.GetRequiredService<Monitors>()
            },
            RunService = hostProvider.GetRequiredService<IRunService>(),
            RunExecutor = hostProvider.GetRequiredService<IRunExecutor>(),
            RunRecovery = hostProvider.GetRequiredService<IRunRecoveryService>(),
            StandaloneService = hostProvider.GetRequiredService<IStandaloneService>(),
            MaintenanceFeed = hostProvider.GetRequiredService<Application.Streaming.IMaintenanceStreamFeed>()
        };

        return new BuiltHost(hostDescriptor, hostSvc, hostProvider);
    }
}

/// <summary>
/// Background task that runs per-host background services.
/// </summary>
public sealed class HostBackgroundTask : IQMBackgroundTask
{
    private readonly string _hostName;
    private readonly IHostServiceResolver _resolver;

    public HostBackgroundTask(string hostName, IHostServiceResolver resolver)
    {
        _hostName = hostName;
        _resolver = resolver;
    }

    public string Name => $"host-background:{_hostName}";

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        var services = _resolver.GetServices(_hostName);
        var tasks = services.BackgroundTasks.Select(t => t.RunAsync(stoppingToken));
        await Task.WhenAll(tasks);
    }
}

/// <summary>
/// Runs the per-host background services (event watcher, stats sampler) of every host registered at start-up, each
/// host isolated: a crashing host is restarted with exponential backoff without affecting the others. Hosts added at
/// runtime start their collectors on the next restart.
/// </summary>
internal sealed partial class HostBackgroundSupervisor(IHostServiceResolver resolver, ILogger<HostBackgroundSupervisor> log) : IQMBackgroundTask
{
    private static readonly TimeSpan FirstRestartDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan MaxRestartDelay = TimeSpan.FromMinutes(5);

    public string Name => "host-background";

    public Task RunAsync(CancellationToken stoppingToken) =>
        Task.WhenAll(resolver.GetHosts().Keys.Select(name => RunIsolatedAsync(new HostBackgroundTask(name, resolver), stoppingToken)));

    private async Task RunIsolatedAsync(HostBackgroundTask task, CancellationToken ct)
    {
        var delay = FirstRestartDelay;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await task.RunAsync(ct);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
#pragma warning disable CA1031 // one crashing host must never stop the others
            catch (Exception e)
#pragma warning restore CA1031
            {
                Log.HostTaskCrashed(log, e, task.Name);
            }

            try
            {
                await Task.Delay(delay, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxRestartDelay.Ticks));
        }
    }

    private static partial class Log
    {
        [LoggerMessage(EventId = 160, Level = LogLevel.Error, Message = "Background task {Name} crashed; restarting after a delay")]
        public static partial void HostTaskCrashed(ILogger logger, Exception exception, string name);
    }
}

public sealed class HostServiceResolver : IHostServiceResolver
{
    private readonly QmContext _context;
    private readonly IHostConfigStore _store;
    private readonly TimeProvider _time;
    private readonly Func<HostRegistration, HostSafetyConfig, DockerDependencyInjection.BuiltHost> _build;
    private readonly SemaphoreSlim _addGate = new(1, 1);

    internal HostServiceResolver(
        QmContext context,
        IHostConfigStore store,
        TimeProvider time,
        Func<HostRegistration, HostSafetyConfig, DockerDependencyInjection.BuiltHost> build)
    {
        _context = context;
        _store = store;
        _time = time;
        _build = build;
    }

    public HostConfig GetHost(string name) => Lookup(_context.Hosts, name);

    public HostServices GetServices(string name) => Lookup(_context.HostServices, name);

    public IServiceProvider GetHostProvider(string name) => Lookup(_context.HostProviders, name);

    public IReadOnlyDictionary<string, HostConfig> GetHosts() => _context.Hosts;

    public string DefaultHost => _context.DefaultHost;

    public async Task<HostConfig> AddHostAsync(HostRegistration registration, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registration);

        // Defense in depth behind the request validator: global safety is a hard ceiling for every caller.
        var loosenings = registration.Safety.Loosenings(_context.Config);
        if (loosenings.Count > 0)
        {
            throw AppException.BadRequest(
                "Invalid request",
                loosenings.Select(l => new ValidationIssue($"safetyOverrides.{l.Field}", l.Message)).ToList());
        }

        await _addGate.WaitAsync(ct);
        try
        {
            if (Exists(registration.Name))
            {
                throw Duplicate(registration.Name);
            }

            var stored = new StoredHost(registration.Name, registration.Endpoint, registration.Safety, _time.GetUtcNow());
            if (!await _store.TryAddAsync(stored, ct))
            {
                throw Duplicate(registration.Name);
            }

            var built = _build(registration, registration.Safety.Resolve(_context.Config));
            if (!_context.TryAdd(built.Config, built.Services, built.Provider))
            {
                throw Duplicate(registration.Name);
            }

            return built.Config;
        }
        finally
        {
            _addGate.Release();
        }
    }

    private bool Exists(string name) => _context.Hosts.Keys.Any(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>An unknown host (e.g. a default host that is not registered) is a clear 404, never a 500.</summary>
    private static T Lookup<T>(IReadOnlyDictionary<string, T> map, string name)
    {
        if (map.TryGetValue(name, out var value))
        {
            return value;
        }

        foreach (var (key, candidate) in map)
        {
            if (string.Equals(key, name, StringComparison.OrdinalIgnoreCase))
            {
                return candidate;
            }
        }

        throw AppException.NotFound($"Host \"{name}\"");
    }

    private static AppException Duplicate(string name) => AppException.Conflict($"A host named \"{name}\" already exists");
}

internal static partial class HostLog
{
    [LoggerMessage(EventId = 161, Level = LogLevel.Warning, Message = "Configured default host {Configured} is not registered in host_configs; using {Effective} as the default host")]
    public static partial void ConfiguredDefaultNotStored(ILogger logger, string configured, string effective);

    [LoggerMessage(EventId = 162, Level = LogLevel.Warning, Message = "Host {Host}: stored safety override {Field} would loosen the global settings and is ignored ({Reason})")]
    public static partial void LooseningOverrideIgnored(ILogger logger, string host, string field, string reason);
}
