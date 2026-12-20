using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Quaymaster.Application.Abstractions;
using Quaymaster.Application.Auth;
using Quaymaster.Application.Docker;
using Quaymaster.Application.Errors;
using Quaymaster.Application.Safety;
using Quaymaster.Application.Storage;
using Quaymaster.Application.Updates;
using Quaymaster.Domain.Safety;
using Quaymaster.Domain.Storage;
using Quaymaster.Domain.Updates;
using Quaymaster.UnitTests.Maintenance;
using Xunit;

namespace Quaymaster.UnitTests.Updates;

/// <summary>
/// Image and storage cleanup on a host other than the default one: every host has its own cleanup services (own engine,
/// own preview store, own safety policy), and the host-less rollback / staged rows are never touched from a remote host.
/// </summary>
public sealed class RemoteHostCleanupTests
{
    private const string Remote = "hadi-Precision-5540";
    private static readonly Actor Admin = new("admin", "127.0.0.1");

    /// <summary>One Docker host: a fake engine with a single old dangling image and one unused network, plus the real services.</summary>
    private sealed class HostWorld
    {
        public HostWorld(string name, bool isDefault, char idChar, string? readOnlySource = null, FakeTimeProvider? time = null)
        {
            HostName = name;
            ImageId = "sha256:" + new string(idChar, 64);
            NetworkId = new string(idChar, 64);
            Policy = new SafetyPolicy(new SafetyOptions(readOnlySource is not null, [], [], [], readOnlySource));
            Time = time ?? new FakeTimeProvider(new DateTimeOffset(2026, 11, 14, 12, 0, 0, TimeSpan.Zero));

            var image = new JsonObject
            {
                ["Id"] = ImageId,
                ["Created"] = "2020-01-01T00:00:00Z",
                ["Config"] = new JsonObject { ["Labels"] = new JsonObject() },
                ["Metadata"] = new JsonObject { ["LastTagTime"] = "0001-01-01T00:00:00Z" },
            };
            Engine.ListContainersAsync(Arg.Any<CancellationToken>()).Returns(_ => new JsonArray());
            Engine.ListImagesAsync(Arg.Any<CancellationToken>()).Returns(_ => new JsonArray(new JsonObject { ["Id"] = ImageId, ["RepoTags"] = new JsonArray("<none>:<none>"), ["Size"] = 1000 }));
            Engine.InspectImageAsync(ImageId, Arg.Any<CancellationToken>()).Returns(_ => (JsonObject)image.DeepClone());
            Engine.ListVolumesAsync(Arg.Any<CancellationToken>()).Returns(_ => new JsonObject { ["Volumes"] = new JsonArray() });
            Engine.ListNetworksAsync(Arg.Any<CancellationToken>()).Returns(_ => new JsonArray(Network()));
            Engine.InspectNetworkAsync(Arg.Any<string>(), Arg.Any<CancellationToken>()).Returns(_ => Network());
            Images.InspectAsync(ImageId, Arg.Any<CancellationToken>()).Returns(_ => (JsonObject)image.DeepClone());
            ContainerService.ListRawAllAsync(Arg.Any<bool>(), Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<ContainerInfo>>([]));
            Gateway.Policy.Returns(Policy);
            Gateway.AuditedAsync(Arg.Any<AuditScope>(), Arg.Any<Func<Task<ResourceRemoveResultDto>>>(), Arg.Any<CancellationToken>())
                .Returns(ci => ci.Arg<Func<Task<ResourceRemoveResultDto>>>()());
            Rollback.ActiveAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlyList<RollbackPoint>>([]));
            Ownership.ProjectImageRefsAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<IReadOnlySet<string>>(new HashSet<string>()));
            Ownership.OwnershipAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult(ComposeOwnership.Empty));
            Df.MeasureAsync(Arg.Any<CancellationToken>()).Returns(Task.FromResult<DfMeasure?>(null));
            Reclaim.MeasureAsync(Arg.Any<Func<DfMeasure?, Task<ReclaimRun<object?>>>>(), Arg.Any<CancellationToken>())
                .Returns(async ci =>
                {
                    var run = await ci.Arg<Func<DfMeasure?, Task<ReclaimRun<object?>>>>()(null);
                    return (run.Value, new ReclaimReport(run.EstimatedBytes, null, null, 0, "estimate", "n", null));
                });
            Reclaim.MeasureAsync(Arg.Any<Func<DfMeasure?, Task<ReclaimRun<(List<StorageRemovedDto>, List<SkippedItemDto>)>>>>(), Arg.Any<CancellationToken>())
                .Returns(async ci =>
                {
                    var run = await ci.Arg<Func<DfMeasure?, Task<ReclaimRun<(List<StorageRemovedDto>, List<SkippedItemDto>)>>>>()(null);
                    return (run.Value, new ReclaimReport(run.EstimatedBytes, null, null, 0, "estimate", "n", null));
                });

            var config = T4cConfig.Load();
            Cleanup = new ImageCleanupService(Engine, ContainerService, Images, Gateway, Rollback, Staged, Ownership, Df, Reclaim, config, Time, new HostIdentity(name, isDefault));
            Storage = new StorageCleanupService(Engine, Gateway, Ownership, Df, Reclaim, config, Time);
        }

        public string HostName { get; }

        public string ImageId { get; }

        public string NetworkId { get; }

        public string NetworkName => $"{HostName}-net";

        public SafetyPolicy Policy { get; }

        public FakeTimeProvider Time { get; }

        public IDockerEngine Engine { get; } = Substitute.For<IDockerEngine>();

        public IContainerService ContainerService { get; } = Substitute.For<IContainerService>();

        public IImageOps Images { get; } = Substitute.For<IImageOps>();

        public IMutationGateway Gateway { get; } = Substitute.For<IMutationGateway>();

        public IRollbackStore Rollback { get; } = Substitute.For<IRollbackStore>();

        public IStagedStore Staged { get; } = Substitute.For<IStagedStore>();

        public IComposeOwnershipProvider Ownership { get; } = Substitute.For<IComposeOwnershipProvider>();

        public IDfMeasurer Df { get; } = Substitute.For<IDfMeasurer>();

        public IReclaimMeasurer Reclaim { get; } = Substitute.For<IReclaimMeasurer>();

        public ImageCleanupService Cleanup { get; }

        public StorageCleanupService Storage { get; }

        private JsonObject Network() => new()
        {
            ["Id"] = NetworkId,
            ["Name"] = NetworkName,
            ["Created"] = "2020-01-01T00:00:00Z",
            ["Labels"] = new JsonObject(),
            ["Containers"] = new JsonObject(),
        };
    }

    private static CleanupPreviewRequest Dangling => new(["dangling_images"], 0, null);

    [Fact]
    public async Task Image_preview_and_execute_on_the_remote_host_use_only_that_hosts_engine()
    {
        var local = new HostWorld("local", isDefault: true, '1');
        var remote = new HostWorld(Remote, isDefault: false, '2');

        var preview = await remote.Cleanup.PreviewAsync(Dangling, Admin, CancellationToken.None);
        preview.Candidates.Select(c => c.Id).Should().Equal($"image:{remote.ImageId}");

        var result = await remote.Cleanup.ExecuteAsync(preview.PreviewId, preview.PreviewId, Admin, CancellationToken.None);
        result.Removed.Select(r => r.Id).Should().Equal($"image:{remote.ImageId}");
        await remote.Images.Received(1).RemoveAsync(remote.ImageId, Arg.Any<CancellationToken>());

        // the default host's daemon was never asked anything
        local.Engine.ReceivedCalls().Should().BeEmpty();
        local.Images.ReceivedCalls().Should().BeEmpty();
        local.Gateway.ReceivedCalls().Should().BeEmpty();
    }

    [Fact]
    public async Task Default_host_behaviour_is_unchanged_all_four_categories_by_default()
    {
        var local = new HostWorld("local", isDefault: true, '1');

        var preview = await local.Cleanup.PreviewAsync(new CleanupPreviewRequest(null, 0, null), Admin, CancellationToken.None);

        preview.Categories.Should().Equal(ImageCleanupService.AllCategories);
        preview.Candidates.Select(c => c.Id).Should().Equal($"image:{local.ImageId}");
    }

    [Fact]
    public async Task An_image_preview_of_one_host_is_unknown_on_another_host()
    {
        var local = new HostWorld("local", isDefault: true, '1');
        var remote = new HostWorld(Remote, isDefault: false, '2');
        var preview = await remote.Cleanup.PreviewAsync(Dangling, Admin, CancellationToken.None);

        var act = () => local.Cleanup.ExecuteAsync(preview.PreviewId, preview.PreviewId, Admin, CancellationToken.None);

        (await act.Should().ThrowAsync<AppException>()).Which.Status.Should().Be(409);
        local.Images.ReceivedCalls().Should().BeEmpty();
        await remote.Images.DidNotReceive().RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Read_only_follows_the_hosts_own_policy_and_names_that_host()
    {
        var local = new HostWorld("local", isDefault: true, '1');
        var remote = new HostWorld(Remote, isDefault: false, '2', readOnlySource: $"read-only is set for host \"{Remote}\" (host safety override)");

        var preview = await remote.Cleanup.PreviewAsync(Dangling, Admin, CancellationToken.None);
        var act = () => remote.Cleanup.ExecuteAsync(preview.PreviewId, preview.PreviewId, Admin, CancellationToken.None);

        var e = (await act.Should().ThrowAsync<AppException>()).Which;
        e.Status.Should().Be(409);
        e.Code.Should().Be(ErrorCode.ReadOnly);
        e.Message.Should().Contain(Remote).And.NotContain("QM_READ_ONLY");
        await remote.Images.DidNotReceive().RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());

        // the writable default host is not affected by the remote host's read-only override
        var localPreview = await local.Cleanup.PreviewAsync(Dangling, Admin, CancellationToken.None);
        (await local.Cleanup.ExecuteAsync(localPreview.PreviewId, localPreview.PreviewId, Admin, CancellationToken.None)).Removed.Should().HaveCount(1);
    }

    [Fact]
    public async Task Expired_rollback_is_refused_on_a_remote_host_and_dropped_from_its_default_categories()
    {
        var remote = new HostWorld(Remote, isDefault: false, '2');

        var explicitAct = () => remote.Cleanup.PreviewAsync(new CleanupPreviewRequest(["dangling_images", "expired_rollback"], 0, null), Admin, CancellationToken.None);
        var e = (await explicitAct.Should().ThrowAsync<AppException>()).Which;
        e.Status.Should().Be(400);
        e.Message.Should().Contain("default host only");
        remote.Engine.ReceivedCalls().Should().BeEmpty("the request is refused before the daemon is asked");

        var byDefault = await remote.Cleanup.PreviewAsync(new CleanupPreviewRequest(null, 0, null), Admin, CancellationToken.None);
        byDefault.Categories.Should().Equal("dangling_images", "unused_images", "stopped_containers");
    }

    [Fact]
    public async Task A_remote_host_never_writes_rollback_or_staged_rows()
    {
        var remote = new HostWorld(Remote, isDefault: false, '2');
        remote.Images.InspectAsync("app:1", Arg.Any<CancellationToken>()).Returns(_ => new JsonObject
        {
            ["Id"] = remote.ImageId,
            ["RepoTags"] = new JsonArray("app:1", "app:2"),
        });

        // untag one of two user tags, then delete the image
        (await remote.Cleanup.RemoveImageAsync("app:1", "app:2", "app:2", Admin, CancellationToken.None)).Action.Should().Be("untagged");
        (await remote.Cleanup.RemoveImageAsync("app:1", "app:1", null, Admin, CancellationToken.None)).Action.Should().Be("deleted");

        await remote.Images.Received().RemoveAsync("app:2", Arg.Any<CancellationToken>());
        await remote.Rollback.DidNotReceive().ReleaseAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await remote.Staged.DidNotReceive().DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task A_remote_host_refuses_removing_rollback_or_staged_tags()
    {
        var remote = new HostWorld(Remote, isDefault: false, '2');
        const string StagedTag = "quaymaster-staged/abc:def";
        remote.Images.InspectAsync("app:1", Arg.Any<CancellationToken>()).Returns(_ => new JsonObject
        {
            ["Id"] = remote.ImageId,
            ["RepoTags"] = new JsonArray("app:1", StagedTag),
        });

        var whole = () => remote.Cleanup.RemoveImageAsync("app:1", "app:1", null, Admin, CancellationToken.None);
        (await whole.Should().ThrowAsync<AppException>()).Which.Message.Should().Contain("default host only");

        var single = () => remote.Cleanup.RemoveImageAsync("app:1", StagedTag, StagedTag, Admin, CancellationToken.None);
        (await single.Should().ThrowAsync<AppException>()).Which.Status.Should().Be(409);

        await remote.Images.DidNotReceive().RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
        await remote.Staged.DidNotReceive().DeleteAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task The_default_host_still_releases_rollback_and_staged_rows_on_removal()
    {
        var local = new HostWorld("local", isDefault: true, '1');
        local.Images.InspectAsync("app:1", Arg.Any<CancellationToken>()).Returns(_ => new JsonObject
        {
            ["Id"] = local.ImageId,
            ["RepoTags"] = new JsonArray("app:1"),
        });

        (await local.Cleanup.RemoveImageAsync("app:1", "app:1", null, Admin, CancellationToken.None)).Action.Should().Be("deleted");

        await local.Rollback.Received(1).ReleaseAsync("app:1", Arg.Any<CancellationToken>());
        await local.Staged.Received(1).DeleteAsync("app:1", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Storage_preview_and_execute_are_per_host_and_read_only_is_the_hosts_own()
    {
        var local = new HostWorld("local", isDefault: true, '1');
        var remote = new HostWorld(Remote, isDefault: false, '2');
        var request = new StoragePreviewRequest(["unused_networks"], null, 0);

        var preview = await remote.Storage.PreviewAsync(request, Admin, CancellationToken.None);
        preview.Candidates.Select(c => c.Name).Should().Equal(remote.NetworkName);

        // a preview id of the remote host does not exist on the default host
        var cross = () => local.Storage.ExecuteAsync(preview.PreviewId, preview.PreviewId, Admin, CancellationToken.None);
        (await cross.Should().ThrowAsync<AppException>()).Which.Status.Should().Be(409);

        var result = await remote.Storage.ExecuteAsync(preview.PreviewId, preview.PreviewId, Admin, CancellationToken.None);
        result.Removed.Select(r => r.Name).Should().Equal(remote.NetworkName);
        await remote.Gateway.Received(1).RemoveNetworkAsync(remote.NetworkId, remote.NetworkName, Arg.Any<CancellationToken>());
        await local.Gateway.DidNotReceive().RemoveNetworkAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        local.Engine.ReceivedCalls().Should().BeEmpty();

        var readOnly = new HostWorld(Remote, isDefault: false, '3', readOnlySource: $"read-only is set for host \"{Remote}\" (host safety override)");
        var roPreview = await readOnly.Storage.PreviewAsync(request, Admin, CancellationToken.None);
        var denied = () => readOnly.Storage.ExecuteAsync(roPreview.PreviewId, roPreview.PreviewId, Admin, CancellationToken.None);
        var e = (await denied.Should().ThrowAsync<AppException>()).Which;
        e.Code.Should().Be(ErrorCode.ReadOnly);
        e.Message.Should().Contain(Remote);
    }

    [Fact]
    public void A_host_override_names_its_host_and_the_global_switch_keeps_its_reason()
    {
        new SafetyPolicy(new SafetyOptions(true, [], [], [])).ReadOnlyReason.Should().Be("QM_READ_ONLY is set");
        new SafetyPolicy(new SafetyOptions(true, [], [], [], "read-only is set for host \"x\" (host safety override)")).ReadOnlyReason
            .Should().Be("read-only is set for host \"x\" (host safety override)");
        new SafetyPolicy(new SafetyOptions(false, [], [], [], "ignored when not read-only")).ReadOnlyReason.Should().BeNull();
    }
}
