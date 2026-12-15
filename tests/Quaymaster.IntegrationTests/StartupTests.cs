using System.Net;
using Quaymaster.IntegrationTests.Support;

namespace Quaymaster.IntegrationTests;

/// <summary>
/// Regression tests for the multi-host startup hang (sha-3845689).
///
/// The app must bind its port and serve /healthz quickly from an empty data dir,
/// both with a single host and with two hosts where one is unreachable.
/// Startup must never hang waiting for Docker or on per-host DI resolution.
/// </summary>
public sealed class StartupTests : IDisposable
{
    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(20);

    [Fact]
    public async Task SingleHost_BootsAndHealthzReturns200()
    {
        using var factory = new QmFactory();
        var client = await Task.Run(() => factory.CreateClient()).WaitAsync(StartupTimeout);
        var response = await client.GetAsync("/healthz").WaitAsync(StartupTimeout);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task TwoHosts_OneUnreachable_DoesNotHangAndHealthzReturns200()
    {
        using var factory = new QmFactory(new Dictionary<string, string>
        {
            ["QM_HOSTS"] = "local=unix:///tmp/qm-test.sock,tcp=tcp://127.0.0.1:1",
        });
        var client = await Task.Run(() => factory.CreateClient()).WaitAsync(StartupTimeout);
        var response = await client.GetAsync("/healthz").WaitAsync(StartupTimeout);
        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    public void Dispose()
    {
    }
}
