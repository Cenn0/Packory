using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

namespace Packory;

internal sealed class NugetRegistrationUnavailableException(string message, Exception? inner = null)
    : IOException(message, inner) { }

internal static class NugetRegistrationLeaf
{
    public static async Task<JsonObject> Read(string root, string id, string version, string key,
        NugetDigest? digest, Settings settings, BlobStore blobs, CancellationToken ct, string? description = null)
    {
        if (digest is not { Origin: "hosted" } || !NugetDigest.Valid(digest.Sha512))
            throw new NugetRegistrationUnavailableException("Hosted NuGet package digest unavailable");
        var expected = Convert.FromBase64String(digest.Sha512);
        NuGetEndpoints.Nuspec nuspec;
        try
        {
            if (!await ArtifactDigests.MatchesRemoteAsync(blobs, key, "sha512", expected,
                    digest.Size, settings.MaxArtifactBytes, ct))
                throw new NugetRegistrationUnavailableException("Hosted NuGet package bytes do not match the ledger");
            var path = await blobs.ExistingAsync(key, ct) ??
                throw new NugetRegistrationUnavailableException("Hosted NuGet package bytes unavailable");
            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.Read, 81920, FileOptions.Asynchronous);
            if (file.Length != digest.Size ||
                !CryptographicOperations.FixedTimeEquals(await SHA512.HashDataAsync(file, ct), expected))
                throw new NugetRegistrationUnavailableException("Hosted NuGet package bytes do not match the ledger");
            file.Position = 0;
            nuspec = NuGetEndpoints.ReadNuspec(file);
        }
        catch (Exception ex) when (ex is not NugetRegistrationUnavailableException &&
            ex is IOException or UnauthorizedAccessException or InvalidDataException or XmlException or
                InvalidOperationException or PayloadTooLargeException)
        {
            throw new NugetRegistrationUnavailableException("Hosted NuGet package could not be read", ex);
        }
        if (!string.Equals(nuspec.Id, id, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(nuspec.Version, version, StringComparison.OrdinalIgnoreCase))
            throw new NugetRegistrationUnavailableException("Hosted NuGet package identity does not match the ledger");

        var payload = root + $"flatcontainer/{id}/{version}/{id}.{version}.nupkg";
        return new JsonObject
        {
            ["@id"] = root + $"registration/{id}/{version}.json",
            ["packageContent"] = payload,
            ["catalogEntry"] = new JsonObject
            {
                ["id"] = id, ["version"] = version, ["description"] = description ?? nuspec.Description,
                ["packageContent"] = payload, ["dependencyGroups"] = DependencyGroups(nuspec.Xml)
            }
        };
    }

    private static JsonArray DependencyGroups(byte[] xml)
    {
        using var stream = new MemoryStream(xml);
        using var reader = XmlReader.Create(stream,
            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var doc = XDocument.Load(reader);
        var dependencies = doc.Descendants().FirstOrDefault(x => x.Name.LocalName == "dependencies");
        var groups = new JsonArray();
        if (dependencies is null) return groups;
        var frames = dependencies.Elements().Where(x => x.Name.LocalName == "group").ToList();
        if (frames.Count == 0) frames.Add(dependencies);
        foreach (var frame in frames)
        {
            var items = new JsonArray();
            foreach (var child in frame.Elements().Where(x => x.Name.LocalName == "dependency"))
                items.Add(new JsonObject
                {
                    ["id"] = (string?)child.Attribute("id") ?? "",
                    ["range"] = (string?)child.Attribute("version") ?? ""
                });
            groups.Add(new JsonObject
            {
                ["targetFramework"] = (string?)frame.Attribute("targetFramework") ?? "",
                ["dependencies"] = items
            });
        }
        return groups;
    }
}
