using NSubstitute;
using Quaymaster.Application.Abstractions;
using Quaymaster.Application.Errors;
using Quaymaster.Application.Validation;

namespace Quaymaster.UnitTests.Validation;

public sealed class QueryReaderHostTests
{
    [Fact]
    public void Host_matches_configured_names_case_insensitively_and_returns_canonical_name()
    {
        var resolver = Substitute.For<IHostServiceResolver>();
        resolver.GetHosts().Returns(new Dictionary<string, HostConfig>(StringComparer.Ordinal)
        {
            ["primary"] = null!
        });
        var reader = new QueryReader(_ => "PRIMARY");

        var result = reader.Host(resolver, "primary");

        Assert.Equal("primary", result);
    }

    [Fact]
    public void Host_rejects_unconfigured_name()
    {
        var resolver = Substitute.For<IHostServiceResolver>();
        resolver.GetHosts().Returns(new Dictionary<string, HostConfig>(StringComparer.Ordinal)
        {
            ["primary"] = null!
        });
        var reader = new QueryReader(_ => "other");

        Assert.Throws<AppException>(() => reader.Host(resolver, "primary"));
    }

    [Fact]
    public void Host_rejects_configured_non_default_until_services_are_host_scoped()
    {
        var resolver = Substitute.For<IHostServiceResolver>();
        resolver.GetHosts().Returns(new Dictionary<string, HostConfig>(StringComparer.Ordinal)
        {
            ["primary"] = null!,
            ["secondary"] = null!
        });
        var reader = new QueryReader(_ => "secondary");

        Assert.Throws<AppException>(() => reader.DefaultOnlyHost(resolver, "primary"));
    }

    [Fact]
    public void Default_only_host_accepts_omitted_and_explicit_default_host()
    {
        var resolver = Substitute.For<IHostServiceResolver>();
        resolver.GetHosts().Returns(new Dictionary<string, HostConfig>(StringComparer.Ordinal)
        {
            ["primary"] = null!,
            ["secondary"] = null!
        });

        Assert.Equal("primary", new QueryReader(_ => null).DefaultOnlyHost(resolver, "primary"));
        Assert.Equal("primary", new QueryReader(_ => "PRIMARY").DefaultOnlyHost(resolver, "primary"));
    }

    [Fact]
    public void A_request_without_host_is_404_when_the_default_host_is_not_registered()
    {
        // Regression: a default host missing from the registered hosts used to fall through to a dictionary lookup
        // and answer 500 on every request that omitted ?host=.
        var resolver = Substitute.For<IHostServiceResolver>();
        resolver.GetHosts().Returns(new Dictionary<string, HostConfig>(StringComparer.Ordinal)
        {
            ["edge"] = null!
        });

        var error = Assert.Throws<AppException>(() => new QueryReader(_ => null).Host(resolver, "local"));

        Assert.Equal(404, error.Status);
        Assert.Equal(ErrorCode.NotFound, error.Code);
        Assert.Contains("\"local\"", error.Message, StringComparison.Ordinal);
        Assert.Contains("edge", error.Message, StringComparison.Ordinal);
        Assert.Equal("edge", new QueryReader(_ => "edge").Host(resolver, "local"));
    }

    [Fact]
    public void The_default_host_is_returned_in_its_registered_spelling()
    {
        var resolver = Substitute.For<IHostServiceResolver>();
        resolver.GetHosts().Returns(new Dictionary<string, HostConfig>(StringComparer.Ordinal)
        {
            ["local"] = null!
        });

        Assert.Equal("local", new QueryReader(_ => null).Host(resolver, "Local"));
    }
}
