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
        // Maintenance policy resolver: registered at root so endpoint parameters (e.g. /maintenance/policies)
        // resolve it from the application services. Per-host overrides live in the host collections below.
        services.AddSingleton<PolicyService>();
        services.AddSingleton<IPolicyResolver>(sp => sp.GetRequiredService<PolicyService>());

        // Notifications (T5): the sink the monitors / maintenance engine emit into is the real dispatcher
        services.AddSingleton<INotificationStore, Quaymaster.Infrastructure.Persistence.Repositories.NotificationStore>();
        services.AddSingleton<INotificationTransport, Quaymaster.Infrastructure.Notifications.OutboundHttpTransport>();
        services.AddSingleton<NotificationService>();
        services.AddSingleton<INotificationService>(sp => sp.GetRequiredService<NotificationService>());
        services.AddSingleton<INotificationSink>(sp => sp.GetRequiredService<NotificationService>());
        services.AddSingleton<IQMBackgroundTask, NotificationWorker>();

        // Updates, image / volume / network removal, storage cleanup, registry credentials (T3)
        services.AddSingleton<ISecretBox>(_ => new Quaymaster.Infrastructure.Security.SecretBox(config.SecretKey.Bytes));
        services.AddSingleton<IImageChecksStore, ImageChecksStore>();
        services.AddSingleton<IStagedStore, StagedStore>();
        services.AddSingleton<IRollbackStore, RollbackStore>();
        services.AddSingleton<IQuarantineStore, QuarantineStore>();
        services.AddSingleton<IRegistryCredentialStore, RegistryCredentialStore>();
        services.AddSingleton<IRegistryClient>(sp => Quaymaster.Infrastructure.Registry.RegistryClientFactory.Create(config, sp.GetRequiredService<IRegistryCredentialStore>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<IQuarantineService, QuarantineService>();
        services.AddSingleton<IImageOps, ImageOps>();
        services.AddSingleton<IUpdateService, UpdateService>();
        services.AddSingleton<IPullService, PullService>();
        services.AddSingleton<IRegistryCredentialService, RegistryCredentialService>();
        services.AddSingleton<IDfMeasurer, DfMeasurer>();
        services.AddSingleton<IReclaimMeasurer, ReclaimMeasurer>();
        services.AddSingleton<IComposeOwnershipProvider, ComposeOwnershipProvider>();
        services.AddSingleton<IImageCleanupService, ImageCleanupService>();
        services.AddSingleton<IStorageCleanupService, StorageCleanupService>();

        // Maintenance configuration + dry-run planner (T4a)
        services.AddSingleton<IPolicyStore, PolicyStore>();
        services.AddSingleton<IWindowStore, WindowStore>();
        services.AddSingleton<IScheduleStore, ScheduleStore>();
        services.AddSingleton<IRunStore, RunStore>();
        services.AddSingleton<IProbeVerifier, HttpProbeVerifier>();
        services.AddSingleton<WindowService>();
        services.AddSingleton<ScheduleService>();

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

        // Build per-host collections. Providers are NOT built here: the root provider does not exist yet.
        // They are built lazily in the QmContext factory below, once the root provider (sp) is available.
        // Shared (root-registered) services are resolved from that captured root provider - never from the host
        // provider itself (sp), which used to self-reference and deadlock (see sha-3845689 startup hang).
        var hostCollections = new Dictionary<string, ServiceCollection>();
        var engineInstances = new Dictionary<string, DockerEngineAdapter>();
        var safetyPolicies = new Dictionary<string, SafetyPolicy>();

        // Captured by the host-collection factories below and assigned to the root provider in the QmContext factory.
        IServiceProvider? root = null;

        foreach (var (name, endpoint) in config.Hosts)
        {
            // Create a scoped service collection for this host
            var hostServicesCollection = new ServiceCollection();

            // Copy shared services that are needed
            var hostSafety = config.HostSafety[name];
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
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<Scrubber>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IComposeCli>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<ISelfProbe>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IHostProbe>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IEventStore>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IStatsStore>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IStreamCounter>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IOperationStore>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IKvStore>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IIgnoreStore>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IAuditReader>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IAuditRepository>());
            hostServicesCollection.AddSingleton<IAuditLog>(sp => new Quaymaster.Application.Audit.AuditLog(
                root!.GetRequiredService<IAuditRepository>(),
                sp.GetRequiredService<TimeProvider>(),
                hostConfig.AuditRetentionDays,
                root!.GetRequiredService<Quaymaster.Domain.Redaction.Scrubber>()));
            hostServicesCollection.AddSingleton<IRunEnvironment, RunEnvironment>();
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IOperationManager>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<INotificationStore>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<INotificationTransport>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<NotificationService>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<INotificationService>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<INotificationSink>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<ISecretBox>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IImageChecksStore>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IStagedStore>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IRollbackStore>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IQuarantineStore>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IRegistryCredentialStore>());
            // Per-host: needs IMutationGateway (per-host), so cannot be a root-activated singleton.
            hostServicesCollection.AddSingleton<IRegistryCredentialService, RegistryCredentialService>();
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IRegistryClient>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IQuarantineService>());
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
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IPolicyStore>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IWindowStore>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IScheduleStore>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IRunStore>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IProbeVerifier>());
            hostServicesCollection.AddSingleton<PolicyService>();
            hostServicesCollection.AddSingleton<IPolicyResolver>(sp => sp.GetRequiredService<PolicyService>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IMaintenanceGate>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<IHttpProbe>());
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<HealthTimings>());
            hostServicesCollection.AddSingleton<HealthGate>();
            hostServicesCollection.AddSingleton(_ => root!.GetRequiredService<RunHooks>());

            // Per-host engine adapter
            var engine = new DockerEngineAdapter(endpoint);
            hostServicesCollection.AddSingleton<IDockerEngine>(engine);
            hostServicesCollection.AddSingleton<IDockerCommands>(engine);
            hostServicesCollection.AddSingleton(engine);
            engineInstances[name] = engine;

            // Per-host safety policy (same options but per-host guard)
            var safetyPolicy = new SafetyPolicy(new SafetyOptions(hostSafety.ReadOnly, hostSafety.ManagedScope, hostSafety.VisibleScope, hostSafety.ProtectedNames));
            hostServicesCollection.AddSingleton(safetyPolicy);
            safetyPolicies[name] = safetyPolicy;

            // Per-host Docker bootstrap (self-detection, Docker root, mount roots)
            hostServicesCollection.AddSingleton<DockerBootstrap>();
            hostServicesCollection.AddSingleton<IMutationGateway, MutationGateway>();
            hostServicesCollection.AddSingleton<IStackFiles>(sp =>
            {
                var bootstrap = sp.GetRequiredService<DockerBootstrap>();
                return new StackFiles(hostConfig, () => bootstrap.DockerRoot, () => bootstrap.MountRoots);
            });

            // Per-host application services (host-local constructor injection via sp is intentional)
            hostServicesCollection.AddSingleton<IContainerService>(sp => new ContainerService(
                sp.GetRequiredService<IDockerEngine>(),
                sp.GetRequiredService<IMutationGateway>(),
                sp.GetRequiredService<IIgnoreList>(),
                root!.GetRequiredService<Scrubber>(),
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
                root!.GetRequiredService<IEventStore>(),
                root!.GetRequiredService<IStatsStore>(),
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
                root!.GetRequiredService<IRegistryClient>(),
                sp.GetRequiredService<IPolicyResolver>(),
                root!.GetRequiredService<IQuarantineStore>(),
                sp.GetRequiredService<ISystemService>(),
                root!.GetRequiredService<IRunStore>(),
                sp.GetRequiredService<IMutationGateway>(),
                sp.GetRequiredService<QmConfig>(),
                sp.GetRequiredService<TimeProvider>()));

            hostCollections[name] = hostServicesCollection;
        }

        // Register the aggregate context. Host providers are built here, once the root provider (sp) is available,
        // so shared services resolve from the root and per-host services resolve from each host provider.
        services.AddSingleton<QmContext>(sp =>
        {
            root = sp;
            var hostProviders = new Dictionary<string, IServiceProvider>();
            var hostConfigs = new Dictionary<string, HostConfig>();
            var hostServices = new Dictionary<string, HostServices>();

            foreach (var (name, hostCollection) in hostCollections)
            {
                // Build the host service provider. Root-registered shared services are resolved from the captured
                // root provider via the `root!.GetRequiredService<T>()` factories above (no self-reference, so no
                // deadlock). Per-host services registered concretely in this collection activate in the host
                // context and pick up root-only dependencies via those same factories.
                var hostProvider = hostCollection.BuildServiceProvider();
                hostProviders[name] = hostProvider;

                var engine = engineInstances[name];
                var safetyPolicy = safetyPolicies[name];
                var hostDescriptor = new HostConfig
                {
                    Name = name,
                    Endpoint = config.Hosts[name],
                    Engine = engine,
                    SafetyPolicy = safetyPolicy,
                    SelfContainerId = config.HostSafety[name].SelfContainer,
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
                        hostProvider.GetRequiredService<StatsSampler>()
                    },
                    RunService = hostProvider.GetRequiredService<IRunService>(),
                    RunExecutor = hostProvider.GetRequiredService<IRunExecutor>(),
                    RunRecovery = hostProvider.GetRequiredService<IRunRecoveryService>(),
                    StandaloneService = hostProvider.GetRequiredService<IStandaloneService>(),
                    MaintenanceFeed = hostProvider.GetRequiredService<Application.Streaming.IMaintenanceStreamFeed>()
                };
                hostConfigs[name] = hostDescriptor;
                hostServices[name] = hostSvc;
            }

            return new QmContext
            {
                Config = config,
                Hosts = hostConfigs,
                HostServices = hostServices,
                HostProviders = hostProviders,
                DefaultHost = config.DefaultHost
            };
        });

        // Register helper to get host-scoped services
        services.AddSingleton<IHostServiceResolver, HostServiceResolver>();

        // Register per-host background tasks with the main host
        foreach (var (name, hostConfig) in config.Hosts)
        {
            services.AddSingleton<IQMBackgroundTask>(sp =>
            {
                var resolver = sp.GetRequiredService<IHostServiceResolver>();
                return new HostBackgroundTask(name, resolver);
            });
        }

        // after StartupInitializer (database first)
        services.AddHostedService<DockerStartupService>();

        return services;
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

public sealed class HostServiceResolver : IHostServiceResolver
{
    private readonly QmContext _context;

    public HostServiceResolver(QmContext context)
    {
        _context = context;
    }

    public HostConfig GetHost(string name) => _context.Hosts[name];

    public HostServices GetServices(string name) => _context.HostServices[name];

    public IServiceProvider GetHostProvider(string name) => _context.HostProviders[name];

    public IReadOnlyDictionary<string, HostConfig> GetHosts() => _context.Hosts;

    public string DefaultHost => _context.DefaultHost;
}
