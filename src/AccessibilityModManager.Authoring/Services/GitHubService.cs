using System.Text.Json;
using Serilog;

namespace AccessibilityModManager.AuthorTool.Services;

public sealed record GitHubRepo(string NameWithOwner, string Description, string Url);
public sealed record GitHubRelease(string TagName, string Name, bool IsDraft, bool IsPrerelease);
public sealed record GitHubRepositoryInfo(long Id, long OwnerId, string FullName, bool IsPrivate);
public sealed record GitHubReleaseAssetInfo(long Id, string Name, long Size, string State, string? Sha256);
public sealed record GitHubReleaseDetails(long Id, string TagName, bool IsDraft, IReadOnlyList<GitHubReleaseAssetInfo> Assets);

public interface IGitHubService
{
    Task<ProcessResult> CreateRepositoryAsync(string repo, CancellationToken ct = default) =>
        throw new NotSupportedException("Repository creation is unavailable.");
    Task<bool> IsAvailableAsync(CancellationToken ct = default);
    Task<bool> IsAuthenticatedAsync(CancellationToken ct = default);
    Task<List<GitHubRepo>> ListReposAsync(int limit = 100, CancellationToken ct = default);
    Task<bool?> IsRepoPrivateAsync(string nameWithOwner, CancellationToken ct = default);
    /// <summary>The repository's ids and visibility, or null when it does not exist or is not visible to this account.</summary>
    Task<GitHubRepositoryInfo?> GetRepositoryInfoAsync(string nameWithOwner, CancellationToken ct = default) =>
        throw new NotSupportedException("Repository details are unavailable.");
    /// <summary>The release with that tag, drafts included, or null when there is none.</summary>
    Task<GitHubReleaseDetails?> GetReleaseByTagAsync(string repo, string tagName, CancellationToken ct = default) =>
        throw new NotSupportedException("Release details are unavailable.");
    Task<List<GitHubRelease>> ListReleasesAsync(string repo, int limit = 30, CancellationToken ct = default);
    Task<ProcessResult> CreateReleaseAsync(
        string repo,
        string tagName,
        string title,
        string? notes,
        IEnumerable<string> assetPaths,
        CancellationToken ct = default);
    Task<ProcessResult> EditReleaseNotesAsync(
        string repo,
        string tagName,
        string notes,
        CancellationToken ct = default);
    Task<ProcessResult> UploadReleaseAssetAsync(
        string repo,
        string tagName,
        string assetPath,
        bool clobber,
        CancellationToken ct = default);
}

/// <summary>
/// Wraps the <c>gh</c> CLI. Authentication is delegated entirely to <c>gh auth login</c> —
/// we do not handle tokens ourselves. If <c>gh</c> is missing or not authed, the relevant
/// methods surface a clear error.
/// </summary>
public sealed class GitHubService : IGitHubService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly ILogger _logger;

    public GitHubService(ILogger logger)
    {
        _logger = logger;
    }

    public static string NormalizeRepository(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var name = value.Trim();
        if (name.StartsWith("git@github.com:", StringComparison.OrdinalIgnoreCase))
            name = name["git@github.com:".Length..];
        else if (Uri.TryCreate(name, UriKind.Absolute, out var uri))
        {
            if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo) ||
                !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) ||
                uri.Query.Length != 0 || uri.Fragment.Length != 0)
                throw new InvalidOperationException("Use an HTTPS github.com repository URL or owner/name.");
            name = uri.AbsolutePath.Trim('/');
        }
        if (name.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
        var parts = name.Split('/');
        if (parts.Length != 2 || parts.Any(string.IsNullOrWhiteSpace) ||
            !char.IsAsciiLetterOrDigit(parts[0][0]) ||
            parts[0].Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-') ||
            parts[1] is "." or ".." ||
            parts[1].Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_' and not '.'))
            throw new InvalidOperationException("GitHub repository must be written as owner/name.");
        return name;
    }

    public Task<ProcessResult> CreateRepositoryAsync(string repo, CancellationToken ct = default) =>
        ProcessRunner.RunAsync("gh", ["repo", "create", repo, "--public"], ct: ct);

    public async Task<bool> IsAvailableAsync(CancellationToken ct = default)
    {
        try
        {
            var result = await ProcessRunner.RunAsync("gh", new[] { "--version" }, ct: ct);
            return result.Success;
        }
        catch
        {
            return false;
        }
    }

    public async Task<bool> IsAuthenticatedAsync(CancellationToken ct = default)
    {
        try
        {
            var result = await ProcessRunner.RunAsync("gh",
                new[] { "auth", "status" }, ct: ct);
            return result.Success;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Every repository the signed-in user can PUSH to — their own, ones they were added to as a
    /// collaborator, and ones they reach through an organisation.
    ///
    /// <para><b>Why not <c>gh repo list</c>.</b> That command only ever returns repositories the
    /// user OWNS, and it has no affiliation switch. Publishing a mod on someone else's behalf means
    /// working in THEIR repository with push access granted to you — exactly the case the picker
    /// could never show. The REST endpoint takes an affiliation filter, so it is used instead.</para>
    ///
    /// <para>Paged by hand rather than with <c>gh api --paginate</c>: that concatenates one JSON
    /// array per page into a single stream, which is not a JSON document and will not parse.</para>
    /// </summary>
    public async Task<List<GitHubRepo>> ListReposAsync(int limit = 100, CancellationToken ct = default)
    {
        const int perPage = 100;
        const int maxPages = 20;   // backstop; 2000 repositories is far past a real author account

        var repos = new List<GitHubRepo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var page = 1; page <= maxPages && repos.Count < limit; page++)
        {
            var endpoint = "user/repos" +
                           "?affiliation=owner,collaborator,organization_member" +
                           $"&sort=full_name&per_page={perPage}&page={page}";
            _logger.Information("gh api {Endpoint}", endpoint);

            var result = await ProcessRunner.RunAsync("gh", new[] { "api", endpoint }, ct: ct);
            if (!result.Success)
                throw new InvalidOperationException($"gh api user/repos failed: {result.Combined}");

            var pageItems = JsonSerializer.Deserialize<List<JsonElement>>(result.Stdout, JsonOptions) ?? [];
            if (pageItems.Count == 0) break;

            foreach (var r in pageItems)
            {
                if (repos.Count >= limit) break;
                if (!CanPush(r)) continue;

                // REST returns snake_case; the old GraphQL-backed call returned camelCase.
                var nameWithOwner = Text(r, "full_name");
                if (string.IsNullOrEmpty(nameWithOwner) || !seen.Add(nameWithOwner)) continue;

                repos.Add(new GitHubRepo(nameWithOwner, Text(r, "description"), Text(r, "html_url")));
            }

            if (pageItems.Count < perPage) break;   // that was the last page
        }

        return repos;
    }

    /// <summary>
    /// Whether the signed-in user can push. Read access alone is no use here — the tool's whole
    /// job is committing an index and publishing releases.
    ///
    /// <para>Only an explicit <c>false</c> excludes a repository. If the permissions block is
    /// missing we cannot tell, and hiding a repository the user may well be able to publish to is
    /// the worse mistake — that is the bug this method exists to fix.</para>
    /// </summary>
    private static bool CanPush(JsonElement repo) =>
        !repo.TryGetProperty("permissions", out var permissions) ||
        !permissions.TryGetProperty("push", out var push) ||
        push.ValueKind != JsonValueKind.False;

    private static string Text(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? ""
            : "";

    /// <summary>
    /// Whether a repository is private, or null when that can't be established.
    ///
    /// <para>It matters for publishing an index: the manager fetches a catalog anonymously, so a
    /// private repository's raw URL returns 404 to everyone but collaborators. A push would look
    /// like a success that nobody outside the repository could read.</para>
    ///
    /// <para>Null rather than an assumption when the call fails — treating "couldn't ask" as
    /// "private" would block a perfectly good publish over a network blip, and treating it as
    /// "public" would claim a check that never ran. The caller decides.</para>
    /// </summary>
    public async Task<bool?> IsRepoPrivateAsync(string nameWithOwner, CancellationToken ct = default)
    {
        try
        {
            var result = await ProcessRunner.RunAsync("gh",
                new[] { "api", $"repos/{nameWithOwner}", "--jq", ".private" }, ct: ct);
            if (!result.Success) return null;

            return result.Stdout.Trim().ToLowerInvariant() switch
            {
                "true" => true,
                "false" => false,
                _ => null
            };
        }
        catch (Exception ex)
        {
            _logger.Warning(ex, "Couldn't read repository visibility for {Repo}", nameWithOwner);
            return null;
        }
    }

    public async Task<GitHubRepositoryInfo?> GetRepositoryInfoAsync(string nameWithOwner, CancellationToken ct = default)
    {
        var result = await ProcessRunner.RunAsync("gh", new[] { "api", $"repos/{nameWithOwner}" }, ct: ct);
        if (IsNotFound(result)) return null;
        if (!result.Success)
            throw new InvalidOperationException($"gh api repos/{nameWithOwner} failed: {result.Combined}");
        return ParseRepository(result.Stdout, nameWithOwner);
    }

    /// <summary>
    /// Only <c>visibility: "private"</c> counts as private. A GitHub Enterprise <c>internal</c>
    /// repository also reports <c>private: true</c> but is readable across the enterprise, so the
    /// boolean is used only when GitHub sends no visibility.
    /// </summary>
    internal static GitHubRepositoryInfo ParseRepository(string json, string fallbackName)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var isPrivate = root.TryGetProperty("visibility", out var visibility) && visibility.ValueKind == JsonValueKind.String
            ? string.Equals(visibility.GetString(), "private", StringComparison.Ordinal)
            : root.TryGetProperty("private", out var flag) && flag.ValueKind == JsonValueKind.True;
        var fullName = Text(root, "full_name");
        return new GitHubRepositoryInfo(
            root.GetProperty("id").GetInt64(),
            root.GetProperty("owner").GetProperty("id").GetInt64(),
            fullName.Length > 0 ? fullName : fallbackName,
            isPrivate);
    }

    /// <summary>
    /// Finds the release with this tag, drafts included. The tag endpoint answers only for
    /// published releases, so on a miss the release list is searched as well: it includes drafts
    /// for accounts that can push, and an interrupted <c>gh release create</c> leaves one behind.
    /// Reports each asset's id, upload state and, when GitHub supplies it, its SHA-256 digest.
    /// </summary>
    public async Task<GitHubReleaseDetails?> GetReleaseByTagAsync(string repo, string tagName, CancellationToken ct = default)
    {
        var endpoint = $"repos/{repo}/releases/tags/{Uri.EscapeDataString(tagName)}";
        var result = await ProcessRunner.RunAsync("gh", new[] { "api", endpoint }, ct: ct);
        if (!IsNotFound(result))
        {
            if (!result.Success)
                throw new InvalidOperationException($"gh api {endpoint} failed: {result.Combined}");
            using var document = JsonDocument.Parse(result.Stdout);
            return ParseRelease(document.RootElement);
        }

        const int perPage = 100;
        const int maxPages = 10;
        for (var page = 1; page <= maxPages; page++)
        {
            var listing = $"repos/{repo}/releases?per_page={perPage}&page={page}";
            var list = await ProcessRunner.RunAsync("gh", new[] { "api", listing }, ct: ct);
            if (!list.Success)
                throw new InvalidOperationException($"gh api {listing} failed: {list.Combined}");
            var (found, count) = FindRelease(list.Stdout, tagName);
            if (found is not null) return found;
            if (count < perPage) return null;
        }
        throw new InvalidOperationException($"{repo} has too many releases to search for {tagName}.");
    }

    /// <summary>The release with this tag in one page of the release list, preferring a published one.</summary>
    internal static (GitHubReleaseDetails? Release, int Count) FindRelease(string json, string tagName)
    {
        using var document = JsonDocument.Parse(json);
        var matches = document.RootElement.EnumerateArray()
            .Where(release => Text(release, "tag_name") == tagName)
            .Select(ParseRelease)
            .OrderBy(release => release.IsDraft)
            .ToList();
        return (matches.FirstOrDefault(), document.RootElement.GetArrayLength());
    }

    internal static GitHubReleaseDetails ParseRelease(JsonElement root)
    {
        var assets = new List<GitHubReleaseAssetInfo>();
        if (root.TryGetProperty("assets", out var list) && list.ValueKind == JsonValueKind.Array)
        {
            foreach (var asset in list.EnumerateArray())
            {
                var digest = Text(asset, "digest");
                assets.Add(new GitHubReleaseAssetInfo(
                    asset.GetProperty("id").GetInt64(),
                    Text(asset, "name"),
                    asset.GetProperty("size").GetInt64(),
                    Text(asset, "state"),
                    digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                        ? digest["sha256:".Length..].ToLowerInvariant()
                        : null));
            }
        }

        return new GitHubReleaseDetails(
            root.GetProperty("id").GetInt64(),
            Text(root, "tag_name"),
            root.TryGetProperty("draft", out var draft) && draft.ValueKind == JsonValueKind.True,
            assets);
    }

    private static bool IsNotFound(ProcessResult result) =>
        !result.Success && result.Combined.Contains("HTTP 404", StringComparison.Ordinal);

    public async Task<List<GitHubRelease>> ListReleasesAsync(string repo, int limit = 30, CancellationToken ct = default)
    {
        _logger.Information("gh release list --repo {Repo}", repo);
        var result = await ProcessRunner.RunAsync("gh",
            new[]
            {
                "release", "list",
                "--repo", repo,
                "--limit", limit.ToString(),
                "--json", "tagName,name,isDraft,isPrerelease"
            },
            ct: ct);

        if (!result.Success)
            throw new InvalidOperationException($"gh release list failed: {result.Combined}");

        var releases = JsonSerializer.Deserialize<List<JsonElement>>(result.Stdout, JsonOptions) ?? [];
        return releases.Select(r => new GitHubRelease(
            r.GetProperty("tagName").GetString() ?? "",
            r.TryGetProperty("name", out var n) && n.ValueKind != JsonValueKind.Null ? n.GetString() ?? "" : "",
            r.TryGetProperty("isDraft", out var d) && d.GetBoolean(),
            r.TryGetProperty("isPrerelease", out var p) && p.GetBoolean()))
            .Where(r => !string.IsNullOrEmpty(r.TagName))
            .ToList();
    }

    public async Task<ProcessResult> CreateReleaseAsync(
        string repo, string tagName, string title, string? notes,
        IEnumerable<string> assetPaths, CancellationToken ct = default)
    {
        _logger.Information("gh release create {Tag} in {Repo}", tagName, repo);

        var args = new List<string>
        {
            "release", "create", tagName,
            "--repo", repo,
            "--title", title,
            "--notes", notes ?? ""
        };
        foreach (var asset in assetPaths) args.Add(asset);

        return await ProcessRunner.RunAsync("gh", args, ct: ct);
    }

    public async Task<ProcessResult> EditReleaseNotesAsync(
        string repo, string tagName, string notes, CancellationToken ct = default)
    {
        _logger.Information("gh release edit {Tag} (notes update) in {Repo}", tagName, repo);
        var args = new List<string>
        {
            "release", "edit", tagName,
            "--repo", repo,
            "--notes", notes
        };
        return await ProcessRunner.RunAsync("gh", args, ct: ct);
    }

    public async Task<ProcessResult> UploadReleaseAssetAsync(
        string repo, string tagName, string assetPath, bool clobber, CancellationToken ct = default)
    {
        _logger.Information("gh release upload {Tag} {Asset} (clobber={Clobber})", tagName, assetPath, clobber);

        var args = new List<string>
        {
            "release", "upload", tagName, assetPath,
            "--repo", repo
        };
        if (clobber) args.Add("--clobber");

        return await ProcessRunner.RunAsync("gh", args, ct: ct);
    }

    /// <summary>
    /// Returns the public download URL for an asset, given the repo and tag.
    /// GitHub's release assets follow a stable URL pattern.
    /// </summary>
    public static Uri BuildAssetUrl(string repo, string tagName, string assetFilename)
    {
        // repo is "owner/name" (keep its slash). The tag and filename are single path segments that
        // can contain characters needing URL-encoding (#, ?, %, spaces) — escape them so the URL
        // written into the index actually points at the uploaded asset.
        var escapedTag = Uri.EscapeDataString(tagName);
        var escapedFile = Uri.EscapeDataString(assetFilename);
        return new Uri($"https://github.com/{repo}/releases/download/{escapedTag}/{escapedFile}");
    }
}
