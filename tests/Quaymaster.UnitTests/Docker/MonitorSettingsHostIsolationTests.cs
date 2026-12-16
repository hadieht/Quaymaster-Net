using System.Collections.Concurrent;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Quaymaster.Application.Abstractions;
using Quaymaster.Application.Auth;
using Quaymaster.Application.Docker;
using Quaymaster.Application.Monitoring;
using Quaymaster.Application.Stats;
using Quaymaster.Application.Streaming;
using Quaymaster.Domain.Stats;

namespace Quaymaster.UnitTests.Docker;

/// <summary>Monitor thresholds live under a per-host KV key; the legacy global key is only a read fallback.</summary>
public sealed class MonitorSettingsHostIsolationTests
{
    private static readonly Actor Admin = new("admin", "127.0.0.1");

    private sealed class MemoryKv : IKvStore
    {
        public ConcurrentDictionary<string, string> Values { get; } = new(StringComparer.Ordinal);

        public Task<string?> GetAsync(string key, CancellationToken ct) =>
            Task.FromResult(Values.TryGetValue(key, out var v) ? v : null);

        public Task SetAsync(string key, string value, CancellationToken ct)
        {
            Values[key] = value;
            return Task.CompletedTask;
        }
    }

    private static (Monitors Monitors, INotificationSink Sink) NewMonitors(IKvStore kv, string host, TimeProvider time)
    {
        var sink = Substitute.For<INotificationSink>();
        var monitors = new Monitors(
            kv,
            Substitute.For<ISystemService>(),
            sink,
            Substitute.For<IAuditLog>(),
            new Broadcaster<DockerEventRecord>(),
            new Broadcaster<StatsSampleEvent>(),
            time,
            NullLogger<Monitors>.Instance,
            host);
        return (monitors, sink);
    }

    [Fact]
    public async Task Save_through_one_host_leaves_the_other_hosts_settings_unchanged()
    {
        var kv = new MemoryKv();
        var time = new FakeTimeProvider();
        var (a, _) = NewMonitors(kv, "local", time);
        var (b, _) = NewMonitors(kv, "remote1", time);

        await a.SaveAsync(Monitors.Defaults with { CpuPercentAbove = 55 }, Admin, CancellationToken.None);
        await b.SaveAsync(Monitors.Defaults with { CpuPercentAbove = 92 }, Admin, CancellationToken.None);

        (await a.GetAsync(CancellationToken.None)).CpuPercentAbove.Should().Be(55);
        (await b.GetAsync(CancellationToken.None)).CpuPercentAbove.Should().Be(92);
        kv.Values.Keys.Should().BeEquivalentTo("monitor.settings:local", "monitor.settings:remote1");
    }

    [Fact]
    public async Task Missing_host_key_falls_back_to_the_legacy_global_settings()
    {
        var kv = new MemoryKv();
        kv.Values[Monitors.SettingsKey] = JsonSerializer.Serialize(new { cpuPercentAbove = 70 });
        var time = new FakeTimeProvider();
        var (a, _) = NewMonitors(kv, "local", time);
        var (b, _) = NewMonitors(kv, "remote1", time);

        (await a.GetAsync(CancellationToken.None)).CpuPercentAbove.Should().Be(70, "existing installs keep their thresholds");
        (await b.GetAsync(CancellationToken.None)).CpuPercentAbove.Should().Be(70);

        await b.SaveAsync(Monitors.Defaults with { CpuPercentAbove = 92 }, Admin, CancellationToken.None);

        (await a.GetAsync(CancellationToken.None)).CpuPercentAbove.Should().Be(70, "saving host B does not touch the legacy value host A falls back to");
        (await b.GetAsync(CancellationToken.None)).CpuPercentAbove.Should().Be(92);
        kv.Values[Monitors.SettingsKey].Should().Contain("70");
    }

    [Fact]
    public async Task Each_hosts_monitor_alerts_against_its_own_thresholds()
    {
        var kv = new MemoryKv();
        var time = new FakeTimeProvider(DateTimeOffset.FromUnixTimeSeconds(1_700_000_000));
        var (a, _) = NewMonitors(kv, "local", time);
        var (b, _) = NewMonitors(kv, "remote1", time);
        await a.SaveAsync(Monitors.Defaults with { CpuPercentAbove = 50, SustainSeconds = 10 }, Admin, CancellationToken.None);
        await b.SaveAsync(Monitors.Defaults with { CpuPercentAbove = 95, SustainSeconds = 10 }, Admin, CancellationToken.None);

        // Fresh instances, as after a restart: each loads its own host's settings.
        var (a2, sinkA2) = NewMonitors(kv, "local", time);
        var (b2, sinkB2) = NewMonitors(kv, "remote1", time);
        await a2.GetAsync(CancellationToken.None);
        await b2.GetAsync(CancellationToken.None);

        var sample = new StatsSampleEvent("c1", "web", new StatsPoint(0, 80, 1, 100, 0, 0, 0, 0));
        a2.OnSample(sample);
        b2.OnSample(sample);
        time.Advance(TimeSpan.FromSeconds(11));
        a2.OnSample(sample);
        b2.OnSample(sample);

        sinkA2.Received(1).Notify(Arg.Is<NotificationEvent>(n => n.Type == "host.cpu_high"));
        sinkB2.DidNotReceiveWithAnyArgs().Notify(default!);
    }
}
