using CacheOrchestrator.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace CacheOrchestrator.Identity;

/// <summary>
/// DI registration for named <see cref="ICacheIdentityContract"/> implementations.
/// </summary>
public static class CacheIdentityServiceCollectionExtensions
{
    /// <summary>
    /// Registers a named identity contract for an authoritative, per-entity revision shared by all readers.
    /// Publish a fresh revision atomically with each write. Null or blank skips both server caches.
    /// The bound method suppresses generated domain ETags. The application may supply its own validator.
    /// The callback runs before lookup and must be safe for concurrent requests.
    /// </summary>
    public static IServiceCollection AddEntityRevisionContract(
        this IServiceCollection services,
        string name,
        Func<CacheIdentityContext, CancellationToken, ValueTask<string?>> readRevision)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(readRevision);
        return services.AddSingleton<ICacheIdentityContract>(new RevisionContract(name.Trim(), readRevision));
    }

    internal sealed class RevisionContract(
        string name,
        Func<CacheIdentityContext, CancellationToken, ValueTask<string?>> readRevision) : ICacheIdentityContract
    {
        public string Name { get; } = name;

        public async ValueTask<CacheIdentityMaterial?> BuildAsync(
            CacheIdentityContext context, CancellationToken cancellationToken)
        {
            var scope = EntityRevisionScope.Capture(context.HttpContext, context.Options);
            string? revision = await readRevision(context, cancellationToken).ConfigureAwait(false);
            CacheIdentityFeatureAccessor.GetOrCreate(context.HttpContext).RevisionScope = scope;
            if (string.IsNullOrWhiteSpace(revision)
                || scope != EntityRevisionScope.Capture(context.HttpContext, context.Options))
            {
                return null;
            }

            return new CacheIdentityMaterial(
            [
                new KeyValuePair<string, string>("revision-contract", Uri.EscapeDataString(Name)),
                new KeyValuePair<string, string>("revision", Uri.EscapeDataString(revision))
            ]);
        }
    }

    /// <summary>
    /// Registers a singleton <see cref="ICacheIdentityContract"/> used by endpoint identity bindings.
    /// Contract instances are resolved onto endpoint metadata at host start — not per request.
    /// </summary>
    /// <typeparam name="TContract">Contract implementation type.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <returns>The same <paramref name="services"/> for chaining.</returns>
    public static IServiceCollection AddCacheIdentityContract<TContract>(this IServiceCollection services)
        where TContract : class, ICacheIdentityContract
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton<TContract>();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<ICacheIdentityContract, TContract>(
                sp => sp.GetRequiredService<TContract>()));
        return services;
    }
}
