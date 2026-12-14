using CacheOrchestrator.Identity;
using Microsoft.AspNetCore.Http;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace CacheOrchestrator.Sample.Identity;

/// <summary>
/// Demo contract: POST search identity is normalized q + sort + page.
/// <c>uiHint</c> in the body is ignored on purpose (must not fragment the cache).
/// </summary>
public sealed class ProductSearchIdentityContract : ICacheIdentityContract
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    public string Name => "product-search-v1";

    public async ValueTask<CacheIdentityMaterial?> BuildAsync(
        CacheIdentityContext context,
        CancellationToken cancellationToken)
    {
        Search? search = await ReadAsync(context.HttpContext.Request, cancellationToken).ConfigureAwait(false);
        if (search is null || search.Q.Length == 0)
            return null;

        return new CacheIdentityMaterial(
        [
            new("q", search.Q),
            new("sort", search.Sort),
            new("page", search.Page.ToString(CultureInfo.InvariantCulture)),
        ]);
    }

    internal sealed record Search(string Q, string Sort, int Page);

    internal static async ValueTask<Search?> ReadAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        request.EnableBuffering();

        SearchBody? body;
        try
        {
            body = await JsonSerializer
                .DeserializeAsync<SearchBody>(request.Body, JsonOptions, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (JsonException)
        {
            return null;
        }
        finally
        {
            if (request.Body.CanSeek)
                request.Body.Position = 0;
        }

        if (body is null)
            return null;
        return new Search(
            body.Q?.Trim().ToLowerInvariant() ?? string.Empty,
            string.IsNullOrWhiteSpace(body.Sort) ? "relevance" : body.Sort.Trim().ToLowerInvariant(),
            body.Page is > 0 ? body.Page.Value : 1);
    }

    private sealed class SearchBody
    {
        [JsonPropertyName("q")]
        public string? Q { get; set; }

        [JsonPropertyName("sort")]
        public string? Sort { get; set; }

        [JsonPropertyName("page")]
        public int? Page { get; set; }
    }
}
