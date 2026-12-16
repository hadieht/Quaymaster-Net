using FluentAssertions;
using Quaymaster.Application.Abstractions;

namespace Quaymaster.UnitTests.Configuration;

public sealed class HostRulesTests
{
    [Theory]
    [InlineData("unix:///var/run/docker.sock")]
    [InlineData("tcp://10.0.0.5:2375")]
    [InlineData("docker://remote:2376")]
    public void Accepts_Supported_Schemes(string endpoint) => HostRules.IsValidEndpoint(endpoint).Should().BeTrue();

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("/var/run/docker.sock")]
    [InlineData("http://10.0.0.5:2375")]
    [InlineData("TCP://10.0.0.5:2375")]
    [InlineData("tcp://")]
    [InlineData("tcp://a b:1")]
    [InlineData("tcp://host:1\n")]
    public void Rejects_Other_Endpoints(string? endpoint) => HostRules.IsValidEndpoint(endpoint).Should().BeFalse();

    [Fact]
    public void Rejects_Overlong_Endpoint() => HostRules.IsValidEndpoint("tcp://" + new string('a', HostRules.MaxEndpointLength)).Should().BeFalse();

    [Theory]
    [InlineData("local", true)]
    [InlineData("remote-1_b", true)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("has space", false)]
    [InlineData("dot.ted", false)]
    [InlineData("ümlaut", false)]
    public void Validates_Host_Names(string? name, bool valid) => HostRules.IsValidName(name).Should().Be(valid);

    [Fact]
    public void Rejects_Overlong_Name() => HostRules.IsValidName(new string('a', HostRules.MaxNameLength + 1)).Should().BeFalse();
}
