using System.ComponentModel;
using System.Security.Cryptography;
using System.Text;
using ModelContextProtocol.Server;

namespace Packory;

/// <summary>Private receipt discovery only. No blob access, manifest parsing or execution.</summary>
[McpServerToolType]
public sealed class ProjectBuildTools
{
    private static bool Label(string? value) => value is { Length: >= 1 and <= 63 } &&
        char.IsAsciiLetterOrDigit(value[0]) &&
        value.All(c => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c is '-' or '_');

    internal static string Name(string project, string task, string commit) =>
        "manifest-v1-" + Convert.ToHexStringLower(SHA256.HashData(
            Encoding.ASCII.GetBytes($"{project}/{task}/{commit}")));

    [McpServerTool(Name = "find_project_artifacts", ReadOnly = true)]
    [Description("List unverified build receipt digests for one explicitly granted Raw feed, project, task and full commit. Obtain the expected digest independently before using a build.")]
    public static object Find(string feedId, string project, string task, string commit,
        IHttpContextAccessor accessor, Settings settings, IPackageDatabase db, string? cursor = null)
    {
        if (!Access.CanDiscoverBuilds(accessor.HttpContext, settings, feedId))
            throw new UnauthorizedAccessException("build_discovery_denied");
        if (!Label(project) || !Label(task) || commit is not { Length: 40 } ||
            !commit.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
            throw new ArgumentException("Invalid build coordinates");

        if (db.Feed(feedId) is not { Kind: "raw", Mode: "hosted", Visibility: "private", Enabled: true })
            return new { error = "unavailable" };

        const int limit = 20;
        var name = Name(project, task, commit);
        var scope = "build-v1/" + feedId + "/" + name;
        string? after = null;
        if (McpSkillCursor.Decode(cursor, scope) is { } marker)
        {
            if (marker.Second.Length != 0 || !marker.First.StartsWith(name, StringComparison.Ordinal))
                throw new ArgumentException("Invalid build cursor");
            after = marker.First;
        }
        var rows = db.RawFeedPage(feedId, after, name, limit + 1);
        if (rows.Any(r => r.FeedId != feedId || r.Kind != "raw" || !FeedAssetEntry.Valid(r)))
            return new { error = "unavailable" };
        var pins = rows.Take(limit).Where(r => r.Name == name && r.Size <= 16384 &&
            r.Sha256 == r.Version).Select(r => r.Sha256).ToArray();
        return new
        {
            unverified_candidates = pins,
            next_cursor = rows.Count > limit ? McpSkillCursor.Encode(scope, rows[limit - 1].Path) : null
        };
    }
}
