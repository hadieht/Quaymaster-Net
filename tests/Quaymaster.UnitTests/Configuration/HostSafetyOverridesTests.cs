using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NSubstitute;
using Quaymaster.Application.Abstractions;
using Quaymaster.Application.Configuration;
using Quaymaster.Application.Errors;
using Quaymaster.Application.Validation;
using Quaymaster.Infrastructure;
using Quaymaster.Infrastructure.Persistence;
using Quaymaster.Infrastructure.Persistence.Repositories;
using Quaymaster.UnitTests.Maintenance;

namespace Quaymaster.UnitTests.Configuration;

/// <summary>
/// Global safety (<c>QM_READ_ONLY</c>, <c>QM_MANAGED_SCOPE</c>, <c>QM_VISIBLE_SCOPE</c>, <c>QM_PROTECTED</c>) is a hard
/// ceiling: a per-host override may tighten it, never loosen it - not at registration and not at resolve time.
/// </summary>
public sealed class HostSafetyOverridesTests
{
    private static readonly QmConfig Strict = T4cConfig.Load() with
    {
        ReadOnly = true,
        ManagedScope = ["web*", "db"],
        VisibleScope = ["prod-*"],
        ProtectedNames = ["db", "cache"],
    };

    private static readonly QmConfig Open = T4cConfig.Load() with
    {
        ReadOnly = false,
        ManagedScope = [],
        VisibleScope = [],
        ProtectedNames = [],
    };

    private static IReadOnlyList<string> Errors(QmConfig global, HostSafetyOverridesRequest overrides)
    {
        var result = new RegisterHostRequestValidator(global).Validate(new RegisterHostRequest("remote1", "tcp://10.0.0.5:2375", overrides));
        return [.. result.Errors.Select(e => e.PropertyName)];
    }

    private static HostSafetyOverridesRequest Req(bool? readOnly = null, string[]? managed = null, string[]? visible = null, string[]? protectedNames = null) =>
        new(readOnly, managed, visible, protectedNames, null);

    [Fact]
    public void Turning_read_only_off_is_rejected_while_QM_READ_ONLY_is_on() =>
        Errors(Strict, Req(readOnly: false)).Should().Equal("safetyOverrides.readOnly");

    [Fact]
    public void Read_only_off_is_not_a_loosening_when_the_instance_is_writable() =>
        Errors(Open, Req(readOnly: false)).Should().BeEmpty();

    [Theory]
    [InlineData("*")]
    [InlineData("w*")]
    [InlineData("web*,api")]
    [InlineData("")]
    public void Widening_the_managed_scope_is_rejected(string scope) =>
        Errors(Strict, Req(managed: List(scope))).Should().Equal("safetyOverrides.managedScope");

    [Theory]
    [InlineData("*")]
    [InlineData("staging-*")]
    [InlineData("")]
    public void Widening_the_visible_scope_is_rejected(string scope) =>
        Errors(Strict, Req(visible: List(scope))).Should().Equal("safetyOverrides.visibleScope");

    [Theory]
    [InlineData("db")]
    [InlineData("other")]
    [InlineData("")]
    public void Dropping_a_global_protected_name_is_rejected(string names) =>
        Errors(Strict, Req(protectedNames: List(names))).Should().Equal("safetyOverrides.protectedNames");

    /// <summary>Comma-separated list; "" is the empty list (which means "unrestricted" for a scope).</summary>
    private static string[] List(string csv) => csv.Split(',', StringSplitOptions.RemoveEmptyEntries);

    [Fact]
    public void Every_loosening_is_reported_at_once()
    {
        var result = new RegisterHostRequestValidator(Strict).Validate(
            new RegisterHostRequest("remote1", "tcp://10.0.0.5:2375", Req(false, ["*"], ["*"], [])));

        result.Errors.Select(e => e.PropertyName).Should().BeEquivalentTo(
            "safetyOverrides.readOnly", "safetyOverrides.managedScope", "safetyOverrides.visibleScope", "safetyOverrides.protectedNames");
        result.Errors.Single(e => e.PropertyName == "safetyOverrides.protectedNames").ErrorMessage.Should().Contain("db").And.Contain("cache");
    }

    [Fact]
    public void Tightening_is_accepted()
    {
        Errors(Strict, Req(true, ["web-api", "WEB-*", "db"], ["prod-web*"], ["DB", "cache", "vault"])).Should().BeEmpty();
        Errors(Open, Req(true, ["web-*"], ["prod-*"], ["db"])).Should().BeEmpty();
        Errors(Strict, Req()).Should().BeEmpty("omitted members inherit the global settings");
    }

    [Fact]
    public void Tightening_overrides_apply_at_resolve_time()
    {
        var effective = new HostSafetyOverrides(true, ["web-api"], ["prod-web*"], ["vault"], "qm").Resolve(Open with { ProtectedNames = ["db"] });

        effective.ReadOnly.Should().BeTrue();
        effective.ManagedScope.Should().Equal("web-api");
        effective.VisibleScope.Should().Equal("prod-web*");
        effective.ProtectedNames.Should().Equal("db", "vault");
        effective.SelfContainer.Should().Be("qm");
    }

    [Fact]
    public void A_loose_override_is_ignored_at_resolve_time_and_the_global_value_applies()
    {
        var loose = new HostSafetyOverrides(false, ["*"], [], ["other"]);

        loose.Loosenings(Strict).Select(l => l.Field).Should().BeEquivalentTo("readOnly", "managedScope", "visibleScope", "protectedNames");
        var effective = loose.Resolve(Strict);

        effective.ReadOnly.Should().BeTrue();
        effective.ManagedScope.Should().Equal("web*", "db");
        effective.VisibleScope.Should().Equal("prod-*");
        effective.ProtectedNames.Should().Equal("db", "cache", "other");
    }

    [Fact]
    public async Task The_resolver_rejects_a_loosening_registration_even_without_the_validator()
    {
        // AddHostAsync is the defense in depth behind the request validator: nothing is stored or built.
        var store = Substitute.For<IHostConfigStore>();
        var resolver = new HostServiceResolver(
            new QmContext { Config = Strict, DefaultHost = "local" },
            store,
            TimeProvider.System,
            (_, _) => throw new InvalidOperationException("must not build a host"));

        var act = () => resolver.AddHostAsync(new HostRegistration("remote1", "tcp://10.0.0.5:2375", new HostSafetyOverrides(ReadOnly: false)), CancellationToken.None);

        var error = (await act.Should().ThrowAsync<AppException>()).Which;
        error.Status.Should().Be(400);
        error.Details.Should().BeEquivalentTo(new[] { new ValidationIssue("safetyOverrides.readOnly", "QM_READ_ONLY is on for this instance; a host override cannot turn read-only off") });
        await store.DidNotReceiveWithAnyArgs().TryAddAsync(default!, default);
    }

    [Fact]
    public void An_unregistered_host_is_a_404_not_a_500()
    {
        var resolver = new HostServiceResolver(
            new QmContext { Config = Open, DefaultHost = "gone" },
            Substitute.For<IHostConfigStore>(),
            TimeProvider.System,
            (_, _) => throw new InvalidOperationException("unused"));

        foreach (var lookup in new Action[] { () => resolver.GetServices("gone"), () => resolver.GetHost("gone"), () => resolver.GetHostProvider("gone") })
        {
            lookup.Should().Throw<AppException>().Which.Status.Should().Be(404);
        }
    }

    [Theory]
    [InlineData("*", "anything", true)]
    [InlineData("web*", "web-*", true)]
    [InlineData("web*", "WEB-api", true)]
    [InlineData("web*", "we*", false)]
    [InlineData("web*", "w?b", false)]
    [InlineData("db", "db", true)]
    [InlineData("db", "db*", false)]
    [InlineData("a?c", "abc", false)]
    [InlineData("w*b*", "web", false)]
    public void Glob_coverage_is_decided_conservatively(string global, string pattern, bool covered) =>
        HostSafetyRules.Covers(global, pattern).Should().Be(covered);

    [Fact]
    public async Task A_row_persisted_with_a_loosening_override_is_enforced_fail_closed_when_loaded()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using (var db = new AppDbContext(options))
        {
            await db.Database.MigrateAsync();

            // As written by the previous build, which accepted any override.
            await db.Database.ExecuteSqlRawAsync(
                "INSERT INTO host_configs (name, endpoint, safety_read_only, safety_managed_scope, safety_visible_scope, safety_protected_names, created_at) " +
                "VALUES ('remote1', 'tcp://10.0.0.5:2375', 0, '[\"*\"]', '[]', '[]', 1)");
        }

        var stored = new HostConfigStore(new ContextFactory(options)).LoadAndEnsure([]);
        var row = stored.Should().ContainSingle().Subject;
        row.Safety.ReadOnly.Should().BeFalse("the row is stored as-is (no destructive migration)");

        var effective = row.Safety.Resolve(Strict);

        effective.ReadOnly.Should().BeTrue();
        effective.ManagedScope.Should().Equal("web*", "db");
        effective.VisibleScope.Should().Equal("prod-*");
        effective.ProtectedNames.Should().Equal("db", "cache");
    }

    [Fact]
    public async Task Configured_hosts_missing_from_the_database_are_added_and_stored_rows_win()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite(connection).Options;
        await using (var db = new AppDbContext(options))
        {
            await db.Database.MigrateAsync();
        }

        var store = new HostConfigStore(new ContextFactory(options));
        var at = DateTimeOffset.FromUnixTimeMilliseconds(1);
        store.LoadAndEnsure([new StoredHost("local", "unix:///a.sock", HostSafetyOverrides.None, at)]);

        // QM_HOSTS changed: a new default host and a different endpoint for "LOCAL".
        var stored = store.LoadAndEnsure(
        [
            new StoredHost("edge", "tcp://10.0.0.9:2375", HostSafetyOverrides.None, at),
            new StoredHost("LOCAL", "unix:///b.sock", HostSafetyOverrides.None, at),
        ]);

        stored.Select(h => (h.Name, h.Endpoint)).Should().Equal(("local", "unix:///a.sock"), ("edge", "tcp://10.0.0.9:2375"));
    }

    private sealed class ContextFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);

        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new AppDbContext(options));
    }
}
