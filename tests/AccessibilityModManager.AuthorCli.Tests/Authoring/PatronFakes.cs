using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessibilityModManager.Authoring.Services;
using AccessibilityModManager.Authoring.Workflows;
using AccessibilityModManager.AuthorTool.Services;
using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Infrastructure.Patreon;
using AccessibilityModManager.Infrastructure.Services;

namespace AccessibilityModManager.Tests.Authoring;

/// <summary>One recorded request to a fake HTTP endpoint. The bearer token is kept for assertions only.</summary>
internal sealed record RecordedRequest(HttpMethod Method, string Url, string? Body, string? Bearer);

/// <summary>
/// Answers requests from a routing function and records them, so tests can assert both what was
/// sent and, as importantly, what was never sent.
/// </summary>
internal sealed class FakeHttp(Func<RecordedRequest, (HttpStatusCode Status, string Body)> respond) : HttpMessageHandler
{
    public List<RecordedRequest> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
        var recorded = new RecordedRequest(request.Method, request.RequestUri!.AbsoluteUri, body,
            request.Headers.Authorization?.Scheme == "Bearer" ? request.Headers.Authorization.Parameter : null);
        Requests.Add(recorded);
        var (status, text) = respond(recorded);
        return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
    }

    public int Count(HttpMethod method, string pathFragment) =>
        Requests.Count(request => request.Method == method && request.Url.Contains(pathFragment, StringComparison.Ordinal));
}

internal sealed class FakeSignInStore : IPatronSignInStore
{
    public PatronSignIn? Value { get; set; }
    public int Clears { get; private set; }
    public Task<PatronSignIn?> LoadAsync() => Task.FromResult(Value);
    public Task SaveAsync(PatronSignIn signIn) { Value = signIn; return Task.CompletedTask; }
    public Task ClearAsync() { Clears++; Value = null; return Task.CompletedTask; }

    public static FakeSignInStore SignedIn(TimeSpan? remaining = null) => new()
    {
        Value = new PatronSignIn(PatronFixture.GitHubToken, DateTimeOffset.UtcNow + (remaining ?? TimeSpan.FromHours(7)), "author",
            PatronFixture.Base.AbsoluteUri)
    };
}

internal sealed class FakeCatalogAddress(string? url = PatronFixture.CatalogUrl) : ICatalogAddressResolver
{
    public Task<CatalogAddress> ResolveAsync(string projectPath, CancellationToken ct) =>
        Task.FromResult(url is null
            ? new CatalogAddress(null, null, "No GitHub remote.")
            : new CatalogAddress(url, "author/catalog, branch main", null));
}

internal sealed class FakeUrlOpener : IUrlOpener
{
    public List<string> Opened { get; } = [];
    public bool TryOpen(string url) { Opened.Add(url); return true; }
}

internal sealed class FakePatreonSession : IPatreonAuthorSession
{
    public PatreonAccount? CurrentAccount { get; set; } = new()
    {
        AccessToken = PatronFixture.PatreonToken,
        RefreshToken = "refresh",
        ExpiresAt = DateTime.UtcNow.AddDays(20),
        UserId = "creator"
    };

    public PatreonOwnCampaign? OwnCampaign { get; set; } = new("campaign-1", "Example Mods",
        [new PatreonTier("111", "Gold", 500), new PatreonTier("222", "Silver", 300)]);

    public bool IsSignedIn => CurrentAccount is not null;
    public Task LoadAsync() => Task.CompletedTask;
    public Task SignInAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task SignOutAsync(CancellationToken ct) => throw new NotSupportedException();
    public Task<PatreonOwnCampaign?> RefreshOwnCampaignAsync(CancellationToken ct) => Task.FromResult(OwnCampaign);
    public Task<(IReadOnlyList<PatreonPostAttachment> Attachments, string? DebugFilePath)> ValidatePostUrlAsync(
        string postUrl, CancellationToken ct) => throw new NotSupportedException();
}

/// <summary>A GitHub account holding one private repository, whose releases are kept in memory.</summary>
internal sealed class FakePatronGitHub : IGitHubService
{
    public GitHubRepositoryInfo? Repository { get; set; } = new(4242, 77, PatronFixture.Repository, true);
    public GitHubReleaseDetails? Release { get; set; }
    public int CreateCalls { get; private set; }
    public int UploadCalls { get; private set; }
    public List<string> UploadedNames { get; } = [];
    public List<string> WrittenRepositories { get; } = [];
    public string? LastCreatedTag { get; private set; }
    public bool? LastClobber { get; private set; }
    public int RepositoryLookups { get; private set; }

    /// <summary>Changes the repository on a given lookup, to simulate a change between planning and upload.</summary>
    public Action<int>? OnRepositoryLookup { get; set; }

    /// <summary>Records uploaded assets with the wrong size, as an interrupted or altered upload would look.</summary>
    public bool CorruptUploads { get; set; }
    private long _nextAssetId = 9000;

    public Task<bool> IsAvailableAsync(CancellationToken ct = default) => Task.FromResult(true);
    public Task<bool> IsAuthenticatedAsync(CancellationToken ct = default) => Task.FromResult(true);
    public Task<bool?> IsRepoPrivateAsync(string nameWithOwner, CancellationToken ct = default) =>
        Task.FromResult(Repository?.IsPrivate);
    public Task<List<GitHubRepo>> ListReposAsync(int limit = 100, CancellationToken ct = default) => Task.FromResult(new List<GitHubRepo>());
    public Task<List<AccessibilityModManager.AuthorTool.Services.GitHubRelease>> ListReleasesAsync(
        string repo, int limit = 30, CancellationToken ct = default) =>
        Task.FromResult(new List<AccessibilityModManager.AuthorTool.Services.GitHubRelease>());

    public Task<GitHubRepositoryInfo?> GetRepositoryInfoAsync(string nameWithOwner, CancellationToken ct = default)
    {
        OnRepositoryLookup?.Invoke(++RepositoryLookups);
        return Task.FromResult(Repository is not null &&
                               string.Equals(Repository.FullName, nameWithOwner, StringComparison.OrdinalIgnoreCase)
            ? Repository : null);
    }

    public Task<GitHubReleaseDetails?> GetReleaseByTagAsync(string repo, string tagName, CancellationToken ct = default) =>
        Task.FromResult(Release?.TagName == tagName ? Release : null);

    public Task<ProcessResult> CreateReleaseAsync(string repo, string tagName, string title, string? notes,
        IEnumerable<string> assetPaths, CancellationToken ct = default)
    {
        CreateCalls++;
        LastCreatedTag = tagName;
        WrittenRepositories.Add(repo);
        Release = new GitHubReleaseDetails(500, tagName, false, assetPaths.Select(Describe).ToList());
        UploadedNames.AddRange(Release.Assets.Select(asset => asset.Name));
        return Task.FromResult(new ProcessResult(0, "created", ""));
    }

    public Task<ProcessResult> EditReleaseNotesAsync(string repo, string tagName, string notes, CancellationToken ct = default) =>
        Task.FromResult(new ProcessResult(0, "edited", ""));

    public Task<ProcessResult> UploadReleaseAssetAsync(string repo, string tagName, string assetPath, bool clobber,
        CancellationToken ct = default)
    {
        UploadCalls++;
        LastClobber = clobber;
        WrittenRepositories.Add(repo);
        var asset = Describe(assetPath);
        UploadedNames.Add(asset.Name);
        Release = Release! with
        {
            Assets = Release.Assets.Where(existing => existing.Name != asset.Name).Append(asset).ToList()
        };
        return Task.FromResult(new ProcessResult(0, "uploaded", ""));
    }

    public static GitHubReleaseAssetInfo AssetFor(long id, string path, string? name = null) =>
        new(id, name ?? Path.GetFileName(path), new FileInfo(path).Length, "uploaded",
            Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))));

    private GitHubReleaseAssetInfo Describe(string path)
    {
        var asset = AssetFor(_nextAssetId++, path);
        return CorruptUploads ? asset with { Size = asset.Size + 1, Sha256 = null } : asset;
    }
}

/// <summary>An index workflow that records publications instead of pushing them.</summary>
internal sealed class RecordingIndexWorkflow(IndexFileService indexFiles) : IIndexWorkflow
{
    public List<IndexPublishRequest> Published { get; } = [];
    public int SaveCalls { get; private set; }
    public bool FailPublish { get; set; }

    public IndexValidationReport Validate(PluginRepoIndex candidate) =>
        PluginIndexValidation.Validate(candidate.PluginId, CatalogWorkflowTests.CatalogFixture.Serialize(candidate));

    public Task<WorkflowResult<PluginRepoIndex>> ReconcileAsync(string projectPath, CancellationToken ct) =>
        ReconcileAsync(projectPath, dryRun: false, ct);

    public Task<WorkflowResult<PluginRepoIndex>> ReconcileAsync(string projectPath, bool dryRun, CancellationToken ct) =>
        Task.FromResult(new WorkflowResult<PluginRepoIndex>(
            dryRun ? "catalogReconcilePreviewed" : "catalogReconciled", indexFiles.Load(projectPath), ["Reconciled."]));

    public Task<WorkflowResult<string>> SaveAsync(string projectPath, PluginRepoIndex candidate, bool dryRun, CancellationToken ct)
    {
        SaveCalls++;
        if (!dryRun) indexFiles.Save(projectPath, candidate);
        return Task.FromResult(new WorkflowResult<string>("indexSaved", new string('a', 64), ["Saved."]));
    }

    public Task<WorkflowResult<IndexPublishPreview>> PreviewPublishAsync(IndexPublishRequest request, CancellationToken ct) =>
        Task.FromResult(new WorkflowResult<IndexPublishPreview>("indexPublishPreviewed",
            new IndexPublishPreview(request.Candidate.PluginId, request.Destination, "author/catalog, branch main",
                request.CommitMessage, ["Release added."]), ["Previewed."]));

    public Task<WorkflowResult<IndexPublishResult>> PublishAsync(IndexPublishRequest request, bool confirmed, CancellationToken ct)
    {
        Published.Add(request);
        if (FailPublish)
            return Task.FromResult(new WorkflowResult<IndexPublishResult>("githubIndexPublishFailed", null,
                ["The push was rejected."], WorkflowErrorKind.Conflict));
        string[] phases = ["indexPublished", "liveVerified"];
        return Task.FromResult(new WorkflowResult<IndexPublishResult>("indexPublished",
            new IndexPublishResult(request.Candidate.PluginId, new string('b', 64), "author/catalog, branch main", phases),
            ["Published."], completedPhases: phases));
    }
}

/// <summary>A stand-in for the patron builds service and GitHub's device flow endpoints.</summary>
internal sealed class PatronFixture
{
    public const string GitHubToken = "ghu_test-token-never-printed";
    public const string PatreonToken = "patreon-creator-token-never-printed";
    public const string CatalogUrl = "https://raw.githubusercontent.com/author/catalog/main/index.json";
    public const string Repository = "author/patron-builds";
    public const string InstallUrl = "https://github.com/apps/amm-patron-builds/installations/new";
    public static readonly Uri Base = new("https://downloads.accessibilitymods.com/");

    public Queue<(HttpStatusCode, string)> VerifyAnswers { get; } = new();
    public (HttpStatusCode, string)? AccessAnswer { get; set; }
    public (HttpStatusCode, string)? ConnectAnswer { get; set; }
    public Dictionary<long, string> References { get; } = [];
    public string CampaignId { get; set; } = "campaign-1";
    public List<string> TierIds { get; set; } = ["111"];

    /// <summary>Lets a test answer a registration with other tiers, per asset id.</summary>
    public Func<long, List<string>>? RegisteredTierIds { get; set; }

    /// <summary>Lets a test answer a registration with a different server address.</summary>
    public string? RegisteredServerUrl { get; set; }

    public FakeHttp Http { get; }

    public PatronFixture()
    {
        Http = new FakeHttp(Answer);
    }

    public PatronBuildsClient Client() => new(new HttpClient(Http), Base);

    private (HttpStatusCode, string) Answer(RecordedRequest request)
    {
        var path = new Uri(request.Url).AbsolutePath;
        if (request.Method == HttpMethod.Get && path == "/patron/api/config")
            return (HttpStatusCode.OK, Json(new { gitHubAppClientId = "Iv1.test", installUrl = InstallUrl, proofField = "patronBuildsVerification" }));
        if (request.Bearer != GitHubToken)
            return (HttpStatusCode.Unauthorized, Json(new { code = "signInRequired", detail = "Sign in to GitHub with the author CLI." }));
        if (request.Method == HttpMethod.Post && path == "/patron/api/catalogs/challenges")
            return (HttpStatusCode.Created, Json(new
            {
                id = "c0ffee", code = "amm-0123456789", field = "patronBuildsVerification",
                expiresAt = DateTimeOffset.UtcNow.AddMinutes(60)
            }));
        if (request.Method == HttpMethod.Post && path == "/patron/api/catalogs/challenges/c0ffee/verify")
            return VerifyAnswers.Count > 0 ? VerifyAnswers.Dequeue() : (HttpStatusCode.OK, Json(new { status = "verified" }));
        if (request.Method == HttpMethod.Post && path == "/patron/api/repositories")
            return ConnectAnswer ?? (HttpStatusCode.OK, Json(new { status = "connected", repositoryId = 4242, repository = Repository }));
        if (request.Method == HttpMethod.Get && path == "/patron/api/access")
            return AccessAnswer ?? (HttpStatusCode.OK, Json(new
            {
                repository = Repository, repositoryId = 4242, campaignId = CampaignId, tierIds = TierIds,
                updatedAt = DateTimeOffset.UtcNow
            }));
        if (request.Method == HttpMethod.Put && path == "/patron/api/access")
            return (HttpStatusCode.OK, Json(new { campaignId = CampaignId, tiers = new[] { new { id = "111", title = "Gold" } } }));
        if (request.Method == HttpMethod.Post && path == "/patron/api/assets")
        {
            using var body = JsonDocument.Parse(request.Body!);
            var assetId = body.RootElement.GetProperty("assetId").GetInt64();
            var created = !References.ContainsKey(assetId);
            if (created) References[assetId] = "ref" + assetId;
            return (created ? HttpStatusCode.Created : HttpStatusCode.OK, Json(new
            {
                reference = References[assetId],
                serverUrl = RegisteredServerUrl ?? "https://downloads.accessibilitymods.com/patron/" + References[assetId],
                campaignId = CampaignId, tierIds = RegisteredTierIds?.Invoke(assetId) ?? TierIds,
                sha256 = body.RootElement.GetProperty("sha256").GetString()
            }));
        }
        return (HttpStatusCode.NotFound, "");
    }

    public static string Json(object value) => JsonSerializer.Serialize(value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    public static (HttpStatusCode, string) Problem(HttpStatusCode status, string code, string detail) =>
        (status, Json(new { code, detail }));
}
