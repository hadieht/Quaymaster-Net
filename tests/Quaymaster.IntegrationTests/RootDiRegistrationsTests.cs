using System.Globalization;
using System.Reflection;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Quaymaster.IntegrationTests.Support;

namespace Quaymaster.IntegrationTests;

/// <summary>
/// Regression test for root DI registrations whose own dependencies exist only per-host
/// (<c>IUpdateService</c>, <c>IPullService</c>, <c>IRegistryCredentialService</c>,
/// <c>IImageCleanupService</c>, <c>IStorageCleanupService</c>, ...).
///
/// Every service registered in the ROOT <see cref="IServiceCollection"/> must be resolvable
/// from the root provider: an endpoint that takes such a service as a root-injected parameter
/// 500s at request time (e.g. GET /updates, PUT /registries/credentials). Startup itself
/// still succeeds because these services are never activated at root during start-up.
/// </summary>
public sealed class RootDiRegistrationsTests : IDisposable
{
    private readonly QmFactory _factory;
    private readonly IServiceProvider _root;
    private readonly IReadOnlyList<Type> _rootServiceTypes;

    // Root-registered service types intentionally excluded from the activation check. These are not
    // Quaymaster root registrations whose constructor graph needs a per-host-only service, so they are
    // out of scope for this test:
    //   - IOpenApiDocumentProvider: ASP.NET OpenAPI framework service added by AddOpenApi() in Program.cs.
    //     In the Testing environment it is not resolvable from the root provider (GetService returns null)
    //     - a pre-existing environmental artifact unrelated to the per-host DI bug this test guards
    //     (IUpdateService, IImageCleanupService, IStorageCleanupService, IRegistryCredentialService). It
    //     is not a Quaymaster registration we own.
    private static readonly HashSet<string> ExcludedRootServiceTypes = new()
    {
        typeof(Microsoft.AspNetCore.OpenApi.IOpenApiDocumentProvider).FullName!
    };

    public RootDiRegistrationsTests()
    {
        IServiceCollection? rootCollection = null;
        _factory = new QmFactory(null, services => rootCollection = services);
        _ = _factory.CreateClient(); // build the app so the root container holds every registration
        _root = _factory.Services;
        _rootServiceTypes = rootCollection!
            .Select(descriptor => descriptor.ServiceType)
            .Where(serviceType => serviceType.IsPublic && !serviceType.IsGenericTypeDefinition)
            .Distinct()
            .ToList();
    }

    public void Dispose()
    {
        _factory.Dispose();
    }

    /// <summary>Activates every root-registered service from the root provider and reports each failure.</summary>
    [Fact]
    public async Task EveryRootRegistrationIsResolvableFromTheRootProvider()
    {
        var failures = new List<(string serviceType, string error)>();
        foreach (var serviceType in _rootServiceTypes)
        {
            if (ExcludedRootServiceTypes.Contains(serviceType.FullName!))
            {
                continue;
            }
            var error = await ResolveAsync(serviceType);
            if (error is not null)
            {
                failures.Add((serviceType.FullName!, error));
            }
        }

        failures.Should().BeEmpty(
            "The following ROOT-registered services cannot be activated from the root provider " +
            "(their constructor graph needs per-host-only services such as IContainerService / IMutationGateway / IDockerEngine):{0}",
            FormatFailures(failures));
    }

    private async Task<string?> ResolveAsync(Type serviceType)
    {
        try
        {
            await Task.Run(() => _root.GetRequiredService(serviceType)).WaitAsync(TimeSpan.FromSeconds(5));
            return null;
        }
        catch (Exception e)
        {
            return MessageOf(e);
        }
    }

    private static string MessageOf(Exception e)
    {
        while (e is (TargetInvocationException or AggregateException) && e.InnerException is { } inner && inner != e)
        {
            e = inner;
        }
        return e.Message;
    }

    private static string FormatFailures(List<(string serviceType, string error)> failures)
    {
        var sb = new StringBuilder();
        foreach (var (serviceType, error) in failures)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"  - {serviceType}: {error}");
        }
        return sb.ToString();
    }
}
