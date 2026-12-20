using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Quaymaster.Api.Http;
using Quaymaster.Application.Errors;
using Quaymaster.Application.Abstractions;
using Quaymaster.Application.Configuration;
using Quaymaster.Application.Storage;
using Quaymaster.Application.Updates;
using Quaymaster.Application.Validation;
using Quaymaster.Application.Safety;
using Quaymaster.Domain.Identity;

namespace Quaymaster.Api.Endpoints;

/// <summary>
/// Phase-2 updates and storage: <c>/updates*</c>, standalone pulls and the staged-image list, image / volume / network removal,
/// image and storage cleanup (preview, then execute) and registry credentials. Routes only validate and delegate: every rule
/// (scope, read-only, self-protection, in-use, Compose ownership, confirmation, TOCTOU re-check, audit) lives in the services.
/// </summary>
public static class UpdateEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);
        var admin = api.MapGroup(string.Empty).RequireCapability(Capability.Write);

        // ---- update detection ------------------------------------------------------------------------------------------------
        api.MapGet("/updates", async (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadDefaultOnlyHost(http, resolver, config);
            return new UpdatesDto(await resolver.GetServices(host).UpdateService.StatusesAsync(false, http.RequestAborted));
        });

        // Forces a fresh registry lookup (outbound requests, throttled): admin only.
        admin.MapPost("/updates/check", async (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadDefaultOnlyHost(http, resolver, config);
            var gateway = resolver.GetHostProvider(host).GetRequiredService<IMutationGateway>();
            var images = await resolver.GetServices(host).UpdateService.StatusesAsync(true, http.RequestAborted);
            await gateway.RecordAsync(
                new Quaymaster.Application.Safety.AuditScope(http.ActorOf(), "updates.check", "all", null),
                Quaymaster.Domain.Auditing.AuditOutcome.Success,
                new { images = images.Count, updates = images.Count(i => i.State.StartsWith("update", StringComparison.Ordinal)) },
                null,
                http.RequestAborted);
            return new UpdatesDto(images);
        });

        api.MapGet("/updates/quarantine", async (HttpContext http, IQuarantineService quarantine) =>
            new QuarantineListDto([.. (await quarantine.ListAsync(http.RequestAborted)).Select(q =>
                new QuarantineEntryDto(q.Target, q.Digest, q.RunId, q.Reason, Quaymaster.Domain.Registry.ImageReferences.Iso(q.CreatedAt)))]));

        admin.MapPost("/updates/quarantine/clear", async (HttpContext http, IValidator<QuarantineClearBody> validator, IQuarantineService quarantine, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadDefaultOnlyHost(http, resolver, config);
            var b = await StrictJsonBody.ReadAsync(http, validator);
            var n = await quarantine.ClearAsync(b.Target!, b.Digest, http.RequestAborted);
            var gateway = resolver.GetHostProvider(host).GetRequiredService<IMutationGateway>();
            await gateway.RecordAsync(
                new Quaymaster.Application.Safety.AuditScope(http.ActorOf(), "updates.quarantine.clear", b.Target, null),
                Quaymaster.Domain.Auditing.AuditOutcome.Success,
                new { digest = b.Digest, cleared = n },
                null,
                http.RequestAborted);
            return new ClearedDto(n);
        });

        // ---- pulls, staged images -------------------------------------------------------------------------------------------
        admin.MapPost("/images/pull", async (HttpContext http, IValidator<ImagePullRequestBody> validator, IHostServiceResolver resolver, QmConfig config) =>
        {
            var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
            var host = q.Host(resolver, config.DefaultHost);
            q.ThrowIfInvalid();
            var b = await StrictJsonBody.ReadAsync(http, validator);
            var id = await resolver.GetHostProvider(host).GetRequiredService<IPullService>().StartAsync(host, b.Ref!, http.ActorOf(), http.RequestAborted);
            return Results.Json(new Quaymaster.Application.Docker.OperationIdDto(id), statusCode: StatusCodes.Status202Accepted);
        });

        // registered before GET /images/{reference}: the literal segment wins either way, but keep the intent explicit
        api.MapGet("/images/staged", async (HttpContext http, IStagedStore staged, IRollbackStore rollback) =>
        {
            var stagedList = await staged.ListAsync(http.RequestAborted);
            var points = await rollback.ListAsync(200, http.RequestAborted);
            return new StagedListDto(
                [.. stagedList.Select(s => new StagedImageDto(s.Tag, s.Ref, s.Digest, s.ImageId, Quaymaster.Domain.Registry.ImageReferences.Iso(s.CreatedAt)))],
                [.. points.Select(r => new RollbackPointDto(
                    r.Tag, r.RunId, r.Project, r.Service, r.Ref, r.ImageId,
                    Quaymaster.Domain.Registry.ImageReferences.Iso(r.CreatedAt), Quaymaster.Domain.Registry.ImageReferences.Iso(r.ExpiresAt), r.Released))]);
        });

        // ---- image cleanup: preview is mandatory -----------------------------------------------------------------------------
        // Cleanup and single removals act on the ?host= daemon (default host when absent). Each host has its own cleanup
        // services, preview store and safety policy, so a preview id from one host is unknown on another (409), and
        // read-only follows that host's own configuration. Rollback / staged tags stay default-host-only (see ImageCleanupService).
        admin.MapPost("/images/cleanup/preview", async (HttpContext http, IValidator<CleanupPreviewBody> validator, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadHost(http, resolver, config);
            var b = await StrictJsonBody.ReadAsync(http, validator);
            return await resolver.GetServices(host).ImageCleanup.PreviewAsync(new CleanupPreviewRequest(b.Categories, b.MinAgeHours, b.LabelFilter), http.ActorOf(), http.RequestAborted);
        });

        admin.MapPost("/images/cleanup/execute", async (HttpContext http, IValidator<ExecuteBody> validator, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadHost(http, resolver, config);
            var b = await StrictJsonBody.ReadAsync(http, validator);
            return await resolver.GetServices(host).ImageCleanup.ExecuteAsync(b.PreviewId!, b.Confirm!, http.ActorOf(), http.RequestAborted);
        });

        admin.MapPost("/images/{reference}/remove", async (HttpContext http, string reference, IValidator<ImageRemoveBody> validator, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadHost(http, resolver, config);
            var b = await StrictJsonBody.ReadAsync(http, validator);
            return await resolver.GetServices(host).ImageCleanup.RemoveImageAsync(Uri.UnescapeDataString(reference), b.Confirm!, b.Tag, http.ActorOf(), http.RequestAborted);
        });

        // ---- volumes / networks / storage cleanup ----------------------------------------------------------------------------
        admin.MapPost("/storage/cleanup/preview", async (HttpContext http, IValidator<StoragePreviewBody> validator, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadHost(http, resolver, config);
            var b = await StrictJsonBody.ReadAsync(http, validator);
            return await resolver.GetServices(host).StorageCleanup.PreviewAsync(new StoragePreviewRequest(b.Categories!, b.IncludeComposeProjectVolumes, b.MinAgeHours), http.ActorOf(), http.RequestAborted);
        });

        admin.MapPost("/storage/cleanup/execute", async (HttpContext http, IValidator<ExecuteBody> validator, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadHost(http, resolver, config);
            var b = await StrictJsonBody.ReadAsync(http, validator);
            return await resolver.GetServices(host).StorageCleanup.ExecuteAsync(b.PreviewId!, b.Confirm!, http.ActorOf(), http.RequestAborted);
        });

        admin.MapPost("/volumes/{name}/remove", async (HttpContext http, string name, IValidator<VolumeRemoveBody> validator, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadHost(http, resolver, config);
            var b = await StrictJsonBody.ReadAsync(http, validator);
            return await resolver.GetServices(host).StorageCleanup.RemoveVolumeAsync(name, b.Confirm!, b.AcknowledgeComposeProject == true, http.ActorOf(), http.RequestAborted);
        });

        admin.MapPost("/networks/{reference}/remove", async (HttpContext http, string reference, IValidator<ConfirmBody> validator, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadHost(http, resolver, config);
            var b = await StrictJsonBody.ReadAsync(http, validator);
            return await resolver.GetServices(host).StorageCleanup.RemoveNetworkAsync(reference, b.Confirm!, http.ActorOf(), http.RequestAborted);
        });

        // ---- registry credentials (encrypted at rest, never returned; admin only, reads included) ----------------------------------
        admin.MapGet("/registries/credentials", async (HttpContext http, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadDefaultOnlyHost(http, resolver, config);
            return await resolver.GetHostProvider(host).GetRequiredService<IRegistryCredentialService>().ListAsync(http.RequestAborted);
        });

        admin.MapPut("/registries/credentials", async (HttpContext http, IValidator<CredentialBody> validator, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadDefaultOnlyHost(http, resolver, config);
            var b = await StrictJsonBody.ReadAsync(http, validator);
            return await resolver.GetHostProvider(host).GetRequiredService<IRegistryCredentialService>().PutAsync(b.Host!, b.Username!, b.Password!, http.ActorOf(), http.RequestAborted);
        });

        admin.MapDelete("/registries/credentials/{registryHost}", async (HttpContext http, string registryHost, IHostServiceResolver resolver, QmConfig config) =>
        {
            var host = ReadDefaultOnlyHost(http, resolver, config);
            await resolver.GetHostProvider(host).GetRequiredService<IRegistryCredentialService>().DeleteAsync(registryHost, http.ActorOf(), http.RequestAborted);
            return new OkDto(true);
        });
    }

    private static string ReadDefaultOnlyHost(HttpContext http, IHostServiceResolver resolver, QmConfig config)
    {
        var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
        var host = q.DefaultOnlyHost(resolver, config.DefaultHost);
        q.ThrowIfInvalid();
        return host;
    }

    /// <summary>Any registered host (validated <c>?host=</c>, default host when absent); an unknown host is 400.</summary>
    private static string ReadHost(HttpContext http, IHostServiceResolver resolver, QmConfig config)
    {
        var q = new QueryReader(k => http.Request.Query[k].FirstOrDefault());
        var host = q.Host(resolver, config.DefaultHost);
        q.ThrowIfInvalid();
        return host;
    }
}
