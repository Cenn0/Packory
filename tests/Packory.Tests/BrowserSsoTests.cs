using System.Net;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Packory;
using Xunit;

namespace Packory.Tests;

/// <summary>
/// Synthetic browser-boundary tests. Interactive Keycloak code/PKCE,
/// cryptographic cookie validation and real-browser CSRF need separate E2E.
/// </summary>
public sealed class BrowserSsoTests
{
    private static Settings Enabled() => new()
    {
        OidcAuthority = "https://identity.example.invalid/realms/test",
        OidcAudience = "packory-api",
        OidcClientId = "packory-dashboard",
        OidcClientSecret = "synthetic-client-secret-of-at-least-32-characters",
        AnonymousRead = false,
        RequireOidcNamespaceGrants = true,
        PublicBaseUrl = "https://registry.example.invalid"
    };

    private sealed class CallbackHost(Settings oidc, string dataDirectory) : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["Packory:DataDirectory"] = dataDirectory,
                    ["Packory:PublicBaseUrl"] = oidc.PublicBaseUrl,
                    ["Packory:AnonymousRead"] = "false",
                    ["Packory:OidcAuthority"] = oidc.OidcAuthority,
                    ["Packory:OidcAudience"] = oidc.OidcAudience,
                    ["Packory:OidcClientId"] = oidc.OidcClientId,
                    ["Packory:OidcClientSecret"] = oidc.OidcClientSecret,
                    ["Packory:OidcPostLogoutRedirectEnabled"] = oidc.OidcPostLogoutRedirectEnabled.ToString()
                }));
            return base.CreateHost(builder);
        }
    }

    [Fact]
    public async Task BrowserCallbackWithoutStateReturnsGenericBadRequestWithoutSession()
    {
        var data = Directory.CreateTempSubdirectory("packory-oidc-callback-");
        try
        {
            var oidc = Enabled();
            using var host = new CallbackHost(oidc, data.FullName);
            using var client = host.CreateClient(new WebApplicationFactoryClientOptions
            {
                BaseAddress = new Uri(oidc.PublicBaseUrl!), AllowAutoRedirect = false
            });
            using var incompleteCallback = new FormUrlEncodedContent([]);
            using var rejected = await client.PostAsync("/auth/callback", incompleteCallback);
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
            Assert.True(rejected.Headers.CacheControl?.NoStore);
            Assert.Equal("text/plain", rejected.Content.Headers.ContentType?.MediaType);
            Assert.Contains("start sign-in again", await rejected.Content.ReadAsStringAsync());

            using var session = JsonDocument.Parse(await client.GetStringAsync("/auth/session"));
            Assert.True(session.RootElement.GetProperty("enabled").GetBoolean());
            Assert.False(session.RootElement.GetProperty("authenticated").GetBoolean());
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/packages")).StatusCode);
        }
        finally
        {
            data.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProviderLogoutIdentifiesBrowserClientWithoutRetainingAnIdToken(bool postLogoutRedirect)
    {
        var data = Directory.CreateTempSubdirectory("packory-oidc-logout-");
        try
        {
            var oidc = Enabled();
            oidc.OidcPostLogoutRedirectEnabled = postLogoutRedirect;
            var endSession = oidc.OidcAuthority + "/logout";
            using var host = new CallbackHost(oidc, data.FullName);
            using var configured = host.WithWebHostBuilder(builder => builder.ConfigureTestServices(
                services => services.Configure<OpenIdConnectOptions>(BrowserSso.OidcScheme, options =>
                {
                    var metadata = new OpenIdConnectConfiguration
                    {
                        Issuer = oidc.OidcAuthority,
                        EndSessionEndpoint = endSession
                    };
                    options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(metadata);
                })));
            using var scope = configured.Services.CreateScope();
            var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
            context.Request.Scheme = "https";
            context.Request.Host = new HostString("backend.example.invalid");
            context.Request.Path = "/auth/logout";

            await context.SignOutAsync(BrowserSso.OidcScheme, new AuthenticationProperties { RedirectUri = "/" });

            Assert.Equal(StatusCodes.Status302Found, context.Response.StatusCode);
            var redirect = new Uri(context.Response.Headers.Location.ToString());
            Assert.Equal(endSession, redirect.GetLeftPart(UriPartial.Path));
            var parameters = QueryHelpers.ParseQuery(redirect.Query);
            Assert.True(parameters.TryGetValue("client_id", out var clientId), "Provider logout omitted client_id.");
            Assert.Equal(oidc.OidcClientId, clientId.ToString());
            if (postLogoutRedirect)
                Assert.Equal(oidc.PublicBaseUrl + "/auth/signed-out", parameters["post_logout_redirect_uri"].ToString());
            else
                Assert.False(parameters.ContainsKey("post_logout_redirect_uri"));
            Assert.False(parameters.ContainsKey("id_token_hint"));
            Assert.False(parameters.ContainsKey("client_secret"));
        }
        finally
        {
            data.Delete(recursive: true);
        }
    }

    private static ClaimsPrincipal Principal(params Claim[] claims) =>
        new(new ClaimsIdentity(claims, "validated-id-token"));

    private static DefaultHttpContext ApiSession(params Claim[] claims)
    {
        var context = new DefaultHttpContext();
        context.Request.Path = "/api/admin/operations/status";
        context.Request.Headers["X-Packory-Browser"] = "1";
        context.Items[BrowserSso.BrowserPrincipalKey] = BrowserSso.RestrictIdentity(Principal(claims));
        return context;
    }

    [Fact]
    public void RestrictsValidatedIdentityToExplicitRolesAndGrants()
    {
        var verified = Principal(
            new Claim("sub", "synthetic-user"),
            new Claim("email", "private@example.invalid"),
            new Claim("scope", "packory.admin"),
            new Claim("packory_role", "admin"),
            new Claim("packory_role", "unexpected"),
            new Claim("packory_namespace", "npm:@team/*"),
            new Claim("packory_namespace", "npm:../bad"),
            new Claim("packory_feed", "my-feed:read"),
            new Claim("packory_feed", "bad-feed:admin"));
        var session = BrowserSso.RestrictIdentity(verified);

        Assert.Equal("admin", BrowserSso.Role(session));
        Assert.All(session.Claims, claim => Assert.Contains(claim.Type,
            new[] { "packory_role", "packory_namespace", "packory_feed" }));
        Assert.DoesNotContain(session.Claims, c => c.Value == "synthetic-user" ||
            c.Value == "private@example.invalid" || c.Value == "packory.admin" ||
            c.Value == "unexpected" || c.Value == "npm:../bad" ||
            c.Value == "bad-feed:admin");
        Assert.Contains(session.Claims, c => c.Type == "packory_feed" && c.Value == "my-feed:read");
    }

    [Fact]
    public void ArbitraryCookiePrincipalDoesNotGrantApiOrMcpAccess()
    {
        var ctx = new DefaultHttpContext
        {
            User = Principal(new Claim("packory_role", "admin"),
                new Claim("scope", "packory.admin"))
        };
        ctx.Request.Headers.Cookie = "Packory.Session=fake";
        ctx.Request.Path = "/api/admin/operations/status";
        ctx.Request.Headers["X-Packory-Browser"] = "1";
        Assert.NotNull(Access.RequireAdmin(ctx, Enabled()));
        Assert.NotNull(Access.RequireMcp(ctx, Enabled()));
    }

    [Fact]
    public void ValidatedBrowserSessionGrantsApiButNeverMcpOrValidation()
    {
        var ctx = ApiSession(new Claim("packory_role", "admin"),
            new Claim("packory_feed", "my-feed:read"),
            new Claim("packory_namespace", "npm:@team/*"));
        var settings = Enabled();
        settings.ValidationEnabled = true;
        Assert.Null(Access.RequireAdmin(ctx, settings));
        Assert.Equal("browser-admin", Access.Actor(ctx));
        Assert.NotNull(Access.RequireMcp(ctx, settings));
        Assert.NotNull(Access.RequireGlobalMcp(ctx, settings));
        Assert.False(Access.HasValidationMcpAccess(ctx, settings));
    }

    [Fact]
    public void ReadAndWriteBrowserRolesRemainScoped()
    {
        var settings = Enabled();
        var reader = ApiSession(new Claim("packory_role", "read"),
            new Claim("packory_feed", "team-feed:read"));
        Assert.Null(Access.Require(reader, settings));
        Assert.NotNull(Access.Require(reader, settings, write: true));
        Assert.NotNull(Access.RequireAdmin(reader, settings));
        Assert.Null(Access.RequireFeed(reader, settings, "team-feed"));
        Assert.NotNull(Access.RequireFeed(reader, settings, "other-feed"));
        Assert.NotNull(Access.RequireFeed(reader, settings, "team-feed", publish: true));

        var publisher = ApiSession(new Claim("packory_role", "write"),
            new Claim("packory_namespace", "npm:@team/*"),
            new Claim("packory_feed", "team-feed:publish"));
        Assert.Null(Access.Require(publisher, settings, write: true));
        Assert.Null(Access.RequireNamespace(publisher, settings, "npm", "@team/pkg"));
        Assert.NotNull(Access.RequireNamespace(publisher, settings, "npm", "@other/pkg"));
        Assert.Null(Access.RequireFeed(publisher, settings, "team-feed", publish: true));
        Assert.NotNull(Access.RequireFeed(publisher, settings, "other-feed", publish: true));
        Assert.NotNull(Access.RequireAdmin(publisher, settings));
    }

    [Fact]
    public void WebClientCannotBeEnabledWithoutSecureConfiguration()
    {
        var enabled = Enabled();
        enabled.Validate();
        enabled.OidcClientSecret = null;
        Assert.Throws<InvalidOperationException>(enabled.Validate);

        var insecure = Enabled();
        insecure.PublicBaseUrl = "http://registry.example.invalid";
        Assert.Throws<InvalidOperationException>(insecure.Validate);

        var noIssuer = Enabled();
        noIssuer.OidcAuthority = null;
        noIssuer.OidcAudience = null;
        Assert.Throws<InvalidOperationException>(noIssuer.Validate);

        var wildcardProxy = Enabled();
        wildcardProxy.TrustedProxyIp = "0.0.0.0";
        Assert.Throws<InvalidOperationException>(wildcardProxy.Validate);
        var networkInsteadOfHost = Enabled();
        networkInsteadOfHost.TrustedProxyIp = "192.0.2.0/24";
        Assert.Throws<InvalidOperationException>(networkInsteadOfHost.Validate);
        var exactProxy = Enabled();
        exactProxy.TrustedProxyIp = "192.0.2.10";
        exactProxy.Validate();
    }

    [Fact]
    public void BrowserOptInRejectsNativeAuthorizationHeaders()
    {
        var ctx = ApiSession(new Claim("packory_role", "admin"));
        Assert.True(BrowserSso.WantsBrowser(ctx));
        ctx.Request.Headers.Authorization = "Bearer invalid";
        Assert.False(BrowserSso.WantsBrowser(ctx));
        ctx.Request.Headers.Authorization = "";
        ctx.Request.Path = "/mcp";
        Assert.False(BrowserSso.WantsBrowser(ctx));
        ctx.Request.Path = "/feeds/team-feed/npm/";
        Assert.False(BrowserSso.WantsBrowser(ctx));
        ctx.Request.Method = "POST";
        ctx.Request.Path = "/api/go/modules";
        Assert.False(BrowserSso.WantsBrowser(ctx));
        ctx.Request.Path = "/API/go/modules/";
        Assert.False(BrowserSso.WantsBrowser(ctx));
        var enabled = Enabled(); enabled.BrowserNativePublishEnabled = true;
        ctx.RequestServices = new ServiceCollection().AddSingleton(enabled).BuildServiceProvider();
        ctx.Request.Method = "PUT";
        ctx.Request.Path = "/feeds/team-feed/npm/@team/pkg";
        Assert.True(BrowserSso.WantsBrowser(ctx));
        ctx.Request.Path = "/feeds/team-feed/raw/example/1.0.0";
        Assert.True(BrowserSso.WantsBrowser(ctx));
        ctx.Request.Path = "/v2/feeds/team-feed/charts/blobs/uploads/session";
        Assert.True(BrowserSso.WantsBrowser(ctx));
        ctx.Request.Method = "POST";
        ctx.Request.Path = "/api/go/modules";
        Assert.True(BrowserSso.WantsBrowser(ctx));
        ctx.Request.Path = "/API/go/modules/";
        Assert.True(BrowserSso.WantsBrowser(ctx));
        ctx.Request.Method = "GET";
        Assert.False(BrowserSso.WantsBrowser(ctx));
        ctx.Request.Method = "PUT";
        ctx.Request.Path = "/feeds/team-feed/cargo/index/config.json";
        Assert.False(BrowserSso.WantsBrowser(ctx));
        ctx.Request.Path = "/api/v1/models/stage";
        Assert.True(BrowserSso.WantsBrowser(ctx));
    }

    [Fact]
    public void BrowserGlobalDashboardReadDoesNotGrantNativeMcpAccess()
    {
        var settings = Enabled();
        var reader = ApiSession(new Claim("packory_role", "read"));
        reader.Request.Path = "/api/v1/mcp/servers";
        Assert.Null(Access.RequireDashboardGlobalRead(reader, settings));
        Assert.NotNull(Access.RequireGlobalMcp(reader, settings));

        reader.Request.Path = "/api/v1/skills/example/1.0.0/quality";
        Assert.Null(SkillQualityEndpoints.RequireRead(reader, settings));
        reader.Request.Path = "/mcp";
        Assert.NotNull(Access.RequireDashboardGlobalRead(reader, settings));
        reader.Request.Path = "/v0.1/servers";
        Assert.NotNull(Access.RequireDashboardGlobalRead(reader, settings));
    }

    [Fact]
    public async Task TicketStoreSupportsExplicitRevocationAndExpiry()
    {
        var store = new BrowserTicketStore();
        var props = new AuthenticationProperties
        {
            ExpiresUtc = DateTimeOffset.UtcNow.AddMinutes(10)
        };
        var ticket = new AuthenticationTicket(
            BrowserSso.RestrictIdentity(Principal(new Claim("packory_role", "read"))),
            props, BrowserSso.CookieScheme);
        var key = await store.StoreAsync(ticket);
        Assert.NotNull(await store.RetrieveAsync(key));
        await store.RemoveAsync(key);
        Assert.Null(await store.RetrieveAsync(key));

        var expired = new AuthenticationTicket(ticket.Principal,
            new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddSeconds(-1) },
            BrowserSso.CookieScheme);
        Assert.Null(await store.RetrieveAsync(await store.StoreAsync(expired)));
    }
}
