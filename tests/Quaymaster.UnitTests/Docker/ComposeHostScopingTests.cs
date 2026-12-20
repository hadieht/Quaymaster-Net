using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Quaymaster.Application.Abstractions;
using Quaymaster.Application.Auth;
using Quaymaster.Application.Compose;
using Quaymaster.Application.Configuration;
using Quaymaster.Application.Docker;
using Quaymaster.Application.Errors;
using Quaymaster.Application.Operations;
using Quaymaster.Application.Safety;
using Quaymaster.Domain.Redaction;
using Quaymaster.Domain.Safety;
using Quaymaster.Infrastructure.Compose;

namespace Quaymaster.UnitTests.Docker;

/// <summary>
/// A Compose stack belongs to exactly one Docker host. QM_STACK_PATHS folders live on Quaymaster's disk and
/// <c>docker compose</c> talks to the local daemon, so a remote host lists only the projects its own containers report and
/// never runs file-level Compose operations (they would hit the local daemon and the local files).
/// </summary>
public sealed class ComposeHostScopingTests : IDisposable
{
    private const string Remote = "hadi-Precision-5540";
    private readonly string _root;
    private readonly string _n8nDir;

    public ComposeHostScopingTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "qm-stack-scope-" + Guid.NewGuid().ToString("N"));
        _n8nDir = Path.Combine(_root, "n8n");
        Directory.CreateDirectory(_n8nDir);
        File.WriteAllText(Path.Combine(_n8nDir, "compose.yaml"), "services:\n  n8n:\n    image: n8nio/n8n\n");
    }

    public void Dispose() => Directory.Delete(_root, true);

    private sealed class NoFiles : IFileReader
    {
        public string ReadAllText(string path) => throw new FileNotFoundException(path);
    }

    private static JsonObject Raw(string id, string name, string project, string workingDir) => new()
    {
        ["Id"] = id,
        ["Names"] = new JsonArray("/" + name),
        ["Image"] = "img:latest",
        ["ImageID"] = "sha256:" + new string('a', 64),
        ["State"] = "running",
        ["Status"] = "Up",
        ["Created"] = 1,
        ["Ports"] = new JsonArray(),
        ["Labels"] = new JsonObject
        {
            ["com.docker.compose.project"] = project,
            ["com.docker.compose.service"] = project,
            ["com.docker.compose.project.working_dir"] = workingDir,
            ["com.docker.compose.project.config_files"] = workingDir + "/compose.yaml",
        },
        ["Mounts"] = new JsonArray(),
        ["NetworkSettings"] = new JsonObject { ["Networks"] = new JsonObject() },
    };

    private sealed record World(ComposeService Compose, IMutationGateway Gateway, IOperationManager Operations);

    private World Build(string host, IStackFiles files, params JsonObject[] containers)
    {
        var config = QmConfigLoader.Load(
            new Dictionary<string, string?> { ["QM_SECRET_KEY"] = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)(i * 7)).ToArray()) },
            new NoFiles()) with { StackPaths = [_root] };
        var gateway = Substitute.For<IMutationGateway>();
        gateway.Policy.Returns(new SafetyPolicy(new SafetyOptions(false, ["*"], [], [])));
        gateway.RunComposeAsync(default!, default, default).ReturnsForAnyArgs(new ComposeRunResult(0, "[]", string.Empty, false));
        var engine = Substitute.For<IDockerEngine>();
        engine.ListContainersAsync(default).ReturnsForAnyArgs(_ => Task.FromResult(new JsonArray([.. containers.Select(c => (JsonNode)c.DeepClone())])));
        var ignore = Substitute.For<IIgnoreList>();
        var operations = Substitute.For<IOperationManager>();
        operations.StartAsync(default!, default).ReturnsForAnyArgs("op-1");
        var time = new FakeTimeProvider();
        var containerService = new ContainerService(engine, gateway, ignore, new Scrubber(), config, () => null!, time, host);
        var compose = new ComposeService(gateway, files, containerService, operations, ignore, new Scrubber(), config, time, host);
        return new World(compose, gateway, operations);
    }

    private StackFiles LocalFiles() =>
        new(QmConfigLoader.Load(
            new Dictionary<string, string?> { ["QM_SECRET_KEY"] = Convert.ToBase64String(Enumerable.Range(1, 32).Select(i => (byte)(i * 7)).ToArray()) },
            new NoFiles()) with { StackPaths = [_root] }, () => null, () => []);

    private static bool IsDown(IReadOnlyList<string> argv) => argv.Contains("down");

    [Fact]
    public async Task Local_host_still_lists_the_QM_STACK_PATHS_stack_with_full_capability()
    {
        var w = Build("local", LocalFiles());

        var projects = await w.Compose.DiscoverAsync(true, default);

        var n8n = projects.Should().ContainSingle(p => p.Name == "n8n").Subject;
        n8n.Level.Should().Be("full");
        n8n.Source.Should().Be("scan");
        n8n.WorkingDir.Should().Be(_n8nDir);
    }

    [Fact]
    public async Task Remote_host_does_not_list_local_stack_paths_only_its_own_label_projects()
    {
        var w = Build(Remote, new RemoteHostStackFiles(Remote), Raw(new string('1', 64), "ollama", "ollama", "/home/hadi/ollama"));

        var projects = await w.Compose.DiscoverAsync(true, default);

        projects.Select(p => p.Name).Should().Equal(["ollama"], "the local n8n folder belongs to the local daemon, not to this host");
        var ollama = projects[0];
        ollama.Level.Should().Be("limited");
        ollama.FileAccess.Should().Be("none");
        ollama.MountHint.Should().BeNull("mounting a local folder cannot give access to another host's files");
        ollama.ReasonDetails.Select(r => r.Code).Should().Contain(ComposeDiscovery.RemoteHostReason);
    }

    [Fact]
    public async Task Remote_project_whose_label_path_also_exists_locally_is_still_limited()
    {
        // The remote daemon reports a working dir that happens to exist on Quaymaster's disk too: still not this host's files.
        var w = Build(Remote, new RemoteHostStackFiles(Remote), Raw(new string('2', 64), "n8n-1", "n8n", _n8nDir));

        var n8n = (await w.Compose.DiscoverAsync(true, default)).Should().ContainSingle().Subject;

        n8n.Level.Should().Be("limited");
        n8n.Source.Should().Be("containers");
    }

    [Fact]
    public async Task Compose_down_of_a_local_stack_selected_under_the_remote_host_is_not_found_and_never_runs()
    {
        var w = Build(Remote, new RemoteHostStackFiles(Remote));

        var act = () => w.Compose.OperateAsync("n8n", "down", new ComposeActionRequest(Confirm: "n8n"), new Actor("admin", null), default);

        (await act.Should().ThrowAsync<AppException>()).Which.Status.Should().Be(404);
        await w.Gateway.DidNotReceive().RunComposeAsync(Arg.Is<IReadOnlyList<string>>(a => IsDown(a)), Arg.Any<ComposeRunOptions?>(), Arg.Any<CancellationToken>());
        await w.Operations.DidNotReceiveWithAnyArgs().StartAsync(default!, default);
    }

    [Theory]
    [InlineData("down")]
    [InlineData("up")]
    [InlineData("redeploy")]
    public async Task File_level_actions_on_a_remote_project_are_refused_with_409(string action)
    {
        var w = Build(Remote, new RemoteHostStackFiles(Remote), Raw(new string('2', 64), "n8n-1", "n8n", _n8nDir));

        var act = () => w.Compose.OperateAsync("n8n", action, new ComposeActionRequest(Confirm: "n8n"), new Actor("admin", null), default);

        var e = (await act.Should().ThrowAsync<AppException>()).Which;
        e.Status.Should().Be(409);
        e.Code.Should().Be(ErrorCode.LimitedCapability);
        e.Message.Should().Contain("remote Docker host");
        await w.Gateway.DidNotReceive().RunComposeAsync(Arg.Is<IReadOnlyList<string>>(a => a.Contains(action == "redeploy" ? "up" : action)), Arg.Any<ComposeRunOptions?>(), Arg.Any<CancellationToken>());
        await w.Operations.DidNotReceiveWithAnyArgs().StartAsync(default!, default);
    }

    [Fact]
    public async Task Container_level_restart_of_a_remote_project_still_runs_through_the_engine()
    {
        var w = Build(Remote, new RemoteHostStackFiles(Remote), Raw(new string('1', 64), "ollama", "ollama", "/home/hadi/ollama"));

        var id = await w.Compose.OperateAsync("ollama", "restart", new ComposeActionRequest(), new Actor("admin", null), default);

        id.Should().Be("op-1");
        await w.Operations.Received(1).StartAsync(Arg.Is<OperationStart>(s => s.Host == Remote), Arg.Any<CancellationToken>());
        await w.Gateway.DidNotReceive().RunComposeAsync(Arg.Is<IReadOnlyList<string>>(a => a.Contains("restart")), Arg.Any<ComposeRunOptions?>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Remote_compose_cli_refuses_everything_but_version_and_never_reaches_the_local_cli()
    {
        var local = Substitute.For<IComposeCli>();
        local.RunAsync(default!, default!, default).ReturnsForAnyArgs(new ComposeRunResult(0, "2.40.0", string.Empty, false));
        var cli = new RemoteHostComposeCli(local, Remote);

        foreach (var argv in new IReadOnlyList<string>[]
                 {
                     ["compose", "--project-name=n8n", "--project-directory=/root/n8n", "--file=/root/n8n/compose.yaml", "down"],
                     ["compose", "--project-name=n8n", "--project-directory=/root/n8n", "--file=/root/n8n/compose.yaml", "up", "--detach"],
                     ComposeArgv.Ls,
                 })
        {
            var act = () => cli.RunAsync(argv, new ComposeRunOptions(), default);
            var e = (await act.Should().ThrowAsync<AppException>()).Which;
            e.Status.Should().Be(409);
            e.Message.Should().Contain(Remote).And.Contain("not available on remote host");
        }

        await local.DidNotReceiveWithAnyArgs().RunAsync(default!, default!, default);
        (await cli.RunAsync(ComposeArgv.Version, new ComposeRunOptions(), default)).Stdout.Should().Be("2.40.0");
    }

    [Theory]
    [InlineData("/var/run/docker.sock", "/var/run/docker.sock", true)]
    [InlineData("unix:///var/run/docker.sock", "/var/run/docker.sock", true)]
    [InlineData("unix:///var/run/docker.sock", "unix:///var/run/docker.sock", true)]
    [InlineData("tcp://10.0.0.5:2375", "/var/run/docker.sock", false)]
    [InlineData("tcp://10.0.0.5:2375", "tcp://10.0.0.5:2375", true)]
    [InlineData("unix:///run/other.sock", "/var/run/docker.sock", false)]
    public void Only_the_host_on_the_compose_socket_is_the_compose_host(string endpoint, string dockerSocket, bool expected) =>
        ComposeHostScope.IsComposeHost(endpoint, dockerSocket).Should().Be(expected);
}
