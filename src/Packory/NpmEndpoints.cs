using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Packory;

public static class NpmEndpoints
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/npm/-/v1/search", (string? text, int? size, Settings settings, IPackageDatabase db, HttpContext ctx) =>
        {
            if (Access.Require(ctx, settings) is { } denied) return denied;
            var found = db.Search(text ?? "", "npm", Math.Clamp(size ?? 20, 1, 100))
                .Where(e => !settings.DeniesNpm(e.Name)).ToList();
            return Results.Json(new { total = found.Count, objects = found.Select(e => new
            {
                package = new { name = e.Name, version = e.Version, description = e.Description }
            }) });
        });

        app.MapGet("/npm/{**resource}", async (string? resource, Settings settings, IPackageDatabase db, BlobStore blobs,
            IHttpClientFactory clients, ArtifactLocks locks, HttpContext ctx) =>
        {
            if (Access.Require(ctx, settings) is { } denied) return denied;
            if (string.IsNullOrEmpty(resource)) return Results.NotFound();
            var path = Uri.UnescapeDataString(resource).Trim('/');
            if (path.Contains("/-/", StringComparison.Ordinal))
            {
                var parts = path.Split("/-/", 2, StringSplitOptions.None);
                var name = parts[0]; var tail = parts[1];
                if (!Names.Npm(name) || !tail.EndsWith(".tgz", StringComparison.Ordinal) ||
                    !Names.Version(tail[..^4])) return Results.NotFound();
                if (settings.DeniesNpm(name)) return Results.StatusCode(403);
                var version = tail[..^4];
                using var gate = await locks.AcquireAsync("npm", name, version, ctx.RequestAborted);
                var key = NpmKey(name, version);
                var origin = db.PackageOrigin("npm", name, version);
                var recorded = db.GetNpmDigest(name, version);
                if (origin is not (null or "hosted" or "mirror") ||
                    recorded is not null && recorded.Origin != origin)
                    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                if (await blobs.ExistingAsync(key, ctx.RequestAborted) is { } local)
                {
                    if (origin is null)
                        throw new InvalidDataException("Unindexed npm blob requires recovery");
                    var verified = recorded is not null
                        ? await NpmTarballIntegrity.VerifyRecordedAsync(local, origin, recorded, ctx.RequestAborted)
                        : await NpmTarballIntegrity.VerifyAsync(local, origin, name, version,
                            db, blobs, settings, ctx.RequestAborted);
                    if (!verified)
                        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                    return Results.File(local, "application/octet-stream", enableRangeProcessing: true);
                }
                if (origin == "hosted") throw new InvalidDataException("Hosted npm blob is missing");
                if (origin == "mirror" && recorded is null)
                    return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
                if (settings.IsReservedNpm(name)) return Results.NotFound();
                return await CacheMirrorAsync(name, version, key, recorded, settings, db, blobs,
                    clients.CreateClient("upstream"), ctx.RequestAborted);
            }
            // npm can request the full packument or one version's metadata.
            string nameOnly = path;
            string? requestedVersion = null;
            if (!Names.Npm(path))
            {
                var cut = path.LastIndexOf('/');
                if (cut < 0) return Results.NotFound();
                nameOnly = path[..cut]; requestedVersion = path[(cut + 1)..];
                if (!Names.Npm(nameOnly) || !Names.Version(requestedVersion)) return Results.NotFound();
            }
            if (settings.DeniesNpm(nameOnly)) return Results.StatusCode(403);
            var packument = await BuildPackument(nameOnly, settings, db, blobs, clients.CreateClient("upstream"), ctx.RequestAborted);
            if (packument is null) return Results.NotFound();
            if (requestedVersion is not null)
                return packument["versions"]?[requestedVersion] is { } selected ? Results.Json(selected) : Results.NotFound();
            return Results.Json(packument);
        });

        app.MapPut("/npm/{**packageName}", async (string? packageName, Settings settings, IPackageDatabase db,
            BlobStore blobs, ArtifactLocks locks, HttpContext ctx) =>
        {
            if (Access.Require(ctx, settings, write: true) is { } denied) return denied;
            var name = Uri.UnescapeDataString(packageName ?? "");
            if (!Names.Npm(name)) return Results.BadRequest(new { error = "Invalid npm package name" });
            if (settings.DeniesNpm(name)) return Results.StatusCode(403);
            if (Access.RequireNamespace(ctx, settings, "npm", name) is { } forbidden) return forbidden;
            var data = await BlobStore.ReadBoundedAsync(ctx.Request.Body, settings.MaxArtifactBytes * 2, ctx.RequestAborted);
            JsonObject publish;
            try
            {
                using var document = JsonDocument.Parse(data, new JsonDocumentOptions { MaxDepth = 64 });
                if (!NpmPublishArchive.UniqueProperties(document.RootElement) ||
                    JsonNode.Parse(data) is not JsonObject root)
                    return Results.BadRequest(new { error = "Invalid or ambiguous npm publish document" });
                publish = root;
            }
            catch (JsonException) { return Results.BadRequest(new { error = "Invalid JSON" }); }
            if (publish["name"]?.ToString() != name || publish["versions"] is not JsonObject versions ||
                versions.Count != 1 || publish["_attachments"] is not JsonObject attachments || attachments.Count != 1)
                return Results.BadRequest(new { error = "Expected one version, one attachment, and matching package name" });
            var (version, value) = versions.First();
            if (!NpmPublishArchive.ValidVersion(version) || value is not JsonObject manifest ||
                manifest["name"]?.ToString() != name || manifest["version"]?.ToString() != version)
                return Results.BadRequest(new { error = "Invalid package manifest" });
            using var gate = await locks.AcquireAsync("npm", name, version, ctx.RequestAborted);
            var key = NpmKey(name, version);
            if (db.HasPackage("npm", name, version) || db.GetNpmDigest(name, version) is not null ||
                await blobs.ContainsAsync(key, ctx.RequestAborted))
                return Results.Conflict(new { error = "Version already exists" });
            var attachment = attachments.First().Value as JsonObject;
            if (attachment?["data"] is not JsonValue dataValue ||
                !dataValue.TryGetValue<string>(out var encoded)) return Results.BadRequest();
            if (encoded.Length > (settings.MaxArtifactBytes + 2) / 3 * 4)
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            byte[] tarball;
            try { tarball = Convert.FromBase64String(encoded); }
            catch (FormatException) { return Results.BadRequest(new { error = "Invalid base64 attachment" }); }
            if (tarball.LongLength > settings.MaxArtifactBytes)
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            if (attachment.ContainsKey("length") &&
                (attachment["length"] is not JsonValue length || !length.TryGetValue<long>(out var declaredLength) ||
                 declaredLength != tarball.LongLength))
                return Results.BadRequest(new { error = "npm attachment length mismatch" });
            try { await NpmPublishArchive.ReadManifestAsync(tarball, name, version, settings.MaxMetadataBytes, ctx.RequestAborted); }
            catch (PayloadTooLargeException) { return Results.StatusCode(StatusCodes.Status413PayloadTooLarge); }
            catch (Exception error) when (error is InvalidDataException or IOException or JsonException or ArgumentException)
            { return Results.BadRequest(new { error = "Invalid npm archive or package identity" }); }
            var tags = new Dictionary<string, string>(StringComparer.Ordinal);
            if (publish["dist-tags"] is JsonObject distTags)
                foreach (var tag in distTags)
                {
                    if (tag.Key.Length is < 1 or > 64 || !tag.Key.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.'))
                        return Results.BadRequest(new { error = "Invalid dist tag" });
                    if (tag.Value?.ToString() == version) tags[tag.Key] = version;
                }
            var sha512 = Convert.ToBase64String(SHA512.HashData(tarball));
            manifest["dist"] = new JsonObject
            {
                ["tarball"] = TarballUrl(settings, name, version),
                ["shasum"] = Convert.ToHexStringLower(SHA1.HashData(tarball)),
                ["integrity"] = "sha512-" + sha512
            };
            var description = manifest["description"]?.ToString() ?? "";
            db.BeginPublication(key, "npm", name, version);
            using var content = new MemoryStream(tarball, writable: false);
            if (!await blobs.PutAsync(key, content, settings.MaxArtifactBytes, ctx.RequestAborted))
                return Results.Conflict();
            if (!db.PutNpmVersion(name, version, manifest.ToJsonString(), description[..Math.Min(description.Length, 2000)],
                    tags, Access.Actor(ctx), sha512, tarball.LongLength))
                return Results.Conflict();
            db.CompletePublication(key);
            return Results.Json(new { ok = true, id = name, version }, statusCode: StatusCodes.Status201Created);
        }).RequireRateLimiting("publish");
    }

    public static string NpmKey(string name, string version) => $"npm/{Names.HashName(name)}/{version}.tgz";

    internal static string MetadataKey(string name) => $"npm-metadata/{Names.HashName(name)}.json";

    public static string TarballUrl(Settings settings, string name, string version) =>
        settings.Base + "/npm/" + Names.EscapedNpm(name) + "/-/" + version + ".tgz";

    private static async Task<IResult> CacheMirrorAsync(string name, string version, string key,
        NpmDigest? recorded, Settings settings, IPackageDatabase db, BlobStore blobs, HttpClient http, CancellationToken ct)
    {
        var raw = await FetchMetadata(name, settings, blobs, http, ct);
        if (raw is null) return Results.NotFound();
        var json = JsonNode.Parse(raw) as JsonObject;
        if (json?["versions"] is not JsonObject versions || versions[version] is not JsonObject manifest ||
            manifest["name"]?.ToString() != name || manifest["version"]?.ToString() != version ||
            manifest["dist"] is not JsonObject dist || dist["tarball"] is not JsonValue tarballValue ||
            !tarballValue.TryGetValue<string>(out var tarball))
            return Results.NotFound();
        var expected = NpmTarballIntegrity.ParseExpected(Encoding.UTF8.GetString(raw), name, version, packument: true);
        if (expected is null) return Results.StatusCode(StatusCodes.Status502BadGateway);
        if (!Uri.TryCreate(tarball, UriKind.Absolute, out var uri) || uri.Scheme != "https" ||
            uri.Host != new Uri(settings.NpmUpstreamUrl).Host || uri.Port != 443 ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Fragment))
            return Results.StatusCode(StatusCodes.Status502BadGateway);

        using var deadline = UpstreamDeadline.Start(http, ct);
        using var response = await http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (response.StatusCode == HttpStatusCode.NotFound) return Results.NotFound();
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > settings.MaxArtifactBytes)
            throw new PayloadTooLargeException();
        await using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
        var bytes = await BlobStore.ReadBoundedAsync(body, settings.MaxArtifactBytes, deadline.Token);
        var digest = SHA512.HashData(bytes);
        var sha512 = Convert.ToBase64String(digest);
        if (bytes.Length == 0 || !Matches(expected, bytes, digest) ||
            recorded is not null && (recorded.Sha512 != sha512 || recorded.Size != bytes.LongLength))
            return Results.StatusCode(StatusCodes.Status502BadGateway);

        if (db.FindQuarantine(key) is { Completed: false })
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        db.BeginPublication(key, "npm-mirror", name, version);
        using var package = new MemoryStream(bytes, writable: false);
        if (!await blobs.PutAsync(key, package, settings.MaxArtifactBytes, ct))
            throw new InvalidDataException("npm cache blob was concurrently replaced");
        var description = manifest["description"]?.ToString() ?? json?["description"]?.ToString() ?? "";
        if (!db.UpsertNpmMirror(name, version, description[..Math.Min(description.Length, 2000)], sha512, bytes.LongLength))
            throw new InvalidDataException("npm cache bytes conflict with recorded package identity");
        var local = await blobs.ExistingAsync(key, ct) ?? throw new InvalidDataException("npm cache blob is missing");
        db.CompletePublication(key);
        return Results.File(local, "application/octet-stream", enableRangeProcessing: true);
    }

    private static bool Matches(NpmTarballIntegrity.ExpectedDigest expected, byte[] tarball, byte[] sha512) =>
        CryptographicOperations.FixedTimeEquals(expected.Bytes,
            expected.Algorithm == "sha512" ? sha512 : SHA1.HashData(tarball));

    public static async Task<byte[]?> FetchMetadata(string name, Settings settings, BlobStore blobs, HttpClient http,
        CancellationToken ct)
    {
        if (settings.IsReservedNpm(name)) return null;
        var key = MetadataKey(name);
        var cached = await blobs.ExistingAsync(key, ct);
        var url = settings.NpmUpstreamUrl.TrimEnd('/') + "/" + Names.EscapedNpm(name);
        using var deadline = UpstreamDeadline.Start(http, ct);
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode == HttpStatusCode.NotFound) return cached is not null ? await File.ReadAllBytesAsync(cached, ct) : null;
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is { } length && length > settings.MaxMetadataBytes)
                throw new PayloadTooLargeException();
            await using var input = await response.Content.ReadAsStreamAsync(deadline.Token);
            var bytes = await BlobStore.ReadBoundedAsync(input, settings.MaxMetadataBytes, deadline.Token);
            // Validate the received document before making it part of the offline cache.
            if (JsonNode.Parse(bytes) is not JsonObject) throw new InvalidDataException("Invalid upstream npm metadata");
            await blobs.ReplaceAsync(key, new MemoryStream(bytes, false), settings.MaxMetadataBytes, ct);
            return bytes;
        }
        catch (HttpRequestException) when (cached is not null) { return await File.ReadAllBytesAsync(cached, ct); }
        catch (OperationCanceledException) when (cached is not null && !ct.IsCancellationRequested) { return await File.ReadAllBytesAsync(cached, ct); }
    }

    public static async Task<JsonObject?> BuildPackument(string name, Settings settings, IPackageDatabase db, BlobStore blobs, HttpClient http, CancellationToken ct)
    {
        var hosted = db.NpmHosted(name);
        byte[]? remote;
        try { remote = await FetchMetadata(name, settings, blobs, http, ct); }
        catch (HttpRequestException) when (hosted.Versions.Count > 0) { remote = null; }
        catch (OperationCanceledException) when (hosted.Versions.Count > 0 && !ct.IsCancellationRequested) { remote = null; }
        var doc = remote is null ? null : JsonNode.Parse(remote) as JsonObject;
        if (doc is null && hosted.Versions.Count == 0) return null;
        doc ??= new JsonObject { ["name"] = name, ["versions"] = new JsonObject(), ["dist-tags"] = new JsonObject() };
        if (doc["versions"] is not JsonObject versions) doc["versions"] = versions = new JsonObject();
        if (doc["dist-tags"] is not JsonObject tags) doc["dist-tags"] = tags = new JsonObject();
        foreach (var (version, json) in hosted.Versions) versions[version] = JsonNode.Parse(json);
        foreach (var (tag, version) in hosted.Tags) tags[tag] = version;
        var recorded = db.NpmDigests(name);
        // Rewrite all download URLs to Packory; clients must never bypass the artifact cache.
        foreach (var (version, node) in versions)
        {
            if (!Names.Version(version) || node is not JsonObject manifest) continue;
            if (manifest["dist"] is not JsonObject dist) manifest["dist"] = dist = new JsonObject();
            dist["tarball"] = TarballUrl(settings, name, version);
            if (!recorded.TryGetValue(version, out var digest)) continue;
            var origin = hosted.Versions.ContainsKey(version) ? "hosted" : "mirror";
            if (digest.Origin != origin || digest.Size <= 0 || NpmTarballIntegrity.DecodeSha512(digest.Sha512) is null)
                throw new InvalidDataException("Invalid recorded npm package identity");
            var integrity = "sha512-" + digest.Sha512;
            if (dist["integrity"] is not JsonValue claim || !claim.TryGetValue<string>(out var upstream) ||
                upstream != integrity)
            {
                dist.Remove("shasum");
                dist.Remove("signatures");
                dist.Remove("attestations");
                dist["integrity"] = integrity;
            }
        }
        return doc;
    }
}
