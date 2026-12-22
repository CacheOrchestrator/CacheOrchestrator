using CacheOrchestrator.Admin;
using CacheOrchestrator.Configuration;
using CacheOrchestrator.Diagnostics;
using CacheOrchestrator.Entity;
using CacheOrchestrator.Identity;
using CacheOrchestrator.Utilities;
using CacheOrchestrator.Vary;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Constraints;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using Microsoft.Net.Http.Headers;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text;

namespace CacheOrchestrator.OutputCache;

/// <summary>
/// Output cache policy that resolves per-domain settings, tags entries with <c>domain:{name}</c>
/// (and optional <c>entity:{domain}:{entityKind}:{id}</c>), and applies client <c>Cache-Control</c> / optional
/// diagnostic <c>X-CacheOrchestrator</c> / ETag headers.
/// </summary>
/// <remarks>
/// Instances are created as endpoint metadata (not via DI). The logger and options are resolved from
/// <see cref="HttpContext.RequestServices"/> at request time.
/// Diagnostic headers honour <c>Cache:EmitDiagnosticsHeaders</c> (default off).
/// </remarks>
public sealed class DomainOutputCachePolicy : IOutputCachePolicy, IFilterMetadata
{
    private const string DomainKey = "cache-domain";
    private const string VersionKey = "data-version";
    private const string PolicyKey = "cache-policy";

    private static readonly object LoggerItemsKey = new();
    private static readonly object EndpointStorageBlockedKey = new();
    private static readonly object OutputOptionsKey = new();
    private static readonly object PendingRestrictionKey = new();
    private static readonly object StoredResponseETagKey = new();
    private readonly Func<HttpContext, string> _domainProvider;

    /// <summary>
    /// Creates a policy bound to a fixed cache domain.
    /// </summary>
    /// <param name="domain">Non-empty domain name (normalized on construction).</param>
    /// <exception cref="ArgumentException">Thrown when <paramref name="domain"/> is null, empty, or whitespace.</exception>
    public DomainOutputCachePolicy(string domain)
        : this(domain, resourceRouteKey: null, entityKind: null, requireEntity: false)
    {
    }

    /// <summary>
    /// Creates a policy bound to a fixed cache domain with kind-scoped tagging (lists / collections).
    /// </summary>
    /// <param name="domain">Non-empty domain name (normalized on construction).</param>
    /// <param name="entityKind">Resource type within the domain (e.g. <c>products</c>).</param>
    public DomainOutputCachePolicy(string domain, string entityKind)
        : this(domain, resourceRouteKey: null, entityKind, requireEntity: false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityKind);
        if (EntityKind is null)
            throw new ArgumentException("Entity kind must contain usable characters.", nameof(entityKind));
    }

    /// <summary>
    /// Creates a policy bound to a fixed cache domain with entity tagging from a route value.
    /// </summary>
    /// <param name="domain">Non-empty domain name (normalized on construction).</param>
    /// <param name="resourceRouteKey">Route value name for the resource id (e.g. <c>"id"</c>).</param>
    /// <param name="entityKind">Resource type within the domain (e.g. <c>products</c>).</param>
    public DomainOutputCachePolicy(string domain, string resourceRouteKey, string entityKind)
        : this(domain, resourceRouteKey, entityKind, requireEntity: true)
    {
    }

    private DomainOutputCachePolicy(string domain, string? resourceRouteKey, string? entityKind, bool requireEntity = false)
    {
        if (string.IsNullOrWhiteSpace(domain))
            throw new ArgumentException("Domain must not be null or empty.", nameof(domain));
        if (requireEntity)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(resourceRouteKey);
            ArgumentException.ThrowIfNullOrWhiteSpace(entityKind);
        }

        string fixedDomain = DomainName.Normalize(domain);
        _domainProvider = _ => fixedDomain;
        FixedDomain = fixedDomain;
        ResourceRouteKey = string.IsNullOrWhiteSpace(resourceRouteKey) ? null : resourceRouteKey.Trim();
        EntityKind = NormalizeConfiguredEntityKind(entityKind, requireEntity);
    }

    /// <summary>
    /// Creates a policy that resolves the cache domain per request.
    /// </summary>
    /// <param name="domainResolver">Delegate that returns the domain for the current <see cref="HttpContext"/>.</param>
    /// <exception cref="ArgumentNullException">Thrown when <paramref name="domainResolver"/> is null.</exception>
    public DomainOutputCachePolicy(Func<HttpContext, string> domainResolver)
        : this(domainResolver, resourceRouteKey: null, entityKind: null, requireEntity: false)
    {
    }

    /// <summary>
    /// Creates a policy that resolves the cache domain per request, with kind-scoped tagging.
    /// </summary>
    /// <param name="domainResolver">Delegate that returns the domain for the current <see cref="HttpContext"/>.</param>
    /// <param name="entityKind">Resource type within the domain (e.g. <c>products</c>).</param>
    public DomainOutputCachePolicy(Func<HttpContext, string> domainResolver, string entityKind)
        : this(domainResolver, resourceRouteKey: null, entityKind, requireEntity: false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(entityKind);
        if (EntityKind is null)
            throw new ArgumentException("Entity kind must contain usable characters.", nameof(entityKind));
    }

    /// <summary>
    /// Creates a policy that resolves the cache domain per request, with entity tagging from a route value.
    /// </summary>
    /// <param name="domainResolver">Delegate that returns the domain for the current <see cref="HttpContext"/>.</param>
    /// <param name="resourceRouteKey">Route value name for the resource id (e.g. <c>"id"</c>).</param>
    /// <param name="entityKind">Resource type within the domain (e.g. <c>products</c>).</param>
    public DomainOutputCachePolicy(Func<HttpContext, string> domainResolver, string resourceRouteKey, string entityKind)
        : this(domainResolver, resourceRouteKey, entityKind, requireEntity: true)
    {
    }

    private DomainOutputCachePolicy(
        Func<HttpContext, string> domainResolver,
        string? resourceRouteKey,
        string? entityKind,
        bool requireEntity = false)
    {
        ArgumentNullException.ThrowIfNull(domainResolver);
        if (requireEntity)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(resourceRouteKey);
            ArgumentException.ThrowIfNullOrWhiteSpace(entityKind);
        }

        _domainProvider = http => domainResolver(http) ?? string.Empty;
        FixedDomain = null;
        ResourceRouteKey = string.IsNullOrWhiteSpace(resourceRouteKey) ? null : resourceRouteKey.Trim();
        EntityKind = NormalizeConfiguredEntityKind(entityKind, requireEntity);
    }

    /// <summary>
    /// Route value name used for entity tagging, or <see langword="null"/> when not configured.
    /// </summary>
    public string? ResourceRouteKey { get; }

    /// <summary>
    /// Normalized entity kind used for entity tags, or <see langword="null"/> when not configured.
    /// </summary>
    public string? EntityKind { get; }

    /// <summary>
    /// Normalized domain when this policy was constructed with a constant domain name;
    /// <see langword="null"/> when the domain is resolved per request (func/template).
    /// Used by Admin API endpoint discovery.
    /// </summary>
    public string? FixedDomain { get; }

    /// <summary>
    /// Resolves the cache domain for the current request (fixed, func, or template-backed).
    /// Used by <see cref="DataCache.IDomainDataCache"/> when domain options are not yet on the request.
    /// </summary>
    /// <param name="http">Current HTTP context.</param>
    /// <returns>
    /// Domain name, or empty when a dynamic result is unresolved or is not declared under
    /// <c>Cache:Domains</c>.
    /// </returns>
    public string ResolveDomain(HttpContext http)
    {
        ArgumentNullException.ThrowIfNull(http);
        string resolved = _domainProvider(http) ?? string.Empty;
        if (string.IsNullOrWhiteSpace(resolved) || FixedDomain is not null)
            return resolved;

        string normalized = DomainName.Normalize(resolved);
        IOptionsMonitor<CacheOrchestratorOptions>? options =
            http.RequestServices.GetService<IOptionsMonitor<CacheOrchestratorOptions>>();
        if (options?.CurrentValue.Domains.ContainsKey(normalized) == true)
            return normalized;

        ILogger<DomainOutputCachePolicy> logger = GetLogger(http);
        if (logger.IsEnabled(LogLevel.Warning))
        {
            logger.LogWarning(
                "Dynamic cache domain '{Domain}' is not configured; caching is bypassed for this request.",
                normalized);
        }
        return string.Empty;
    }

    private static string? NormalizeConfiguredEntityKind(string? entityKind, bool requireEntity)
    {
        if (string.IsNullOrWhiteSpace(entityKind))
            return null;

        string normalized = DomainName.NormalizeEntityKind(entityKind);
        if (!string.IsNullOrEmpty(normalized))
            return normalized;

        if (requireEntity)
            throw new ArgumentException("Entity kind must contain usable characters.", nameof(entityKind));

        return null;
    }

    private static ILogger<DomainOutputCachePolicy> GetLogger(HttpContext http)
    {
        if (http.Items.TryGetValue(LoggerItemsKey, out object? existing)
            && existing is ILogger<DomainOutputCachePolicy> cached)
        {
            return cached;
        }

        ILogger<DomainOutputCachePolicy> logger =
            http.RequestServices.GetService<ILogger<DomainOutputCachePolicy>>()
            ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<DomainOutputCachePolicy>.Instance;
        http.Items[LoggerItemsKey] = logger;
        return logger;
    }

    private static readonly object LateResponseKey = new();

    /// <summary>
    /// Decides whether the request is cacheable and configures vary rules, tags, and TTL for the domain.
    /// </summary>
    /// <param name="context">The output cache context for the current request.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>A <see cref="ValueTask"/> that completes when the request has been evaluated.</returns>
    public async ValueTask CacheRequestAsync(OutputCacheContext context, CancellationToken cancellationToken)
    {
        HttpContext http = context.HttpContext;

        // Entity helpers also need the route identity when storage is bypassed.
        string? entityKind = TryResolveEntityKind(http);
        string? resourceId = TryResolveResourceId(http);
        string domain = ResolveDomain(http);
        if (string.IsNullOrWhiteSpace(domain))
        {
            // Dynamic/template domain unresolved or unconfigured: fail closed.
            CacheFactoryExecutionFeatureAccessor.GetOrCreate(http).DirectFactoryDomain = "_";
            context.EnableOutputCaching = false;
            CacheOrchestratorMetrics.RecordOutput("_", "unresolved");
            ApplyUnresolvedPolicy(http);
            http.Response.OnStarting(static state =>
            {
                ApplyUnresolvedPolicy((HttpContext)state);
                return Task.CompletedTask;
            }, http);
            return;
        }

        DomainHttpCacheOptions opts = http.RequestServices
            .GetRequiredService<IRequestDomainCacheOptions>()
            .EnsureDomainOptions(http, domain);

        context.EnableOutputCaching = false;

        // Identity metadata absent ⇒ GET/HEAD + Url only (no contract / body work).
        // Present ⇒ method must have a binding or Output Cache stays disabled.
        Endpoint? endpoint = http.GetEndpoint();
        CacheIdentityEndpointMetadata? identityMeta =
            endpoint?.Metadata.GetMetadata<CacheIdentityEndpointMetadata>();
        CacheIdentityBinding? identityBinding = null;
        if (identityMeta is { IsResolved: false })
            CacheIdentityEndpointResolver.EnsureResolved(endpoint!, http.RequestServices);

        bool eligibleMethod = identityMeta is null
            ? HttpMethods.IsGet(http.Request.Method) || HttpMethods.IsHead(http.Request.Method)
            : identityMeta.TryGetBinding(http.Request.Method, out identityBinding);
        // Browser and Edge keys omit request bodies and cannot honor a custom contract bypass.
        // Revision contracts only isolate server entries and keep their client policy.
        bool serverOnly = opts.VaryByCookiesArray is { Length: > 0 }
            || (opts.VaryByHeadersArray is { } headers
                && Array.Exists(headers, static name => CacheVaryMaterializer.IsSensitiveHeader(name?.Trim() ?? string.Empty)))
            || identityBinding?.Kind == CacheIdentityKind.ContentHash
            || identityBinding?.Contract is not (null or CacheIdentityServiceCollectionExtensions.RevisionContract);
        ClientCacheClass? clientPolicy = serverOnly ? ClientCacheClass.NoStore : null;
        if (!eligibleMethod)
        {
            // Method bindings decide OC eligibility. Strict response privacy applies to every method.
            if (opts.RequireAllAuthClaims || serverOnly
                || http.GetEndpoint()?.Metadata.GetMetadata<DomainTemplateCompiler.HeaderSelection>() is not null)
            {
                context.AllowCacheLookup = false;
                context.AllowCacheStorage = false;
                HttpHelper.ApplyNoCache(http.Response);
                RegisterResponseHeaders(http, opts, OutputCacheResult.Bypass, forceClient: ClientCacheClass.NoStore);
            }
            return;
        }

        // Always respect request Cache-Control: no-store (HTTP semantics; token match, not substring).
        if (HttpHelper.ContainsCacheDirective(http.Request.Headers.CacheControl, "no-store"))
        {
            HttpHelper.ApplyNoCache(http.Response);
            RegisterResponseHeaders(http, opts, OutputCacheResult.Bypass, forceClient: ClientCacheClass.NoStore);
            return;
        }

        // Default: no shared caching for auth traffic (safe). Opt out per domain with AuthBypassMode=Never.
        if (DomainAuthEvaluator.ShouldBypassOutputCache(http, opts))
        {
            HttpHelper.ApplyNoCache(http.Response);
            RegisterResponseHeaders(http, opts, OutputCacheResult.Bypass, forceClient: ClientCacheClass.Blocked);
            return;
        }

        // A domain version and resource ID can outlive many revisions, even with OC disabled.
        // Auto is bound to the stored response instead and is applied after a lookup miss.
        if (opts.ETagMode == ETagMode.Auto)
            http.Response.Headers.Remove(HeaderNames.ETag);
        else if (!serverOnly && identityBinding?.Contract is not CacheIdentityServiceCollectionExtensions.RevisionContract)
            ApplyETag(http, opts, entityKind, resourceId);

        if (!opts.OutputCacheEnabled || opts.OutputTtl <= TimeSpan.Zero)
        {
            RegisterResponseHeaders(http, opts, OutputCacheResult.Off, clientPolicy);
            return;
        }

        CacheIdentityMaterial? identityMaterial = null;
        if (identityBinding is not null
            && identityBinding.Kind is not CacheIdentityKind.Url)
        {
            ILogger<DomainOutputCachePolicy> logger = GetLogger(http);
            identityMaterial = await CacheIdentityApplicator
                .BuildAsync(identityBinding, http, opts, CacheVarySurface.OutputCache, logger, cancellationToken)
                .ConfigureAwait(false);

            if (identityMaterial is null)
            {
                CacheIdentityApplicator.StoreOnFeature(http, material: null, bypass: true, logger);
                RegisterResponseHeaders(http, opts, OutputCacheResult.Bypass, clientPolicy);
                return;
            }

            CacheIdentityApplicator.StoreOnFeature(http, identityMaterial, bypass: false, logger);
        }

        CacheVaryMaterializer materializer =
            http.RequestServices.GetRequiredService<CacheVaryMaterializer>();
        CacheVaryMaterial vary = materializer.Build(http, opts, CacheVarySurface.OutputCache);
        if (DomainAuthEvaluator.StrictIdentityChanged(http, opts))
        {
            HttpHelper.ApplyNoCache(http.Response);
            RegisterResponseHeaders(http, opts, OutputCacheResult.Bypass, forceClient: ClientCacheClass.Blocked);
            return;
        }

        // Before the lookup, so that every read of this request happens later.
        if (http.RequestServices.GetService<OutputCacheLateResponseGuard>() is { } guard)
            http.Items[LateResponseKey] = guard.Begin();

        // A handler may switch its Data Cache domain. Keep the OC decision tied to the endpoint.
        context.EnableOutputCaching = true;
        context.AllowCacheLookup = true;
        context.AllowCacheStorage = true;
        context.AllowLocking = true;
        context.ResponseExpirationTimeSpan = opts.OutputTtl;
        if (opts.ETagMode == ETagMode.Auto && !serverOnly)
            http.Items[StoredResponseETagKey] = opts;

        context.CacheVaryByRules.VaryByHost = opts.OutputCacheVaryByHost;
        ApplyQueryVary(context, vary.QueryKeys);
        context.CacheVaryByRules.CacheKeyPrefix = opts.OutputCacheNamespace;
        context.CacheVaryByRules.VaryByValues[DomainKey] = opts.Domain;
        context.CacheVaryByRules.VaryByValues[VersionKey] = opts.VersionHex;
        context.CacheVaryByRules.VaryByValues[PolicyKey] = opts.OutputCachePolicyGeneration;

        foreach ((string key, string value) in vary.Values)
            context.CacheVaryByRules.VaryByValues[OutputVaryKey(key)] = value;

        if (identityMaterial is not null)
            CacheIdentityApplicator.ApplyToOutputCache(context, identityMaterial);

        if (vary.HeaderNames.Count > 0)
        {
            StringValues currentHeaders = context.CacheVaryByRules.HeaderNames;
            for (int i = 0; i < vary.HeaderNames.Count; i++)
            {
                string headerName = vary.HeaderNames[i];
                StringValues values = http.Request.Headers[headerName];
                // Native OC treats missing and empty as the same value. Mark both
                // states so neither can reuse an ambiguous entry from an older host.
                if (values.Count == 0 || (values.Count == 1 && string.IsNullOrEmpty(values[0])))
                {
                    context.CacheVaryByRules.VaryByValues["co-vary:presence:" + headerName.ToUpperInvariant()] =
                        values.Count == 0 ? "absent" : "empty";
                }
                if (values.Count > 1)
                    currentHeaders = ApplyRepeatedHeaderVary(context, currentHeaders, headerName, values);
                else if (!currentHeaders.Contains(headerName))
                    currentHeaders = StringValues.Concat(currentHeaders, headerName);
            }

            context.CacheVaryByRules.HeaderNames = currentHeaders;
        }

        context.Tags.Add(CacheTags.Domain(opts.Domain));
        if (!string.IsNullOrEmpty(entityKind) && !string.IsNullOrEmpty(resourceId))
        {
            // The framework can fold path casing. Preserve opaque IDs in a reserved key dimension.
            string entityTag = CacheTags.Entity(opts.Domain, entityKind, resourceId);
            // A pre-existing contributor may already use this name. The encoded tag cannot contain '|'.
            if (!context.CacheVaryByRules.VaryByValues.TryAdd("cache-entity", entityTag))
            {
                context.CacheVaryByRules.VaryByValues["cache-entity"] =
                    string.Concat(entityTag, "|", context.CacheVaryByRules.VaryByValues["cache-entity"]);
            }
            context.Tags.Add(entityTag);
            context.Tags.Add(CacheTags.EntityKind(opts.Domain, entityKind));
        }
        else if (!string.IsNullOrEmpty(entityKind))
        {
            // Kind-scoped list / collection endpoints: no single resource id yet.
            context.Tags.Add(CacheTags.EntityKind(opts.Domain, entityKind));
            context.Tags.Add(CacheTags.EntitySet(opts.Domain, entityKind));
        }

        RegisterResponseHeaders(http, opts, OutputCacheResult.Miss, clientPolicy, vary);
    }

    private static StringValues ApplyRepeatedHeaderVary(
        OutputCacheContext context, StringValues nativeHeaders, string name, StringValues values)
    {
        // Native OC sorts multi-value headers in place. Encode each value separately so
        // order and boundaries survive, including empty values and embedded delimiters.
        string canonical = QueryString.Create([new KeyValuePair<string, StringValues>("v", values)]).ToString();
        context.CacheVaryByRules.VaryByValues["co-vary:header:" + name.ToUpperInvariant()] =
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));

        // An earlier policy may already have registered this name with the native provider.
        if (nativeHeaders.Count == 0)
            return nativeHeaders;
        return new StringValues(nativeHeaders.Where(h => !string.Equals(h, name, StringComparison.OrdinalIgnoreCase)).ToArray());
    }

    private static void ApplyQueryVary(OutputCacheContext context, IReadOnlyList<string> keys)
    {
        if (keys.Count == 0)
        {
            context.CacheVaryByRules.QueryKeys = StringValues.Empty;
            return;
        }

        // The native OC key provider can sort repeated values in the request itself.
        // Keep its normal path for single values. A literal "*" is also a native wildcard.
        IQueryCollection query = context.HttpContext.Request.Query;
        for (int i = 0; i < keys.Count; i++)
        {
            if (keys[i] != "*" && query[keys[i]].Count <= 1)
                continue;

            var ordered = new KeyValuePair<string, StringValues>[keys.Count];
            for (int j = 0; j < keys.Count; j++)
                ordered[j] = new(keys[j].ToUpperInvariant(), query[keys[j]]);
            Array.Sort(ordered, static (a, b) => string.CompareOrdinal(a.Key, b.Key));

            // QueryString encodes delimiters and preserves the order within each name.
            // The reserved co-vary: escape uses hex, so "query" cannot collide with it.
            string canonical = QueryString.Create(ordered).ToString();
            context.CacheVaryByRules.QueryKeys = StringValues.Empty;
            context.CacheVaryByRules.VaryByValues["co-vary:query"] =
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
            return;
        }

        context.CacheVaryByRules.QueryKeys = CacheVaryMaterializer.ToOutputQueryKeys(keys);
    }

    private static string OutputVaryKey(string key)
    {
        const string prefix = "co-vary:";
        if (key.Equals(DomainKey, StringComparison.OrdinalIgnoreCase)
            || key.Equals(VersionKey, StringComparison.OrdinalIgnoreCase)
            || key.Equals(PolicyKey, StringComparison.OrdinalIgnoreCase)
            || key.StartsWith(CacheIdentityApplicator.VaryValuePrefix, StringComparison.OrdinalIgnoreCase)
            || key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            // Preserve case-distinct names and escape the prefix itself to prevent secondary collisions.
            return string.Concat(prefix, Convert.ToHexString(Encoding.UTF8.GetBytes(key)));
        }

        return key;
    }

    private static bool ApplyResponseVary(HttpResponse response, IReadOnlyList<string>? headerNames, bool emit)
    {
        StringValues existing = response.Headers.Vary;
        string[] tokens = existing.Count == 0 ? [] : response.Headers.GetCommaSeparatedValues(HeaderNames.Vary);
        // An endpoint can reveal a new dimension after lookup, too late to change the storage key.
        bool covered = true;
        foreach (string token in tokens)
        {
            if (token == "*")
                return false;
            if (headerNames is null || !headerNames.Contains(token, StringComparer.OrdinalIgnoreCase))
                covered = false;
        }

        if (!emit || headerNames is not { Count: > 0 })
            return covered;

        for (int i = 0; i < headerNames.Count; i++)
        {
            string name = headerNames[i];
            if (tokens.Length > 0 && tokens.Contains(name, StringComparer.OrdinalIgnoreCase))
                continue;
            existing = existing.Count == 0 ? name : StringValues.Concat(existing, name);
        }

        response.Headers.Vary = existing;
        return covered;
    }

    private string? TryResolveEntityKind(HttpContext http)
    {
        ICacheOrchestratorFeature? feature = http.Features.Get<ICacheOrchestratorFeature>();
        if (feature?.EntityKind is { Length: > 0 } itemKind)
        {
            return itemKind;
        }

        if (EntityKind is null)
            return null;

        feature = CacheOrchestratorFeatureAccessor.GetOrCreate(http);
        feature.EntityKind = EntityKind;
        return EntityKind;
    }

    private string? TryResolveResourceId(HttpContext http)
    {
        ICacheOrchestratorFeature? feature = http.Features.Get<ICacheOrchestratorFeature>();
        if (feature?.ResourceId is { Length: > 0 } itemId)
        {
            return itemId;
        }

        if (ResourceRouteKey is null)
            return null;

        if (!http.Request.RouteValues.TryGetValue(ResourceRouteKey, out object? raw) || raw is null)
            return null;

        string text = raw.ToString() ?? string.Empty;
        if (http.GetEndpoint() is RouteEndpoint route)
            text = FormatRouteId(route, ResourceRouteKey, text);
        string normalized = DomainName.NormalizeResourceId(text);
        if (string.IsNullOrEmpty(normalized))
            return null;

        feature = CacheOrchestratorFeatureAccessor.GetOrCreate(http);
        feature.ResourceId = normalized;
        return normalized;
    }

    private static string FormatRouteId(RouteEndpoint route, string key, string text)
    {
        // Use the matched route's parsed policies. An MVC action can have multiple route templates.
        if (!route.RoutePattern.ParameterPolicies.TryGetValue(key,
            out IReadOnlyList<RoutePatternParameterPolicyReference>? policies))
        {
            return text;
        }

        for (int i = 0; i < policies.Count; i++)
        {
            RoutePatternParameterPolicyReference policy = policies[i];
            if (policy.ParameterPolicy is IntRouteConstraint
                || string.Equals(policy.Content, "int", StringComparison.OrdinalIgnoreCase))
            {
                return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id)
                    ? id.ToString(CultureInfo.InvariantCulture) : text;
            }

            if (policy.ParameterPolicy is LongRouteConstraint
                || string.Equals(policy.Content, "long", StringComparison.OrdinalIgnoreCase))
            {
                return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out long longId)
                    ? longId.ToString(CultureInfo.InvariantCulture) : text;
            }
        }

        return text;
    }

    /// <summary>
    /// Stamps the response that Output Cache is about to store. Call it after a lookup miss and before the endpoint,
    /// so an endpoint can replace the value and every replay carries the stored one.
    /// </summary>
    internal static void ApplyStoredResponseETag(HttpContext http)
    {
        if (!http.Items.TryGetValue(StoredResponseETagKey, out object? value) || value is not DomainHttpCacheOptions opts)
            return;

        TimeProvider timeProvider = http.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
        http.Response.Headers.ETag = CacheETagFactory.ForStoredResponse(opts.VersionHex, timeProvider.GetUtcNow());
    }

    private static void ApplyETag(HttpContext http, DomainHttpCacheOptions opts, string? entityKind, string? resourceId)
    {
        switch (opts.ETagMode)
        {
            case ETagMode.None:
                http.Response.Headers.Remove(HeaderNames.ETag);
                break;

            case ETagMode.Resource:
                http.Response.Headers.ETag = resourceId is not null && entityKind is not null
                    ? CacheETagFactory.FromVersionAndResource(
                        opts.VersionHex, entityKind.AsSpan(), ":".AsSpan(), resourceId.AsSpan())
                    : resourceId is not null
                        ? CacheETagFactory.FromVersionAndResource(
                        opts.VersionHex, resourceId.AsSpan())
                        : CacheETagFactory.FromVersionAndResource(
                        opts.VersionHex,
                        (http.Request.Path.Value ?? "/").AsSpan(),
                        (http.Request.QueryString.Value ?? string.Empty).AsSpan());
                break;

            case ETagMode.Auto:
            case ETagMode.Version:
            default:
                http.Response.Headers.ETag = opts.ETag;
                break;
        }
    }

    /// <summary>
    /// Called when a response is served from the output cache (HIT). Records disposition and activity tags.
    /// </summary>
    /// <param name="context">The output cache context for the current request.</param>
    /// <param name="cancellationToken">Cancellation token (unused; interface contract).</param>
    /// <returns>A completed <see cref="ValueTask"/>.</returns>
    public ValueTask ServeFromCacheAsync(OutputCacheContext context, CancellationToken cancellationToken)
    {
        HttpContext http = context.HttpContext;
        ILogger<DomainOutputCachePolicy> logger = GetLogger(http);
        if (logger.IsEnabled(LogLevel.Debug))
            logger.LogDebug("OutputCache HIT: [{Method}] {Path}", http.Request.Method, http.Request.Path);

        ICacheOrchestratorFeature feature = CacheOrchestratorFeatureAccessor.GetOrCreate(http);

        feature.Disposition = new CacheDisposition
        {
            Output = OutputCacheResult.Hit
        };

        CacheResponseTagStaging.BeginReplay(http);
        using Activity? activity = CacheOrchestratorActivitySource.Source.StartActivity("cache.oc.hit");
        if (activity is not null)
        {
            if (feature.DomainOptions is { } opts)
            {
                activity.SetTag("domain", opts.Domain);
            }

            activity.SetTag("cache.result", "hit");
        }

        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// Called before storing a generated response. Disables storage for non-cacheable status codes or sensitive headers.
    /// </summary>
    /// <param name="context">The output cache context for the current request.</param>
    /// <param name="cancellationToken">Cancellation token (unused; interface contract).</param>
    /// <returns>A completed task after the storage decision. Response contributors run at response start.</returns>
    public ValueTask ServeResponseAsync(OutputCacheContext context, CancellationToken cancellationToken)
    {
        HttpContext http = context.HttpContext;
        bool registered = http.Items.TryGetValue(OutputOptionsKey, out object? pinned);
        DomainHttpCacheOptions? opts = (DomainHttpCacheOptions?)pinned
            ?? http.Features.Get<ICacheOrchestratorFeature>()?.DomainOptions;
        if (opts is null)
            return ValueTask.CompletedTask;

        // A bodyless or buffered response may reach storage before endpoint OnStarting callbacks.
        // Never commit that response based on provisional headers or force the response to start.
        bool finalized = http.Items.TryGetValue(EndpointStorageBlockedKey, out object? blocked);
        if (!finalized && ReadRestriction(http.Response) is { } restriction)
        {
            http.Items[PendingRestrictionKey] = restriction;
            blocked = true;
        }

        if ((registered && !finalized)
            || DomainAuthEvaluator.ShouldBypassOutputCache(http, opts)
            || blocked is true
            || !IsCacheableStatusCode(http.Response.StatusCode, opts.CacheableStatusCodesArray)
            || http.Response.Headers.ContainsKey(HeaderNames.SetCookie)
            || http.Response.Headers.ContainsKey(HeaderNames.Authorization))
        {
            context.AllowCacheStorage = false;
        }
        else if (UsedFallbackValue(http))
        {
            // Data Cache replaces a fallback after the next successful read. Output Cache would keep it for its whole TTL.
            context.AllowCacheStorage = false;
            ILogger<DomainOutputCachePolicy> logger = GetLogger(http);
            if (logger.IsEnabled(LogLevel.Debug))
                logger.LogDebug("OutputCache not stored, fail-safe value: [{Method}] {Path}", http.Request.Method, http.Request.Path);
        }
        else
        {
            MergePendingFootprintTags(context, opts.Domain);

            // An eviction during this request could not remove a response that was not stored yet.
            if (http.Items.TryGetValue(LateResponseKey, out object? late)
                && !((OutputCacheLateResponseGuard.Fill)late!).TryAccept(http, context.Tags))
            {
                context.AllowCacheStorage = false;
                ILogger<DomainOutputCachePolicy> logger = GetLogger(http);
                if (logger.IsEnabled(LogLevel.Debug))
                    logger.LogDebug("OutputCache not stored, invalidated meanwhile: [{Method}] {Path}", http.Request.Method, http.Request.Path);
            }
        }
        return ValueTask.CompletedTask;
    }

    private static bool UsedFallbackValue(HttpContext http) =>
        http.Features.Get<CacheFactoryExecutionFeature>() is { UsedFallbackValue: true };

    private static void MergePendingFootprintTags(OutputCacheContext context, string domain)
    {
        HttpContext http = context.HttpContext;
        if (http.Features.Get<ICacheOrchestratorFeature>()?.PendingEntityFootprint is not { } footprint
            || ReferenceEquals(footprint, EntityFootprint.Empty))
        {
            return;
        }

        IReadOnlyList<string> tags = footprint.ToTags(domain);
        // Skip domain tag (already added in CacheRequestAsync); add the rest with dedupe.
        for (int i = 0; i < tags.Count; i++)
        {
            string tag = tags[i];
            if (tag.StartsWith(CacheTags.DomainPrefix, StringComparison.Ordinal))
                continue;
            context.Tags.Add(tag);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsCacheableStatusCode(int statusCode, int[] allowed)
    {
        if (allowed.Length == 1)
            return allowed[0] == statusCode;

        for (int i = 0; i < allowed.Length; i++)
        {
            if (allowed[i] == statusCode)
                return true;
        }

        return false;
    }

    private static ClientCacheClass? ReadRestriction(HttpResponse response)
    {
        StringValues directives = response.Headers.CacheControl;
        if (StringValues.IsNullOrEmpty(directives))
            return null;
        if (HttpHelper.ContainsCacheDirective(directives, "no-store"))
            return ClientCacheClass.NoStore;
        if (HttpHelper.ContainsCacheDirective(directives, "private"))
            return ClientCacheClass.Private;

        // OC cannot revalidate a stored response with the endpoint before serving it.
        if (!CacheControlHeaderValue.TryParse(directives.ToString(), out CacheControlHeaderValue? policy)
            || policy.NoCache || policy.MaxAge == TimeSpan.Zero || policy.SharedMaxAge == TimeSpan.Zero)
        {
            return ClientCacheClass.NoStore;
        }
        return null;
    }

    private static bool ShouldForcePrivate(HttpContext http, DomainHttpCacheOptions options) =>
        options.ClientForcePrivateWhenAuthenticated && options.ClientCacheability == ClientCacheability.Public
        && DomainAuthEvaluator.HasAuthSignal(http, options);

    private static void ApplyUnresolvedPolicy(HttpContext http)
    {
        IHeaderDictionary headers = http.Response.Headers;
        headers.CacheControl = "no-store";
        headers.Remove("CDN-Cache-Control");
        headers.Remove("Cloudflare-CDN-Cache-Control");
        headers.Remove("Surrogate-Control");
        headers.Remove("X-CacheOrchestrator-Edge-Cacheable");
        headers.Remove("X-CacheOrchestrator-Edge-Ttl");
        headers.Remove("X-CacheOrchestrator-Edge-Grace");
        if (ShouldEmitDiagnosticsHeaders(http))
        {
            headers["X-CacheOrchestrator"] = CacheOrchestratorHeaderFormatter.Format(
                "_", ClientCacheClass.NoStore, OutputCacheResult.Bypass, data: null, ms: null, version: "-");
        }
        else
        {
            headers.Remove("X-CacheOrchestrator");
        }
    }

    internal static bool HasResponsePolicy(HttpContext http) => http.Items.ContainsKey(OutputOptionsKey);

    private static void RegisterResponseHeaders(
        HttpContext http,
        DomainHttpCacheOptions opts,
        OutputCacheResult defaultOutput,
        ClientCacheClass? forceClient = null,
        CacheVaryMaterial? vary = null)
    {
        http.Items[OutputOptionsKey] = opts;
        if (forceClient is null && http.RequestServices.GetService<ICacheResponseContributor>() is not null)
            CacheResponseTagStaging.Initialize(http, opts.Domain);
        IReadOnlyList<string>? varyNames = vary?.ResponseVaryHeaderNames;
        bool sensitive = vary?.HasSensitiveHeader == true;
        if (forceClient is null && varyNames is null)
        {
            // Responses can still be cached downstream when OC is off or identity resolution bypasses it.
            (varyNames, sensitive) = http.RequestServices
                .GetRequiredService<CacheVaryMaterializer>().BuildResponseVary(http, opts);
        }
        if (!opts.EmitResponseVary && http.GetEndpoint()?.Metadata.GetMetadata<DomainTemplateCompiler.HeaderSelection>() is not null)
            sensitive = true;
        if (sensitive)
            forceClient = ClientCacheClass.NoStore;
        if (forceClient is null && ShouldForcePrivate(http, opts))
            forceClient = ClientCacheClass.Private;
        http.Response.OnStarting(ApplyHeadersAsync, (http, opts, defaultOutput, forceClient, varyNames));
    }

    private static async Task ApplyHeadersAsync(object state)
    {
        (HttpContext httpContext, DomainHttpCacheOptions config, OutputCacheResult defOutput,
            ClientCacheClass? forcedClient, IReadOnlyList<string>? varyNames) =
            ((HttpContext, DomainHttpCacheOptions, OutputCacheResult, ClientCacheClass?, IReadOnlyList<string>?))state;

        HttpResponse response = httpContext.Response;
        ClientCacheClass? restriction = ReadRestriction(response);
        if (!ApplyResponseVary(response, varyNames, config.EmitResponseVary))
            restriction = ClientCacheClass.NoStore;
        if (httpContext.Items.TryGetValue(PendingRestrictionKey, out object? pending)
            && (restriction is null || (pending is ClientCacheClass.NoStore && restriction != ClientCacheClass.NoStore)))
        {
            HttpHelper.ApplyNoCache(response);
            restriction = ClientCacheClass.NoStore;
        }
        // ASP.NET Core can snapshot headers before OnStarting. If automatic replay is disabled,
        // an endpoint-supplied Vary (including a late one) could disappear on an OC hit.
        bool cannotReplayVary = !config.EmitResponseVary && response.Headers.Vary.Count != 0;
        int sc = response.StatusCode;

        ICacheOrchestratorFeature feature = CacheOrchestratorFeatureAccessor.GetOrCreate(httpContext);
        CacheDisposition disp;
        if (feature.Disposition is { } existing)
        {
            disp = existing;
            disp.Output ??= defOutput;
        }
        else
        {
            disp = new CacheDisposition { Output = defOutput };
        }

        feature.Disposition = disp;

        OutputCacheResult output = disp.Output ?? defOutput;
        bool hit = output == OutputCacheResult.Hit;
        IReadOnlyList<string>? storedResponseTags = CacheResponseTagStaging.Take(httpContext, hit, out bool missingSnapshot);
        httpContext.Items[EndpointStorageBlockedKey] = restriction is not null || cannotReplayVary || missingSnapshot ? true : null;

        string ocMetric = output switch
        {
            OutputCacheResult.Hit => "hit",
            OutputCacheResult.Bypass => "bypass",
            OutputCacheResult.Off => "off",
            OutputCacheResult.Miss => "miss",
            _ => "miss"
        };
        IAdminStatsCollector? adminStats = httpContext.RequestServices.GetService<IAdminStatsCollector>();
        bool adminOn = adminStats is { IsEnabled: true };
        CacheOrchestratorMetricsHttpExtensions.ResolveEndpointKeys(
            httpContext,
            forAdminStats: adminOn,
            forMetrics: CacheOrchestratorMetrics.IsOutputCacheEnabled,
            out string? endpointKey,
            out string? metricsRoute);
        string servedBy = hit ? "oc" : httpContext.Features.Get<CacheFactoryExecutionFeature>()?.ServedBy ?? "direct";
        CacheOrchestratorMetrics.RecordOutput(config.Domain, ocMetric, metricsRoute, servedBy);

        if (adminOn)
        {
            adminStats!.RecordOutput(
                endpointKey,
                config.Domain,
                ocMetric);
        }

        ClientCacheClass client;
        ClientCacheSchedulePhase phase = ClientCacheSchedulePhase.NotApplicable;
        DateTimeOffset? filled = null;
        bool cacheableStatus = IsCacheableStatusCode(sc, config.CacheableStatusCodesArray)
            || sc == StatusCodes.Status304NotModified;

        if (DomainAuthEvaluator.ShouldBypassOutputCache(httpContext, config) ||
            response.Headers.ContainsKey(HeaderNames.SetCookie) ||
            response.Headers.ContainsKey(HeaderNames.Authorization))
        {
            httpContext.Items[EndpointStorageBlockedKey] = true;
            HttpHelper.ApplyNoCache(response);
            client = ClientCacheClass.Blocked;
        }
        else if (forcedClient is ClientCacheClass.NoStore or ClientCacheClass.Blocked)
        {
            // Auth / no-store request paths pass forceClient so client headers stay non-cacheable
            // even when the response status would otherwise allow a public/private max-age.
            HttpHelper.ApplyNoCache(response);
            client = forcedClient.Value;
        }
        else if (restriction == ClientCacheClass.NoStore)
        {
            if (!HttpHelper.ContainsCacheDirective(response.Headers.CacheControl, "no-store"))
                HttpHelper.ApplyNoCache(response);
            client = ClientCacheClass.NoStore;
        }
        else if (restriction == ClientCacheClass.Private && cacheableStatus
            && config.ClientCacheability != ClientCacheability.NoStore)
        {
            // Preserve the endpoint's private lifetime and revalidation directives.
            client = ClientCacheClass.Private;
        }
        else if (cacheableStatus)
        {
            TimeProvider timeProvider = httpContext.RequestServices.GetService<TimeProvider>() ?? TimeProvider.System;
            // Protect signals observed either at lookup or when the response starts.
            ClientCacheability? cacheabilityOverride = forcedClient == ClientCacheClass.Private
                || ShouldForcePrivate(httpContext, config) ? ClientCacheability.Private : null;

            DateTimeOffset now = timeProvider.GetUtcNow();
            ClientCacheHeaderGenerator.Result built = ClientCacheHeaderGenerator.Build(
                config,
                now,
                cacheabilityOverride);
            response.Headers.CacheControl = built.Header;
            phase = built.Phase;
            ClientCacheability effectiveCacheability = cacheabilityOverride ?? config.ClientCacheability;
            if (hit && effectiveCacheability != ClientCacheability.NoStore)
            {
                // The origin issues a new downstream lifetime on every replay. The age
                // of our internal OC entry would otherwise consume that lifetime twice.
                filled = StoredAt(response, now);
                response.Headers.Date = now.ToString("R", System.Globalization.CultureInfo.InvariantCulture);
                response.Headers.Remove(HeaderNames.Age);
            }
            client = effectiveCacheability switch
            {
                ClientCacheability.Private => ClientCacheClass.Private,
                ClientCacheability.NoStore => ClientCacheClass.NoStore,
                ClientCacheability.Public => ClientCacheClass.Public,
                _ => ClientCacheClass.Public
            };
        }
        else
        {
            HttpHelper.ApplyNoCache(response);
            client = ClientCacheClass.NoStore;
        }

        string phaseWire = CacheOrchestratorHeaderFormatter.PhaseToString(phase);
        CacheOrchestratorMetrics.RecordClientSchedule(config.Domain, phaseWire);

        // Metrics always; client-visible diagnostic headers are optional (Cache:EmitDiagnosticsHeaders).
        if (ShouldEmitDiagnosticsHeaders(httpContext))
        {
            response.Headers["X-CacheOrchestrator"] = CacheOrchestratorHeaderFormatter.FormatCore(
                config.Domain,
                client,
                output,
                data: output == OutputCacheResult.Hit ? null : disp.Data,
                ms: output == OutputCacheResult.Hit ? null : disp.ElapsedMs,
                version: config.Version,
                phase: phase,
                filled: filled);
        }
        else
        {
            // Output Cache can replay a response captured while diagnostics were enabled.
            response.Headers.Remove("X-CacheOrchestrator");
        }

        // A shared edge key cannot be assumed to include a template selector.
        bool selectedByHeader = httpContext.GetEndpoint()?.Metadata.GetMetadata<DomainTemplateCompiler.HeaderSelection>() is not null;
        // Edge would keep a fail-safe value for its own TTL, after the purge that made it obsolete.
        bool sharedCacheEligible = client == ClientCacheClass.Public
            && !(hit && missingSnapshot)
            && !selectedByHeader
            && !UsedFallbackValue(httpContext);
        await ContributeResponseAsync(
            httpContext,
            config,
            sharedCacheEligible,
            output,
            httpContext.RequestAborted,
            storedResponseTags).ConfigureAwait(false);
    }

    private static DateTimeOffset? StoredAt(HttpResponse response, DateTimeOffset now) =>
        long.TryParse(
            response.Headers.Age.ToString(),
            System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture,
            out long age)
            ? now.AddSeconds(-age)
            : null;

    private static async ValueTask ContributeResponseAsync(
        HttpContext httpContext,
        DomainHttpCacheOptions config,
        bool sharedCacheEligible,
        OutputCacheResult output,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? tags = null)
    {
        IEnumerable<ICacheResponseContributor> contributors = httpContext.RequestServices.GetServices<ICacheResponseContributor>();
        if (contributors.TryGetNonEnumeratedCount(out int count) && count == 0)
            return;

        ICacheOrchestratorFeature feature = CacheOrchestratorFeatureAccessor.GetOrCreate(httpContext);
        IReadOnlyList<string> responseTags = tags ?? CacheResponseTagStaging.Collect(feature, config.Domain);
        var contributionContext = new CacheResponseContext(
            httpContext,
            config,
            sharedCacheEligible,
            responseTags,
            output);

        foreach (ICacheResponseContributor contributor in contributors)
        {
            try
            {
                await contributor.ContributeAsync(contributionContext, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                GetLogger(httpContext).LogWarning(
                    ex,
                    "Cache response contributor failed ({Contributor}) for domain '{Domain}'",
                    contributor.GetType().Name,
                    config.Domain);
            }
        }
    }

    /// <summary>
    /// Reads <c>Cache:EmitDiagnosticsHeaders</c> from ASP.NET Core options when available.
    /// Diagnostics require an explicit opt-in, including when options are unavailable.
    /// </summary>
    private static bool ShouldEmitDiagnosticsHeaders(HttpContext httpContext)
    {
        IOptionsMonitor<CacheOrchestratorHttpOptions>? monitor =
            httpContext.RequestServices.GetService<IOptionsMonitor<CacheOrchestratorHttpOptions>>();
        return monitor?.CurrentValue.EmitDiagnosticsHeaders == true;
    }

}
