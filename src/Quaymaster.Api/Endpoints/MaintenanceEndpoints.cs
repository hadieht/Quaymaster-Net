using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Quaymaster.Api.Http;
using Quaymaster.Application.Abstractions;
using Quaymaster.Application.Configuration;
using Quaymaster.Application.Maintenance;
using Quaymaster.Application.Validation;
using Quaymaster.Domain.Identity;
using Quaymaster.Domain.Maintenance;

namespace Quaymaster.Api.Endpoints;

/// <summary>
/// Maintenance configuration and the dry-run planner: <c>/maintenance/{policies,windows,schedules,plan}</c>. Routes only validate and
/// delegate; the rules (scope, audit, DST-safe time math, plan hash) live in the services. Run lifecycle, approval, rollback,
/// restore and standalone updates are T4b/T4c.
/// </summary>
public static class MaintenanceEndpoints
{
    private static readonly System.Text.Json.JsonSerializerOptions WebJson = new(System.Text.Json.JsonSerializerDefaults.Web);

    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var admin = api.MapGroup(string.Empty).RequireCapability(Capability.Write);

        // ---- policies ---------------------------------------------------------------------------------------------------------
        api.MapGet("/maintenance/policies", async (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadOnlyHost(http, resolver, config);
            return await resolver.GetHostProvider(host).GetRequiredService<PolicyService>().ListAsync(http.RequestAborted);
        });

        api.MapGet("/maintenance/policies/effective", async (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var project = q.Text("project", 100);
            var service = q.Text("service", 100);
            var container = q.Text("container", 200);
            q.ThrowIfInvalid();
            var host = ReadOnlyHost(http, resolver, config);
            return await resolver.GetHostProvider(host).GetRequiredService<IPolicyResolver>().ResolveAsync(project, service, container, http.RequestAborted);
        });

        admin.MapPut("/maintenance/policies/{kind}/{key}", async (HttpContext http, string kind, string key, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadOnlyHost(http, resolver, config);
            var body = await StrictJsonBody.ParseAsync<System.Text.Json.Nodes.JsonObject>(http);
            return await resolver.GetHostProvider(host).GetRequiredService<PolicyService>().PutAsync(kind, key, body, http.ActorOf(), http.RequestAborted);
        });

        admin.MapDelete("/maintenance/policies/{kind}/{key}", async (HttpContext http, string kind, string key, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadOnlyHost(http, resolver, config);
            return await resolver.GetHostProvider(host).GetRequiredService<PolicyService>().DeleteAsync(kind, key, http.ActorOf(), http.RequestAborted);
        });

        // ---- windows ----------------------------------------------------------------------------------------------------------
        api.MapGet("/maintenance/windows", async (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadOnlyHost(http, resolver, config);
            return await resolver.GetHostProvider(host).GetRequiredService<WindowService>().ListAsync(http.RequestAborted);
        });

        admin.MapPost("/maintenance/windows", async (HttpContext http, IValidator<WindowBody> validator, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadOnlyHost(http, resolver, config);
            var body = await StrictJsonBody.ReadAsync(http, validator);
            return Results.Json(await resolver.GetHostProvider(host).GetRequiredService<WindowService>().CreateAsync(body, http.ActorOf(), http.RequestAborted), statusCode: StatusCodes.Status201Created);
        });

        admin.MapPut("/maintenance/windows/{id}", async (HttpContext http, string id, IValidator<WindowBody> validator, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadOnlyHost(http, resolver, config);
            var body = await StrictJsonBody.ReadAsync(http, validator);
            return await resolver.GetHostProvider(host).GetRequiredService<WindowService>().UpdateAsync(id, body, http.ActorOf(), http.RequestAborted);
        });

        admin.MapDelete("/maintenance/windows/{id}", async (HttpContext http, string id, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadOnlyHost(http, resolver, config);
            return await resolver.GetHostProvider(host).GetRequiredService<WindowService>().DeleteAsync(id, http.ActorOf(), http.RequestAborted);
        });

        // ---- schedules --------------------------------------------------------------------------------------------------------
        api.MapGet("/maintenance/schedules", async (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadOnlyHost(http, resolver, config);
            return await resolver.GetHostProvider(host).GetRequiredService<ScheduleService>().ListAsync(http.RequestAborted);
        });

        admin.MapPost("/maintenance/schedules", async (HttpContext http, IValidator<ScheduleBody> validator, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadOnlyHost(http, resolver, config);
            var body = await StrictJsonBody.ReadAsync(http, validator);
            return Results.Json(await resolver.GetHostProvider(host).GetRequiredService<ScheduleService>().CreateAsync(body, http.ActorOf(), http.RequestAborted), statusCode: StatusCodes.Status201Created);
        });

        admin.MapPut("/maintenance/schedules/{id}", async (HttpContext http, string id, IValidator<ScheduleBody> validator, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadOnlyHost(http, resolver, config);
            var body = await StrictJsonBody.ReadAsync(http, validator);
            return await resolver.GetHostProvider(host).GetRequiredService<ScheduleService>().UpdateAsync(id, body, http.ActorOf(), http.RequestAborted);
        });

        admin.MapDelete("/maintenance/schedules/{id}", async (HttpContext http, string id, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadOnlyHost(http, resolver, config);
            return await resolver.GetHostProvider(host).GetRequiredService<ScheduleService>().DeleteAsync(id, http.ActorOf(), http.RequestAborted);
        });

        // ---- dry run ----------------------------------------------------------------------------------------------------------
        // Preflight, validate, check, impact. Stores the plan as a <c>dry_run</c> run; changes and pulls nothing.
        admin.MapPost("/maintenance/plan", async (HttpContext http, IValidator<PlanBody> validator, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var host = q.DefaultOnlyHost(resolver, config.DefaultHost);
            q.ThrowIfInvalid();
            var b = await StrictJsonBody.ReadAsync(http, validator);
            var planner = resolver.GetHostProvider(host).GetRequiredService<IPlanService>();
            return await planner.DryRunAsync(
                new PlanRequest(b.Project!, b.Services, ApplyDrift: b.ApplyDrift == true, AllowUnhealthy: b.AllowUnhealthy == true),
                http.ActorOf(),
                http.RequestAborted);
        });

        // ---- runs (T4b) -------------------------------------------------------------------------------------------------------
        api.MapGet("/maintenance/runs", async (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var limit = q.NumberInRange("limit", 1, 200, 50) ?? 50;
            var status = q.Text("status", 40);
            var target = q.Text("target", 200);
            var host = q.Host(resolver, config.DefaultHost);
            var runs = resolver.GetServices(host).RunService;
            q.ThrowIfInvalid();
            return await runs.ListAsync(host, limit, status, target, http.RequestAborted);
        });

        api.MapGet("/maintenance/runs/{id}", async (HttpContext http, string id, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var host = q.Host(resolver, config.DefaultHost);
            var runs = resolver.GetServices(host).RunService;
            q.ThrowIfInvalid();
            return await runs.GetAsync(host, id, http.RequestAborted);
        });

        // Creates an update run from a fresh plan. It waits for approval unless <c>startNow</c> (+ <c>confirm</c> = project) or the unattended truth table holds.
        admin.MapPost("/maintenance/runs", async (HttpContext http, IValidator<RunBody> validator, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var host = q.Host(resolver, config.DefaultHost);
            var runs = resolver.GetServices(host).RunService;
            q.ThrowIfInvalid();
            var b = await StrictJsonBody.ReadAsync(http, validator);
            var run = await runs.CreateAsync(
                new CreateRunRequest(b.Project!, b.Services, b.ApplyDrift == true, b.AllowUnhealthy == true, b.StartNow == true, b.Confirm, b.WindowId, b.IgnoreWindow == true),
                http.ActorOf(),
                null,
                CancellationToken.None,
                host); // state-changing: completes even if the client navigates away (Node parity)
            return Results.Json(run, statusCode: run.Status is RunStatuses.Approved or RunStatuses.Running ? StatusCodes.Status202Accepted : StatusCodes.Status201Created);
        });

        admin.MapPost("/maintenance/runs/{id}/approve", async (HttpContext http, string id, IValidator<ApproveBody> validator, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var host = q.Host(resolver, config.DefaultHost);
            var runs = resolver.GetServices(host).RunService;
            q.ThrowIfInvalid();
            var b = await StrictJsonBody.ReadAsync(http, validator);
            return Results.Json(await runs.ApproveAsync(host, id, b.PlanHash!, http.ActorOf(), CancellationToken.None), statusCode: StatusCodes.Status202Accepted);
        });

        admin.MapPost("/maintenance/runs/{id}/reject", async (HttpContext http, string id, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var host = q.Host(resolver, config.DefaultHost);
            var runs = resolver.GetServices(host).RunService;
            q.ThrowIfInvalid();
            return await runs.RejectAsync(host, id, http.ActorOf(), CancellationToken.None);
        });

        // Config-clone update of a standalone (non-Compose) container; manual only. 202 with the run (+ <c>runId</c>); output streams on /stream/operations/:runId.
        admin.MapPost("/maintenance/standalone", async (HttpContext http, IValidator<StandaloneBody> validator, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var host = q.Host(resolver, config.DefaultHost);
            var runs = resolver.GetServices(host).RunService;
            q.ThrowIfInvalid();
            var b = await StrictJsonBody.ReadAsync(http, validator);
            var standalone = resolver.GetHostProvider(host).GetRequiredService<IStandaloneService>();
            var runId = await standalone.StartAsync(new StandaloneRequest(b.Container!, b.Confirm), http.ActorOf(), CancellationToken.None, host);
            var run = System.Text.Json.JsonSerializer.SerializeToNode(await runs.GetAsync(host, runId, http.RequestAborted), WebJson)!.AsObject();
            run["runId"] = runId;
            return Results.Json(run, statusCode: StatusCodes.Status202Accepted);
        });

        // One-click restore of the run's recovery points (confirm = the run's target).
        admin.MapPost("/maintenance/runs/{id}/restore", async (HttpContext http, string id, IValidator<RestoreBody> validator, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var host = q.Host(resolver, config.DefaultHost);
            var runs = resolver.GetServices(host).RunService;
            q.ThrowIfInvalid();
            var b = await StrictJsonBody.ReadAsync(http, validator);
            return Results.Json(await runs.RestoreAsync(host, id, b, http.ActorOf(), CancellationToken.None), statusCode: StatusCodes.Status202Accepted);
        });
    }

    private static string ReadOnlyHost(HttpContext http, IHostServiceResolver resolver, QmConfig config)
    {
        var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
        var host = q.DefaultOnlyHost(resolver, config.DefaultHost);
        q.ThrowIfInvalid();
        return host;
    }
}
