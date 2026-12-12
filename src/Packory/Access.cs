using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace Packory;

/// <summary>
/// Static token authorization. Audit identities represent credential roles, not individual users.
/// Never store, log, or return submitted tokens.
/// </summary>
public static class Access
{
    private const string ActorKey = "packory.actor";
    private const string RoleKey = "packory.role";
    private const string ManagedNamespaceKey = "packory.managed-namespace";
    private const string ManagedIdKey = "packory.managed-id";
    private const string ValidatedJwtKey = "packory.jwt-bearer-principal";

    private static ClaimsPrincipal? ValidatedBrowser(HttpContext context, Settings settings) =>
        settings.OidcWebEnabled &&
        context.Items.TryGetValue(BrowserSso.BrowserPrincipalKey, out var value) &&
        value is ClaimsPrincipal principal &&
        principal.Identity?.AuthenticationType == BrowserSso.CookieScheme
            ? principal : null;

    private static string? BrowserCredentialRole(HttpContext context, Settings settings) =>
        BrowserSso.Role(ValidatedBrowser(context, settings)) switch
        {
            "admin" => "browser-admin",
            "write" => "browser-write",
            "read" => "browser-read",
            _ => null
        };

    /// <summary>
    /// Called only by JwtBearerEvents.OnTokenValidated after cryptographic
    /// signature, issuer, audience and lifetime verification. A browser cookie
    /// is never an API bearer principal.
    /// </summary>
    public static void RecordValidatedJwt(HttpContext context, ClaimsPrincipal verified)
    {
        if (verified.Identity?.IsAuthenticated == true &&
            context.Request.Headers.Authorization.ToString()
                .StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            context.Items[ValidatedJwtKey] = verified;
    }

    private static ClaimsPrincipal? ValidatedBearer(HttpContext context, Settings settings)
    {
        if (!settings.OidcEnabled ||
            !context.Request.Headers.Authorization.ToString()
                .StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ||
            !context.Items.TryGetValue(ValidatedJwtKey, out var candidate) ||
            candidate is not ClaimsPrincipal verified ||
            verified.Identity?.IsAuthenticated != true)
            return null;
        // Use only claims from the validated JWT, NOT HttpContext.User, which
        // another authentication scheme may replace with a cookie principal.
        return verified;
    }

    public static IResult? Require(HttpContext context, Settings settings, bool write = false)
    {
        if (!write && settings.AnonymousRead) return null;
        var token = ExtractToken(context);
        if (string.IsNullOrEmpty(token) && OidcCredentialRole(context, settings) is null &&
            BrowserCredentialRole(context, settings) is null)
            return Results.Unauthorized();

        var role = (token is null ? null : CredentialRole(token, settings, context)) ??
            OidcCredentialRole(context, settings) ?? BrowserCredentialRole(context, settings);
        if (role is null) return Results.Unauthorized();
        // A grant scoped to one private feed or publish namespace is NOT a
        // global registry read permission. Native private feed routes use
        // RequireFeed instead; unscoped managed readers retain global access.
        // Public legacy routes remain public when AnonymousRead is enabled.
        if (!write && role is ("managed-read" or "managed-write") &&
            context.Items[ManagedNamespaceKey] is string)
            return Results.Json(new { error = "Scoped credentials cannot read global registries" },
                statusCode: StatusCodes.Status403Forbidden);
        if (role is "admin-token" or "write-token" or "oidc-admin" or "oidc-write" or
            "browser-admin" or "browser-write" or "managed-write" ||
            (!write && role is "read-token" or "oidc-read" or "browser-read" or "managed-read"))
        {
            context.Items[RoleKey] = role;
            context.Items[ActorKey] = role.StartsWith("managed-", StringComparison.Ordinal)
                ? "managed-token:" + (context.Items[ManagedIdKey] as string ?? "unknown") : role;
            return null;
        }
        return Results.Json(new { error = "Token lacks required permissions" },
            statusCode: StatusCodes.Status403Forbidden);
    }

    /// <summary>
    /// Global NuGet v3 endpoints use a Basic challenge so native NuGet clients
    /// retry their configured source credentials. The underlying authorization
    /// policy remains identical to Require (including 403 for insufficient grants).
    /// </summary>
    public static IResult? RequireNativeNuget(HttpContext context, Settings settings, bool write = false)
    {
        var denied = Require(context, settings, write);
        if (denied is IStatusCodeHttpResult { StatusCode: StatusCodes.Status401Unauthorized })
            context.Response.Headers.WWWAuthenticate = "Basic realm=\"Packory NuGet\"";
        return denied;
    }

    // Remote MCP must require an authenticated reader even when the public REST catalog is anonymous.
    public static IResult? RequireMcp(HttpContext context, Settings settings)
    {
        var token = ExtractToken(context);
        var role = (token is null ? null : CredentialRole(token, settings, context)) ??
            OidcCredentialRole(context, settings);
        if (role is not ("admin-token" or "write-token" or "read-token" or "managed-write"
            or "managed-read" or "oidc-admin" or "oidc-write" or "oidc-read"))
            return Results.Unauthorized();
        context.Items[RoleKey] = role;
        context.Items[ActorKey] = role.StartsWith("managed-", StringComparison.Ordinal)
            ? "managed-token:" + (context.Items[ManagedIdKey] as string ?? "unknown") : role;
        return null;
    }

    public static bool CanPingPrivateOci(HttpContext context, Settings settings)
    {
        if (RequireMcp(context, settings) is not null) return false;
        var candidates = new List<string>();
        if (context.Items[ManagedNamespaceKey] is string grant && ValidFeedGrant(grant))
            candidates.Add(grant.Split(':')[1]);
        if (ValidatedBearer(context, settings) is { } jwt)
            candidates.AddRange(jwt.FindAll("packory_feed")
                .Select(claim => claim.Value.Split(':')[0]).Where(FeedDefinition.ValidId));
        var db = context.RequestServices.GetRequiredService<IPackageDatabase>();
        return candidates.Any(id => db.Feed(id) is
            { Kind: "oci", Mode: "hosted", Visibility: "private", Enabled: true } &&
            RequireFeed(context, settings, id) is null);
    }

    // A per-feed or package namespace managed token must never become a global
    // Raw catalog reader when the instance disables anonymous reads.
    public static IResult? RequireGlobalRaw(HttpContext context, Settings settings)
    {
        if (Require(context, settings) is { } denied) return denied;
        if (context.Items[RoleKey] is string role &&
            role is "managed-read" or "managed-write" &&
            context.Items[ManagedNamespaceKey] is string)
            return Results.Json(new { error = "Scoped credentials cannot read the global Raw registry" },
                statusCode: StatusCodes.Status403Forbidden);
        return null;
    }

    /// <summary>
    /// Packory MCP exposes the global artifact catalog, not a single hosted
    /// feed. A managed credential restricted to one feed or publishing
    /// namespace must never escape that grant by calling MCP tools.
    /// RequireFeed continues to use RequireMcp so native feed tokens work.
    /// </summary>
    public static IResult? RequireGlobalMcp(HttpContext context, Settings settings)
    {
        if (RequireMcp(context, settings) is { } denied) return denied;
        var role = context.Items[RoleKey] as string;
        if ((role is "managed-read" or "managed-write") &&
            context.Items.TryGetValue(ManagedNamespaceKey, out var scope) &&
            scope is string)
            return Results.Json(new { error = "Scoped credentials cannot read the global MCP catalog" },
                statusCode: StatusCodes.Status403Forbidden);
        return null;
    }

    // Dashboard REST reads may use an explicitly opted-in, CSRF-isolated
    // browser session. Native MCP and registry routes continue to require
    // Bearer/static credentials; a cookie alone never authorizes them.
    public static IResult? RequireDashboardGlobalRead(HttpContext context, Settings settings) =>
        settings.AnonymousRead ? null :
        BrowserSso.WantsBrowser(context)
            ? RequireGlobalRaw(context, settings)
            : RequireGlobalMcp(context, settings);

    internal static bool CanDiscoverBuilds(HttpContext? context, Settings settings, string feedId)
    {
        if (!settings.BuildDiscoveryEnabled || !settings.McpEnabled || context is null ||
            !FeedDefinition.ValidId(feedId) || ValidatedBearer(context, settings) is not { } jwt)
            return false;
        return jwt.FindAll("scope").Concat(jwt.FindAll("scp"))
            .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Contains("packory.read", StringComparer.Ordinal) &&
            jwt.FindAll("packory_feed").Any(c => c.Value == feedId + ":read");
    }

    // Validation is never authorized by static catalog credentials or general packory.read.
    // The authenticated OIDC token must carry both the ordinary MCP entry scope
    // and the additional, dedicated validation scope.
    public static bool HasValidationMcpAccess(HttpContext? context, Settings settings)
    {
        var verified = context is null ? null : ValidatedBearer(context, settings);
        if (!settings.ValidationEnabled || verified is null) return false;
        var scopes = verified.FindAll("scope").Concat(verified.FindAll("scp"))
            .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .ToHashSet(StringComparer.Ordinal);
        return scopes.Contains("packory.validation.read") &&
               (scopes.Contains("packory.read") || scopes.Contains("packory.admin"));
    }

    /// <summary>
    /// A connector caller gets an exact tool capability from a validated OIDC bearer.
    /// The token must already carry packory.read for the /mcp transport gate, plus
    /// packory.connector.call and packory_connector = "connector-id:tool-name".
    /// Static read/write tokens and browser sessions never acquire this capability.
    /// </summary>
    public static bool HasConnectorGrant(HttpContext context, Settings settings,
        string connectorId, string? toolName = null)
    {
        if (!McpConnectorPolicy.ValidId(connectorId) ||
            (toolName is not null && !McpConnectorPolicy.ValidTool(toolName)))
            return false;
        var verified = ValidatedBearer(context, settings);
        if (verified is null) return false;
        var scopes = verified.FindAll("scope").Concat(verified.FindAll("scp"))
            .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .ToHashSet(StringComparer.Ordinal);
        if (!scopes.Contains("packory.read") || !scopes.Contains("packory.connector.call")) return false;
        var prefix = connectorId + ":";
        return verified.FindAll("packory_connector").Take(64)
            .Select(c => c.Value)
            .Any(grant => grant.StartsWith(prefix, StringComparison.Ordinal) &&
                McpConnectorPolicy.ValidTool(grant[prefix.Length..]) &&
                (toolName is null || grant == prefix + toolName));
    }

    // Database capabilities are deliberately separate from remote MCP tool grants.
    // Even an OIDC administrator must explicitly receive the exact database/query grant for MCP.
    public static bool HasDatabaseConnectorGrant(HttpContext context, Settings settings,
        string connectorId, string? queryName = null)
    {
        if (!McpConnectorPolicy.ValidId(connectorId) ||
            (queryName is not null && !DatabaseConnectorPolicy.ValidName(queryName))) return false;
        var verified = ValidatedBearer(context, settings);
        if (verified is null) return false;
        var scopes = verified.FindAll("scope").Concat(verified.FindAll("scp"))
            .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .ToHashSet(StringComparer.Ordinal);
        if (!scopes.Contains("packory.read") || !scopes.Contains("packory.database.read")) return false;
        var prefix = connectorId + ":";
        return verified.FindAll("packory_database").Take(64).Select(c => c.Value)
            .Any(grant => grant.StartsWith(prefix, StringComparison.Ordinal) &&
                DatabaseConnectorPolicy.ValidName(grant[prefix.Length..]) &&
                (queryName is null || grant == prefix + queryName));
    }

    public static IResult? RequireAdmin(HttpContext context, Settings settings)
    {
        if (Require(context, settings, write: true) is { } denied) return denied;
        return Actor(context) is "admin-token" or "oidc-admin" or "browser-admin"
            ? null : Results.Json(new { error = "Administrator credential required" },
                statusCode: StatusCodes.Status403Forbidden);
    }

    public static string Actor(HttpContext context) =>
        context.Items.TryGetValue(ActorKey, out var value) ? value as string ?? "unknown" : "unknown";

    // Used for pre-handler rate limiting: never partition by untrusted token or IP/header value.
    // At most four partitions exist (three known roles plus unauthenticated).
    public static string RateLimitPartition(HttpContext context, Settings settings)
    {
        var token = ExtractToken(context);
        return (token is null ? null : CredentialRole(token, settings, context))
            ?? OidcCredentialRole(context, settings)
            ?? BrowserCredentialRole(context, settings) ?? "unauthenticated";
    }

    private static string? OidcCredentialRole(HttpContext context, Settings settings)
    {
        var verified = ValidatedBearer(context, settings);
        if (verified is null) return null;
        // No blanket access based only on being logged in: require an explicit
        // Packory scope from the verified JWT. Never store subject/email claims.
        var scopes = verified.FindAll("scope").Concat(verified.FindAll("scp"))
            .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .ToHashSet(StringComparer.Ordinal);
        if (scopes.Contains("packory.admin")) return "oidc-admin";
        if (scopes.Contains("packory.write")) return "oidc-write";
        if (scopes.Contains("packory.read")) return "oidc-read";
        return null;
    }

    /// <summary>
    /// Authorization for a specific artifact target, performed after identity verification
    /// and package-name validation, but before writing bytes or mutating metadata.
    /// Only grants from server configuration or validated OIDC identity claims are trusted.
    /// </summary>
    public static IResult? RequireNamespace(HttpContext context, Settings settings, string kind, string name)
    {
        var role = context.Items.TryGetValue(RoleKey, out var value)
            ? value as string ?? Actor(context) : Actor(context);
        if (role is "admin-token" or "oidc-admin" or "browser-admin") return null;
        if (role == "write-token" && settings.WriteNamespaces.Length == 0) return null;
        if (role is "oidc-write" or "browser-write" && !settings.RequireOidcNamespaceGrants) return null;
        IEnumerable<string> grants = role switch
        {
            "write-token" => settings.WriteNamespaces,
            "managed-write" when context.Items[ManagedNamespaceKey] is string grant =>
                new[] { grant },
            "oidc-write" =>
                ValidatedBearer(context, settings)?.FindAll("packory_namespace").Select(x => x.Value)
                    ?? Enumerable.Empty<string>(),
            "browser-write" =>
                ValidatedBrowser(context, settings)?.FindAll("packory_namespace").Select(x => x.Value)
                    ?? Enumerable.Empty<string>(),
            _ => []
        };
        return grants.Any(grant => MatchesNamespace(grant, kind, name))
            ? null : Results.Json(new { error = "Publishing to this namespace is not permitted" },
                statusCode: StatusCodes.Status403Forbidden);
    }

    // Feed grants live in the existing revocable managed-token namespace field
    // but NEVER grant access to legacy/global NuGet publishing. The grant only
    // authorizes the matching private feed and one permission.
    public static bool ValidFeedGrant(string? grant)
    {
        if (grant is null) return false;
        var parts = grant.Split(':');
        return parts.Length == 3 && parts[0] == "feed" &&
            FeedDefinition.ValidId(parts[1]) &&
            parts[2] is "read" or "publish";
    }

    public static IResult? RequireFeed(HttpContext ctx, Settings settings, string feedId,
        bool publish = false)
    {
        if (!FeedDefinition.ValidId(feedId))
            return Results.BadRequest(new { error = "Invalid feed ID" });
        // Unlike generic package reads, private feeds must authenticate
        // even when anonymous catalog reads are configured.
        // Hosted feed routes are also used from the web dashboard, but MCP
        // and native package routes must remain strictly bearer-only.
        var browser = BrowserCredentialRole(ctx, settings);
        var admission = browser is null ? RequireMcp(ctx, settings)
            : Require(ctx, settings, write: publish);
        if (admission is { } denied)
        {
            // NuGet clients need a standards-compliant authentication challenge
            // before retrying a private service-index request with configured
            // Basic credentials. Never echo credentials or relax feed grants.
            ctx.Response.Headers.WWWAuthenticate = "Basic realm=\"Packory private feed\"";
            return denied;
        }
        // Anonymous global reads must not erase a valid browser role when
        // evaluating a specific private hosted feed.
        if (browser is not null)
        {
            ctx.Items[RoleKey] = browser;
            ctx.Items[ActorKey] = browser;
        }
        var role = ctx.Items[RoleKey] as string;
        if (role is "admin-token" or "oidc-admin" or "browser-admin") return null;
        if (role is "managed-read" or "managed-write" &&
            ctx.Items[ManagedNamespaceKey] is string grant && ValidFeedGrant(grant))
        {
            var required = "feed:" + feedId + ":" + (publish ? "publish" : "read");
            if ((!publish || role == "managed-write") &&
                (string.Equals(grant, required, StringComparison.Ordinal) ||
                 (!publish && string.Equals(grant, "feed:" + feedId + ":publish",
                     StringComparison.Ordinal))))
                return null;
        }
        if (role is ("oidc-read" or "oidc-write") &&
            ValidatedBearer(ctx, settings) is { } verified)
        {
            var required = feedId + ":" + (publish ? "publish" : "read");
            if ((!publish || role == "oidc-write") &&
                verified.FindAll("packory_feed").Any(c =>
                    string.Equals(c.Value, required, StringComparison.Ordinal) ||
                    (!publish && string.Equals(c.Value, feedId + ":publish",
                        StringComparison.Ordinal))))
                return null;
        }
        if (role is "browser-read" or "browser-write" &&
            ValidatedBrowser(ctx, settings) is { } session)
        {
            var required = feedId + ":" + (publish ? "publish" : "read");
            if ((!publish || role == "browser-write") &&
                session.FindAll("packory_feed").Any(c =>
                    string.Equals(c.Value, required, StringComparison.Ordinal) ||
                    (!publish && string.Equals(c.Value, feedId + ":publish",
                        StringComparison.Ordinal))))
                return null;
        }
        return Results.Json(new { error = "Feed permission required" },
            statusCode: StatusCodes.Status403Forbidden);
    }

    public static bool ValidNamespaceGrant(string grant)
    {
        var sep = grant.IndexOf(':');
        if (sep <= 0 || sep == grant.Length - 1) return false;
        var kind = grant[..sep];
        if (kind is not ("nuget" or "npm" or "skill" or "cargo" or "pypi" or "oci" or "raw" or "maven" or "go" or "model")) return false;
        var value = grant[(sep + 1)..];
        var wildcard = value.EndsWith('*');
        if (wildcard) value = value[..^1];
        // No traversal, arbitrary regex, whitespace, embedded wildcards or URLs.
        return value.Length is >= 1 and <= 200 &&
               !value.Contains("..", StringComparison.Ordinal) &&
               value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '/' or '@');
    }

    public static bool MatchesNamespace(string grant, string kind, string name)
    {
        if (!ValidNamespaceGrant(grant)) return false;
        var separator = grant.IndexOf(':');
        if (!string.Equals(kind, grant[..separator], StringComparison.Ordinal)) return false;
        var value = grant[(separator + 1)..];
        if (value.EndsWith('*'))
            return name.StartsWith(value[..^1], StringComparison.Ordinal);
        return string.Equals(name, value, StringComparison.Ordinal);
    }

    private static string? CredentialRole(string token, Settings settings, HttpContext? context = null)
    {
        if (Matches(token, settings.AdminToken)) return "admin-token";
        if (Matches(token, settings.WriteToken)) return "write-token";
        if (Matches(token, settings.ReadToken)) return "read-token";
        // Only generated 32-byte hexadecimal tokens can trigger a database lookup.
        // This avoids unbounded DB reads for arbitrary Authorization garbage.
        if (context is null || token.Length != 64 || !token.All(Uri.IsHexDigit)) return null;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
        var record = context.RequestServices?.GetService<IPackageDatabase>()?.FindManagedToken(hash);
        if (record is null ||
            !DateTimeOffset.TryParse(record.ExpiresAt, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.RoundtripKind, out var expires) ||
            expires <= DateTimeOffset.UtcNow) return null;
        if (record.Role is not ("read" or "write")) return null;
        context.Items[ManagedNamespaceKey] = record.Namespace;
        context.Items[ManagedIdKey] = record.Id;
        return record.Role == "write" ? "managed-write" : "managed-read";
    }

    private static string? ExtractToken(HttpContext context)
    {
        var auth = context.Request.Headers.Authorization.ToString();
        if (auth.Length > 8192) return null;
        string? token = auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? auth[7..] : null;
        if (string.IsNullOrWhiteSpace(token) && auth.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            // NuGet.Config may carry a token as the Basic password.
            try
            {
                var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(auth[6..]));
                var delimiter = decoded.IndexOf(':');
                if (delimiter >= 0) token = decoded[(delimiter + 1)..];
            }
            catch (FormatException) { }
        }
        if (string.IsNullOrWhiteSpace(token) && (context.Request.Path.StartsWithSegments("/cargo") || IsPrivateCargoPath(context.Request.Path)) &&
            !string.IsNullOrWhiteSpace(auth) && !auth.Contains(' ') && !auth.Contains('\t'))
            token = auth; // Cargo's registry API uses a bare Authorization token.
        if (string.IsNullOrWhiteSpace(token)) token = context.Request.Headers["X-NuGet-ApiKey"].ToString();
        return !string.IsNullOrWhiteSpace(token) && token.Length <= 8192 ? token : null;
    }

    private static bool IsPrivateCargoPath(PathString path)
    {
        var pieces = (path.Value ?? "").Split('/');
        return pieces.Length >= 4 && pieces[1] == "feeds" &&
            FeedDefinition.ValidId(pieces[2]) && pieces[3] == "cargo";
    }

    private static bool Matches(string provided, string? expected)
    {
        if (expected is null) return false;
        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(provided)),
            SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
    }
}
