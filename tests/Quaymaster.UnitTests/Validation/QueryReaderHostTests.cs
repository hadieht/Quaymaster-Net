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
}
