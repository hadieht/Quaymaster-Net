using System.Text.RegularExpressions;
using Quaymaster.Application.Docker;
using Quaymaster.Domain.Safety;

namespace Quaymaster.Application.Safety;

/// <summary>Host facts needed to find out whether (and which container) we run in. Abstracted for tests.</summary>
public interface ISelfProbe
{
    string? ReadFile(string path);

    string Hostname();

    bool IsDirectory(string path);
}

/// <summary>
/// Self-detection order (RT-05): QM_SELF_CONTAINER, mountinfo, cgroup, hostname match. Runs once per Docker host. Inside a
/// container, failure to identify ourselves on the daemon we run in is reported (and makes the policy fail closed:
/// read-only); a daemon that definitely does not know our full container id is a different (remote) daemon, where
/// self-protection does not apply.
/// </summary>
public static partial class SelfDetection
{
    public static string? ContainerIdFromMountinfo(string mountinfo)
    {
        ArgumentNullException.ThrowIfNull(mountinfo);
        var m = MountinfoRe().Match(mountinfo);
        return m.Success ? m.Groups[1].Value : null;
    }

    public static string? ContainerIdFromCgroup(string cgroup)
    {
        ArgumentNullException.ThrowIfNull(cgroup);
        var m = CgroupRe().Match(cgroup);
        return m.Success ? m.Groups[1].Value : null;
    }

    public static bool LooksContainerised(ISelfProbe probe)
    {
        ArgumentNullException.ThrowIfNull(probe);
        if (probe.ReadFile("/.dockerenv") is not null)
        {
            return true;
        }

        var mi = probe.ReadFile("/proc/self/mountinfo");
        if (mi is not null && ContainerIdFromMountinfo(mi) is not null)
        {
            return true;
        }

        var cg = probe.ReadFile("/proc/1/cgroup");
        return cg is not null && ContainerHintRe().IsMatch(cg);
    }

    /// <summary>
    /// Finds Quaymaster's own container on the daemon behind <paramref name="engine"/>. Order:
    /// <list type="number">
    /// <item>An explicit self container (<c>QM_SELF_CONTAINER</c> / <c>QM_HOST_&lt;NAME&gt;_SELF_CONTAINER</c>): used when it
    /// resolves; when it does not, that is an operator error and detection fails closed.</item>
    /// <item>A strong local id (the full 64-hex container id from mountinfo or cgroup). It can only exist on the daemon
    /// this process runs in, so a daemon that answers 404 for it is a <em>different</em> daemon (a remote host):
    /// self-protection does not apply there (<see cref="SelfInfo.NotApplicableReason"/>, no failure).</item>
    /// <item>Otherwise (no strong id, or the daemon could not be asked) the hostname is tried and, when nothing
    /// resolves, detection fails closed (read-only), as before.</item>
    /// </list>
    /// </summary>
    public static async Task<SelfInfo> DetectAsync(string? configured, ISelfProbe probe, IDockerEngine engine, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(engine);
        configured = configured?.Trim();
        var inContainer = !string.IsNullOrEmpty(configured) || LooksContainerised(probe);
        if (!inContainer)
        {
            return SelfInfo.None;
        }

        // 1. explicit setting: an explicit setting that does not resolve is an error (fail closed)
        if (!string.IsNullOrEmpty(configured))
        {
            var explicitLookup = await LookupAsync(engine, "QM_SELF_CONTAINER", configured, ct);
            return explicitLookup.Info is { } explicitInfo ? ToSelfInfo(explicitInfo) : Failed(explicitLookup.Error);
        }

        // 2. strong local ids: only the daemon we run in can know them
        var strong = new List<(string How, string Ref)>();
        var mi = probe.ReadFile("/proc/self/mountinfo");
        if (mi is not null && ContainerIdFromMountinfo(mi) is { } fromMi)
        {
            strong.Add(("mountinfo", fromMi));
        }

        var cg = probe.ReadFile("/proc/self/cgroup");
        if (cg is not null && ContainerIdFromCgroup(cg) is { } fromCg && !strong.Any(s => s.Ref == fromCg))
        {
            strong.Add(("cgroup", fromCg));
        }

        var lastError = "no identification source succeeded";
        var engineFailed = false;
        foreach (var (how, reference) in strong)
        {
            var lookup = await LookupAsync(engine, how, reference, ct);
            if (lookup.Info is { } info)
            {
                return ToSelfInfo(info);
            }

            engineFailed |= lookup.EngineFailed;
            lastError = lookup.Error;
        }

        if (strong.Count > 0 && !engineFailed)
        {
            // Every strong id got a definite 404: this daemon is not the one Quaymaster runs in.
            return SelfInfo.None with
            {
                NotApplicableReason = $"Quaymaster's own container {Short(strong[0].Ref)} does not exist on this Docker daemon (a different machine)",
            };
        }

        // 3. weak identity (hostname) - only when there is no strong id or the daemon could not be asked
        var host = probe.Hostname();
        if (!string.IsNullOrEmpty(host))
        {
            var lookup = await LookupAsync(engine, "hostname", host, ct);
            if (lookup.Info is { } info)
            {
                return ToSelfInfo(info);
            }

            // keep the engine error visible: it is the actual reason when the daemon could not be asked
            lastError = engineFailed ? lastError : lookup.Error;
        }

        return Failed(lastError);
    }

    private static SelfInfo Failed(string reason) => SelfInfo.None with { InContainer = true, Failure = reason };

    private static SelfInfo ToSelfInfo(System.Text.Json.Nodes.JsonObject info) => new(
        true,
        info.Str("Id"),
        (info.Str("Name") ?? string.Empty).TrimStart('/'),
        info.Obj("Config")?.Obj("Labels")?.Str(Quaymaster.Domain.Docker.ComposeLabels.Project),
        [.. (info.Obj("NetworkSettings")?.Obj("Networks")?.Select(kv => kv.Key) ?? [])],
        [.. info.Arr("Mounts").Objects().Where(m => m.Str("Type") == "volume" && !string.IsNullOrEmpty(m.Str("Name"))).Select(m => m.Str("Name")!)],
        null);

    private static string Short(string reference) => reference.Length > 12 ? reference[..12] : reference;

    /// <summary>Result of inspecting one candidate: found, a definite 404, or the daemon could not be asked.</summary>
    private readonly record struct Lookup(System.Text.Json.Nodes.JsonObject? Info, bool EngineFailed, string Error);

    private static async Task<Lookup> LookupAsync(IDockerEngine engine, string how, string reference, CancellationToken ct)
    {
        try
        {
            var info = await engine.InspectContainerAsync(reference, ct);
            return info is null
                ? new Lookup(null, false, NoMatch(how, reference))
                : new Lookup(info, false, string.Empty);
        }
        catch (Quaymaster.Application.Errors.AppException e) when (e.Status == 404)
        {
            return new Lookup(null, false, NoMatch(how, reference));
        }
        catch (Quaymaster.Application.Errors.AppException e)
        {
            return new Lookup(null, true, $"{how}=\"{Short(reference)}\" could not be checked: {e.Message}");
        }
    }

    private static string NoMatch(string how, string reference) => $"{how}=\"{Short(reference)}\" does not match any container";

    [GeneratedRegex(@"/containers/([0-9a-f]{64})/(?:hostname|hosts|resolv\.conf)", RegexOptions.CultureInvariant)]
    private static partial Regex MountinfoRe();

    [GeneratedRegex(@"(?:docker[-/]|/docker/)([0-9a-f]{64})", RegexOptions.CultureInvariant)]
    private static partial Regex CgroupRe();

    [GeneratedRegex("(docker|containerd|kubepods)", RegexOptions.CultureInvariant)]
    private static partial Regex ContainerHintRe();
}
