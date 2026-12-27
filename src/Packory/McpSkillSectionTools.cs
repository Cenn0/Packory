using System.ComponentModel;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Packory;

[McpServerToolType]
public sealed class McpSkillSectionTools
{
    private const int CatalogWindowSize = 64;
    private const long CatalogWindowBytes = 16L * 1024 * 1024;
    private const int MaxMarkdownProbeBytes = 2 * 1024 * 1024;
    private const int MaxWindowMatches = 512;
    private const int MaxMatches = 12;
    private const int MaxMarkdownFiles = 16;
    private const int MaxTitleChars = 160;
    private const int MaxReadChars = 4096;
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public sealed record SectionReference(
        [property: JsonPropertyName("uri")] string Uri,
        [property: JsonPropertyName("archiveSha256")] string ArchiveSha256,
        [property: JsonPropertyName("startLine")] int StartLine,
        [property: JsonPropertyName("heading")] string Heading);

    [McpServerTool(Name = "find_skill_sections", ReadOnly = true)]
    [Description("Search Markdown sections in approved global Skills. Returns references without body text. " +
        "Supply both name and version to narrow the search to one Skill. Follow nextCursor with the same query.")]
    public static object FindSkillSections(string query, IPackageDatabase db, BlobStore blobs,
        SkillSecurityStore security, Settings settings, McpSkillRankedWindows windows,
        CancellationToken cancellationToken, string? name = null, string? version = null, string? cursor = null)
    {
        if (query is null || query.Length is < 1 or > 160 || query.Any(char.IsControl) ||
            (name is null) != (version is null) ||
            (name is not null && (!Names.Skill(name) || !Names.Version(version!) || cursor is not null)))
            throw Invalid("Invalid section query or Skill filter.");

        var terms = Regex.Matches(query, @"[\p{L}\p{N}]+")
            .Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (terms.Length is < 1 or > 16)
            throw Invalid("Expected between one and sixteen search terms.");

        var scope = "skill-sections/2:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(query)));
        var after = McpSkillCursor.Decode(cursor, scope);
        RequireApprovalPolicy(settings);

        if (name is not null)
        {
            var snapshot = PackoryMcpCatalog.Get(name, version!, db, blobs, security, settings);
            McpSkillRankedWindows.Hit[] results = snapshot is null ? [] : Rank(FindMatches(snapshot)).Take(MaxMatches + 1).ToArray();
            if (snapshot is not null && !StillApproved(name, version!, snapshot.ArchiveSha256, security))
                results = [];
            return new
            {
                items = results.Take(MaxMatches).Select(hit => hit.Reference).ToArray(),
                truncated = results.Length > MaxMatches,
                nextCursor = (string?)null
            };
        }

        string? windowId = null;
        var index = 0;
        McpSkillRankedWindows.Window? window = null;
        (string Name, string Version)? lastArchive = null;
        if (after is { } marker)
        {
            if (marker.First.Length != 32 || marker.First.Any(c => !char.IsAsciiHexDigitLower(c)) ||
                !int.TryParse(marker.Second, NumberStyles.None, CultureInfo.InvariantCulture, out index) ||
                !windows.TryRead(marker.First, scope, out window) || index < 0 || index > window!.Hits.Length)
                throw McpSkillCursor.Invalid();
            windowId = marker.First;
            if (index == window.Hits.Length)
            {
                lastArchive = window.NextArchive ?? throw McpSkillCursor.Invalid();
                window = null;
                windowId = null;
                index = 0;
            }
        }

        var cachedWindow = window is not null;
        using var revalidationSlot = cachedWindow ? windows.Enter(cancellationToken) : null;
        long revalidationBytes = 0;
        window ??= BuildWindow(lastArchive);
        var pageItems = new List<SectionReference>(MaxMatches);
        var approvals = new Dictionary<(string Name, string Version, string Digest), bool>();
        while (index < window.Hits.Length && pageItems.Count < MaxMatches &&
            revalidationBytes < CatalogWindowBytes && (!cachedWindow || approvals.Count < MaxMatches))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var hit = window.Hits[index++];
            var identity = (hit.Name, hit.Version, Digest: hit.Reference.ArchiveSha256);
            if (!approvals.TryGetValue(identity, out var current))
            {
                current = true;
                if (cachedWindow)
                {
                    var bytes = security.Readable(identity.Name, identity.Version, approvalEnforced: true) is not null
                        ? SkillEndpoints.ReadVerifiedPublishedBytes(identity.Name, identity.Version, blobs, security, settings)
                        : null;
                    revalidationBytes += bytes?.LongLength ?? MaxMarkdownProbeBytes;
                    current = bytes is not null;
                }
                current = current && StillApproved(identity.Name, identity.Version, identity.Digest, security);
                approvals.Add(identity, current);
            }
            if (current) pageItems.Add(hit.Reference);
        }

        string? nextCursor = null;
        if (index < window.Hits.Length || window.NextArchive is not null)
        {
            windowId ??= windows.Remember(scope, window);
            nextCursor = McpSkillCursor.Encode(scope, windowId, index.ToString(CultureInfo.InvariantCulture));
        }

        return new { items = pageItems, truncated = window.Truncated, nextCursor };

        McpSkillRankedWindows.Window BuildWindow((string Name, string Version)? previous)
        {
            using var slot = windows.Enter(cancellationToken);
            var candidates = security.ReadablePage(previous?.Name, previous?.Version, CatalogWindowSize + 1,
                approvalEnforced: true);
            McpSkillRankedWindows.Hit[] kept = [];
            long bytes = 0;
            var examined = 0;
            foreach (var skill in candidates.Take(CatalogWindowSize))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var snapshot = PackoryMcpCatalog.Get(skill.Name, skill.Version, db, blobs, security, settings);
                bytes += snapshot?.Files.Sum(file => (long)file.Bytes.Length) ?? MaxMarkdownProbeBytes;
                if (snapshot is not null)
                    kept = Rank(kept.Concat(FindMatches(snapshot))).Take(MaxWindowMatches + 1).ToArray();
                examined++;
                if (bytes >= CatalogWindowBytes) break;
            }

            var next = examined < candidates.Count
                ? (candidates[examined - 1].Name, candidates[examined - 1].Version)
                : ((string, string)?)null;
            return new(kept.Take(MaxWindowMatches).ToArray(), next, kept.Length > MaxWindowMatches);
        }

        IEnumerable<McpSkillRankedWindows.Hit> FindMatches(PackoryMcpCatalog.SkillSnapshot snapshot)
        {
            foreach (var file in MarkdownFiles(snapshot))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var markdown = Decode(file.Bytes);
                if (markdown is null) continue;
                foreach (var section in SkillMarkdownSections.Index(markdown))
                {
                    if (section.Heading.Length == 0) continue;
                    var score = Score(terms, section.Heading, file.Path, markdown.AsSpan(section.Start, section.End - section.Start));
                    if (score == 0) continue;
                    var title = section.Heading[..CharacterBoundary(section.Heading, MaxTitleChars)];
                    yield return new(snapshot.Name, snapshot.Version, new(
                        PackoryMcpCatalog.UriFor(snapshot.Version, snapshot.Name, file.Path),
                        snapshot.ArchiveSha256, section.Line, title), score);
                }
            }
        }
    }

    [McpServerTool(Name = "read_skill_section", ReadOnly = true)]
    [Description("Read one approved Markdown section using the URI, archive SHA-256 and startLine from " +
        "find_skill_sections. Continue an oversized section with nextOffset. Approval is checked on every read.")]
    public static object ReadSkillSection(string uri, string archiveSha256, int startLine,
        IPackageDatabase db, BlobStore blobs, SkillSecurityStore security, Settings settings,
        CancellationToken cancellationToken, int offset = 0)
    {
        if (!PackoryMcpCatalog.TryParseResourceUri(uri, out var version, out var name, out var path) ||
            uri != PackoryMcpCatalog.UriFor(version, name, path) ||
            !path.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ||
            !ArtifactDigests.ValidSha256(archiveSha256) || startLine < 1 || offset < 0)
            throw Invalid("Invalid section reference.");

        RequireApprovalPolicy(settings);
        cancellationToken.ThrowIfCancellationRequested();
        var snapshot = PackoryMcpCatalog.Get(name, version, db, blobs, security, settings);
        if (snapshot is null || !string.Equals(snapshot.ArchiveSha256, archiveSha256, StringComparison.Ordinal))
            return Unavailable();

        var file = MarkdownFiles(snapshot).FirstOrDefault(candidate => candidate.Path == path);
        var markdown = file is null ? null : Decode(file.Bytes);
        var section = markdown is null ? null : SkillMarkdownSections.Index(markdown)
            .FirstOrDefault(candidate => candidate.Line == startLine && candidate.Heading.Length > 0);
        cancellationToken.ThrowIfCancellationRequested();
        if (markdown is null || section is null ||
            !StillApproved(name, version, snapshot.ArchiveSha256, security))
            return Unavailable();

        var length = section.End - section.Start;
        if (offset >= length || char.IsLowSurrogate(markdown[section.Start + offset]))
            throw Invalid("Invalid section continuation offset.");

        var start = section.Start + offset;
        var end = CharacterBoundary(markdown, Math.Min(start + MaxReadChars, section.End));
        return new
        {
            status = "available",
            text = markdown[start..end],
            nextOffset = end < section.End ? (int?)(end - section.Start) : null
        };
    }

    private static bool StillApproved(string name, string version, string digest, SkillSecurityStore security) =>
        security.Get(name, version) is { State: "APPROVED" } revision && revision.Sha256 == digest;

    private static IEnumerable<PackoryMcpCatalog.SkillFile> MarkdownFiles(PackoryMcpCatalog.SkillSnapshot snapshot)
    {
        long bytes = 0;
        var count = 0;
        foreach (var file in snapshot.Files
            .Where(file => file.Path.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            .OrderBy(file => file.Path != "SKILL.md").ThenBy(file => file.Path, StringComparer.Ordinal))
        {
            if (file.Bytes.Length > SkillQualityAssessment.MaxMarkdownFileBytes ||
                bytes + file.Bytes.Length > SkillQualityAssessment.MaxMarkdownBytes)
                continue;
            bytes += file.Bytes.Length;
            yield return file;
            if (++count == MaxMarkdownFiles) yield break;
        }
    }

    private static string? Decode(byte[] bytes)
    {
        try { return StrictUtf8.GetString(bytes); }
        catch (DecoderFallbackException) { return null; }
    }

    private static IOrderedEnumerable<McpSkillRankedWindows.Hit> Rank(IEnumerable<McpSkillRankedWindows.Hit> hits) =>
        hits.OrderByDescending(hit => hit.Score)
            .ThenBy(hit => hit.Reference.Uri, StringComparer.Ordinal)
            .ThenBy(hit => hit.Reference.StartLine);

    private static int Score(string[] terms, string heading, string path, ReadOnlySpan<char> body)
    {
        var headingMatches = 0;
        var coverage = 0;
        var score = 0;
        foreach (var term in terms)
        {
            var inHeading = heading.Contains(term, StringComparison.OrdinalIgnoreCase);
            var inPath = path.Contains(term, StringComparison.OrdinalIgnoreCase);
            var inBody = body.Contains(term, StringComparison.OrdinalIgnoreCase);
            if (inHeading) headingMatches++;
            if (inHeading || inPath || inBody) coverage++;
            score += (inHeading ? 4 : 0) + (inPath ? 2 : 0) + (inBody ? 1 : 0);
        }

        // Headings with every term outrank scattered partial matches.
        return score + (headingMatches == terms.Length ? 512 : coverage == terms.Length ? 256 : 0);
    }

    // Do not split a decoded supplementary character at a clip or page boundary.
    private static int CharacterBoundary(string value, int end) =>
        value.Length <= end ? value.Length : char.IsLowSurrogate(value[end]) ? end - 1 : end;

    private static object Unavailable() => new { status = "unavailable" };

    private static void RequireApprovalPolicy(Settings settings)
    {
        if (!settings.SkillSecurityEnforced)
            throw Invalid("Skill section tools require enforced Skill approval.");
    }

    private static McpProtocolException Invalid(string message) => new(message, McpErrorCode.InvalidParams);
}
