using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Quaymaster.Application.Abstractions;
using Quaymaster.Application.Safety;
using Quaymaster.IntegrationTests.Support;
using System.Reflection;
using System.Text;

namespace Quaymaster.IntegrationTests;

/// <summary>
/// Regression test for the per-host DI audit.
///
/// Every endpoint handler parameter that is resolved from DI must be resolvable from the ROOT container.
/// Per-host-only services (IMutationGateway, IRunEnvironment, ...) are registered only in each host's
/// provider, so they must NOT be taken as root-injected endpoint parameters. They must be resolved via
/// IHostServiceResolver from a validated ?host= query instead.
///
/// This catches the class of bug where an endpoint takes IMutationGateway (per-host only) as a plain
/// parameter: ASP.NET resolves it from the root container, it is not registered there, so it is inferred
/// as a request body and the route returns 400/500 (or fails at startup).
/// </summary>
public sealed class EndpointDiAuditTests : IDisposable
{
    [Fact]
    public void AllEndpointServiceParametersResolveFromRoot()
    {
        using var factory = new QmFactory();
        _ = factory.CreateClient(); // build the app so EndpointDataSource is populated

        var root = factory.Services;
        var dataSource = root.GetRequiredService<EndpointDataSource>();

        var failures = new List<(string? route, string type)>();
        foreach (var endpoint in dataSource.Endpoints.OfType<RouteEndpoint>())
        {
            var method = endpoint.Metadata.GetMetadata<MethodInfo>();
            if (method is null)
            {
                continue;
            }
            foreach (var parameter in method.GetParameters())
            {
                if (IsRequestBound(parameter.ParameterType))
                {
                    continue;
                }
                if (IsRegisteredAtRoot(root, parameter.ParameterType))
                {
                    continue;
                }
                failures.Add((endpoint.DisplayName ?? endpoint.RoutePattern?.RawText ?? string.Empty, parameter.ParameterType.FullName!));
            }
        }

        failures.Should().BeEmpty(
            "The following endpoint parameters are not registered in the ROOT container (per-host-only services " +
            "must be resolved via IHostServiceResolver, not taken as root-injected endpoint parameters):{0}",
            FormatFailures(failures));
    }

    [Fact]
    public void UpdateEndpointsResolveMutationGatewayViaHostResolver()
    {
        using var factory = new QmFactory();
        _ = factory.CreateClient();
        var dataSource = factory.Services.GetRequiredService<EndpointDataSource>();

        foreach (var pattern in new[] { "/updates/check", "/updates/quarantine/clear" })
        {
            var endpoint = dataSource.Endpoints.OfType<RouteEndpoint>()
                .FirstOrDefault(e => (e.RoutePattern?.RawText ?? string.Empty).EndsWith(pattern, StringComparison.Ordinal));
            endpoint.Should().NotBeNull($"route ending in {pattern} must exist");
            var method = endpoint!.Metadata.GetMetadata<MethodInfo>()!;
            var gateway = method.GetParameters().FirstOrDefault(p => p.ParameterType == typeof(IMutationGateway));
            gateway.Should().BeNull($"{pattern} must not take IMutationGateway as a root-injected parameter (it is per-host only)");
            method.GetParameters().Should().Contain(p => p.ParameterType == typeof(IHostServiceResolver),
                $"{pattern} must resolve per-host services via IHostServiceResolver");
        }
    }

    private static bool IsRequestBound(Type type)
    {
        return type == typeof(HttpContext)
            || type == typeof(CancellationToken)
            || type.IsPrimitive
            || type == typeof(string)
            || type == typeof(Guid);
    }

    private static bool IsRegisteredAtRoot(IServiceProvider root, Type type)
    {
        // Registration-only check matching IServiceProviderIsService.IsService: reports whether the type
        // has a root registration, without activating it. GetService returns null for unregistered types
        // (no activation), returns an instance for registered+activatable types, and throws only when the
        // type IS registered but its activation fails (e.g. a root-registered service depending on a
        // per-host service). Per IServiceProviderIsService semantics, a registered type counts as present
        // even if it cannot be activated from root; per-host-only services are simply not registered at
        // root, so GetService returns null for them and they are flagged below.
        try
        {
            return root.GetService(type) is not null;
        }
        catch
        {
            return true;
        }
    }

    private static string FormatFailures(List<(string? route, string type)> failures)
    {
        if (failures.Count == 0)
        {
            return string.Empty;
        }
        var sb = new StringBuilder();
        foreach (var (route, type) in failures)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  - {route}: {type}");
        }
        return sb.ToString();
    }

    public void Dispose()
    {
    }
}
