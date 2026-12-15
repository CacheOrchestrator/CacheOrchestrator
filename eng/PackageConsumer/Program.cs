using CacheOrchestrator.Configuration;
using CacheOrchestrator.DependencyInjection;
using CacheOrchestrator.Edge.Configuration;
using CacheOrchestrator.Identity;
using CacheOrchestrator.Invalidation;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

IConfiguration configuration = new ConfigurationBuilder().Build();
var queue = new EdgeQueueOptions { MaxParallelism = 2, EnqueueTimeoutSeconds = 5 };
if (queue.MaxParallelism != 2 || queue.EnqueueTimeoutSeconds != 5)
    throw new InvalidOperationException("Incorrect queue options");
foreach (string composition in new[] { "core", "hybrid-web", "fusion-web" })
{
    var services = new ServiceCollection();
    services.AddLogging();
    if (composition == "core")
        services.AddCacheOrchestratorCore(configuration);
    else if (composition == "hybrid-web")
    {
        services.AddCacheOrchestratorAspNetCore(configuration);
        services.AddHybridCache();
        services.AddCacheOrchestratorHybridCache();
    }
    else
    {
        var quickStart = new ConfigurationBuilder()
            .AddJsonFile(Path.GetFullPath("quick-start.json"))
            .Build();
        services.AddCacheOrchestrator(quickStart);
    }

    if (composition != "core")
        services.AddEntityRevisionContract("revision", (_, _) => ValueTask.FromResult<string?>("1"));

    using ServiceProvider provider = services.BuildServiceProvider();
    if (composition == "fusion-web")
    {
        provider.GetRequiredService<Microsoft.Extensions.Options.IStartupValidator>().Validate();
        var domain = provider.GetRequiredService<IRequestDomainCacheOptions>().GetOrCreateDomainOptions("catalog");
        if (domain.ClientTtlSeconds != 30 || domain.ClientTtlMinSeconds != 30)
            throw new InvalidOperationException("The packaged README must configure a 30-second client TTL.");
        Console.WriteLine("Packaged README configuration OK");
    }
    DomainSettingCatalog catalog = provider.GetRequiredService<DomainSettingCatalog>();
    if (catalog.Find("dataCache.ttlSeconds") is null ||
        (catalog.Find("fusionCache.hardTtlSeconds") is not null) != (composition == "fusion-web") ||
        (catalog.Find("requireAllAuthClaims") is not null) != (composition != "core") ||
        (catalog.Find("authBypassMode") is not null) != (composition != "core"))
        throw new InvalidOperationException($"Incorrect catalog: {composition}");
    _ = provider.GetRequiredService<ICacheOrchestratorInvalidator>();
    Console.WriteLine($"Packaged composition OK: {composition}");
}

// Same short name as the product attribute: the packaged analyzer must ignore it.
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
public sealed class CacheIdentityAttribute(string[] methods) : Attribute
{
    public string[] Methods { get; } = methods;
}

public sealed class UnrelatedConsumer
{
    [CacheIdentity(["GET"]), CacheIdentity(["GET"])]
    public void Execute() { }
}
