using System.Security.Cryptography;
using System.Text;

namespace CacheOrchestrator.Configuration;

internal static class DomainCachePolicyGeneration
{
    public static void Apply(DomainHttpCacheOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.OutputCachePolicyGeneration = Compute(options, outputCache: true);
        options.DataCachePolicyGeneration = Compute(options, outputCache: false);
    }

    private static string Compute(DomainHttpCacheOptions options, bool outputCache)
    {
        var value = new StringBuilder(384);
        Add(value, "authBypassMode", options.AuthBypassMode);
        Add(value, "varyOutputCacheByUser", options.VaryOutputCacheByUser);
        Add(value, "treatAuthorizationAsAuthSignal", options.TreatAuthorizationAsAuthSignal);
        Add(value, "authVaryIncludeAuthorizationHash", options.AuthVaryIncludeAuthorizationHash);
        if (options.RequireAllAuthClaims)
            Add(value, "strictIdentityVersion", 2);
        Add(value, "varyByAuthClaims", options.VaryByAuthClaimsArray);
        Add(value, "varyByAccept", outputCache ? options.VaryByAccept : options.DataCacheVaryByAccept);
        Add(value, "acceptNormalizationList", options.AcceptNormalizationListArray);
        Add(value, "varyByAcceptLanguage", options.VaryByAcceptLanguage);
        Add(value, "acceptLanguageNormalizationList", options.AcceptLanguageNormalizationListArray);
        Add(value, "varyByHeaders", options.VaryByHeadersArray);
        Add(value, "varyByQueryKeys", options.VaryByQueryKeysArray);
        Add(value, "ignoreQueryKeys", options.IgnoreQueryKeysArray);
        Add(value, "varyByCookies", options.VaryByCookiesArray);
        Add(value, "encodingNormalizationList", options.EncodingNormalizationListArray);

        if (outputCache)
        {
            // Isolate entries with older response restrictions and validators. Version ETags stored by 3.1
            // could still confirm content that changed without a new domain version.
            Add(value, "responsePolicy", 8);
            Add(value, "varyByHost", options.OutputCacheVaryByHost);
        }
        else
        {
            Add(value, "dataCacheRespectAuthBypass", options.DataCacheRespectAuthBypass);
            Add(value, "varyOnPublicAddress", options.DataCacheVaryOnPublicAddress);
            Add(value, "varyOnEncoding", options.DataCacheVaryOnEncoding);
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value.ToString()));
        return Convert.ToHexString(hash.AsSpan(0, 8)).ToLowerInvariant();
    }

    private static void Add<T>(StringBuilder builder, string name, T value) where T : struct
    {
        builder.Append(name).Append('=').Append(value).Append(';');
    }

    private static void Add(StringBuilder builder, string name, string[]? values)
    {
        builder.Append(name).Append('=');
        if (values is null)
        {
            builder.Append("null;");
            return;
        }

        builder.Append(values.Length).Append(':');
        for (int i = 0; i < values.Length; i++)
        {
            string value = values[i] ?? string.Empty;
            builder.Append(value.Length).Append(':').Append(value).Append(';');
        }
    }
}
