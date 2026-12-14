using CacheOrchestrator.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using System.Security.Cryptography;
using System.Text;

namespace CacheOrchestrator.Admin;

/// <summary>
/// Validates <c>X-CacheOrchestrator-Admin-Key</c> when the ASP.NET Core Admin API key is set.
/// </summary>
internal sealed class AdminApiKeyEndpointFilter : IEndpointFilter, IDisposable
{
    /// <summary>Header name for the shared admin API key.</summary>
    public const string HeaderName = "X-CacheOrchestrator-Admin-Key";

    private readonly IOptionsMonitor<CacheOrchestratorHttpOptions> _options;
    private readonly IDisposable? _subscription;
    private volatile bool _requiresKey;

    public AdminApiKeyEndpointFilter(
        IOptionsMonitor<CacheOrchestratorHttpOptions> options,
        IOptions<CacheOrchestratorHttpOptions> startup)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(startup);
        _options = options;
        // All mapped routes share this instance. Never downgrade a protected host on reload,
        // including a key rotation that occurs between requests.
        _requiresKey = !string.IsNullOrWhiteSpace(startup.Value.Admin.ApiKey);
        _subscription = options.OnChange((current, _) => ObserveKey(current.Admin));
        ObserveKey(options.CurrentValue.Admin);
    }

    private void ObserveKey(HttpAdminOptions admin)
    {
        if (!string.IsNullOrWhiteSpace(admin.ApiKey))
            _requiresKey = true;
    }

    public void Dispose() => _subscription?.Dispose();

    /// <inheritdoc />
    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        HttpAdminOptions admin = _options.CurrentValue.Admin;
        if (!admin.Enabled)
            return Results.NotFound();

        string? configured = admin.ApiKey;
        if (string.IsNullOrWhiteSpace(configured))
            return _requiresKey || !admin.AllowUnauthenticated ? Results.Unauthorized() : await next(context).ConfigureAwait(false);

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
            // Still compare to reduce timing oracle on length alone (dummy).
            CryptographicOperations.FixedTimeEquals(a, a);
            return false;
        }

        return CryptographicOperations.FixedTimeEquals(a, b);
    }
}
