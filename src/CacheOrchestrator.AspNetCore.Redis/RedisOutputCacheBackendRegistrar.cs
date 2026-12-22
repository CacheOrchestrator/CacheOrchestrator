using CacheOrchestrator.Backends;
using CacheOrchestrator.Configuration;
using CacheOrchestrator.Diagnostics;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.OutputCaching.StackExchangeRedis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace CacheOrchestrator.Redis;

/// <summary>
/// Registers a Redis-backed ASP.NET Core Output Cache store and health probe.
/// </summary>
internal sealed class RedisOutputCacheBackendRegistrar : IOutputCacheBackendRegistrar
{
    private static readonly object ConnectionKey = new();

    /// <inheritdoc />
    public string Name => RedisConfiguration.ProviderName;

    /// <inheritdoc />
    public void RegisterOutputCache(OutputCacheRegistrationContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        RedisConnectionOptions redis = RedisConfiguration.ResolveForOutputCache(
            context.Configuration, context.ConfigSection);

        if (string.IsNullOrWhiteSpace(redis.Configuration))
        {
            throw new InvalidOperationException(
                "Redis configuration is required when OutputCache.Provider is 'Redis'. " +
                $"Set '{context.ConfigSection}:Redis:Configuration' or " +
                $"'{context.ConfigSection}:OutputCache:Redis:Configuration'.");
        }

        ConfigurationOptions configOptions = RedisConfigurationOptionsFactory.Create(redis);

        var resilience = new DistributedResilienceOptions();
        context.Configuration.GetSection($"{context.ConfigSection}:Distributed").Bind(resilience);
        var breakDuration = TimeSpan.FromSeconds(Math.Max(0, resilience.CircuitBreakerSeconds));

        context.Services.AddSingleton<ICacheOrchestratorHealthProbe>(sp =>
        {
            IConnectionMultiplexer mux = sp.GetRequiredKeyedService<IConnectionMultiplexer>(ConnectionKey);
            return new RedisCacheHealthProbe("redis:output-cache", mux);
        });

        context.RegisterStore(() =>
        {
            context.Services.TryAddKeyedSingleton<IConnectionMultiplexer>(
                ConnectionKey,
                (_, _) => ConnectionMultiplexer.Connect(configOptions));

            context.Services.AddStackExchangeRedisOutputCache(o =>
            {
                o.ConfigurationOptions = configOptions;
                o.InstanceName = context.OutputCacheNamespace;
            });
            context.Services.AddOptions<RedisOutputCacheOptions>().Configure<IServiceProvider>(static (o, sp) =>
                o.ConnectionMultiplexerFactory = () =>
                    Task.FromResult(sp.GetRequiredKeyedService<IConnectionMultiplexer>(ConnectionKey)));

            ServiceDescriptor store = context.Services.Last(static d => d.ServiceType == typeof(IOutputCacheStore));
            context.Services.Remove(store);
            context.Services.AddKeyedSingleton(ConnectionKey, (sp, _) => (IOutputCacheStore)(
                store.ImplementationInstance
                ?? store.ImplementationFactory?.Invoke(sp)
                ?? ActivatorUtilities.CreateInstance(sp, store.ImplementationType!)));
            context.Services.AddSingleton<IOutputCacheStore>(sp =>
            {
                IConnectionMultiplexer connection = sp.GetRequiredKeyedService<IConnectionMultiplexer>(ConnectionKey);
                return new RedisOutputCacheCircuit(
                    sp.GetRequiredKeyedService<IOutputCacheStore>(ConnectionKey),
                    () => connection.IsConnected,
                    breakDuration,
                    sp.GetRequiredService<ILoggerFactory>().CreateLogger<RedisOutputCacheCircuit>(),
                    sp.GetService<TimeProvider>());
            });
        });
    }
}
