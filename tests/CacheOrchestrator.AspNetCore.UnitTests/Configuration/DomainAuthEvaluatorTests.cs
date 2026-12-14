using CacheOrchestrator.Configuration;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;
using System.Security.Claims;

namespace CacheOrchestrator.AspNetCore.UnitTests.Configuration;

public class DomainAuthEvaluatorTests
{
    [Theory]
    [InlineData(AuthBypassMode.Never, true, true, false)]
    [InlineData(AuthBypassMode.AuthenticatedIdentityOnly, true, false, true)]
    [InlineData(AuthBypassMode.AuthenticatedIdentityOnly, false, true, false)]
    [InlineData(AuthBypassMode.AuthorizationHeaderOnly, false, true, true)]
    [InlineData(AuthBypassMode.AuthorizationHeaderOnly, true, false, false)]
    [InlineData(AuthBypassMode.AuthenticatedOrAuthorization, true, false, true)]
    [InlineData(AuthBypassMode.AuthenticatedOrAuthorization, false, true, true)]
    [InlineData(AuthBypassMode.AuthenticatedOrAuthorization, false, false, false)]
    public void ShouldBypassForAuth_RespectsMode(
        AuthBypassMode mode,
        bool authenticated,
        bool hasAuthorization,
        bool expectedBypass)
    {
        HttpContext http = CreateHttp(authenticated, hasAuthorization);
        DomainHttpCacheOptions opts = new()
        {
            AuthBypassMode = mode,
            TreatAuthorizationAsAuthSignal = true,
        };

        DomainAuthEvaluator.ShouldBypassForAuth(http, opts).Should().Be(expectedBypass);
    }

    [Fact]
    public void Strict_snapshot_reuses_the_fingerprint_and_keeps_bypass_after_claim_restoration()
    {
        var identity = new ClaimsIdentity([new Claim("tenant", "org"), new Claim("sub", "alice")], "test");
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
        DomainHttpCacheOptions options = new()
        {
            AuthBypassMode = AuthBypassMode.Never,
            RequireAllAuthClaims = true,
            VaryByAuthClaims = ["tenant", "sub"]
        };
        DomainAuthEvaluator.ShouldBypassOutputCache(http, options).Should().BeFalse();
        string key = DomainAuthEvaluator.RequiredVaryKey(http, options);
        DomainAuthEvaluator.ShouldBypassDataCache(http, options).Should().BeFalse();
        DomainAuthEvaluator.RequiredVaryKey(http, options).Should().BeSameAs(key);
        var duplicate = new Claim("tenant", "org", ClaimValueTypes.String, "issuer", "issuer", identity);
        identity.AddClaim(duplicate);
        DomainAuthEvaluator.StrictIdentityChanged(http, options).Should().BeTrue();
        identity.RemoveClaim(duplicate);
        DomainAuthEvaluator.ShouldBypassDataCache(http, options).Should().BeTrue();
        DomainAuthEvaluator.ShouldBypassOutputCache(http, options).Should().BeTrue();
    }

    [Fact]
    public void Strict_claims_reject_ambiguous_values_and_secondary_identities()
    {
        var identity = new ClaimsIdentity([new Claim("sub", "alice")], "test");
        var secondary = new ClaimsIdentity([new Claim("tenant", "one")], "other");
        var http = new DefaultHttpContext { User = new ClaimsPrincipal(new[] { identity, secondary }) };
        DomainHttpCacheOptions options = new()
        {
            AuthBypassMode = AuthBypassMode.Never,
            RequireAllAuthClaims = true,
            VaryByAuthClaims = ["sub", "tenant"]
        };
        DomainAuthEvaluator.ShouldBypassForAuth(http, options).Should().BeTrue();
        Assert.Throws<InvalidOperationException>(() => DomainAuthEvaluator.ResolveAuthenticatedVaryKey(http, options));
        identity.AddClaim(new Claim("tenant", "two"));
        DomainAuthEvaluator.ShouldBypassForAuth(http, options).Should().BeFalse();
        identity.AddClaim(new Claim("tenant", "three"));
        DomainAuthEvaluator.ShouldBypassForAuth(http, options).Should().BeTrue();
    }

    [Fact]
    public void TreatAuthorizationAsAuthSignal_False_IgnoresAuthorizationHeaderForOrMode()
    {
        HttpContext http = CreateHttp(authenticated: false, hasAuthorization: true);
        DomainHttpCacheOptions opts = new()
        {
            AuthBypassMode = AuthBypassMode.AuthenticatedOrAuthorization,
            TreatAuthorizationAsAuthSignal = false,
        };

        DomainAuthEvaluator.ShouldBypassForAuth(http, opts).Should().BeFalse();
        DomainAuthEvaluator.HasAuthSignal(http, opts).Should().BeFalse();
    }

    [Fact]
    public void GetEffectiveAuthBypassMode_ReturnsConfiguredMode()
    {
        DomainHttpCacheOptions opts = new() { AuthBypassMode = AuthBypassMode.Never };

        DomainAuthEvaluator.GetEffectiveAuthBypassMode(opts).Should().Be(AuthBypassMode.Never);
    }

    [Fact]
    public void ResolveAuthenticatedVaryKey_UsesNamePrefix()
    {
        HttpContext http = CreateHttp(authenticated: true, hasAuthorization: false);
        DomainHttpCacheOptions opts = new() { AuthBypassMode = AuthBypassMode.Never };

        DomainAuthEvaluator.ResolveAuthenticatedVaryKey(http, opts).Should().Be("u:user");
    }

    [Fact]
    public void ResolveAuthenticatedVaryKey_UsesSortedClaims()
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("tenant_id", "acme"), new Claim("role", "admin"), new Claim(ClaimTypes.Name, "carol")],
                authenticationType: "test"))
        };
        DomainHttpCacheOptions opts = new()
        {
            AuthBypassMode = AuthBypassMode.Never,
            VaryByAuthClaims = ["tenant_id", "role"],
        };

        DomainAuthEvaluator.ResolveAuthenticatedVaryKey(http, opts)
            .Should().Be("claims2:00000004role00000005admin00000009tenant_id00000004acme");
    }

    [Fact]
    public void ResolveAuthenticatedVaryKey_ClaimValueSeparatorsCannotAliasAnotherUser()
    {
        DomainHttpCacheOptions options = new() { VaryByAuthClaims = ["sub", "tenant_id"] };
        DefaultHttpContext first = new()
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("sub", "user;tenant_id=x"), new Claim("tenant_id", "y")], "test"))
        };
        DefaultHttpContext second = new()
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("sub", "user"), new Claim("tenant_id", "x;tenant_id=y")], "test"))
        };

        string firstKey = DomainAuthEvaluator.ResolveAuthenticatedVaryKey(first, options);
        string secondKey = DomainAuthEvaluator.ResolveAuthenticatedVaryKey(second, options);

        firstKey.Should().NotBe(secondKey);
        DomainHttpCacheOptions reordered = new() { VaryByAuthClaims = ["tenant_id", "sub"] };
        DomainAuthEvaluator.ResolveAuthenticatedVaryKey(first, reordered).Should().Be(firstKey);
    }

    [Fact]
    public void ResolveAuthenticatedVaryKey_HashesAuthorization_AndDoesNotLeakToken()
    {
        HttpContext http = CreateHttp(authenticated: false, hasAuthorization: true);
        DomainHttpCacheOptions opts = new()
        {
            AuthBypassMode = AuthBypassMode.Never,
            AuthVaryIncludeAuthorizationHash = true,
        };

        string key = DomainAuthEvaluator.ResolveAuthenticatedVaryKey(http, opts);
        key.Should().StartWith("ah:");
        key.Should().NotContain("Bearer");
        key.Should().NotContain("token");
        key.Length.Should().Be("ah:".Length + 16);
    }

    [Fact]
    public void ResolveAuthenticatedVaryKey_WhenHashDisabled_ReturnsAuthSentinel()
    {
        HttpContext http = CreateHttp(authenticated: false, hasAuthorization: true);
        DomainHttpCacheOptions opts = new()
        {
            AuthBypassMode = AuthBypassMode.Never,
            AuthVaryIncludeAuthorizationHash = false,
        };

        DomainAuthEvaluator.ResolveAuthenticatedVaryKey(http, opts).Should().Be("auth");
    }

    [Fact]
    public void ResolveAuthenticatedVaryKey_UsesSubWhenNameMissing()
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("sub", "user-42")],
                authenticationType: "test"))
        };
        DomainHttpCacheOptions opts = new() { AuthBypassMode = AuthBypassMode.Never };

        DomainAuthEvaluator.ResolveAuthenticatedVaryKey(http, opts).Should().Be("id:user-42");
    }

    [Fact]
    public void ResolveAuthenticatedVaryKey_UsesNameIdentifierWhenNameAndSubMissing()
    {
        var http = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, "nid-7")],
                authenticationType: "test"))
        };
        DomainHttpCacheOptions opts = new() { AuthBypassMode = AuthBypassMode.Never };

        DomainAuthEvaluator.ResolveAuthenticatedVaryKey(http, opts).Should().Be("id:nid-7");
    }

    [Fact]
    public void ResolveAuthenticatedVaryKey_WhenAnonymous_ReturnsAuthSentinel()
    {
        HttpContext http = CreateHttp(authenticated: false, hasAuthorization: false);
        DomainHttpCacheOptions opts = new() { AuthBypassMode = AuthBypassMode.Never };

        DomainAuthEvaluator.ResolveAuthenticatedVaryKey(http, opts).Should().Be("auth");
    }

    [Fact]
    public void Anonymous_protected_endpoint_and_unidentified_principal_bypass_both_stores()
    {
        var http = new DefaultHttpContext();
        http.SetEndpoint(new Endpoint(null, new EndpointMetadataCollection(
            new Microsoft.AspNetCore.Authorization.AuthorizeAttribute()), "protected"));
        var options = new DomainHttpCacheOptions { AuthBypassMode = AuthBypassMode.Never, VaryOutputCacheByUser = true };
        DomainAuthEvaluator.ShouldBypassOutputCache(http, options).Should().BeTrue();
        DomainAuthEvaluator.ShouldBypassDataCache(http, options).Should().BeTrue();
        http.User = new ClaimsPrincipal(new ClaimsIdentity("cookie"));
        DomainAuthEvaluator.ShouldBypassOutputCache(http, options).Should().BeTrue();
        DomainAuthEvaluator.ShouldBypassDataCache(http, options).Should().BeTrue();
    }

    private static DefaultHttpContext CreateHttp(bool authenticated, bool hasAuthorization)
    {
        var http = new DefaultHttpContext();
        if (authenticated)
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim(ClaimTypes.Name, "user")],
                authenticationType: "test"));
        }

        if (hasAuthorization)
            http.Request.Headers[HeaderNames.Authorization] = "Bearer token";

        return http;
    }
}
