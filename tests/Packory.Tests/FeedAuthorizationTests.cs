using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Packory;
using Xunit;

namespace Packory.Tests;

/// <summary>
/// Feed authorization after JWT authentication. Signature/issuer validation is
/// separately exercised by the signed Keycloak workflow; these tests never
/// claim that a synthetic ClaimsPrincipal is a verified JWT.
/// </summary>
public sealed class FeedAuthorizationTests
{
    private static readonly Settings Oidc = new()
    {
        OidcAuthority = "https://identity.example.invalid/realms/synthetic",
        OidcAudience = "packory", AnonymousRead = true
    };

    private static DefaultHttpContext Principal(string scope, params string[] grants)
    {
        var claims = new List<Claim> { new("scope", scope) };
        claims.AddRange(grants.Select(grant => new Claim("packory_feed", grant)));
        var context = new DefaultHttpContext
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(claims, "synthetic-authenticated-principal"))
        };
        context.Request.Headers.Authorization = "Bearer synthetic-jwt-claims-fixture";
        // Unit-only injection: actual runtime marker is set only after JWT verification.
        Access.RecordValidatedJwt(context, context.User);
        return context;
    }

    private static int? Status(IResult? result) => result is IStatusCodeHttpResult code ? code.StatusCode : null;

    [Fact]
    public void BuildLookupRequiresOptInAndExplicitReadGrantEvenForAdministrators()
    {
        var cfg = new Settings { OidcAuthority = Oidc.OidcAuthority, OidcAudience = Oidc.OidcAudience };
        var caller = Principal("packory.read", "alpha-feed:read");
        Assert.False(Access.CanDiscoverBuilds(caller, cfg, "alpha-feed"));
        cfg.BuildDiscoveryEnabled = true;
        Assert.True(Access.CanDiscoverBuilds(caller, cfg, "alpha-feed"));
        Assert.False(Access.CanDiscoverBuilds(caller, cfg, "beta-feed"));
        Assert.False(Access.CanDiscoverBuilds(Principal("packory.admin packory.read"), cfg, "alpha-feed"));
        Assert.False(Access.CanDiscoverBuilds(Principal("packory.read", "alpha-feed:publish"), cfg, "alpha-feed"));
        Assert.False(Access.CanDiscoverBuilds(Principal("other", "alpha-feed:read"), cfg, "alpha-feed"));
        Assert.False(Access.CanDiscoverBuilds(null, cfg, "alpha-feed"));
        Assert.Throws<InvalidOperationException>(() => new Settings { BuildDiscoveryEnabled = true }.Validate());
        Assert.Equal("manifest-v1-fa9e0ab2b5f0bee59d87d267a1deb9720700d158305a952eed635f0bc8d8f56c",
            ProjectBuildTools.Name("demo", "task-1", new string('a', 40)));
    }

    [Theory]
    [InlineData("nuget")]
    [InlineData("npm")]
    [InlineData("cargo")]
    [InlineData("pypi")]
    [InlineData("oci")]
    [InlineData("maven")]
    [InlineData("go")]
    [InlineData("raw")]
    public void AuthenticatedFeedClaimsRequireExactIdentityAndBothScopeAndPermission(string kind)
    {
        var alpha = kind + "-alpha";
        var beta = kind + "-beta";
        Assert.Null(Access.RequireFeed(Principal("packory.read", alpha + ":read"), Oidc, alpha));
        Assert.Equal(403, Status(Access.RequireFeed(Principal("packory.read", alpha + ":read"), Oidc, beta)));
        Assert.Equal(403, Status(Access.RequireFeed(Principal("packory.read", alpha + ":read"), Oidc, alpha, publish: true)));
        Assert.Equal(403, Status(Access.RequireFeed(Principal("packory.read", alpha + ":publish"), Oidc, alpha, publish: true)));
        Assert.Equal(403, Status(Access.RequireFeed(Principal("packory.write"), Oidc, alpha, publish: true)));
        Assert.Equal(403, Status(Access.RequireFeed(Principal("packory.write", alpha + ":read"), Oidc, alpha, publish: true)));
        Assert.Null(Access.RequireFeed(Principal("packory.write", alpha + ":publish"), Oidc, alpha, publish: true));
        Assert.Null(Access.RequireFeed(Principal("packory.write", alpha + ":publish"), Oidc, alpha));
        Assert.Equal(403, Status(Access.RequireFeed(Principal("packory.read", "*:*", alpha.ToUpperInvariant() + ":read"), Oidc, alpha)));
        Assert.Equal(401, Status(Access.RequireFeed(Principal("unrelated.scope", alpha + ":read"), Oidc, alpha)));
        Assert.Equal(401, Status(Access.RequireFeed(new DefaultHttpContext(), Oidc, alpha)));
        Assert.Null(Access.RequireFeed(Principal("packory.admin"), Oidc, alpha, publish: true));
    }
}
