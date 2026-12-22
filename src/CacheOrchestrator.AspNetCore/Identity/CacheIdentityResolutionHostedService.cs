using Microsoft.Extensions.Hosting;

namespace CacheOrchestrator.Identity;

/// <summary>
/// Resolves named identity contracts onto endpoint metadata once every hosted service has started
/// (endpoints from <c>Map*</c> are present). An unknown contract name stops host startup.
/// </summary>
/// <remarks>
/// Route endpoints can be missing during <see cref="IHostedService.StartAsync"/>. Exceptions from an
/// <see cref="IHostApplicationLifetime.ApplicationStarted"/> callback are only logged, so resolution runs in
/// <see cref="IHostedLifecycleService.StartedAsync"/>, which fails the start of the host.
/// Requests that arrive earlier resolve lazily (see <see cref="CacheIdentityEndpointResolver"/>).
/// </remarks>
internal sealed class CacheIdentityResolutionHostedService : IHostedLifecycleService
{
    private readonly IServiceProvider _services;

    public CacheIdentityResolutionHostedService(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);
        _services = services;
    }

    public Task StartingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken)
    {
        CacheIdentityEndpointResolver.ResolveAll(_services);
        return Task.CompletedTask;
    }

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
