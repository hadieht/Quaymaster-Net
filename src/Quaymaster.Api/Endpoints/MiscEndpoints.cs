using FluentValidation;
using Quaymaster.Api.Http;
using Quaymaster.Application.Abstractions;
using Quaymaster.Application.Configuration;
using Quaymaster.Application.Docker;
using Quaymaster.Application.Errors;
using Quaymaster.Application.Events;
using Quaymaster.Application.Monitoring;
using Quaymaster.Application.Operations;
using Quaymaster.Application.Validation;
using Quaymaster.Domain.Identity;
using Quaymaster.Infrastructure;

namespace Quaymaster.Api.Endpoints;

/// <summary><c>/events</c>, <c>/audit</c> (admin), <c>/operations</c> and <c>/monitors/settings</c>.</summary>
public static class MiscEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var admin = api.MapGroup(string.Empty).RequireCapability(Capability.Write);

        api.MapGet("/events", async (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var services = resolver.GetServices(hostName);
            var limit = q.NumberInRange("limit", 1, 500, 100) ?? 100;
            var beforeId = q.Number64InRange("beforeId", 1, long.MaxValue);
            var container = q.Text("container", 64, FullIdPattern);
            var project = q.Text("project", 100);
            q.ThrowIfInvalid();
            return new EventsDto(await services.EventQueries.ListAsync(new EventQuery(limit, beforeId, null, container, project, hostName), http.RequestAborted));
        });

        // The audit log is admin-only and has no write/update/delete API.
        admin.MapGet("/audit", async (HttpContext http, IAuditReader audit) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var limit = q.NumberInRange("limit", 1, 500, 100) ?? 100;
            var beforeId = q.Number64InRange("beforeId", 1, long.MaxValue);
            var action = q.Text("action", 100);
            var actor = q.Text("actor", 100);
            q.ThrowIfInvalid();
            return new AuditListDto(await audit.ListAsync(new AuditQuery(limit, beforeId, action, actor), http.RequestAborted));
        });

        api.MapGet("/operations", async (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            q.ThrowIfInvalid();
            return new OperationsDto(await resolver.GetServices(hostName).Operations.ListAsync(hostName, 50, http.RequestAborted));
        });

        api.MapGet("/operations/{id}", async (HttpContext http, string id, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            q.ThrowIfInvalid();
            return await resolver.GetServices(hostName).Operations.GetAsync(hostName, id, http.RequestAborted) ?? throw AppException.NotFound("Operation");
        });

        // "Stop monitoring" list (admin). Never touches Docker or files.
        admin.MapGet("/ignored", (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            return resolver.GetServices(hostName).Ignore.List();
        });

        admin.MapPost("/ignored", async (HttpContext http, IValidator<IgnoreRequest> validator, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var body = await StrictJsonBody.ReadAsync(http, validator);
            return Results.Json(await resolver.GetServices(hostName).Ignore.IgnoreAsync(hostName, body, http.ActorOf(), http.RequestAborted), statusCode: StatusCodes.Status201Created);
        });

        admin.MapDelete("/ignored/{id}", async (HttpContext http, string id, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            if (!long.TryParse(id, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) || n <= 0)
            {
                throw AppException.BadRequest("Invalid id");
            }

            return await resolver.GetServices(hostName).Ignore.RestoreAsync(hostName, n, http.ActorOf(), http.RequestAborted);
        });

        api.MapGet("/monitors/settings", (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            return resolver.GetServices(hostName).Monitors.GetAsync(http.RequestAborted);
        });

        admin.MapPut("/monitors/settings", async (HttpContext http, IValidator<MonitorSettingsRequest> validator, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var hostName = q.Host(resolver, config.DefaultHost);
            var body = await StrictJsonBody.ReadAsync(http, validator);
            return await resolver.GetServices(hostName).Monitors.SaveAsync(body.ToDto(), http.ActorOf(), http.RequestAborted);
        });
    }

    private static readonly System.Text.RegularExpressions.Regex FullIdPattern = new("^[0-9a-f]{64}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
}
