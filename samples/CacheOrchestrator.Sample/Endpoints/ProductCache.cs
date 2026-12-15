using CacheOrchestrator.DataCache;
using CacheOrchestrator.Invalidation;
using System.Globalization;
using System.Text;

namespace CacheOrchestrator.Sample.Endpoints;

internal static class ProductCache
{
    internal sealed class SqliteIdentity;

    // SQLite NOCASE folds ASCII only. Preserve every other code point and the stored display ID.
    internal static string CanonicalId(string id)
    {
        string folded = string.Create(id.Length, id, static (target, source) =>
        {
            for (int i = 0; i < source.Length; i++)
            {
                char c = source[i];
                target[i] = c is >= 'A' and <= 'Z' ? char.ToLowerInvariant(c) : c;
            }
        });

        // Escape the prefix itself as well as IDs that Core would trim or parse as a GUID.
        const string prefix = "sqlite:";
        return folded.StartsWith(prefix, StringComparison.Ordinal) || folded.Trim() != folded || Guid.TryParse(folded, out _)
            ? prefix + Convert.ToHexString(Encoding.UTF8.GetBytes(folded))
            : folded;
    }

    internal static void UseProductIdentity(this WebApplication app)
    {
        app.Use(static (HttpContext http, RequestDelegate next) =>
        {
            if (http.GetEndpoint()?.Metadata.GetMetadata<SqliteIdentity>() is not null
                && http.Request.RouteValues["id"] is string id)
            {
                http.RequestServices.GetRequiredService<IDomainDataCache>()
                    .SetEntityIdentity(http, "products", CanonicalId(id));
            }
            return next(http);
        });
    }

    internal static async Task<bool> InvalidateAsync(ICacheOrchestratorInvalidator invalidator, string id, ILogger logger)
    {
        // The row is committed. A disconnected caller must not cancel the remaining purges.
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        async Task<bool> Purge(string domain)
        {
            try
            {
                var result = await invalidator.InvalidateEntityAsync(domain, "products", CanonicalId(id), budget.Token)
                    .ConfigureAwait(false);
                if (result.Succeeded && !result.IsSkipped && result.ClusterPublish?.AllSucceeded != false)
                    return true;

                logger.LogWarning("Product {Id} saved. Invalidation incomplete for {Domain}", id, domain);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "Product {Id} saved. Invalidation failed for {Domain}", id, domain);
            }
            return false;
        }

        // A text row such as "042" is distinct from the integer endpoint's row "42".
        Task<bool> crud = Purge("product-crud");
        if (!int.TryParse(id, CultureInfo.InvariantCulture, out int number) || number.ToString(CultureInfo.InvariantCulture) != id)
            return await crud.ConfigureAwait(false);

        bool[] results = await Task.WhenAll(crud, Purge("catalog")).ConfigureAwait(false);
        return results.All(static ok => ok);
    }

    internal static IResult Incomplete() => Results.Json(new
    {
        saved = true,
        error = "Product saved. Cache invalidation incomplete. Invalidate the affected domains before retrying reads."
    }, statusCode: StatusCodes.Status503ServiceUnavailable);
}
