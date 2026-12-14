using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using System.Security.Cryptography;
using System.Text;

namespace CacheOrchestrator.HttpBus;

/// <summary>
/// Validates <c>X-CacheOrchestrator-Admin-Key</c> for cluster receive endpoints using
/// <c>Cache:Cluster:Bus:ApiKey</c> or fallback <c>Cache:Admin:ApiKey</c>.
/// </summary>
internal sealed class ClusterEndpointAuth : IEndpointFilter
{
    /// <summary>Shared header name with Admin API.</summary>
    public const string HeaderName = "X-CacheOrchestrator-Admin-Key";

    private readonly IOptionsMonitor<HttpBusOptions> _options;

    public ClusterEndpointAuth(IOptionsMonitor<HttpBusOptions> options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
    }

    /// <inheritdoc />
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        HttpBusOptions options = _options.CurrentValue;
        if (!options.Cluster.Bus.Enabled)
            return Results.NotFound();
        string? configured = HttpClusterCommandBus.ResolveApiKey(options);
        if (string.IsNullOrWhiteSpace(configured))
            return options.Cluster.Bus.AllowUnauthenticated ? await next(context).ConfigureAwait(false) : Results.Unauthorized();

        HttpContext http = context.HttpContext;
        if (!http.Request.Headers.TryGetValue(HeaderName, out Microsoft.Extensions.Primitives.StringValues provided)
            || provided.Count != 1
            || !FixedTimeEquals(configured, provided.ToString()))
        {
            return Results.Unauthorized();
        }

        return await next(context).ConfigureAwait(false);
    }

    private static bool FixedTimeEquals(string expected, string actual)
    {
        byte[] a = Encoding.UTF8.GetBytes(expected);
        byte[] b = Encoding.UTF8.GetBytes(actual);
        if (a.Length != b.Length)
        {
            CryptographicOperations.FixedTimeEquals(a, a);
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}
