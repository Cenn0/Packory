using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Packory;
using Xunit;

namespace Packory.Tests;

public sealed class NugetRegistrationTests
{
    private const string Id = "sample.registry";
    private const string Route = "/nuget/v3/registration/" + Id + "/";

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            Task.FromResult(respond(request));
    }

    private sealed class Host(Func<HttpRequestMessage, HttpResponseMessage> respond, bool reserved = false,
        bool trailingUpstreamSlash = true)
        : WebApplicationFactory<Program>
    {
        private readonly string _root = Path.Combine(Path.GetTempPath(), "packory-nuget-reg-" + Guid.NewGuid().ToString("N"));

        protected override void ConfigureWebHost(IWebHostBuilder builder) => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<Settings>();
            var settings = new Settings
            {
                DataDirectory = _root,
                PublicBaseUrl = "http://localhost:8080",
                AnonymousRead = true,
                ReservedNugetPrefixes = reserved ? [Id] : []
            };
            if (!trailingUpstreamSlash)
            {
                settings.NugetRegistrationUrl = settings.NugetRegistrationUrl.TrimEnd('/');
                settings.NugetUpstreamUrl = settings.NugetUpstreamUrl.TrimEnd('/');
            }
            services.AddSingleton(settings);
            services.DisableBackgroundSkillScanning();
            services.AddHttpClient("upstream").ConfigurePrimaryHttpMessageHandler(() => new Handler(respond));
        });

        public IPackageDatabase Database => Services.GetRequiredService<IPackageDatabase>();
        public BlobStore Blobs => Services.GetRequiredService<BlobStore>();

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
    }

    private static async Task<string> AddPackage(Host host, string version, bool recordDigest = true, string id = Id)
    {
        var metadata = new XElement("metadata", new XElement("id", id), new XElement("version", version),
            new XElement("description", "Published description"), new XElement("dependencies",
                new XElement("dependency", new XAttribute("id", "sample.dependency"), new XAttribute("version", "1.0.0"))));
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        using (var entry = zip.CreateEntry(id + ".nuspec").Open())
            new XDocument(new XElement("package", metadata)).Save(entry);
        var bytes = buffer.ToArray();
        var key = NuGetEndpoints.NugetKey(id, version);
        buffer.Position = 0;
        Assert.True(await host.Blobs.PutAsync(key, buffer, 1024 * 1024, CancellationToken.None));
        if (recordDigest)
            Assert.True(host.Database.PublishNuget(id, version, "Published description", "fixture",
                Convert.ToBase64String(SHA512.HashData(bytes)), bytes.LongLength));
        else
            host.Database.UpsertPackage("nuget", id, version, "Published description", "hosted");
        return Assert.IsType<string>(host.Blobs.Existing(key));
    }

    private static string PagePath(JsonElement page) => new Uri(page.GetProperty("@id").GetString()!).AbsolutePath;

    [Fact]
    public async Task HostedRegistrationIndexRemainsAvailableWithInvalidUpstreamJson()
    {
        using var host = new Host(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("[")
        });
        using var client = host.CreateClient();
        await AddPackage(host, "1.0.0");
        using var index = await client.GetAsync(Route + "index.json");
        Assert.Equal(HttpStatusCode.OK, index.StatusCode);
        using var body = JsonDocument.Parse(await index.Content.ReadAsByteArrayAsync());
        var page = Assert.Single(body.RootElement.GetProperty("items").EnumerateArray());
        using var response = await client.GetAsync(PagePath(page));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectedRemoteLeafDoesNotReplaceValidatedCache(bool trailingUpstreamSlash)
    {
        const string version = "2.0.0";
        const string upstream = "https://api.nuget.org/v3/registration5-gz-semver2/" + Id + "/";
        const string contentRoot = "https://api.nuget.org/v3-flatcontainer/" + Id + "/";
        var responseStatus = HttpStatusCode.OK;
        var returnedVersion = version;
        using var host = new Host(_ => new(responseStatus)
        {
            Content = JsonContent.Create(new Dictionary<string, object>
            {
                ["@id"] = upstream + version + ".json",
                ["catalogEntry"] = "https://api.nuget.org/v3/catalog0/data/" + Id + "." + version + ".json",
                ["packageContent"] = contentRoot + returnedVersion + "/" + Id + "." + returnedVersion + ".nupkg"
            })
        }, trailingUpstreamSlash: trailingUpstreamSlash);
        using var client = host.CreateClient();
        var route = Route + version + ".json";
        using var accepted = await client.GetAsync(route);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);

        returnedVersion = "1.0.0";
        using var rejected = await client.GetAsync(route);
        Assert.Equal(HttpStatusCode.BadGateway, rejected.StatusCode);

        responseStatus = HttpStatusCode.BadGateway;
        using var cached = await client.GetAsync(route);
        Assert.Equal(HttpStatusCode.OK, cached.StatusCode);
        Assert.Equal(await accepted.Content.ReadAsStringAsync(), await cached.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task HostedRegistrationUsesAllExactVersionsInSemanticPages()
    {
        using var host = new Host(_ => throw new InvalidOperationException("Reserved IDs must stay local"), reserved: true);
        using var client = host.CreateClient();
        for (var major = 1; major <= 105; major++) await AddPackage(host, $"{major}.0.0");
        await AddPackage(host, "1.0.0-beta.2");
        await AddPackage(host, "1.0.0-beta.10");
        await AddPackage(host, "1.0.0+build");
        await AddPackage(host, "0.0.1", id: Id + ".other");
        host.Database.UpsertNugetMirror(Id, "0.0.2", "Mirrored registration", Convert.ToBase64String(new byte[64]), 1);

        var index = await client.GetFromJsonAsync<JsonElement>(Route + "index.json");
        var pages = index.GetProperty("items");
        Assert.Equal(2, index.GetProperty("count").GetInt32());
        Assert.Equal(2, pages.GetArrayLength());
        Assert.Equal(64, pages[0].GetProperty("count").GetInt32());
        Assert.Equal(44, pages[1].GetProperty("count").GetInt32());
        Assert.Equal("1.0.0-beta.2", pages[0].GetProperty("lower").GetString());
        Assert.Equal("61.0.0", pages[0].GetProperty("upper").GetString());
        Assert.Equal("62.0.0", pages[1].GetProperty("lower").GetString());
        Assert.Equal("105.0.0", pages[1].GetProperty("upper").GetString());

        var page = await client.GetFromJsonAsync<JsonElement>(PagePath(pages[0]));
        var items = page.GetProperty("items");
        Assert.Equal(64, items.GetArrayLength());
        Assert.Equal("1.0.0-beta.10", items[1].GetProperty("catalogEntry").GetProperty("version").GetString());
        Assert.Equal("1.0.0+build", items[3].GetProperty("catalogEntry").GetProperty("version").GetString());
        var leaf = await client.GetFromJsonAsync<JsonElement>(PagePath(items[3]));
        Assert.Equal("sample.dependency", leaf.GetProperty("catalogEntry").GetProperty("dependencyGroups")[0]
            .GetProperty("dependencies")[0].GetProperty("id").GetString());

        var lastPage = await client.GetFromJsonAsync<JsonElement>(PagePath(pages[1]));
        Assert.Equal(44, lastPage.GetProperty("items").GetArrayLength());
        var newest = await client.GetFromJsonAsync<JsonElement>(Route + "105.0.0.json");
        Assert.Equal("105.0.0", newest.GetProperty("catalogEntry").GetProperty("version").GetString());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("corrupt")]
    [InlineData("legacy")]
    public async Task UnavailableHostedArtifactCannotUseUpstreamMetadata(string state)
    {
        var upstreamCalls = 0;
        using var host = new Host(_ =>
        {
            Interlocked.Increment(ref upstreamCalls);
            return new(HttpStatusCode.NotFound);
        });
        using var client = host.CreateClient();
        var path = await AddPackage(host, "1.0.0", recordDigest: state != "legacy");
        if (state == "missing") File.Delete(path);
        if (state == "corrupt")
        {
            var bytes = await File.ReadAllBytesAsync(path);
            bytes[^1] ^= 0x40;
            await File.WriteAllBytesAsync(path, bytes);
        }

        var index = await client.GetFromJsonAsync<JsonElement>(Route + "index.json");
        var page = Assert.Single(index.GetProperty("items").EnumerateArray());
        Assert.Equal(1, upstreamCalls);
        using var leaf = await client.GetAsync(Route + "1.0.0.json");
        using var localPage = await client.GetAsync(PagePath(page));
        using var absentPage = await client.GetAsync(Route + "packory-local/page/100.json");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, leaf.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, localPage.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, absentPage.StatusCode);
        Assert.Equal(1, upstreamCalls);
    }

    [Fact]
    public async Task MixedRegistrationKeepsUpstreamOnlyVersionsAndPrefersHostedCoordinates()
    {
        const string upstream = "https://api.nuget.org/v3/registration5-gz-semver2/" + Id + "/";
        using var host = new Host(request =>
        {
            var entries = new object[]
            {
                new { catalogEntry = new { version = "1.0.0" } },
                new Dictionary<string, object> { ["@id"] = upstream + "1.0.0.json", ["catalogEntry"] = "fixture-reference" },
                new Dictionary<string, object>
                {
                    ["@id"] = upstream + "2.0.0.json",
                    ["catalogEntry"] = new { id = Id, version = "2.0.0" }
                }
            };
            var page = new Dictionary<string, object>
            {
                ["@id"] = upstream + "page/1.0.0/2.0.0.json", ["count"] = entries.Length, ["items"] = entries
            };
            var suffix = request.RequestUri!.AbsolutePath.Split("/" + Id + "/", StringSplitOptions.None)[1];
            object? content = suffix switch
            {
                "index.json" => new Dictionary<string, object>
                {
                    ["@id"] = upstream + "index.json", ["count"] = 1, ["items"] = new[] { page }
                },
                "page/1.0.0/2.0.0.json" => page,
                "2.0.0.json" => entries[^1],
                "3.0.0.json" => new Dictionary<string, object>
                {
                    ["@id"] = upstream + "3.0.0.json",
                    ["catalogEntry"] = new { id = Id, version = "1.0.0" }
                },
                _ => null
            };
            return content is null ? new(HttpStatusCode.NotFound) :
                new(HttpStatusCode.OK) { Content = JsonContent.Create(content) };
        });
        using var client = host.CreateClient();
        await AddPackage(host, "1.0.0");

        var index = await client.GetFromJsonAsync<JsonElement>(Route + "index.json");
        var pages = index.GetProperty("items");
        Assert.Equal(2, pages.GetArrayLength());
        var remote = Assert.Single(pages[1].GetProperty("items").EnumerateArray());
        Assert.Equal("2.0.0", remote.GetProperty("catalogEntry").GetProperty("version").GetString());
        var remotePage = await client.GetFromJsonAsync<JsonElement>(PagePath(pages[1]));
        Assert.Single(remotePage.GetProperty("items").EnumerateArray());
        var local = await client.GetFromJsonAsync<JsonElement>(Route + "1.0.0.json");
        Assert.Equal("Published description", local.GetProperty("catalogEntry").GetProperty("description").GetString());
        var upstreamLeaf = await client.GetFromJsonAsync<JsonElement>(Route + "2.0.0.json");
        Assert.Equal("2.0.0", upstreamLeaf.GetProperty("catalogEntry").GetProperty("version").GetString());
        using var mismatch = await client.GetAsync(Route + "3.0.0.json");
        Assert.Equal(HttpStatusCode.BadGateway, mismatch.StatusCode);
    }
}
