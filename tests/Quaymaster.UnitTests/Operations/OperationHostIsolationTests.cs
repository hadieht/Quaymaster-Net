using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Quaymaster.Application.Docker;
using Quaymaster.Application.Operations;
using Quaymaster.Domain.Redaction;

namespace Quaymaster.UnitTests.Operations;

public sealed class OperationHostIsolationTests
{
    [Fact]
    public async Task Same_operation_id_and_lock_are_isolated_by_host_for_reads_and_live_subscriptions()
    {
        var store = new HostStore();
        var manager = new OperationManager(store, new Scrubber(), TimeProvider.System, NullLogger<OperationManager>.Instance);
        var contexts = new Dictionary<string, IOperationContext>(StringComparer.Ordinal);
        var gates = new Dictionary<string, TaskCompletionSource>(StringComparer.Ordinal);
        var ready = new Dictionary<string, TaskCompletionSource>(StringComparer.Ordinal);

        foreach (var host in new[] { "alpha", "beta" })
        {
            gates[host] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            ready[host] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            await manager.StartAsync(new OperationStart(
                "test", "target", "actor", null, "same-lock",
                async context =>
                {
                    contexts[host] = context;
                    ready[host].SetResult();
                    await gates[host].Task;
                },
                Id: "same-id",
                Host: host), CancellationToken.None);
        }

        await Task.WhenAll(ready.Values.Select(signal => signal.Task));
        (await manager.GetAsync("alpha", "same-id", CancellationToken.None)).Should().NotBeNull();
        (await manager.GetAsync("beta", "same-id", CancellationToken.None)).Should().NotBeNull();
        (await manager.GetAsync("gamma", "same-id", CancellationToken.None)).Should().BeNull();

        var alphaEvents = new List<OperationEvent>();
        var betaEvents = new List<OperationEvent>();
        using var alphaSubscription = await manager.SubscribeAsync("alpha", "same-id", alphaEvents.Add, CancellationToken.None);
        using var betaSubscription = await manager.SubscribeAsync("beta", "same-id", betaEvents.Add, CancellationToken.None);

        contexts["alpha"].Log("alpha-only");
        contexts["beta"].Log("beta-only");
        alphaEvents.OfType<OperationEvent.Output>().Select(item => item.Text).Should().ContainSingle().Which.Should().Be("alpha-only");
        betaEvents.OfType<OperationEvent.Output>().Select(item => item.Text).Should().ContainSingle().Which.Should().Be("beta-only");
        manager.IsLocked("alpha", "same-lock").Should().BeTrue();
        manager.IsLocked("beta", "same-lock").Should().BeTrue();

        foreach (var gate in gates.Values)
        {
            gate.SetResult();
        }
        await manager.DrainAsync(TimeSpan.FromSeconds(2));
    }

    private sealed class HostStore : IOperationStore
    {
        private readonly Dictionary<(string Host, string Id), OperationInfoDto> _rows = [];

        public Task CreateAsync(string host, NewOperation operation, CancellationToken ct)
        {
            _rows[(host, operation.Id)] = new OperationInfoDto(operation.Id, operation.Kind, operation.Target, "running", "now", null, operation.Actor, operation.ComposeVersion, string.Empty, null, host);
            return Task.CompletedTask;
        }

        public Task AppendOutputAsync(string host, string id, string text, CancellationToken ct)
        {
            var key = (host, id);
            _rows[key] = _rows[key] with { Output = _rows[key].Output + text };
            return Task.CompletedTask;
        }

        public Task FinishAsync(string host, string id, string status, string? failure, CancellationToken ct)
        {
            var key = (host, id);
            _rows[key] = _rows[key] with { Status = status, Error = failure, FinishedAt = "now" };
            return Task.CompletedTask;
        }

        public Task<OperationInfoDto?> GetAsync(string host, string id, CancellationToken ct) => Task.FromResult(_rows.GetValueOrDefault((host, id)));

        public Task<IReadOnlyList<OperationInfoDto>> ListAsync(string host, int limit, CancellationToken ct) => Task.FromResult<IReadOnlyList<OperationInfoDto>>(_rows.Where(row => row.Key.Host == host).Select(row => row.Value).Take(limit).ToArray());

        public Task<int> MarkInterruptedAsync(string host, CancellationToken ct) => Task.FromResult(0);
    }
}
