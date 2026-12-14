using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

namespace CacheOrchestrator.Configuration;

/// <summary>
/// Shared auth-signal and bypass evaluation for Output Cache and Data Cache.
/// </summary>
public static class DomainAuthEvaluator
{
    /// <summary>
    /// Returns whether the request carries an auth signal under the domain's policy
    /// (authenticated identity and/or <c>Authorization</c> header).
    /// </summary>
    public static bool HasAuthSignal(HttpContext http, DomainHttpCacheOptions options)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);

        if (http.User?.Identity?.IsAuthenticated == true)
            return true;

        return options.TreatAuthorizationAsAuthSignal
            && http.Request.Headers.ContainsKey(HeaderNames.Authorization);
    }

    /// <summary>
    /// Effective bypass mode — returns <see cref="DomainHttpCacheOptions.AuthBypassMode"/>.
    /// </summary>
    public static AuthBypassMode GetEffectiveAuthBypassMode(DomainHttpCacheOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options.AuthBypassMode;
    }

    /// <summary>
    /// Returns whether Output Cache (and optionally Data Cache) should bypass caching
    /// for this request under <see cref="DomainHttpCacheOptions.AuthBypassMode"/>.
    /// </summary>
    public static bool ShouldBypassForAuth(HttpContext http, DomainHttpCacheOptions options)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);

        return BypassesByMode(http, options)
            || (options.RequireAllAuthClaims && ReadRequiredClaims(http, options) is null);
    }

    private static bool BypassesByMode(HttpContext http, DomainHttpCacheOptions options) =>
        GetEffectiveAuthBypassMode(options) switch
        {
            AuthBypassMode.Never => false,
            AuthBypassMode.AuthenticatedIdentityOnly => http.User?.Identity?.IsAuthenticated == true,
            AuthBypassMode.AuthorizationHeaderOnly => http.Request.Headers.ContainsKey(HeaderNames.Authorization),
            _ => HasAuthSignal(http, options),
        };

    internal static bool ShouldBypassOutputCache(HttpContext http, DomainHttpCacheOptions options) =>
        options.RequireAllAuthClaims ? StrictIdentityChanged(http, options) : BypassesByMode(http, options);

    internal static bool ShouldBypassDataCache(HttpContext http, DomainHttpCacheOptions options) =>
        options.RequireAllAuthClaims ? StrictIdentityChanged(http, options)
            : options.DataCacheRespectAuthBypass && BypassesByMode(http, options);

    private sealed class StrictRequestKeys
    {
        public Dictionary<string, string?> Keys { get; } = new(StringComparer.Ordinal);
    }

    // Pin the verified key before user callbacks. A change disables caching for this domain
    // for the rest of the request, even if a later callback restores the original claims.
    internal static bool StrictIdentityChanged(HttpContext http, DomainHttpCacheOptions options)
    {
        if (!options.RequireAllAuthClaims)
            return false;

        StrictRequestKeys? state = http.Features.Get<StrictRequestKeys>();
        if (state is null)
        {
            state = new StrictRequestKeys();
            http.Features.Set(state);
        }
        string? claims = BypassesByMode(http, options) ? null : ReadRequiredClaims(http, options);
        string? key = claims is null ? null : HashClaims(claims);
        if (state.Keys.TryGetValue(options.Domain, out string? original) && original != key)
            key = null;
        state.Keys[options.Domain] = key;
        return key is null;
    }

    internal static string RequiredVaryKey(HttpContext http, DomainHttpCacheOptions options)
    {
        if (http.Features.Get<StrictRequestKeys>() is { } state
            && state.Keys.TryGetValue(options.Domain, out string? pinned))
        {
            return pinned ?? throw new InvalidOperationException("The authenticated cache identity is no longer valid.");
        }
        return HashClaims(ResolveAuthenticatedVaryKey(http, options));
    }

    private static string HashClaims(string claims) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(claims)));

    private static string? ReadRequiredClaims(HttpContext http, DomainHttpCacheOptions options)
    {
        if (!options.VaryOutputCacheByUser || options.VaryByAuthClaimsArray is not { Length: > 0 } types
            || http.User.Identity is not System.Security.Claims.ClaimsIdentity { IsAuthenticated: true } identity)
        {
            return null;
        }

        List<(string Type, string Value)> parts = new(types.Length);
        foreach (string type in types)
        {
            if (string.IsNullOrWhiteSpace(type))
                return null;
            string name = type.Trim();
            using IEnumerator<System.Security.Claims.Claim> claims = identity.FindAll(name).GetEnumerator();
            if (!claims.MoveNext())
                return null;
            string value = claims.Current.Value;
            if (string.IsNullOrWhiteSpace(value) || claims.MoveNext())
                return null;
            parts.Add((name, value));
        }
        return FormatClaims(parts);
    }

    /// <summary>
    /// Builds the stable auth-user vary key (never includes raw Authorization / cookies).
    /// </summary>
    /// <exception cref="InvalidOperationException">Strict mode requires a complete, unambiguous identity.</exception>
    public static string ResolveAuthenticatedVaryKey(HttpContext http, DomainHttpCacheOptions options)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);

        if (options.RequireAllAuthClaims)
        {
            return ReadRequiredClaims(http, options)
                ?? throw new InvalidOperationException("A complete authenticated cache identity is required.");
        }

        System.Security.Claims.ClaimsPrincipal? user = http.User;
        if (user?.Identity?.IsAuthenticated == true)
        {
            string[]? claimTypes = options.VaryByAuthClaimsArray;
            if (claimTypes is { Length: > 0 })
            {
                List<(string Type, string Value)> parts = new(claimTypes.Length);
                for (int i = 0; i < claimTypes.Length; i++)
                {
                    string type = claimTypes[i];
                    if (string.IsNullOrWhiteSpace(type))
                        continue;
                    type = type.Trim();
                    string? value = user.FindFirst(type)?.Value;
                    if (!string.IsNullOrWhiteSpace(value))
                    {
                        parts.Add((type, value));
                    }
                }

                if (parts.Count > 0)
                    return FormatClaims(parts);
            }

            string? name = user.Identity.Name;
            if (!string.IsNullOrWhiteSpace(name))
                return "u:" + name;

            string? sub = user.FindFirst("sub")?.Value
                ?? user.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
            if (!string.IsNullOrWhiteSpace(sub))
                return "id:" + sub;
        }

        if (options.AuthVaryIncludeAuthorizationHash)
        {
            string? auth = http.Request.Headers.Authorization.ToString();
            if (!string.IsNullOrEmpty(auth))
            {
                ulong hash = System.IO.Hashing.XxHash3.HashToUInt64(
                    System.Text.Encoding.UTF8.GetBytes(auth));
                return "ah:" + hash.ToString("x16", System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        return "auth";
    }

    private static string FormatClaims(List<(string Type, string Value)> parts)
    {
        int length = "claims2:".Length;
        foreach ((string type, string value) in parts)
            length = checked(length + 16 + type.Length + value.Length);
        parts.Sort(static (left, right) =>
        {
            int order = StringComparer.Ordinal.Compare(left.Type, right.Type);
            return order != 0 ? order : StringComparer.Ordinal.Compare(left.Value, right.Value);
        });
        // Fixed-width lengths frame both fields without escaping or temporary
        // concatenated strings. Claim values may contain arbitrary separators.
        return string.Create(length, parts, static (destination, claims) =>
        {
            "claims2:".AsSpan().CopyTo(destination);
            destination = destination[8..];
            foreach ((string type, string value) in claims)
            {
                WriteClaimPart(ref destination, type);
                WriteClaimPart(ref destination, value);
            }
        });
    }

    private static void WriteClaimPart(ref Span<char> destination, string value)
    {
        value.Length.TryFormat(destination[..8], out _, "x8", System.Globalization.CultureInfo.InvariantCulture);
        destination = destination[8..];
        value.AsSpan().CopyTo(destination);
        destination = destination[value.Length..];
    }
}
