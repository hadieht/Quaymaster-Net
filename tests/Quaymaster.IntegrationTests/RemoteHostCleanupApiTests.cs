using Quaymaster.IntegrationTests.Support;

namespace Quaymaster.IntegrationTests;

/// <summary>
/// Image / storage cleanup and single removals accept <c>?host=</c> for every registered host. The second host here points
/// at a dead endpoint (nothing listens on port 1), so no request can reach a real daemon: a read-only override answers 409
/// before any Docker call, and a writable remote host proves the route used ITS engine by failing to reach it.
/// </summary>
public sealed class RemoteHostCleanupApiTests : IAsyncLifetime
{
    private const string Remote = "hadi-Precision-5540";
    private const string ReadOnlyRemote = "ro-remote";
    private const string DeadEndpoint = "tcp://127.0.0.1:1";

    private DockerHarness _h = null!;

    public async Task InitializeAsync()
    {
        _h = await DockerHarness.CreateAsync();
        (await _h.Admin.PostAsync("/system/hosts", new { name = Remote, endpoint = DeadEndpoint })).Status.Should().Be(201);
        (await _h.Admin.PostAsync("/system/hosts", new { name = ReadOnlyRemote, endpoint = DeadEndpoint, safetyOverrides = new { readOnly = true } })).Status.Should().Be(201);
    }

    public Task DisposeAsync()
    {
        _h.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Image_cleanup_preview_on_the_remote_host_goes_to_that_hosts_engine()
    {
        var r = await _h.Admin.PostAsync($"/images/cleanup/preview?host={Remote}", new { categories = new[] { "dangling_images" }, minAgeHours = 0 });

        // the route is accepted (no more 400 "only the configured default host") and asks the remote daemon, which is down
        r.Status.Should().Be(503, r.Body);
        r.ErrorCode.Should().Be("docker_unavailable");
    }

    [Theory]
    [InlineData("/images/cleanup/execute", "{\"previewId\":\"00000000-0000-4000-8000-000000000001\",\"confirm\":\"00000000-0000-4000-8000-000000000001\"}")]
    [InlineData("/storage/cleanup/execute", "{\"previewId\":\"00000000-0000-4000-8000-000000000001\",\"confirm\":\"00000000-0000-4000-8000-000000000001\"}")]
    [InlineData("/images/old:1/remove", "{\"confirm\":\"old:1\"}")]
    [InlineData("/volumes/data/remove", "{\"confirm\":\"data\"}")]
    [InlineData("/networks/backend/remove", "{\"confirm\":\"backend\"}")]
    public async Task Mutations_on_a_read_only_remote_host_are_409_with_that_hosts_own_reason(string path, string body)
    {
        var r = await _h.Admin.SendAsync(HttpMethod.Post, $"{path}?host={ReadOnlyRemote}", rawBody: body);

        if (path == "/images/cleanup/execute")
        {
            // image cleanup checks the preview first: an id that this host never issued is a 409 conflict
            r.Status.Should().Be(409, r.Body);
            r.ErrorCode.Should().Be("conflict");
            return;
        }

        r.Status.Should().Be(409, r.Body);
        r.ErrorCode.Should().Be("read_only");
        r.Body.Should().Contain(ReadOnlyRemote).And.NotContain("QM_READ_ONLY");
    }

    [Fact]
    public async Task Read_only_reason_of_a_host_override_names_the_host_and_the_default_host_stays_writable()
    {
        var mode = await _h.Viewer.GetAsync($"/system/mode?host={ReadOnlyRemote}");
        mode.Status.Should().Be(200, mode.Body);
        mode.Json.GetProperty("readOnly").GetBoolean().Should().BeTrue();
        mode.Json.GetProperty("readOnlyReason").GetString().Should().Contain(ReadOnlyRemote).And.NotContain("QM_READ_ONLY");

        (await _h.Viewer.GetAsync($"/system/mode?host={Remote}")).Json.GetProperty("readOnly").GetBoolean().Should().BeFalse();
        (await _h.Viewer.GetAsync("/system/mode")).Json.GetProperty("readOnly").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task Expired_rollback_cleanup_is_refused_on_a_remote_host()
    {
        var r = await _h.Admin.PostAsync($"/images/cleanup/preview?host={Remote}", new { categories = new[] { "expired_rollback" } });

        r.Status.Should().Be(400, r.Body);
        r.Body.Should().Contain("default host only");
    }

    [Fact]
    public async Task Unknown_hosts_are_400_and_viewers_are_403()
    {
        (await _h.Admin.PostAsync("/storage/cleanup/preview?host=nope", new { categories = new[] { "unused_networks" } })).Status.Should().Be(400);
        (await _h.Viewer.PostAsync($"/storage/cleanup/preview?host={Remote}", new { categories = new[] { "unused_networks" } })).Status.Should().Be(403);
    }

    [Theory]
    [InlineData("GET", "/updates")]
    [InlineData("POST", "/updates/check")]
    [InlineData("GET", "/registries/credentials")]
    public async Task Update_checks_and_registry_credentials_stay_default_host_only(string method, string path)
    {
        var r = method == "GET"
            ? await _h.Admin.GetAsync($"{path}?host={Remote}")
            : await _h.Admin.SendAsync(HttpMethod.Post, $"{path}?host={Remote}", rawBody: "{}");

        r.Status.Should().Be(400, r.Body);
        r.Body.Should().Contain("only the configured default host");
    }
}
