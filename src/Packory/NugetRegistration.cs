using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Packory;

public static class NugetRegistration
{
    private const int PageSize = 64;
    private const string LocalPagePrefix = "packory-local/page/";
    private static readonly IComparer<string> VersionOrder = Comparer<string>.Create(CompareVersions);

    public static async Task<JsonObject?> GetIndex(string id, Settings settings, IPackageDatabase db,
        BlobStore blobs, HttpClient client, CancellationToken ct)
    {
        var local = HostedVersions(db, id);
        JsonObject? remote = null;
        if (!settings.IsReservedNuget(id))
        {
            try { remote = await Fetch(id, "index.json", settings, blobs, client, ct); }
            catch (HttpRequestException) when (local.Length > 0) { }
            catch (OperationCanceledException) when (local.Length > 0 && !ct.IsCancellationRequested) { }
            catch (Exception ex) when (local.Length > 0 &&
                ex is JsonException or InvalidDataException or PayloadTooLargeException) { }
        }
        if (local.Length == 0) return remote;
        var origin = RegistrationRoot(settings, id);
        var result = remote ?? new JsonObject
        {
            ["@id"] = origin + "index.json"
        };
        if (result["items"] is not JsonArray pages) result["items"] = pages = new JsonArray();
        var hosted = local.ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = pages.Count - 1; i >= 0; i--)
            if (pages[i] is JsonObject page && page["items"] is JsonArray leaves)
            {
                RemoveHostedLeaves(page, leaves, hosted, origin);
                if (leaves.Count == 0) pages.RemoveAt(i);
            }
        var pageNumber = 0;
        foreach (var versions in local.Chunk(PageSize))
        {
            var url = origin + LocalPagePrefix + pageNumber.ToString(CultureInfo.InvariantCulture) + ".json";
            pages.Insert(pageNumber, Page(url, versions));
            pageNumber++;
        }
        result["count"] = pages.Count;
        return result;
    }

    public static async Task<JsonObject?> GetResource(string id, string suffix, Settings settings, IPackageDatabase db,
        BlobStore blobs, HttpClient client, CancellationToken ct)
    {
        if (suffix.Length > 256) return null;
        if (suffix.StartsWith(LocalPagePrefix, StringComparison.OrdinalIgnoreCase))
        {
            var number = suffix.AsSpan(LocalPagePrefix.Length);
            if (!number.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
                !int.TryParse(number[..^5], NumberStyles.None, CultureInfo.InvariantCulture, out var page))
                return null;
            return await GetLocalPage(id, page, settings, db, blobs, ct);
        }

        var isLeaf = suffix.EndsWith(".json", StringComparison.OrdinalIgnoreCase) && Names.Version(suffix[..^5]);
        if (suffix.StartsWith('/') || suffix.Contains('\\') ||
            suffix.Contains(':') || suffix.Split('/').Any(x => x is "" or "." or "..") ||
            !suffix.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ||
            suffix.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '/' || (isLeaf && c == '+'))))
            return null;
        var version = isLeaf ? suffix[..^5].ToLowerInvariant() : null;
        if (version is not null)
        {
            if (db.PackageOrigin("nuget", id, version) == "hosted")
                return await LocalLeaf(id, version, settings, db, blobs, ct);
        }
        if (settings.IsReservedNuget(id)) return null;
        var remote = await Fetch(id, suffix, settings, blobs, client, ct, version);
        if (remote is null) return null;
        if (version is null && remote["items"] is JsonArray leaves)
            RemoveHostedLeaves(remote, leaves, db.HostedNugetVersions(id).ToHashSet(StringComparer.OrdinalIgnoreCase),
                RegistrationRoot(settings, id));
        return remote;
    }

    private static void ValidateRemoteLeaf(JsonObject leaf, Settings settings, string id, string version)
    {
        var registration = RegistrationRoot(settings, id) + version + ".json";
        var package = settings.Base + $"/nuget/v3/flatcontainer/{id}/{version}/{id}.{version}.nupkg";
        if (!Matches(leaf["@id"], registration) ||
            (leaf.ContainsKey("packageContent") && !Matches(leaf["packageContent"], package)) ||
            (leaf["catalogEntry"] is JsonObject catalog &&
             (!Matches(catalog["id"], id) || !Matches(catalog["version"], version))))
            throw new InvalidDataException("Upstream NuGet registration leaf has a mismatched identity");

        static bool Matches(JsonNode? node, string expected) =>
            node is JsonValue value && value.TryGetValue<string>(out var text) &&
            text is not null && string.Equals(Uri.UnescapeDataString(text), expected, StringComparison.OrdinalIgnoreCase);
    }

    private static void RemoveHostedLeaves(JsonObject page, JsonArray leaves, HashSet<string> hosted, string root)
    {
        if (hosted.Count == 0) return;
        var prior = leaves.Count;
        for (var i = leaves.Count - 1; i >= 0; i--)
        {
            if (leaves[i] is JsonObject leaf && IsHostedLeaf(leaf, hosted, root))
                leaves.RemoveAt(i);
        }
        if (leaves.Count != prior) page["count"] = leaves.Count;
    }

    private static bool IsHostedLeaf(JsonObject leaf, HashSet<string> hosted, string root)
    {
        if (leaf["catalogEntry"] is JsonObject catalog && catalog["version"] is JsonValue version &&
            version.TryGetValue<string>(out var value) && value is not null && hosted.Contains(value)) return true;
        return leaf["@id"] is JsonValue url && url.TryGetValue<string>(out var path) &&
            path is not null && path.Length > root.Length + 5 &&
            path.StartsWith(root, StringComparison.OrdinalIgnoreCase) && path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) &&
            hosted.Contains(Uri.UnescapeDataString(path[root.Length..^5]));
    }

    private static string RegistrationRoot(Settings settings, string id) =>
        settings.Base + "/nuget/v3/registration/" + id + "/";

    private static string[] HostedVersions(IPackageDatabase db, string id) =>
        db.HostedNugetVersions(id).Order(VersionOrder).ToArray();

    private static JsonObject Page(string url, string[] versions) => new()
    {
        ["@id"] = url, ["count"] = versions.Length, ["lower"] = versions[0], ["upper"] = versions[^1]
    };

    private static async Task<JsonObject?> GetLocalPage(string id, int page, Settings settings,
        IPackageDatabase db, BlobStore blobs, CancellationToken ct)
    {
        var offset = (long)page * PageSize;
        var hosted = HostedVersions(db, id);
        if (offset >= hosted.Length) return null;
        var versions = hosted.Skip((int)offset).Take(PageSize).ToArray();
        var url = RegistrationRoot(settings, id) + LocalPagePrefix + page.ToString(CultureInfo.InvariantCulture) + ".json";
        var result = Page(url, versions);
        var items = new JsonArray();
        foreach (var version in versions)
            items.Add(await LocalLeaf(id, version, settings, db, blobs, ct));
        result["items"] = items;
        return result;
    }

    private static Task<JsonObject> LocalLeaf(string id, string version, Settings settings,
        IPackageDatabase db, BlobStore blobs, CancellationToken ct) =>
        NugetRegistrationLeaf.Read(settings.Base + "/nuget/v3/", id, version,
            NuGetEndpoints.NugetKey(id, version), db.GetNugetDigest(id, version), settings, blobs, ct);

    private static int CompareVersions(string left, string right)
    {
        var first = left.Split('+', 2)[0].Split('-', 2);
        var second = right.Split('+', 2)[0].Split('-', 2);
        var firstCore = first[0].Split('.');
        var secondCore = second[0].Split('.');
        var firstNumeric = firstCore.Length <= 4 && firstCore.All(Numeric);
        var secondNumeric = secondCore.Length <= 4 && secondCore.All(Numeric);
        if (!firstNumeric || !secondNumeric)
            return firstNumeric == secondNumeric ? string.CompareOrdinal(left, right) : firstNumeric ? -1 : 1;

        for (var i = 0; i < Math.Max(firstCore.Length, secondCore.Length); i++)
        {
            var comparison = CompareNumber(i < firstCore.Length ? firstCore[i] : "0",
                i < secondCore.Length ? secondCore[i] : "0");
            if (comparison != 0) return comparison;
        }
        if (first.Length != second.Length) return second.Length.CompareTo(first.Length);
        if (first.Length == 2)
        {
            var firstRelease = first[1].Split('.');
            var secondRelease = second[1].Split('.');
            for (var i = 0; i < Math.Min(firstRelease.Length, secondRelease.Length); i++)
            {
                var a = firstRelease[i];
                var b = secondRelease[i];
                var aNumeric = Numeric(a);
                var bNumeric = Numeric(b);
                var comparison = aNumeric && bNumeric ? CompareNumber(a, b) :
                    aNumeric != bNumeric ? (aNumeric ? -1 : 1) : string.CompareOrdinal(a, b);
                if (comparison != 0) return comparison;
            }
            var length = firstRelease.Length.CompareTo(secondRelease.Length);
            if (length != 0) return length;
        }
        return string.CompareOrdinal(left, right);
    }

    private static bool Numeric(string value) => value.Length > 0 && value.All(char.IsAsciiDigit);

    private static int CompareNumber(string left, string right)
    {
        var a = left.AsSpan().TrimStart('0');
        var b = right.AsSpan().TrimStart('0');
        var length = a.Length.CompareTo(b.Length);
        return length == 0 ? a.SequenceCompareTo(b) : length;
    }

    private static async Task<JsonObject?> Fetch(string id, string suffix, Settings settings,
        BlobStore blobs, HttpClient client, CancellationToken ct, string? leafVersion = null)
    {
        var key = $"nuget-registration/{id}/{Names.HashName(suffix)}.json";
        var cached = await blobs.ExistingAsync(key, ct);
        using var deadline = UpstreamDeadline.Start(client, ct);
        try
        {
            var url = settings.NugetRegistrationUrl.TrimEnd('/') + "/" + id + "/" + suffix;
            using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.IsSuccessStatusCode)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
                var bytes = await BlobStore.ReadBoundedAsync(stream, settings.MaxMetadataBytes, deadline.Token);
                var doc = Parse(bytes);
                await blobs.ReplaceAsync(key, new MemoryStream(bytes, false), settings.MaxMetadataBytes, ct);
                return doc;
            }
            else if (response.StatusCode != System.Net.HttpStatusCode.NotFound) response.EnsureSuccessStatusCode();
        }
        catch (HttpRequestException) when (cached is not null) { }
        catch (OperationCanceledException) when (cached is not null && !ct.IsCancellationRequested) { }
        if (cached is null) return null;
        await using var cachedStream = File.OpenRead(cached);
        return Parse(await BlobStore.ReadBoundedAsync(cachedStream, settings.MaxMetadataBytes, ct));

        JsonObject Parse(byte[] bytes)
        {
            if (JsonNode.Parse(bytes) is not JsonObject doc)
                throw new InvalidDataException("Invalid upstream registration");
            Rewrite(doc, settings);
            if (leafVersion is not null)
                ValidateRemoteLeaf(doc, settings, id, leafVersion);
            else if (doc["items"] is not JsonArray)
                throw new InvalidDataException("Invalid upstream registration index or page");
            return doc;
        }
    }

    private static void Rewrite(JsonNode? node, Settings settings)
    {
        if (node is JsonArray array)
        {
            foreach (var child in array) Rewrite(child, settings);
        }
        else if (node is JsonObject obj)
        {
            foreach (var pair in obj.ToList())
            {
                if (pair.Value is JsonValue value && value.TryGetValue<string>(out var original) &&
                    Uri.TryCreate(original, UriKind.Absolute, out var url) && url.Scheme == "https")
                {
                    var registration = new Uri(settings.NugetRegistrationUrl);
                    var flat = new Uri(settings.NugetUpstreamUrl);
                    var registrationPath = registration.AbsolutePath.TrimEnd('/') + "/";
                    var flatPath = flat.AbsolutePath.TrimEnd('/') + "/";
                    if (url.Host == registration.Host && url.AbsolutePath.StartsWith(registrationPath, StringComparison.Ordinal))
                        obj[pair.Key] = settings.Base + "/nuget/v3/registration/" + url.AbsolutePath[registrationPath.Length..] + url.Fragment;
                    else if (url.Host == flat.Host && url.AbsolutePath.StartsWith(flatPath, StringComparison.Ordinal))
                        obj[pair.Key] = settings.Base + "/nuget/v3/flatcontainer/" + url.AbsolutePath[flatPath.Length..];
                }
                else Rewrite(pair.Value, settings);
            }
        }
    }
}
