using CacheOrchestrator.Configuration;
using CacheOrchestrator.Edge.DependencyInjection;
using CacheOrchestrator.Edge.Providers;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace CacheOrchestrator.Edge.Varnish;

/// <summary>Varnish edge-cache registration extensions.</summary>
public static class VarnishEdgeBuilderExtensions
{
    /// <summary>Registers the Varnish xkey response and invalidation providers.</summary>
    public static ICacheOrchestratorEdgeBuilder AddVarnish(this ICacheOrchestratorEdgeBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);
        builder.Services.AddOptions<VarnishEdgeConfiguration>()
            .Bind(builder.Configuration.GetSection(builder.ConfigSection))
            .KeepLastValid(builder.Configuration)
            .ValidateOnStart();
        builder.Services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<VarnishEdgeConfiguration>>(
                new VarnishEdgeOptionsValidator(builder.Configuration.GetSection(builder.ConfigSection))));
        // The default 100 s lets one stalled purge hold the delivery worker for minutes.
        builder.Services.AddHttpClient(VarnishEdgeProvider.HttpClientName, client =>
            client.Timeout = TimeSpan.FromSeconds(10));
        builder.Services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IEdgeResponseProvider, VarnishEdgeProvider>());
        builder.Services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IEdgeInvalidationProvider, VarnishEdgeProvider>());
        return builder;
    }
}
