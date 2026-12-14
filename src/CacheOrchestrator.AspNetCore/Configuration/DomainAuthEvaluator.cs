using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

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

        if (BypassesByMode(http, options) || AnonymousOnProtectedEndpoint(http))
            return true;
        if (options.RequireAllAuthClaims)
            return ReadRequiredClaims(http, options) is null;

        // A non-bypassed request under the default mode has no auth signal.
        return options.AuthBypassMode != AuthBypassMode.AuthenticatedOrAuthorization
            && options.VaryOutputCacheByUser && HasAuthSignal(http, options)
            && !HasIdentityMaterial(http, options);
    }

    // Check eligibility without building a fingerprint or hashing the header on each
    // policy check. Keep these sources aligned with ResolveAuthenticatedVaryKey.
    private static bool HasIdentityMaterial(HttpContext http, DomainHttpCacheOptions options)
    {
        ClaimsPrincipal user = http.User;
        if (user.Identity?.IsAuthenticated == true)
        {
            if (!string.IsNullOrWhiteSpace(user.Identity.Name)
                || !string.IsNullOrWhiteSpace(user.FindFirst("sub")?.Value ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value))
            {
                return true;
            }

            if (options.VaryByAuthClaimsArray is { } types)
            {
                foreach (string type in types)
                {
                    if (!string.IsNullOrWhiteSpace(type) && !string.IsNullOrWhiteSpace(user.FindFirst(type.Trim())?.Value))
                        return true;
                }
            }
        }
        return options.AuthVaryIncludeAuthorizationHash
            && !Microsoft.Extensions.Primitives.StringValues.IsNullOrEmpty(http.Request.Headers.Authorization);
    }

    private static bool AnonymousOnProtectedEndpoint(HttpContext http) =>
        http.User.Identity?.IsAuthenticated != true
        && http.GetEndpoint()?.Metadata is { } metadata
        && metadata.GetMetadata<IAuthorizeData>() is not null
        && metadata.GetMetadata<IAllowAnonymous>() is null;

    private static bool BypassesByMode(HttpContext http, DomainHttpCacheOptions options) =>
        GetEffectiveAuthBypassMode(options) switch
        {
            AuthBypassMode.Never => false,
            AuthBypassMode.AuthenticatedIdentityOnly => http.User?.Identity?.IsAuthenticated == true,
            AuthBypassMode.AuthorizationHeaderOnly => http.Request.Headers.ContainsKey(HeaderNames.Authorization),
            _ => HasAuthSignal(http, options),
        };

    internal static bool ShouldBypassOutputCache(HttpContext http, DomainHttpCacheOptions options) =>
        options.RequireAllAuthClaims ? StrictIdentityChanged(http, options) : ShouldBypassForAuth(http, options);

    internal static bool ShouldBypassDataCache(HttpContext http, DomainHttpCacheOptions options)
    {
        if (options.RequireAllAuthClaims || options.DataCacheRespectAuthBypass)
            return ShouldBypassOutputCache(http, options);
        return AnonymousOnProtectedEndpoint(http);
    }

    private sealed class StrictRequestKeys
    {
        public Dictionary<string, StrictIdentity?> Keys { get; } = new(StringComparer.Ordinal);
    }

    private sealed class StrictIdentity(string[] types, List<(string Type, string Value)> claims)
    {
        public string Fingerprint { get; } = HashClaims(FormatClaims(claims));

        public bool Matches(HttpContext http, DomainHttpCacheOptions options)
        {
            if (!options.VaryOutputCacheByUser
                || !types.AsSpan().SequenceEqual(options.VaryByAuthClaimsArray)
                || http.User.Identity is not ClaimsIdentity { IsAuthenticated: true } identity)
            {
                return false;
            }

            // Revalidate after user code without sorting, serializing or hashing again.
            foreach ((string type, string value) in claims)
            {
                if (ReadSingleClaim(identity, type) != value)
                    return false;
            }
            return true;
        }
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
        if (state.Keys.TryGetValue(options.Domain, out StrictIdentity? pinned))
        {
            if (pinned is null)
                return true;
            if (!BypassesByMode(http, options) && pinned.Matches(http, options))
                return false;
        }
        else if (!BypassesByMode(http, options) && ReadRequiredClaims(http, options) is { } claims)
        {
            state.Keys[options.Domain] = new StrictIdentity(options.VaryByAuthClaimsArray!, claims);
            return false;
        }

        state.Keys[options.Domain] = null;
        return true;
    }

    internal static string RequiredVaryKey(HttpContext http, DomainHttpCacheOptions options)
    {
        if (http.Features.Get<StrictRequestKeys>() is { } state
            && state.Keys.TryGetValue(options.Domain, out StrictIdentity? pinned))
        {
            return pinned?.Fingerprint ?? throw new InvalidOperationException("The authenticated cache identity is no longer valid.");
        }
        return HashClaims(ResolveAuthenticatedVaryKey(http, options));
    }

    private static string HashClaims(string claims)
    {
        int length = Encoding.UTF8.GetByteCount(claims);
        Span<byte> bytes = length <= 512 ? stackalloc byte[length] : new byte[length];
        Encoding.UTF8.GetBytes(claims, bytes);
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(bytes, hash);
        return Convert.ToHexString(hash);
    }

    private static string? ReadSingleClaim(ClaimsIdentity identity, string type)
    {
        using IEnumerator<Claim> claims = identity.FindAll(type).GetEnumerator();
        if (!claims.MoveNext())
            return null;
        string value = claims.Current.Value;
        return string.IsNullOrWhiteSpace(value) || claims.MoveNext() ? null : value;
    }

    private static List<(string Type, string Value)>? ReadRequiredClaims(HttpContext http, DomainHttpCacheOptions options)
    {
        if (!options.VaryOutputCacheByUser || options.VaryByAuthClaimsArray is not { Length: > 0 } types
            || http.User.Identity is not ClaimsIdentity { IsAuthenticated: true } identity)
        {
            return null;
        }

        List<(string Type, string Value)> parts = new(types.Length);
        foreach (string type in types)
        {
            if (string.IsNullOrWhiteSpace(type))
                return null;
            string name = type.Trim();
            string? value = ReadSingleClaim(identity, name);
            if (value is null)
                return null;
            parts.Add((name, value));
        }
        return parts;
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
            return FormatClaims(ReadRequiredClaims(http, options)
                ?? throw new InvalidOperationException("A complete authenticated cache identity is required."));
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
