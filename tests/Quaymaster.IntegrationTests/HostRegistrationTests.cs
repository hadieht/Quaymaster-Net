using Quaymaster.IntegrationTests.Support;

namespace Quaymaster.IntegrationTests;

/// <summary><c>POST /system/hosts</c>: dynamic Docker host registration persisted in <c>host_configs</c>.</summary>
public sealed class HostRegistrationTests : IAsyncLifetime
{
    // Nothing listens on port 1: the host registers fine and is reported "unreachable" quickly.
    private const string DeadEndpoint = "tcp://127.0.0.1:1";

    private DockerHarness _h = null!;

    public async Task InitializeAsync() => _h = await DockerHarness.CreateAsync();

    public Task DisposeAsync()
    {
        _h.Dispose();
        return Task.CompletedTask;
    }

    [Fact]
    public async Task Admin_Registers_Host_Returns_201_With_HostInfo()
    {
        var r = await _h.Admin.PostAsync("/system/hosts", new { name = "remote1", endpoint = DeadEndpoint });

        r.Status.Should().Be(201, r.Body);
        r.Json.GetProperty("name").GetString().Should().Be("remote1");
        r.Json.GetProperty("endpoint").GetString().Should().Be(DeadEndpoint);
        r.Json.GetProperty("docker").GetString().Should().Be("unreachable");
    }

    [Fact]
    public async Task Registered_Host_Appears_In_List_Immediately_And_Is_Addressable()
    {
        (await _h.Admin.PostAsync("/system/hosts", new { name = "remote1", endpoint = DeadEndpoint, safetyOverrides = new { readOnly = true } })).Status.Should().Be(201);

        var list = await _h.Viewer.GetAsync("/system/hosts");
        list.Status.Should().Be(200);
        var names = list.Json.GetProperty("hosts").EnumerateArray().Select(h => h.GetProperty("name").GetString()).ToList();
        names.Should().Equal("local", "remote1");

        // The new host resolves through ?host= and carries its per-host safety override.
        var mode = await _h.Viewer.GetAsync("/system/mode?host=remote1");
        mode.Status.Should().Be(200, mode.Body);
        mode.Json.GetProperty("readOnly").GetBoolean().Should().BeTrue();
        (await _h.Viewer.GetAsync("/system/mode")).Json.GetProperty("readOnly").GetBoolean().Should().BeFalse("the default host keeps the global setting");
    }

    [Theory]
    [InlineData("http://10.0.0.1:2375")]
    [InlineData("/var/run/docker.sock")]
    [InlineData("tcp://")]
    [InlineData("tcp://host name:2375")]
    [InlineData("")]
    public async Task Invalid_Endpoint_Is_400_Validation(string endpoint)
    {
        var r = await _h.Admin.PostAsync("/system/hosts", new { name = "bad", endpoint });

        r.Status.Should().Be(400, r.Body);
        r.ErrorCode.Should().Be("validation");
        r.Details.Select(d => d.Path).Should().Contain("endpoint");
    }

    [Fact]
    public async Task Invalid_Name_Missing_Fields_And_Unknown_Properties_Are_400()
    {
        (await _h.Admin.PostAsync("/system/hosts", new { name = "no spaces", endpoint = DeadEndpoint })).Status.Should().Be(400);
        (await _h.Admin.PostAsync("/system/hosts", new { endpoint = DeadEndpoint })).Status.Should().Be(400);
        (await _h.Admin.PostAsync("/system/hosts", new { name = "x", endpoint = DeadEndpoint, extra = 1 })).Status.Should().Be(400);
        (await _h.Admin.PostAsync("/system/hosts", new { name = "x", endpoint = DeadEndpoint, safetyOverrides = new { managedScope = new[] { "" } } })).Status.Should().Be(400);

        var list = await _h.Viewer.GetAsync("/system/hosts");
        list.Json.GetProperty("hosts").GetArrayLength().Should().Be(1, "nothing was registered");
    }

    [Theory]
    [InlineData("remote1")]
    [InlineData("REMOTE1")]
    [InlineData("local")]
    [InlineData("Local")]
    public async Task Duplicate_Name_Is_409_Conflict(string duplicate)
    {
        (await _h.Admin.PostAsync("/system/hosts", new { name = "remote1", endpoint = DeadEndpoint })).Status.Should().Be(201);

        var r = await _h.Admin.PostAsync("/system/hosts", new { name = duplicate, endpoint = "tcp://127.0.0.1:2" });

        r.Status.Should().Be(409, r.Body);
        r.ErrorCode.Should().Be("conflict");
    }

    [Fact]
    public async Task Non_Admin_Gets_403_And_Anonymous_Gets_401()
    {
        var viewer = await _h.Viewer.PostAsync("/system/hosts", new { name = "remote1", endpoint = DeadEndpoint });
        viewer.Status.Should().Be(403, viewer.Body);
        (await _h.LogsViewer.PostAsync("/system/hosts", new { name = "remote1", endpoint = DeadEndpoint })).Status.Should().Be(403);
        (await _h.Factory.NewClient().PostAsync("/system/hosts", new { name = "remote1", endpoint = DeadEndpoint }, auth: false)).Status.Should().Be(401);

        var list = await _h.Viewer.GetAsync("/system/hosts");
        list.Json.GetProperty("hosts").GetArrayLength().Should().Be(1, "a denied request registers nothing");
    }
}

/// <summary>Registered hosts survive a restart: the database (not QM_HOSTS) is the source of truth once seeded.</summary>
public sealed class HostRegistrationRestartTests : IDisposable
{
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "qm-it-hosts-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_dataDir))
        {
            try
            {
                Directory.Delete(_dataDir, recursive: true);
            }
            catch (IOException)
            {
                // best effort: temp dir
            }
        }
    }

    [Fact]
    public async Task Registered_Host_Persists_Across_Restart()
    {
        var settings = new Dictionary<string, string> { ["QM_DATA_DIR"] = _dataDir, ["QM_MANAGED_SCOPE"] = "*" };

        using (var first = new QmFactory(settings))
        {
            var admin = first.NewClient();
            var token = (await File.ReadAllTextAsync(Path.Combine(_dataDir, "setup-token"))).Trim();
            (await admin.SetupAsync("admin", QmFactory.AdminPassword, token)).Status.Should().Be(200);
            (await admin.PostAsync("/system/hosts", new { name = "remote1", endpoint = "tcp://127.0.0.1:1", safetyOverrides = new { readOnly = true } })).Status.Should().Be(201);
        }

        using var second = new QmFactory(settings);
        var again = second.NewClient();
        (await again.LoginAsync("admin", QmFactory.AdminPassword)).Status.Should().Be(200);

        var list = await again.GetAsync("/system/hosts");
        list.Status.Should().Be(200, list.Body);
        list.Json.GetProperty("hosts").EnumerateArray().Select(h => h.GetProperty("name").GetString()).Should().Equal("local", "remote1");
        (await again.GetAsync("/system/mode?host=remote1")).Json.GetProperty("readOnly").GetBoolean().Should().BeTrue("the safety override is persisted");
        (await again.PostAsync("/system/hosts", new { name = "remote1", endpoint = "tcp://127.0.0.1:1" })).Status.Should().Be(409, "the restored host still owns its name");
    }
}
