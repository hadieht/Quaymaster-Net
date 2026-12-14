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
        services.AddSingleton<IRunEnvironment, RunEnvironment>();

        // Shared application services
        services.AddSingleton<IMutationGateway, MutationGateway>();
        services.AddSingleton<IOperationManager, OperationManager>();
        services.AddSingleton<Func<IRecreator>>(sp => () => sp.GetRequiredService<IRecreator>());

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
        services.AddSingleton<PolicyService>();
        services.AddSingleton<IPolicyResolver>(sp => sp.GetRequiredService<PolicyService>());
        services.AddSingleton<WindowService>();
        services.AddSingleton<ScheduleService>();
        services.AddSingleton<IPlanService, PlannerService>();

        // Run lifecycle: executor, approval, rollback, restore, crash recovery (T4b)
        services.AddSingleton<IMaintenanceGate, MaintenanceGate>();
        services.AddSingleton<IRunEnvironment, RunEnvironment>();
        services.AddSingleton<IHttpProbe, HttpStatusProbe>();
        services.AddSingleton(new HealthTimings());
        services.AddSingleton<HealthGate>();
        services.AddSingleton<RunHooks>();

        // Background collectors (shared, host-aware)
        services.AddSingleton<Monitors>();
        services.AddSingleton<MaintenanceMonitor>();
        services.AddSingleton<IMonitorEvaluator>(sp => sp.GetRequiredService<MaintenanceMonitor>());
        services.AddSingleton<IMonitorSettingsService>(sp => sp.GetRequiredService<Monitors>());
        services.AddSingleton<IQMBackgroundTask>(sp => sp.GetRequiredService<Monitors>());

        // SSE
        services.AddSingleton(config.Sse);
        services.AddSingleton<SseHub>();
        services.AddSingleton<ISseHub>(sp => sp.GetRequiredService<SseHub>());
        services.AddSingleton<IStreamCounter>(sp => sp.GetRequiredService<SseHub>());

        // Build per-host services
        var hostConfigs = new Dictionary<string, HostConfig>();
        var hostServices = new Dictionary<string, HostServices>();
        var hostProviders = new Dictionary<string, IServiceProvider>();

        foreach (var (name, endpoint) in config.Hosts)
        {
            // Create a scoped service provider for this host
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
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<Scrubber>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IComposeCli>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<ISelfProbe>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IHostProbe>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IEventStore>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IStatsStore>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IOperationStore>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IKvStore>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IIgnoreStore>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IAuditReader>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IAuditRepository>());
            hostServicesCollection.AddSingleton<IAuditLog>(sp => new Quaymaster.Application.Audit.AuditLog(
                sp.GetRequiredService<IAuditRepository>(),
                sp.GetRequiredService<TimeProvider>(),
                hostConfig.AuditRetentionDays,
                sp.GetRequiredService<Quaymaster.Domain.Redaction.Scrubber>()));
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IRunEnvironment>());

            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IOperationManager>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<Func<IRecreator>>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<INotificationStore>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<INotificationTransport>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<NotificationService>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<INotificationService>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<INotificationSink>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<ISecretBox>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IImageChecksStore>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IStagedStore>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IRollbackStore>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IQuarantineStore>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IRegistryCredentialStore>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IRegistryClient>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IQuarantineService>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IImageOps>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IUpdateService>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IPullService>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IRegistryCredentialService>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IDfMeasurer>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IReclaimMeasurer>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IComposeOwnershipProvider>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IImageCleanupService>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IStorageCleanupService>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IPolicyStore>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IWindowStore>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IScheduleStore>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IRunStore>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IProbeVerifier>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<PolicyService>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IPolicyResolver>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<WindowService>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<ScheduleService>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IPlanService>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IMaintenanceGate>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IRunEnvironment>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<IHttpProbe>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<HealthTimings>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<HealthGate>());
            hostServicesCollection.AddSingleton(sp => sp.GetRequiredService<RunHooks>());

            // Per-host engine adapter
            var engine = new DockerEngineAdapter(endpoint);
            hostServicesCollection.AddSingleton<IDockerEngine>(engine);
            hostServicesCollection.AddSingleton<IDockerCommands>(engine);
            hostServicesCollection.AddSingleton(engine);

            // Per-host safety policy (same options but per-host guard)
            var safetyPolicy = new SafetyPolicy(new SafetyOptions(hostSafety.ReadOnly, hostSafety.ManagedScope, hostSafety.VisibleScope, hostSafety.ProtectedNames));
            hostServicesCollection.AddSingleton(safetyPolicy);

            // Per-host Docker bootstrap (self-detection, Docker root, mount roots)
            hostServicesCollection.AddSingleton<DockerBootstrap>();
            hostServicesCollection.AddSingleton<IMutationGateway, MutationGateway>();
            hostServicesCollection.AddSingleton<IStackFiles>(sp =>
            {
                var bootstrap = sp.GetRequiredService<DockerBootstrap>();
                return new StackFiles(hostConfig, () => bootstrap.DockerRoot, () => bootstrap.MountRoots);
            });

            // Per-host application services
            hostServicesCollection.AddSingleton<IContainerService>(sp => new ContainerService(
                sp.GetRequiredService<IDockerEngine>(),
                sp.GetRequiredService<IMutationGateway>(),
                sp.GetRequiredService<IIgnoreList>(),
                sp.GetRequiredService<Scrubber>(),
                sp.GetRequiredService<QmConfig>(),
                sp.GetRequiredService<Func<IRecreator>>(),
                sp.GetRequiredService<TimeProvider>(),
                name));
            hostServicesCollection.AddSingleton<ComposeService>();
            hostServicesCollection.AddSingleton<IComposeService>(sp => sp.GetRequiredService<ComposeService>());
            hostServicesCollection.AddSingleton<IRecreator>(sp => sp.GetRequiredService<ComposeService>());
            hostServicesCollection.AddSingleton<IContainerQueries, ContainerQueries>();
            hostServicesCollection.AddSingleton<IDiskUsageService, DiskUsageService>();
            hostServicesCollection.AddSingleton<IInventoryService, InventoryService>();
            hostServicesCollection.AddSingleton<ISystemService, SystemService>();

            // Per-host ignore list and service (each host gets its own instance with isolated cache)
            hostServicesCollection.AddSingleton<IIgnoreList, IgnoreList>();
            hostServicesCollection.AddSingleton<IIgnoreService, IgnoreService>();

            // Per-host EventQueries (needs host name for ignore list filtering)
            hostServicesCollection.AddSingleton<IEventQueries>(sp => new EventQueries(
                sp.GetRequiredService<IEventStore>(),
                sp.GetRequiredService<IStatsStore>(),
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
            hostServicesCollection.AddSingleton<StatsSampler>();
            hostServicesCollection.AddSingleton<IStatsSampler>(sp => sp.GetRequiredService<StatsSampler>());

            // Per-host maintenance services
            hostServicesCollection.AddSingleton<IRunExecutor, RunExecutor>();
            hostServicesCollection.AddSingleton<IRunService, RunService>();
            hostServicesCollection.AddSingleton<IRunRecoveryService, RunRecoveryService>();
            hostServicesCollection.AddSingleton<IStandaloneService, StandaloneExecutor>();
            hostServicesCollection.AddSingleton<Application.Streaming.IMaintenanceStreamFeed, Application.Streaming.MaintenanceStreamFeed>();

            // Build the host service provider
            var hostProvider = hostServicesCollection.BuildServiceProvider();
            hostProviders[name] = hostProvider;

            // Get the background tasks for this host
            var backgroundTasks = new List<IQMBackgroundTask>
            {
                hostProvider.GetRequiredService<EventWatcher>(),
                hostProvider.GetRequiredService<StatsSampler>()
            };

            // Get the services
            var hostDescriptor = new HostConfig
            {
                Name = name,
                Endpoint = endpoint,
                Engine = hostProvider.GetRequiredService<DockerEngineAdapter>(),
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
                BackgroundTasks = backgroundTasks,
                RunService = hostProvider.GetRequiredService<IRunService>(),
                RunExecutor = hostProvider.GetRequiredService<IRunExecutor>(),
                RunRecovery = hostProvider.GetRequiredService<IRunRecoveryService>(),
                StandaloneService = hostProvider.GetRequiredService<IStandaloneService>(),
                MaintenanceFeed = hostProvider.GetRequiredService<Application.Streaming.IMaintenanceStreamFeed>()
            };

            hostConfigs[name] = hostDescriptor;
            hostServices[name] = hostSvc;
        }

        // Register the aggregate context
        services.AddSingleton(new QmContext
        {
            Config = config,
            Hosts = hostConfigs,
            HostServices = hostServices,
            HostProviders = hostProviders,
            DefaultHost = config.DefaultHost
        });

        // Register helper to get host-scoped services
        services.AddSingleton<IHostServiceResolver, HostServiceResolver>();

        // Register per-host background tasks with the main host
        foreach (var (name, hostConfig) in hostConfigs)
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