using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using FluentValidation;
using Quaymaster.Api.Http;
using Quaymaster.Application.Abstractions;
using Quaymaster.Application.Configuration;
using Quaymaster.Application.Compose;
using Quaymaster.Application.Docker;
using Quaymaster.Application.Errors;
using Quaymaster.Application.Stats;
using Quaymaster.Application.Validation;
using Quaymaster.Domain.Auditing;
using Quaymaster.Domain.Identity;
using Quaymaster.Domain.Stats;
using Quaymaster.Infrastructure;

namespace Quaymaster.Api.Endpoints;

/// <summary><c>/system/*</c>, <c>/containers/*</c>, <c>/compose/*</c> and the read-only inventory (images, volumes, networks).</summary>
public static partial class DockerEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var admin = api.MapGroup(string.Empty).RequireCapability(Capability.Write);
        var logs = api.MapGroup(string.Empty).RequireCapability(Capability.Logs);
        MapSystem(api, admin);
        MapContainers(api, admin, logs);
        MapCompose(api, admin);
        MapInventory(api);
    }

    /// <summary>How long <c>/system/hosts</c> waits for one host's ping + info before reporting it unreachable.</summary>
    private static readonly TimeSpan HostProbeTimeout = TimeSpan.FromSeconds(5);

    private static async Task<HostInfoDto> HostInfoAsync(HostConfig host, CancellationToken ct)
    {
        JsonNode? info = null;
        var healthy = true;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(HostProbeTimeout);
        try
        {
            // Check if the host is reachable
            await host.Engine.PingAsync(timeout.Token);
            info = await host.Engine.InfoAsync(timeout.Token);
        }
#pragma warning disable CA1031 // any failure to reach a host is reported as "unreachable", never as a 500
        catch (Exception) when (!ct.IsCancellationRequested)
#pragma warning restore CA1031
        {
            healthy = false;
        }

        return new HostInfoDto(
            host.Name,
            host.Endpoint,
            healthy ? "ok" : "unreachable",
            info?.Str("Version") ?? "unknown",
            info?.Str("ApiVersion") ?? "unknown",
            info?.Obj("ContainersRunning")?.GetValue<int>(),
            info?.Obj("Containers")?.GetValue<int>(),
            info?.Obj("Images")?.GetValue<int>(),
            info?.Obj("NCPU")?.GetValue<int>(),
            info?.Obj("MemTotal")?.GetValue<long>(),
            host.SelfContainerId,
            host.SelfProject);
    }

    private static void MapSystem(RouteGroupBuilder api, RouteGroupBuilder admin)
    {
        api.MapGet("/system/mode", (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            return services.System.Mode();
        });

        api.MapGet("/system/health", async (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            return await services.System.HealthAsync(http.RequestAborted);
        });

        api.MapGet("/system/info", async (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            return await services.System.InfoAsync(http.RequestAborted);
        });

        api.MapGet("/system/host", async (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            return await services.System.HostAsync(http.RequestAborted);
        });

        api.MapGet("/system/hosts", async (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var hosts = new List<HostInfoDto>();
            foreach (var host in resolver.GetHosts().Values)
            {
                hosts.Add(await HostInfoAsync(host, http.RequestAborted));
            }
            return new { hosts, @default = config.DefaultHost };
        });

        // Registers a Docker host at runtime (persisted in host_configs, usable immediately). Admin only.
        admin.MapPost("/system/hosts", async (HttpContext http, IValidator<RegisterHostRequest> validator, IHostServiceResolver resolver, IAuditLog audit) =>
        {
            var me = http.RequireAuth();
            var body = await StrictJsonBody.ReadAsync(http, validator);
            var host = await resolver.AddHostAsync(body.ToRegistration(), http.RequestAborted);
            await audit.RecordAsync(new AuditRecord(me.User.Username, "host.register", AuditOutcome.Success, http.ClientIp(), host.Name, new { endpoint = host.Endpoint }), CancellationToken.None);
            return Results.Json(await HostInfoAsync(host, http.RequestAborted), statusCode: StatusCodes.Status201Created);
        });

        api.MapGet("/system/df", async (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            var refresh = http.Request.Query["refresh"].FirstOrDefault() == "1";
            var usage = await services.DiskUsage.GetAsync(refresh, http.RequestAborted);
            return new DiskUsageResponseDto(usage, usage is null);
        });
    }

    private static void MapContainers(RouteGroupBuilder api, RouteGroupBuilder admin, RouteGroupBuilder logs)
    {
        api.MapGet("/containers", (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            return services.Queries.ListAsync(http.RequestAborted);
        });

        api.MapGet("/containers/{reference}", (HttpContext http, string reference, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            return services.Containers.InspectAsync(reference, http.RequestAborted);
        });

        logs.MapGet("/containers/{reference}/logs", async (HttpContext http, string reference, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            var tail = q.NumberInRange("tail", 1, 5000);
            var since = q.Number64InRange("since", 0, long.MaxValue);
            var timestamps = q.Enum("timestamps", "true", "false");
            q.ThrowIfInvalid();
            return await services.Containers.LogsTailAsync(reference, new LogQuery(tail, since, timestamps != "false"), http.RequestAborted);
        });

        api.MapGet("/containers/{reference}/stats", async (HttpContext http, string reference, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            var c = await services.Containers.ResolveAsync(reference, http.RequestAborted);
            return new { points = services.StatsSampler.History(c.Id) };
        });

        api.MapGet("/containers/{reference}/stats/history", async (HttpContext http, string reference, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            const int maxMinutes = 30 * 24 * 60; // = the QM_STATS_RETENTION_HOURS ceiling (720 h)
            var minutes = q.NumberInRange("minutes", 1, maxMinutes, 60) ?? 60;
            var bucket = q.NumberInRange("bucket", 1, 1440);
            var sinceParam = q.Number64InRange("since", 0, long.MaxValue);
            var untilParam = q.Number64InRange("until", 0, long.MaxValue);
            q.ThrowIfInvalid();
            var c = await services.Containers.ResolveAsync(reference, http.RequestAborted);
            var nowMinute = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 60_000;
            var until = untilParam ?? nowMinute;
            var since = sinceParam ?? (until - minutes);
            if (until <= since || until - since > maxMinutes)
            {
                throw AppException.BadRequest($"since/until must span 1..{maxMinutes} minutes (epoch minutes)");
            }

            var rawRows = await services.EventQueries.HistoryAsync(hostName, c.Id, since, maxMinutes + 1_000, http.RequestAborted, untilParam);
            var rows = RollupBucketing.Downsample(rawRows, bucket ?? RollupBucketing.AutoBucket(until - since));
            return new
            {
                rollups = rows.Select(r => new RollupDto(r.ContainerId, r.Minute, r.Name, r.Samples, r.CpuAvg, r.CpuMax, r.MemAvg, r.MemMax, r.NetRx, r.NetTx, r.BlkRead, r.BlkWrite, hostName)),
            };
        });

        admin.MapPost("/containers/{reference}/actions/{action}", async (HttpContext http, string reference, string action, IValidator<ActionRequest> validator, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            if (!ContainerService.Actions.Contains(action, StringComparer.Ordinal))
            {
                throw AppException.BadRequest($"Unknown action \"{action}\"");
            }

            var body = await StrictJsonBody.ReadAsync(http, validator);
            return await services.Containers.ActAsync(reference, action, body, http.ActorOf(), http.RequestAborted);
        });
    }

    private static string ProjectName(string raw) =>
        ComposeArgv.IsValidProjectName(raw) ? raw : throw AppException.BadRequest("Invalid project name");

    private static void MapCompose(RouteGroupBuilder api, RouteGroupBuilder admin)
    {
        api.MapGet("/compose/projects", (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            return services.Compose.DiscoverAsync(false, http.RequestAborted);
        });

        api.MapGet("/compose/projects/{name}", (HttpContext http, string name, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            return services.Compose.DetailAsync(ProjectName(name), http.RequestAborted);
        });

        api.MapGet("/compose/projects/{name}/graph", async (HttpContext http, string name, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            var d = await services.Compose.DetailAsync(ProjectName(name), http.RequestAborted);
            return new ComposeGraphDto(d.Graph, d.NamespaceProviders);
        });

        // Redacted resolved configuration (secrets are masked server-side; there is no reveal API).
        api.MapGet("/compose/projects/{name}/config", (HttpContext http, string name, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            return services.Compose.ConfigViewAsync(ProjectName(name), http.RequestAborted);
        });

        // `docker compose config --quiet` plus path-policy checks. Read-only.
        api.MapGet("/compose/projects/{name}/validate", (HttpContext http, string name, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            return services.Compose.ValidateAsync(ProjectName(name), http.RequestAborted);
        });

        admin.MapPost("/compose/projects/{name}/actions/{action}", async (HttpContext http, string name, string action, IValidator<ComposeActionRequest> validator, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            if (!ComposeService.Actions.Contains(action, StringComparer.Ordinal))
            {
                throw AppException.BadRequest($"Unknown action \"{action}\"");
            }

            var body = await StrictJsonBody.ReadAsync(http, validator);
            var id = await services.Compose.OperateAsync(ProjectName(name), action, body, http.ActorOf(), http.RequestAborted);
            return Results.Json(new OperationIdDto(id), statusCode: StatusCodes.Status202Accepted);
        });
    }

    private static void MapInventory(RouteGroupBuilder api)
    {
        api.MapGet("/images", (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            return services.Inventory.ListImagesAsync(http.RequestAborted);
        });

        api.MapGet("/images/{reference}", (HttpContext http, string reference, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            return services.Inventory.InspectImageAsync(Uri.UnescapeDataString(reference), http.RequestAborted);
        });

        api.MapGet("/volumes", (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            return services.Inventory.ListVolumesAsync(http.RequestAborted);
        });

        api.MapGet("/volumes/{name}", (HttpContext http, string name, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            return services.Inventory.InspectVolumeAsync(name, http.RequestAborted);
        });

        api.MapGet("/networks", (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            return services.Inventory.ListNetworksAsync(http.RequestAborted);
        });

        api.MapGet("/networks/{reference}", (HttpContext http, string reference, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            return services.Inventory.InspectNetworkAsync(reference, http.RequestAborted);
        });
    }

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    internal static partial Regex FullIdRe();
}
