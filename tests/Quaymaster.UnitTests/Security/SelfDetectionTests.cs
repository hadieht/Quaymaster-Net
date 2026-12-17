using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Quaymaster.Application.Configuration;
using Quaymaster.Application.Docker;
using Quaymaster.Application.Errors;
using Quaymaster.Application.Safety;
using Quaymaster.Domain.Safety;

namespace Quaymaster.UnitTests.Security;

/// <summary>
/// Self-detection per Docker daemon (RT-05). Local-probe facts (mountinfo / cgroup / hostname) describe the daemon this
/// process runs in; a remote daemon that has never heard of our full container id must not be put into read-only mode,
/// while the local daemon keeps failing closed whenever we cannot identify ourselves.
/// </summary>
public sealed class SelfDetectionTests
{
    // The user's live scenario: container df947cd7ee03 on hadi-ubuntu, remote host reached through a tcp:// socket proxy.
    private const string SelfId = "df947cd7ee03db132f25c05601bc5dac30e77d18c604f878c5b50de28a72ff60";
    private const string ShortId = "df947cd7ee03";

    private static readonly string Mountinfo =
        $"812 790 259:2 /var/lib/docker/containers/{SelfId}/resolv.conf /etc/resolv.conf rw,relatime - ext4 /dev/nvme0n1p2 rw\n" +
        $"813 790 259:2 /var/lib/docker/containers/{SelfId}/hostname /etc/hostname rw,relatime - ext4 /dev/nvme0n1p2 rw\n" +
        $"814 790 259:2 /var/lib/docker/containers/{SelfId}/hosts /etc/hosts rw,relatime - ext4 /dev/nvme0n1p2 rw\n";

    private sealed class Probe(Dictionary<string, string> files, string hostname = ShortId) : ISelfProbe
    {
        public string? ReadFile(string path) => files.TryGetValue(path, out var text) ? text : null;

        public string Hostname() => hostname;

        public bool IsDirectory(string path) => false;
    }

    /// <summary>Inside a container with cgroup v2 (no id in cgroup): the strong id comes from mountinfo.</summary>
    private static Probe ContainerProbe() => new(new()
    {
        ["/.dockerenv"] = string.Empty,
        ["/proc/self/mountinfo"] = Mountinfo,
        ["/proc/self/cgroup"] = "0::/\n",
        ["/proc/1/cgroup"] = "0::/\n",
    });

    /// <summary>cgroup v1 style: the strong id comes from /proc/self/cgroup only.</summary>
    private static Probe CgroupV1Probe() => new(new()
    {
        ["/.dockerenv"] = string.Empty,
        ["/proc/self/cgroup"] = $"12:pids:/docker/{SelfId}\n11:memory:/docker/{SelfId}\n",
        ["/proc/1/cgroup"] = $"12:pids:/docker/{SelfId}\n",
    });

    /// <summary>Containerised, but neither mountinfo nor cgroup carries a 64-hex id (exotic runtime).</summary>
    private static Probe NoStrongIdProbe() => new(new()
    {
        ["/.dockerenv"] = string.Empty,
        ["/proc/self/mountinfo"] = "22 1 0:21 / / rw - overlay overlay rw\n",
        ["/proc/self/cgroup"] = "0::/\n",
    });

    private static JsonObject Container(string id, string name, string? project = null) => new()
    {
        ["Id"] = id,
        ["Name"] = "/" + name,
        ["Config"] = new JsonObject
        {
            ["Labels"] = project is null ? new JsonObject() : new JsonObject { ["com.docker.compose.project"] = project },
        },
        ["NetworkSettings"] = new JsonObject { ["Networks"] = new JsonObject { ["quaymaster_default"] = new JsonObject() } },
        ["Mounts"] = new JsonArray(
            new JsonObject { ["Type"] = "volume", ["Name"] = "quaymaster_data" },
            new JsonObject { ["Type"] = "bind", ["Source"] = "/srv", ["Destination"] = "/srv" }),
    };

    /// <summary>An engine that knows exactly <paramref name="known"/> (by id, short id or name) and 404s everything else.</summary>
    private static IDockerEngine Engine(params (string Ref, JsonObject Info)[] known)
    {
        var engine = Substitute.For<IDockerEngine>();
        engine.InspectContainerAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns((JsonObject?)null);
        foreach (var (reference, info) in known)
        {
            engine.InspectContainerAsync(reference, Arg.Any<CancellationToken>()).Returns(info);
        }

        engine.InfoAsync(Arg.Any<CancellationToken>()).Returns(new JsonObject());
        return engine;
    }

    private static SafetyPolicy Policy(SelfInfo self, bool readOnly = false)
    {
        var policy = new SafetyPolicy(new SafetyOptions(readOnly, ["app-*"], [], []));
        policy.Self = self;
        return policy;
    }

    // ---- criterion 1: remote daemon (strong id 404s) -> not applicable, not a failure ----------------------------------

    [Fact]
    public async Task Remote_daemon_that_404s_our_full_container_id_is_not_self_protected_and_not_read_only()
    {
        var engine = Engine(); // remote daemon: 404 for the mountinfo id AND for the hostname

        var self = await SelfDetection.DetectAsync(null, ContainerProbe(), engine, CancellationToken.None);

        self.InContainer.Should().BeFalse();
        self.Failure.Should().BeNull();
        self.ContainerId.Should().BeNull();
        self.Project.Should().BeNull();
        self.NotApplicableReason.Should().NotBeNull().And.Contain(ShortId).And.Contain("does not exist on this Docker daemon");

        var policy = Policy(self);
        policy.ReadOnly.Should().BeFalse();
        policy.ReadOnlyReason.Should().BeNull();
        policy.ContainerRefusal(new ContainerRef(new string('c', 64), "app-web", null)).Should().BeNull();
    }

    [Fact]
    public async Task Remote_daemon_with_cgroup_v1_id_is_not_applicable_either()
    {
        var self = await SelfDetection.DetectAsync(null, CgroupV1Probe(), Engine(), CancellationToken.None);

        self.Failure.Should().BeNull();
        self.InContainer.Should().BeFalse();
        self.NotApplicableReason.Should().Contain(ShortId);
    }

    [Fact]
    public async Task A_404_reported_as_AppException_NotFound_counts_as_a_different_daemon()
    {
        var engine = Substitute.For<IDockerEngine>();
        engine.InspectContainerAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).ThrowsAsync(AppException.NotFound("Container"));

        var self = await SelfDetection.DetectAsync(null, ContainerProbe(), engine, CancellationToken.None);

        self.Failure.Should().BeNull();
        self.NotApplicableReason.Should().NotBeNull();
    }

    [Fact]
    public async Task Read_only_message_for_a_remote_host_no_longer_mentions_self_protection()
    {
        var self = await SelfDetection.DetectAsync(null, ContainerProbe(), Engine(), CancellationToken.None);

        Policy(self, readOnly: false).ReadOnlyReason.Should().BeNull();
        var configured = Policy(self, readOnly: true);
        configured.ReadOnlyReason.Should().Be("QM_READ_ONLY is set");
        configured.ContainerRefusal(new ContainerRef(new string('c', 64), "app-web", null))!.Message
            .Should().NotContain("self-protection");
    }

    // ---- criterion 2: strong id resolves -> full identity, own container protected ------------------------------------

    [Fact]
    public async Task Strong_id_that_resolves_identifies_the_container_and_protects_it()
    {
        var engine = Engine((SelfId, Container(SelfId, "quaymaster", project: "quaymaster")));

        var self = await SelfDetection.DetectAsync(null, ContainerProbe(), engine, CancellationToken.None);

        self.InContainer.Should().BeTrue();
        self.Failure.Should().BeNull();
        self.NotApplicableReason.Should().BeNull();
        self.ContainerId.Should().Be(SelfId);
        self.ContainerName.Should().Be("quaymaster");
        self.Project.Should().Be("quaymaster");
        self.Networks.Should().Equal("quaymaster_default");
        self.Volumes.Should().Equal("quaymaster_data");

        var policy = Policy(self);
        policy.ReadOnly.Should().BeFalse();
        policy.ContainerProtectedReason(new ContainerRef(SelfId, "quaymaster", "quaymaster")).Should().NotBeNull();
        policy.ContainerRefusal(new ContainerRef(SelfId, "app-quaymaster", null))!.Code.Should().Be(RefusalCode.SelfProtected);
    }

    // ---- criterion 3: explicit self container -------------------------------------------------------------------------

    [Fact]
    public async Task Explicit_self_container_that_resolves_is_used_even_on_a_remote_daemon()
    {
        var proxyId = new string('e', 64);
        var engine = Engine(("socket-proxy", Container(proxyId, "socket-proxy", project: "proxy"))); // our own id 404s here

        var self = await SelfDetection.DetectAsync("socket-proxy", ContainerProbe(), engine, CancellationToken.None);

        self.InContainer.Should().BeTrue();
        self.Failure.Should().BeNull();
        self.ContainerId.Should().Be(proxyId);
        self.Project.Should().Be("proxy");
    }

    [Fact]
    public async Task Explicit_self_container_that_does_not_resolve_on_our_own_daemon_still_fails_closed()
    {
        var engine = Engine((SelfId, Container(SelfId, "quaymaster")));

        var self = await SelfDetection.DetectAsync("typo-name", ContainerProbe(), engine, CancellationToken.None);

        self.InContainer.Should().BeTrue();
        self.ContainerId.Should().BeNull();
        self.Failure.Should().Contain("QM_SELF_CONTAINER").And.Contain("does not match any container");
        self.NotApplicableReason.Should().BeNull();
        Policy(self).ReadOnly.Should().BeTrue();
    }

    [Fact]
    public async Task Explicit_self_container_that_does_not_resolve_on_a_remote_daemon_still_fails_closed()
    {
        // An explicit setting that does not resolve is an operator error wherever it is configured: never silently ignored.
        var self = await SelfDetection.DetectAsync("typo-name", ContainerProbe(), Engine(), CancellationToken.None);

        self.InContainer.Should().BeTrue();
        self.Failure.Should().Contain("QM_SELF_CONTAINER");
        Policy(self).ReadOnly.Should().BeTrue();
    }

    // ---- criterion 4: engine cannot be asked -> fail closed -----------------------------------------------------------

    [Fact]
    public async Task Engine_that_cannot_be_asked_still_fails_closed_even_with_a_strong_id()
    {
        var engine = Substitute.For<IDockerEngine>();
        engine.InspectContainerAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AppException(503, ErrorCode.DockerUnavailable, "Docker is not reachable"));

        var self = await SelfDetection.DetectAsync(null, ContainerProbe(), engine, CancellationToken.None);

        self.InContainer.Should().BeTrue();
        self.Failure.Should().NotBeNull();
        self.NotApplicableReason.Should().BeNull();
        Policy(self).ReadOnly.Should().BeTrue();
        Policy(self).ReadOnlyReason.Should().StartWith("self-protection could not identify this container");
    }

    [Fact]
    public async Task Socket_proxy_that_forbids_container_inspection_fails_closed()
    {
        var engine = Substitute.For<IDockerEngine>();
        engine.InspectContainerAsync(Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new AppException(502, ErrorCode.Internal, "Docker error: 403 Forbidden"));

        var self = await SelfDetection.DetectAsync(null, ContainerProbe(), engine, CancellationToken.None);

        self.Failure.Should().NotBeNull();
        Policy(self).ReadOnly.Should().BeTrue();
    }

    // ---- criterion 5: no strong id -> today's behavior -----------------------------------------------------------------

    [Fact]
    public async Task Without_a_strong_id_an_unresolvable_hostname_still_fails_closed()
    {
        var self = await SelfDetection.DetectAsync(null, NoStrongIdProbe(), Engine(), CancellationToken.None);

        self.InContainer.Should().BeTrue();
        self.NotApplicableReason.Should().BeNull();
        self.Failure.Should().Contain("hostname=").And.Contain("does not match any container");
        Policy(self).ReadOnly.Should().BeTrue();
    }

    [Fact]
    public async Task Without_a_strong_id_a_resolving_hostname_identifies_the_container()
    {
        var engine = Engine((ShortId, Container(SelfId, "quaymaster")));

        var self = await SelfDetection.DetectAsync(null, NoStrongIdProbe(), engine, CancellationToken.None);

        self.ContainerId.Should().Be(SelfId);
        self.Failure.Should().BeNull();
    }

    [Fact]
    public async Task Outside_a_container_there_is_nothing_to_detect()
    {
        var self = await SelfDetection.DetectAsync(null, new Probe([], "my-laptop"), Engine(), CancellationToken.None);

        self.Should().Be(SelfInfo.None);
    }

    // ---- DockerBootstrap: per-host policy + log line --------------------------------------------------------------------

    [Fact]
    public async Task Bootstrap_for_a_remote_host_leaves_the_policy_writable_and_logs_the_host_name()
    {
        var engine = Engine();
        var policy = new SafetyPolicy(new SafetyOptions(false, [], [], []));
        var log = new ListLogger<DockerBootstrap>();
        var bootstrap = new DockerBootstrap(engine, policy, ContainerProbe(), Config(), log, "hadi-Precision-5540");

        await bootstrap.EnsureReadyAsync(CancellationToken.None);

        policy.ReadOnly.Should().BeFalse();
        policy.Self.NotApplicableReason.Should().NotBeNull();
        log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Information && e.Message.Contains("hadi-Precision-5540"));
        log.Entries.Should().NotContain(e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task Bootstrap_that_cannot_identify_itself_warns_with_the_host_name()
    {
        var policy = new SafetyPolicy(new SafetyOptions(false, [], [], []));
        var log = new ListLogger<DockerBootstrap>();
        var bootstrap = new DockerBootstrap(Engine(), policy, NoStrongIdProbe(), Config(), log, "local");

        await bootstrap.EnsureReadyAsync(CancellationToken.None);

        policy.ReadOnly.Should().BeTrue();
        log.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning && e.Message.Contains("local") && e.Message.Contains("fail closed"));
    }

    private static QmConfig Config() => QmConfigLoader.Load(
        new Dictionary<string, string?>
        {
            ["QM_SECRET_KEY"] = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)(i * 7)).ToArray()),
        },
        new NoFiles());

    private sealed class NoFiles : Quaymaster.Application.Abstractions.IFileReader
    {
        public string ReadAllText(string path) => throw new FileNotFoundException(path);
    }

    private sealed class ListLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
