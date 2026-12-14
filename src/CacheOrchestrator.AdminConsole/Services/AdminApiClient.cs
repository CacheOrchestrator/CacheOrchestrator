using CacheOrchestrator.Admin;
using CacheOrchestrator.AdminConsole.Models;
using CacheOrchestrator.AdminConsole.Options;
using CacheOrchestrator.Cluster;
using CacheOrchestrator.Configuration;
using CacheOrchestrator.Invalidation;
using Microsoft.Extensions.Options;
using System.Diagnostics;
using System.Text.Json;

namespace CacheOrchestrator.AdminConsole.Services;

/// <summary>
/// Default <see cref="IAdminApiClient"/> using <see cref="IHttpClientFactory"/>.
/// </summary>
public sealed class AdminApiClient : IAdminApiClient
{
    /// <summary>Named HttpClient registration key.</summary>
    public const string HttpClientName = "AdminConsoleAdminApi";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        AllowDuplicateProperties = false,
        Converters = { new PublishConverter() }
    };

    // Preserve missing or contradictory wire fields before the Core DTO derives AllSucceeded.
    private sealed class PublishConverter : System.Text.Json.Serialization.JsonConverter<ClusterPublishResult>
    {
        private sealed record Summary(ClusterPeerPublishOutcome?[]? Peers, bool? AllSucceeded, JsonElement Failures);

        public override ClusterPublishResult Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            Summary? summary = JsonSerializer.Deserialize<Summary>(ref reader, options);
            if (summary?.Peers is { } peers && peers.All(p => p is not null && !string.IsNullOrWhiteSpace(p.PeerId)
                && (!p.Succeeded || string.IsNullOrWhiteSpace(p.Error))))
            {
                ClusterPublishResult result = new(peers!);
                if (!result.AllSucceeded || (summary.AllSucceeded != false
                    && (summary.Failures.ValueKind == JsonValueKind.Undefined ||
                        (summary.Failures.ValueKind == JsonValueKind.Array && summary.Failures.GetArrayLength() == 0))))
                    return result;
            }

            return new ClusterPublishResult(
                [new ClusterPeerPublishOutcome { PeerId = "(distribution)", Error = "Invalid cluster confirmation." }]);
        }

        public override void Write(Utf8JsonWriter writer, ClusterPublishResult value, JsonSerializerOptions options) =>
            JsonSerializer.Serialize(writer, value, JsonSerializerOptions.Web);
    }

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly AdminConsoleOptions _options;

    public AdminApiClient(IHttpClientFactory httpClientFactory, IOptions<AdminConsoleOptions> options)
    {
        ArgumentNullException.ThrowIfNull(httpClientFactory);
        ArgumentNullException.ThrowIfNull(options);
        _httpClientFactory = httpClientFactory;
        _options = options.Value;
    }

    /// <inheritdoc />
    public Task<InstanceCallOutcome<AdminHealthDto>> GetHealthAsync(
        AdminInstanceOptions instance,
        CancellationToken cancellationToken = default) =>
        GetAsync<AdminHealthDto>(instance, "/health", cancellationToken);

    /// <inheritdoc />
    public async Task<InstanceCallOutcome<IReadOnlyList<AdminDomainConfigDto>>> GetDomainsAsync(
        AdminInstanceOptions instance,
        CancellationToken cancellationToken = default)
    {
        InstanceCallOutcome<List<AdminDomainConfigDto>> raw =
            await GetAsync<List<AdminDomainConfigDto>>(instance, "/domains", cancellationToken)
                .ConfigureAwait(false);

        return new InstanceCallOutcome<IReadOnlyList<AdminDomainConfigDto>>
        {
            InstanceId = raw.InstanceId,
            Succeeded = raw.Succeeded,
            Value = raw.Value,
            StatusCode = raw.StatusCode,
            Error = raw.Error,
            LatencyMs = raw.LatencyMs
        };
    }

    /// <inheritdoc />
    public Task<InstanceCallOutcome<CacheInvalidationResult>> InvalidateAsync(
        AdminInstanceOptions instance,
        AdminInvalidateRequest body,
        CancellationToken cancellationToken = default) =>
        PostAsync<AdminInvalidateRequest, CacheInvalidationResult>(
            instance, "/invalidate", body, cancellationToken);

    /// <inheritdoc />
    public Task<InstanceCallOutcome<AdminDomainMutationResultDto>> SetVersionAsync(
        AdminInstanceOptions instance,
        string domain,
        AdminVersionRequest body,
        CancellationToken cancellationToken = default) =>
        PostAsync<AdminVersionRequest, AdminDomainMutationResultDto>(
            instance, $"/domains/{Uri.EscapeDataString(domain)}/version", body, cancellationToken);

    /// <inheritdoc />
    public Task<InstanceCallOutcome<AdminDomainMutationResultDto>> PatchSettingsAsync(
        AdminInstanceOptions instance,
        string domain,
        AdminSettingsPatchRequest body,
        CancellationToken cancellationToken = default) =>
        SendAsync<AdminSettingsPatchRequest, AdminDomainMutationResultDto>(
            instance,
            HttpMethod.Patch,
            $"/domains/{Uri.EscapeDataString(domain)}/settings",
            body,
            cancellationToken);

    /// <inheritdoc />
    public Task<InstanceCallOutcome<AdminDomainSettingsCatalogDto>> GetDomainSettingsCatalogAsync(
        AdminInstanceOptions instance,
        CancellationToken cancellationToken = default) =>
        GetAsync<AdminDomainSettingsCatalogDto>(instance, "/domain-settings/catalog", cancellationToken);

    /// <inheritdoc />
    public Task<InstanceCallOutcome<AdminApiClusterInfoDto>> GetClusterInfoAsync(
        AdminInstanceOptions instance,
        CancellationToken cancellationToken = default) =>
        GetAsync<AdminApiClusterInfoDto>(instance, "/cluster/info", cancellationToken);

    private async Task<InstanceCallOutcome<T>> GetAsync<T>(
        AdminInstanceOptions instance,
        string relativePath,
        CancellationToken cancellationToken)
    {
        return await SendAsync<object, T>(
            instance,
            HttpMethod.Get,
            relativePath,
            body: null,
            cancellationToken).ConfigureAwait(false);
    }

    private Task<InstanceCallOutcome<TResponse>> PostAsync<TRequest, TResponse>(
        AdminInstanceOptions instance,
        string relativePath,
        TRequest body,
        CancellationToken cancellationToken) =>
        SendAsync<TRequest, TResponse>(instance, HttpMethod.Post, relativePath, body, cancellationToken);

    private async Task<InstanceCallOutcome<TResponse>> SendAsync<TRequest, TResponse>(
        AdminInstanceOptions instance,
        HttpMethod method,
        string relativePath,
        TRequest? body,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(instance);
        if (string.IsNullOrWhiteSpace(instance.Id))
            throw new ArgumentException("Instance Id is required.", nameof(instance));
        if (string.IsNullOrWhiteSpace(instance.Url))
            throw new ArgumentException("Instance Url is required.", nameof(instance));

        string baseUrl = instance.Url.TrimEnd('/');
        string prefix = string.IsNullOrWhiteSpace(_options.AdminApiPathPrefix)
            ? "/cache-admin/local"
            : _options.AdminApiPathPrefix.TrimEnd('/');
        string url = baseUrl + prefix + relativePath;

        HttpClient client = _httpClientFactory.CreateClient(HttpClientName);
        using HttpRequestMessage request = new(method, url);
        if (!string.IsNullOrEmpty(_options.ApiKey))
            request.Headers.TryAddWithoutValidation("X-CacheOrchestrator-Admin-Key", _options.ApiKey);

        if (body is not null && method != HttpMethod.Get)
            request.Content = JsonContent.Create(body, options: JsonOptions);

        var sw = Stopwatch.StartNew();
        try
        {
            using HttpResponseMessage response = await client
                .SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                .ConfigureAwait(false);

            string raw = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            sw.Stop();
            if (!response.IsSuccessStatusCode)
            {
                if ((int)response.StatusCode == StatusCodes.Status503ServiceUnavailable
                    && typeof(TResponse) == typeof(AdminDomainMutationResultDto)
                    && TryReadAppliedSettings(raw) is { } applied)
                {
                    return new InstanceCallOutcome<TResponse>
                    {
                        InstanceId = instance.Id,
                        StatusCode = StatusCodes.Status503ServiceUnavailable,
                        Succeeded = false,
                        LocalApplied = true,
                        Value = (TResponse)(object)applied,
                        Error = "Settings applied locally. Invalidation incomplete. " + string.Join(", ", applied.LocalInvalidationErrors),
                        PeerFailures = applied.ClusterPublish?.Failures
                            .Where(p => p is not null && !string.IsNullOrWhiteSpace(p.PeerId))
                            .Select(p => new AdminApiPeerFailureDto { PeerId = p.PeerId, Error = p.Error }).ToArray() ?? [],
                        LatencyMs = sw.Elapsed.TotalMilliseconds
                    };
                }

                if ((int)response.StatusCode == StatusCodes.Status409Conflict
                    && TryParseClusterPublishIncomplete(raw, out AdminApiClusterPublishIncompleteDto? incomplete)
                    && incomplete is not null
                    && incomplete.LocalApplied
                    && incomplete.PeerFailures is { Count: > 0 })
                {
                    return new InstanceCallOutcome<TResponse>
                    {
                        InstanceId = instance.Id,
                        Succeeded = false,
                        StatusCode = StatusCodes.Status409Conflict,
                        Error = string.IsNullOrWhiteSpace(incomplete.Error)
                            ? "Cluster publish incomplete."
                            : incomplete.Error.Trim(),
                        LatencyMs = sw.Elapsed.TotalMilliseconds,
                        LocalApplied = true,
                        Value = ReadConflictResult<TResponse>(incomplete.Result, body as AdminInvalidateRequest),
                        PeerFailures = incomplete.PeerFailures
                            .Where(p => p is not null && !string.IsNullOrWhiteSpace(p.PeerId))
                            .ToArray(),
                    };
                }

                return Fail<TResponse>(
                    instance.Id,
                    (int)response.StatusCode,
                    FormatHttpError((int)response.StatusCode, response.ReasonPhrase, raw),
                    sw.Elapsed.TotalMilliseconds);
            }

            if (LooksLikeHtmlOrNonJson(raw, response.Content.Headers.ContentType?.MediaType))
            {
                return Fail<TResponse>(
                    instance.Id,
                    (int)response.StatusCode,
                    "Non-JSON response (often SPA MapFallbackToFile HTML). " +
                    "Endpoint may be missing — enable Admin API and/or map the cluster bus receive endpoints.",
                    sw.Elapsed.TotalMilliseconds);
            }

            TResponse? value;
            try
            {
                if (body is AdminInvalidateRequest invalidation && !string.IsNullOrWhiteSpace(raw))
                {
                    using JsonDocument document = JsonDocument.Parse(raw);
                    value = ReadLocalResult<TResponse>(document.RootElement, invalidation);
                }
                else
                {
                    value = string.IsNullOrWhiteSpace(raw)
                        ? default
                        : JsonSerializer.Deserialize<TResponse>(raw, JsonOptions);
                }
            }
            catch (JsonException ex)
            {
                return Fail<TResponse>(
                    instance.Id,
                    (int)response.StatusCode,
                    "Invalid JSON from instance: " + ex.Message,
                    sw.Elapsed.TotalMilliseconds);
            }

            return new InstanceCallOutcome<TResponse>
            {
                InstanceId = instance.Id,
                Succeeded = true,
                EffectiveFields = body is AdminSettingsPatchRequest && value is AdminDomainMutationResultDto
                    ? ReadEffectiveFields(raw) : null,
                Value = value,
                StatusCode = (int)response.StatusCode,
                LatencyMs = sw.Elapsed.TotalMilliseconds
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            sw.Stop();
            return Fail<TResponse>(instance.Id, null, "Request timed out.", sw.Elapsed.TotalMilliseconds);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            sw.Stop();
            return Fail<TResponse>(instance.Id, null, ex.Message, sw.Elapsed.TotalMilliseconds);
        }
    }

    private static T? ReadConflictResult<T>(JsonElement payload, AdminInvalidateRequest? request)
    {
        if (payload.ValueKind != JsonValueKind.Object)
            return default;
        try
        {
            return ReadLocalResult<T>(payload, request);
        }
        catch (JsonException)
        {
            // Keep the 409 and failed peers even when the local result cannot be confirmed.
            return default;
        }
    }

    private static T? ReadLocalResult<T>(JsonElement payload, AdminInvalidateRequest? request)
    {
        T? value = payload.Deserialize<T>(JsonOptions);
        if (request is not null && value is CacheInvalidationResult result && result.Succeeded)
            ValidateInvalidation(payload, result, ExpectedTarget(request));
        return value;
    }

    private static void ValidateInvalidation(JsonElement payload, CacheInvalidationResult result, (string Scope, HashSet<string> Tags) target)
    {
        // Succeeded is computed by Core. Check the original field before trusting that projection.
        foreach (JsonProperty property in payload.EnumerateObject())
        {
            if (property.Name.Equals("succeeded", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind != JsonValueKind.True)
            {
                throw new JsonException("Invalidation was not confirmed.");
            }
            if (property.Name.Equals("scope", StringComparison.OrdinalIgnoreCase) && result.Scope != target.Scope)
            {
                throw new JsonException("Invalidation target does not match the request.");
            }
            // The description cannot distinguish two tags from one tag containing a comma.
            if (property.Name.Equals("tags", StringComparison.OrdinalIgnoreCase)
                && (property.Value.ValueKind != JsonValueKind.Array || !target.Tags.SetEquals(result.Tags)))
            {
                throw new JsonException("Invalidation tags do not match the request.");
            }
            if (!property.Name.Equals("parts", StringComparison.OrdinalIgnoreCase))
                continue;
            if (property.Value.ValueKind != JsonValueKind.Array || property.Value.GetArrayLength() != result.Parts.Count)
                throw new JsonException("Invalid invalidation parts.");

            int index = 0;
            foreach (JsonElement part in property.Value.EnumerateArray())
            {
                if (result.Parts[index++] is not { Succeeded: true } child)
                    throw new JsonException("Incomplete invalidation part.");
                ValidateInvalidation(part, child, target);
            }
        }
    }

    private static (string Scope, HashSet<string> Tags) ExpectedTarget(AdminInvalidateRequest request)
    {
        string domain = DomainName.Normalize(request.Domain);
        string kind = DomainName.NormalizeEntityKind(request.EntityKind);
        string id = DomainName.NormalizeResourceId(request.EntityId);
        switch ((request.Scope ?? "domain").Trim().ToLowerInvariant())
        {
            case "domain" when domain.Length > 0:
                return (domain, [CacheTags.Domain(domain)]);
            case "entitykind" when domain.Length > 0 && kind.Length > 0:
                return ($"{domain}/{kind}", [CacheTags.EntityKind(domain, kind)]);
            case "entity" when domain.Length > 0 && kind.Length > 0 && id.Length > 0:
                return ($"{domain}/{kind}/{id}", [CacheTags.Entity(domain, kind, id)]);
            case "tags":
                string[] tags = (request.Tags ?? []).Where(t => !string.IsNullOrWhiteSpace(t))
                    .Select(t => t.Trim()).Distinct(StringComparer.Ordinal).ToArray();
                return (string.Join(',', tags), new HashSet<string>(tags, StringComparer.Ordinal));
            default:
                throw new JsonException("Invalid invalidation target.");
        }
    }

    private static HashSet<string> ReadEffectiveFields(string raw)
    {
        using JsonDocument document = JsonDocument.Parse(raw);
        foreach (JsonProperty property in document.RootElement.EnumerateObject())
        {
            if (property.Name.Equals("effective", StringComparison.OrdinalIgnoreCase)
                && property.Value.ValueKind == JsonValueKind.Object)
                return property.Value.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        return [];
    }

    private static InstanceCallOutcome<T> Fail<T>(
        string instanceId,
        int? statusCode,
        string error,
        double latencyMs) =>
        new()
        {
            InstanceId = instanceId,
            Succeeded = false,
            StatusCode = statusCode,
            Error = error,
            LatencyMs = latencyMs
        };

    private static bool LooksLikeHtmlOrNonJson(string raw, string? mediaType)
    {
        if (!string.IsNullOrEmpty(mediaType)
            && mediaType.Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ReadOnlySpan<char> trimmed = raw.AsSpan().TrimStart();
        if (trimmed.IsEmpty)
            return false;

        if (trimmed[0] is '<' or '!')
            return true;

        if (!string.IsNullOrEmpty(mediaType)
            && (mediaType.Contains("html", StringComparison.OrdinalIgnoreCase)
                || mediaType.Contains("text/plain", StringComparison.OrdinalIgnoreCase))
            && trimmed[0] is not '{' and not '[')
        {
            return true;
        }

        return false;
    }

    private static string FormatHttpError(int statusCode, string? reason, string body)
    {
        if (string.IsNullOrWhiteSpace(body))
            return $"HTTP {statusCode} {reason}".Trim();

        string trimmed = body.Trim();
        if (trimmed.StartsWith('<') || trimmed.StartsWith("<!"))
            return $"HTTP {statusCode}: non-JSON body (HTML). Check Admin API path and that the target is not an SPA fallback.";

        if (TryParseClusterPublishIncomplete(trimmed, out AdminApiClusterPublishIncompleteDto? incomplete)
            && incomplete is not null
            && !string.IsNullOrWhiteSpace(incomplete.Error))
        {
            return incomplete.Error.Trim();
        }

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("error", out JsonElement err)
                && err.ValueKind == JsonValueKind.String)
            {
                string? msg = err.GetString();
                if (!string.IsNullOrWhiteSpace(msg))
                    return msg.Trim();
            }
        }
        catch (JsonException)
        {
            // fall through to raw body
        }

        if (trimmed.Length > 280)
            trimmed = trimmed[..280] + "…";
        return trimmed;
    }

    private sealed record IncompleteSettings(bool LocalApplied, AdminDomainMutationResultDto? Result);

    private static AdminDomainMutationResultDto? TryReadAppliedSettings(string raw)
    {
        try
        {
            var body = JsonSerializer.Deserialize<IncompleteSettings>(raw, JsonOptions);
            return body is { LocalApplied: true, Result.LocalInvalidationErrors.Count: > 0 } ? body.Result : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool TryParseClusterPublishIncomplete(
        string raw,
        out AdminApiClusterPublishIncompleteDto? dto)
    {
        dto = null;
        if (string.IsNullOrWhiteSpace(raw))
            return false;
        try
        {
            dto = JsonSerializer.Deserialize<AdminApiClusterPublishIncompleteDto>(raw, JsonOptions);
            return dto is not null
                && (dto.LocalApplied || (dto.PeerFailures is { Count: > 0 }));
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
