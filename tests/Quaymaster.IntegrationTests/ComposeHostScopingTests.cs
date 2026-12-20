using Microsoft.Extensions.DependencyInjection;
using Quaymaster.Application.Abstractions;
using Quaymaster.Application.Compose;
using Quaymaster.Application.Errors;
using Quaymaster.Infrastructure.Compose;
using Quaymaster.IntegrationTests.Support;

namespace Quaymaster.IntegrationTests;

/// <summary>
/// Compose stacks are scoped to the host that owns them: the default host (on the Compose socket) keeps QM_STACK_PATHS and
/// the Compose CLI; a remote host gets no stack folders and a Compose CLI that refuses instead of falling through to the
/// local daemon. The remote host points at a dead endpoint, so nothing here can reach a real daemon.
/// </summary>
public sealed class ComposeHostScopingTests : IAsyncLifetime
{
    private const string Remote = "hadi-Precision-5540";
    private const string DeadEndpoint = "tcp://127.0.0.1:1";

    private DockerHarness _h = null!;

    public async Task InitializeAsync()
    {
        _h = await DockerHarness.CreateAsync();
        (await _h.Admin.PostAsync("/system/hosts", new { name = Remote, endpoint = DeadEndpoint })).Status.Should().Be(201);
    }

    public Task DisposeAsync()
    {
        _h.Dispose();
        return Task.CompletedTask;
    }

    private IHostServiceResolver Resolver => _h.Factory.Services.GetRequiredService<IHostServiceResolver>();

    private bool AnyComposeRun(string sub)
    {
        lock (_h.Docker.ComposeRuns)
        {
            return _h.Docker.ComposeRuns.Any(a => a.Contains(sub));
        }
    }

    [Fact]
    public async Task Remote_host_has_no_stack_folders()
    {
        var files = Resolver.GetHostProvider(Remote).GetRequiredService<IStackFiles>();

        files.Should().BeOfType<RemoteHostStackFiles>();
        files.AllowedRoots.Should().BeEmpty();
        files.Scan().Should().BeEmpty();
        files.Check("/srv/shop").Code.Should().Be(ComposeDiscovery.RemoteHostReason);
        Resolver.GetHost(Remote).MountRoots.Should().BeEmpty();
        (await _h.Viewer.GetAsync($"/system/mode?host={Remote}")).Json.GetProperty("stackPaths").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public void Default_host_keeps_QM_STACK_PATHS_and_the_shared_compose_cli()
    {
        var local = Resolver.GetHostProvider(Resolver.DefaultHost);

        local.GetRequiredService<IStackFiles>().AllowedRoots.Should().Contain("/srv");
        local.GetRequiredService<IComposeCli>().Should().BeSameAs(_h.Docker);
    }

    [Fact]
    public async Task Remote_compose_cli_refuses_down_and_nothing_reaches_the_local_cli()
    {
        var cli = Resolver.GetHostProvider(Remote).GetRequiredService<IComposeCli>();

        var act = () => cli.RunAsync(["compose", "--project-name=n8n", "--project-directory=/srv/n8n", "--file=/srv/n8n/compose.yaml", "down"], new ComposeRunOptions(), default);

        (await act.Should().ThrowAsync<AppException>()).Which.Status.Should().Be(409);
        AnyComposeRun("down").Should().BeFalse();
    }

    [Fact]
    public async Task Compose_down_requested_for_the_remote_host_never_runs_compose()
    {
        var r = await _h.Admin.PostAsync($"/compose/projects/shop/actions/down?host={Remote}", new { confirm = "shop" });

        r.Status.Should().BeGreaterThanOrEqualTo(400, r.Body);
        AnyComposeRun("down").Should().BeFalse("a remote host's request must never fall through to the local Compose CLI");
    }
}
