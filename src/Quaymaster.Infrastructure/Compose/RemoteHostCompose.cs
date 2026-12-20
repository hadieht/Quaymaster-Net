using Quaymaster.Application.Compose;
using Quaymaster.Application.Errors;

namespace Quaymaster.Infrastructure.Compose;

/// <summary>
/// Which Docker host owns the Compose files Quaymaster can see. <c>docker compose</c> always runs against
/// <c>QmConfig.DockerSocket</c> and reads files from Quaymaster's own disk (<c>QM_STACK_PATHS</c>), so only a host whose
/// endpoint IS that socket may list disk-discovered stacks or run Compose. Every other host is "remote" for Compose: its
/// projects come from container labels only and are limited (start / stop / restart through that host's Engine API).
/// </summary>
internal static class ComposeHostScope
{
    public static bool IsComposeHost(string endpoint, string dockerSocket) =>
        string.Equals(Normalize(endpoint), Normalize(dockerSocket), StringComparison.Ordinal);

    /// <summary><c>unix:///var/run/docker.sock</c> and <c>/var/run/docker.sock</c> are the same endpoint.</summary>
    private static string Normalize(string endpoint)
    {
        var e = endpoint.Trim();
        if (e.StartsWith("unix://", StringComparison.Ordinal))
        {
            e = e["unix://".Length..];
        }

        return e.Length > 1 ? e.TrimEnd('/') : e;
    }
}

/// <summary>
/// The stack allow-list of a remote Docker host: empty. Quaymaster's local stack folders belong to the local daemon, so a
/// remote host never lists them, and every label path it reports is refused (code <see cref="ComposeDiscovery.RemoteHostReason"/>).
/// </summary>
internal sealed class RemoteHostStackFiles(string host) : IStackFiles
{
    public IReadOnlyList<string> AllowedRoots => [];

    public PathCheck Check(string path, bool requireReadable = false) =>
        PathCheck.Fail(
            ComposeDiscovery.RemoteHostReason,
            $"the project runs on the remote Docker host \"{host}\": its Compose files are not accessible to Quaymaster, so file-level operations (up, down, redeploy, configuration) are unavailable; start, stop and restart work through that host's Engine API");

    public IReadOnlyList<ScannedProject> Scan() => [];

    public string RealPath(string path) => path;

    public string? ReadText(string file) => null;
}

/// <summary>
/// The Compose CLI of a remote Docker host: refuses everything except <c>compose version</c> (which never contacts a
/// daemon). The real CLI targets the local daemon and local files, so falling through would act on the wrong host.
/// </summary>
internal sealed class RemoteHostComposeCli(IComposeCli local, string host) : IComposeCli
{
    public Task<ComposeRunResult> RunAsync(IReadOnlyList<string> argv, ComposeRunOptions options, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(argv);
        if (argv.SequenceEqual(ComposeArgv.Version, StringComparer.Ordinal))
        {
            return local.RunAsync(argv, options, ct);
        }

        throw new AppException(
            409,
            ErrorCode.Unsupported,
            $"Compose file operations are not available on remote host \"{host}\": its Compose files are not accessible to Quaymaster. Use start, stop or restart, which work through that host's Engine API.");
    }
}
