using System.ComponentModel;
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
    private const int CatalogPageSize = 4;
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

    private sealed record Match(SectionReference Reference, int Score);

    [McpServerTool(Name = "find_skill_sections", ReadOnly = true)]
    [Description("Search Markdown sections in approved global Skills. Returns references without body text. " +
        "Supply both name and version to narrow the search to one Skill. Follow nextCursor with the same query.")]
    public static object FindSkillSections(string query, IPackageDatabase db, BlobStore blobs,
        SkillSecurityStore security, Settings settings, CancellationToken cancellationToken,
        string? name = null, string? version = null, string? cursor = null)
    {
        if (query is null || query.Length is < 1 or > 160 || query.Any(char.IsControl) ||
            (name is null) != (version is null) ||
            (name is not null && (!Names.Skill(name) || !Names.Version(version!) || cursor is not null)))
            throw Invalid("Invalid section query or Skill filter.");

        var terms = Regex.Matches(query, @"[\p{L}\p{N}]+")
            .Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (terms.Length is < 1 or > 16)
            throw Invalid("Expected between one and sixteen search terms.");

        var scope = "skill-sections/1:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(query)));
        var after = McpSkillCursor.Decode(cursor, scope);
        if (after is { } marker && (!Names.Skill(marker.First) || !Names.Version(marker.Second)))
            throw McpSkillCursor.Invalid();

        RequireApprovalPolicy(settings);
        var candidates = new List<(string Name, string Version, string Digest, List<Match> Matches)>();
        string? nextCursor = null;
        if (name is not null)
        {
            AddMatches(name, version!);
        }
        else
        {
            var page = security.ReadablePage(after?.First, after?.Second, CatalogPageSize + 1,
                approvalEnforced: true);
            foreach (var skill in page.Take(CatalogPageSize))
                AddMatches(skill.Name, skill.Version);
            if (page.Count > CatalogPageSize)
            {
                var last = page[CatalogPageSize - 1];
                nextCursor = McpSkillCursor.Encode(scope, last.Name, last.Version);
            }
        }

        // Recheck each candidate after the whole catalog page has been examined.
        var ordered = candidates.Where(candidate =>
                StillApproved(candidate.Name, candidate.Version, candidate.Digest, security))
            .SelectMany(candidate => candidate.Matches)
            .OrderByDescending(match => match.Score).Take(MaxMatches + 1).ToArray();
        return new
        {
            items = ordered.Take(MaxMatches).Select(match => match.Reference).ToArray(),
            truncated = ordered.Length > MaxMatches,
            nextCursor
        };

        void AddMatches(string skillName, string skillVersion)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var snapshot = PackoryMcpCatalog.Get(skillName, skillVersion, db, blobs, security, settings);
            if (snapshot is null) return;

            var fromSkill = new List<Match>();
            foreach (var file in MarkdownFiles(snapshot))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var markdown = Decode(file.Bytes);
                if (markdown is null) continue;
                foreach (var section in SkillMarkdownSections.Index(markdown))
                {
                    if (section.Heading.Length == 0) continue;
                    var body = markdown.AsSpan(section.Start, section.End - section.Start);
                    var score = Score(terms, section.Heading, file.Path, body);
                    if (score == 0) continue;
                    var title = section.Heading[..CharacterBoundary(section.Heading, MaxTitleChars)];
                    fromSkill.Add(new Match(new SectionReference(
                        PackoryMcpCatalog.UriFor(skillVersion, skillName, file.Path),
                        snapshot.ArchiveSha256, section.Line, title), score));
                }
            }

            if (fromSkill.Count > 0)
                candidates.Add((skillName, skillVersion, snapshot.ArchiveSha256, fromSkill));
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

    private static int Score(string[] terms, string heading, string path, ReadOnlySpan<char> body)
    {
        var score = 0;
        foreach (var term in terms)
        {
            if (heading.Contains(term, StringComparison.OrdinalIgnoreCase)) score += 4;
            if (path.Contains(term, StringComparison.OrdinalIgnoreCase)) score += 2;
            if (body.Contains(term, StringComparison.OrdinalIgnoreCase)) score++;
        }
        return score;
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
