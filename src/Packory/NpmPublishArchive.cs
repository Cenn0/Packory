using System.Formats.Tar;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Packory;

internal static partial class NpmPublishArchive
{
    internal const long MaxUncompressedBytes = 128L * 1024 * 1024;
    private const int MaxArchiveEntries = 16384;

    [GeneratedRegex("\\A(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)\\.(0|[1-9][0-9]*)(?:-((?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*)(?:\\.(?:0|[1-9][0-9]*|[0-9]*[A-Za-z-][0-9A-Za-z-]*))*))?(?:\\+[0-9A-Za-z-]+(?:\\.[0-9A-Za-z-]+)*)?\\z", RegexOptions.CultureInvariant)]
    private static partial Regex SemverRegex();

    internal static bool ValidVersion(string? version)
    {
        // npm's semver.clean publication identity excludes build metadata.
        if (version is null || version.Length is < 5 or > 128 || version.Contains('+')) return false;
        var match = SemverRegex().Match(version);
        return match.Success && Enumerable.Range(1, 3).All(i =>
            long.TryParse(match.Groups[i].Value, out var part) && part <= 9007199254740991);
    }

    private static string? ArchiveVersion(string? version)
    {
        if (version is null || version.Length > 128) return null;
        var cleaned = version.Trim().TrimStart('v', '=');
        if (!SemverRegex().IsMatch(cleaned)) return null;
        var canonical = cleaned.Split('+', 2)[0];
        return ValidVersion(canonical) ? canonical : null;
    }

    internal static bool UniqueProperties(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Array) return value.EnumerateArray().All(UniqueProperties);
        if (value.ValueKind != JsonValueKind.Object) return true;
        var names = new HashSet<string>(StringComparer.Ordinal);
        return value.EnumerateObject().All(p => names.Add(p.Name) && UniqueProperties(p.Value));
    }

    internal static async Task<JsonObject> ReadManifestAsync(byte[] tarball, string name, string version,
        long maxMetadataBytes, CancellationToken ct)
    {
        using var compressed = new MemoryStream(tarball, writable: false);
        using var gzip = new GZipStream(compressed, CompressionMode.Decompress);
        var expanded = await BlobStore.ReadBoundedAsync(gzip, MaxUncompressedBytes, ct);
        using var tar = new MemoryStream(expanded, writable: false);
        using var reader = new TarReader(tar);
        var paths = new HashSet<string>(StringComparer.Ordinal);
        var buffer = new byte[81920];
        var count = 0;
        JsonObject? manifest = null;
        while (await reader.GetNextEntryAsync(cancellationToken: ct) is { } entry)
        {
            if (++count > MaxArchiveEntries) throw new InvalidDataException("Too many npm archive entries.");
            var path = entry.Name;
            if (!path.StartsWith("package/", StringComparison.Ordinal) || path.Length > 1024 ||
                path.Contains('\\') || path.Contains(':') || path.Contains("//", StringComparison.Ordinal) || path.Any(char.IsControl) ||
                path.Split('/').Any(x => x is "." or "..") || !paths.Add(path.TrimEnd('/')) ||
                entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.Directory))
                throw new InvalidDataException("Unsafe npm archive path or entry type.");
            if (entry.EntryType == TarEntryType.Directory)
            {
                if (entry.Length != 0) throw new InvalidDataException("npm directory has file data.");
                continue;
            }
            if (path.EndsWith('/') || entry.Length < 0 || entry.Length > expanded.LongLength ||
                (entry.Length > 0 && entry.DataStream is null))
                throw new InvalidDataException("Invalid npm archive length.");
            if (path != "package/package.json")
            {
                long consumed = 0;
                if (entry.DataStream is { } content)
                    while (true)
                    {
                        var read = await content.ReadAsync(buffer, ct);
                        if (read == 0) break;
                        consumed += read;
                    }
                if (consumed != entry.Length) throw new InvalidDataException("Truncated npm archive entry.");
                continue;
            }
            if (entry.DataStream is null || entry.Length > maxMetadataBytes)
                throw new InvalidDataException("Invalid npm package manifest.");
            var manifestBytes = await BlobStore.ReadBoundedAsync(entry.DataStream, maxMetadataBytes, ct);
            if (manifestBytes.LongLength != entry.Length) throw new InvalidDataException("Truncated npm package manifest.");
            using var document = JsonDocument.Parse(manifestBytes, new JsonDocumentOptions { MaxDepth = 64 });
            var root = document.RootElement;
            if (!UniqueProperties(root) || root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("name", out var packageName) || packageName.ValueKind != JsonValueKind.String ||
                packageName.GetString() != name ||
                !root.TryGetProperty("version", out var release) || release.ValueKind != JsonValueKind.String ||
                ArchiveVersion(release.GetString()) != version)
                throw new InvalidDataException("npm archive identity differs from publication metadata.");
            manifest = JsonNode.Parse(manifestBytes)!.AsObject();
        }
        return manifest ?? throw new InvalidDataException("npm package manifest is missing.");
    }
}
