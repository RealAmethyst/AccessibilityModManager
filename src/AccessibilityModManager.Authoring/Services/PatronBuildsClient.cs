using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AccessibilityModManager.Authoring.Services;

/// <summary>
/// Where the patron builds service lives. The production address is fixed; a staging address can
/// be chosen with <see cref="EnvironmentVariable"/>. Only an HTTPS origin is accepted, because the
/// author's GitHub sign-in and, once, their Patreon creator token are sent to it.
/// </summary>
public static class PatronServerEndpoint
{
    public const string EnvironmentVariable = "AMM_PATRON_SERVER_URL";

    public static Uri Default { get; } = new("https://downloads.accessibilitymods.com/");

    public static Uri FromEnvironment() => Resolve(Environment.GetEnvironmentVariable(EnvironmentVariable));

    public static Uri Resolve(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Default;
        if (!Uri.TryCreate(value.Trim(), UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps ||
            !string.IsNullOrEmpty(uri.UserInfo) ||
            !string.IsNullOrEmpty(uri.Query) ||
            !string.IsNullOrEmpty(uri.Fragment) ||
            uri.AbsolutePath != "/")
        {
            throw new InvalidOperationException(
                $"{EnvironmentVariable} must be an HTTPS origin such as https://staging.example.com, with no path, query or credentials.");
        }

        return new Uri(uri.GetLeftPart(UriPartial.Authority) + "/");
    }
}

public sealed record PatronServiceConfig(string GitHubAppClientId, string InstallUrl, string ProofField);

public sealed record PatronChallenge(string Id, string Code, string Field, DateTimeOffset ExpiresAt);

public sealed record PatronRepositoryConnection(
    bool Connected,
    long? RepositoryId,
    string? Repository,
    string? Detail,
    string? InstallUrl);

public sealed record PatronAccessPolicy(
    string? Repository,
    long RepositoryId,
    string CampaignId,
    IReadOnlyList<string> TierIds,
    DateTimeOffset UpdatedAt);

public sealed record PatronTierTitle(string Id, string Title);

public sealed record PatronAccessSaved(string CampaignId, IReadOnlyList<PatronTierTitle> Tiers);

public sealed record PatronAssetRegistrationRequest(
    string PluginId,
    string CatalogUrl,
    string GameId,
    string Version,
    string Channel,
    string TargetPlatform,
    string Repository,
    string Tag,
    long AssetId,
    long Size,
    string Sha256);

public sealed record PatronAssetRegistration(
    string Reference,
    string ServerUrl,
    string CampaignId,
    IReadOnlyList<string> TierIds,
    string Sha256,
    bool Created);

/// <summary>
/// A refusal from the patron builds service: its <c>code</c>, which the CLI branches on, and its
/// <c>detail</c>, which is written for the author and shown to them as it is.
/// </summary>
public sealed class PatronServiceException(int statusCode, string code, string detail)
    : Exception(detail)
{
    public int StatusCode { get; } = statusCode;
    public string Code { get; } = code;
    public string Detail { get; } = detail;
    public bool SignInRequired => StatusCode == (int)HttpStatusCode.Unauthorized;
}

/// <summary>
/// The author API of the patron builds service (<c>/patron/api</c>). Every author call carries the
/// GitHub App user token as a bearer token on that one request; nothing is set on the shared
/// <see cref="HttpClient"/>, and no token is logged.
/// </summary>
public sealed class PatronBuildsClient(HttpClient http, Func<Uri> baseAddress)
{
    private readonly Lazy<Uri> _baseAddress = new(baseAddress ?? throw new ArgumentNullException(nameof(baseAddress)));

    public PatronBuildsClient(HttpClient http, Uri baseAddress) : this(http, () => baseAddress)
    {
    }

    private const int MaxResponseBytes = 1024 * 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(45);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>Resolved on first use, so a bad staging setting fails the patron commands only.</summary>
    public Uri BaseAddress => _baseAddress.Value;

    public async Task<PatronServiceConfig> GetConfigAsync(CancellationToken ct)
    {
        var (status, body) = await SendAsync(HttpMethod.Get, "patron/api/config", token: null, content: null, ct);
        EnsureSuccess(status, body);
        var config = Deserialize<ConfigDto>(body);
        if (string.IsNullOrWhiteSpace(config.GitHubAppClientId) ||
            !config.GitHubAppClientId.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-') ||
            string.IsNullOrWhiteSpace(config.ProofField) ||
            !config.ProofField.All(char.IsAsciiLetterOrDigit))
        {
            throw new PatronServiceException((int)status, "invalidConfig",
                "The patron builds service returned an unusable configuration.");
        }

        return new PatronServiceConfig(config.GitHubAppClientId, config.InstallUrl ?? "", config.ProofField);
    }

    public async Task<PatronChallenge> CreateChallengeAsync(
        string token, string pluginId, string catalogUrl, CancellationToken ct)
    {
        var (status, body) = await SendAsync(HttpMethod.Post, "patron/api/catalogs/challenges", token,
            new { pluginId, catalogUrl }, ct);
        EnsureSuccess(status, body);
        var dto = Deserialize<ChallengeDto>(body);
        if (string.IsNullOrWhiteSpace(dto.Id) || !dto.Id.All(char.IsAsciiLetterOrDigit) ||
            string.IsNullOrWhiteSpace(dto.Code) || string.IsNullOrWhiteSpace(dto.Field) ||
            !dto.Field.All(char.IsAsciiLetterOrDigit))
        {
            throw new PatronServiceException((int)status, "invalidChallenge",
                "The patron builds service returned an unusable proof code.");
        }

        return new PatronChallenge(dto.Id, dto.Code, dto.Field, dto.ExpiresAt);
    }

    /// <summary>Records the proof, or throws with code <c>proofNotFound</c> while the catalog does not show it yet.</summary>
    public async Task VerifyChallengeAsync(string token, string challengeId, CancellationToken ct)
    {
        var (status, body) = await SendAsync(HttpMethod.Post,
            $"patron/api/catalogs/challenges/{Uri.EscapeDataString(challengeId)}/verify", token, new { }, ct);
        EnsureSuccess(status, body);
    }

    /// <summary>
    /// Connects a repository. The service's "not installed" answer is a normal outcome here, not
    /// an error: it carries the installation page the author needs next.
    /// </summary>
    public async Task<PatronRepositoryConnection> ConnectRepositoryAsync(
        string token, string repository, CancellationToken ct)
    {
        var (status, body) = await SendAsync(HttpMethod.Post, "patron/api/repositories", token, new { repository }, ct);
        if (status == HttpStatusCode.Conflict && TryDeserialize<ConnectionDto>(body) is { Status: "notInstalled" } pending)
            return new PatronRepositoryConnection(false, null, null, pending.Detail, pending.InstallUrl);
        EnsureSuccess(status, body);
        var dto = Deserialize<ConnectionDto>(body);
        if (dto.Status != "connected" || dto.RepositoryId is not > 0 || string.IsNullOrWhiteSpace(dto.Repository))
            throw new PatronServiceException((int)status, "invalidConnection",
                "The patron builds service returned an unusable repository connection.");
        return new PatronRepositoryConnection(true, dto.RepositoryId, dto.Repository, null, null);
    }

    /// <summary>The game's policy, or null when none is set (code <c>noPatronAccess</c>).</summary>
    public async Task<PatronAccessPolicy?> GetAccessAsync(
        string token, string pluginId, string catalogUrl, string gameId, CancellationToken ct)
    {
        var path = "patron/api/access?pluginId=" + Uri.EscapeDataString(pluginId) +
                   "&catalogUrl=" + Uri.EscapeDataString(catalogUrl) +
                   "&gameId=" + Uri.EscapeDataString(gameId);
        var (status, body) = await SendAsync(HttpMethod.Get, path, token, content: null, ct);
        if (status == HttpStatusCode.NotFound && TryDeserialize<ProblemDto>(body) is { Code: "noPatronAccess" })
            return null;
        EnsureSuccess(status, body);
        var dto = Deserialize<AccessDto>(body);
        if (string.IsNullOrWhiteSpace(dto.CampaignId) || dto.TierIds is not { Count: > 0 })
            throw new PatronServiceException((int)status, "invalidAccess",
                "The patron builds service returned an unusable access setting.");
        return new PatronAccessPolicy(dto.Repository, dto.RepositoryId, dto.CampaignId, dto.TierIds, dto.UpdatedAt);
    }

    public async Task<PatronAccessSaved> SaveAccessAsync(
        string token,
        string pluginId,
        string catalogUrl,
        string gameId,
        string repository,
        IReadOnlyList<string> tierIds,
        string patreonToken,
        CancellationToken ct)
    {
        var (status, body) = await SendAsync(HttpMethod.Put, "patron/api/access", token,
            new { pluginId, catalogUrl, gameId, repository, tierIds, patreonToken }, ct);
        EnsureSuccess(status, body);
        var dto = Deserialize<AccessSavedDto>(body);
        if (string.IsNullOrWhiteSpace(dto.CampaignId) || dto.Tiers is null)
            throw new PatronServiceException((int)status, "invalidAccess",
                "The patron builds service returned an unusable access setting.");
        return new PatronAccessSaved(dto.CampaignId,
            dto.Tiers.Select(tier => new PatronTierTitle(tier.Id ?? "", tier.Title ?? "")).ToArray());
    }

    public async Task<PatronAssetRegistration> RegisterAssetAsync(
        string token, PatronAssetRegistrationRequest request, CancellationToken ct)
    {
        var (status, body) = await SendAsync(HttpMethod.Post, "patron/api/assets", token, request, ct);
        EnsureSuccess(status, body);
        var dto = Deserialize<AssetDto>(body);
        if (string.IsNullOrWhiteSpace(dto.Reference) || string.IsNullOrWhiteSpace(dto.ServerUrl) ||
            string.IsNullOrWhiteSpace(dto.CampaignId) || dto.TierIds is not { Count: > 0 } ||
            string.IsNullOrWhiteSpace(dto.Sha256))
        {
            throw new PatronServiceException((int)status, "invalidAsset",
                "The patron builds service returned an unusable package registration.");
        }

        return new PatronAssetRegistration(dto.Reference, dto.ServerUrl, dto.CampaignId, dto.TierIds, dto.Sha256,
            status == HttpStatusCode.Created);
    }

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(
        HttpMethod method, string relative, string? token, object? content, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, new Uri(BaseAddress, relative));
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.UserAgent.ParseAdd("amm-author");
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (content is not null)
            request.Content = JsonContent.Create(content, options: Json);

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(RequestTimeout);
        try
        {
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.Content.Headers.ContentLength > MaxResponseBytes)
                throw new PatronServiceException((int)response.StatusCode, "responseTooLarge",
                    "The patron builds service sent an oversized response.");
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            using var buffer = new MemoryStream();
            var chunk = new byte[16 * 1024];
            int read;
            while ((read = await stream.ReadAsync(chunk, deadline.Token)) > 0)
            {
                if (buffer.Length + read > MaxResponseBytes)
                    throw new PatronServiceException((int)response.StatusCode, "responseTooLarge",
                        "The patron builds service sent an oversized response.");
                buffer.Write(chunk, 0, read);
            }

            return (response.StatusCode, System.Text.Encoding.UTF8.GetString(buffer.ToArray()));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new PatronServiceException(0, "serviceUnavailable",
                $"The patron builds service at {BaseAddress.Host} did not answer in time. Try again.");
        }
        catch (HttpRequestException)
        {
            throw new PatronServiceException(0, "serviceUnavailable",
                $"The patron builds service at {BaseAddress.Host} could not be reached. Try again.");
        }
    }

    private static void EnsureSuccess(HttpStatusCode status, string body)
    {
        if ((int)status is >= 200 and < 300) return;
        var problem = TryDeserialize<ProblemDto>(body);
        var code = string.IsNullOrWhiteSpace(problem?.Code) ? "http" + (int)status : problem!.Code!;
        var detail = !string.IsNullOrWhiteSpace(problem?.Detail) ? problem!.Detail!
            : status == HttpStatusCode.NotFound
                ? "The patron builds service is not available at this address."
                : $"The patron builds service answered {(int)status}.";
        throw new PatronServiceException((int)status, code, detail);
    }

    private static T Deserialize<T>(string body) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(body, Json)
                   ?? throw new PatronServiceException(0, "invalidResponse",
                       "The patron builds service sent an empty response.");
        }
        catch (JsonException)
        {
            throw new PatronServiceException(0, "invalidResponse",
                "The patron builds service sent a response the CLI cannot read.");
        }
    }

    private static T? TryDeserialize<T>(string body) where T : class
    {
        try { return JsonSerializer.Deserialize<T>(body, Json); }
        catch (JsonException) { return null; }
    }

    private sealed record ConfigDto(string? GitHubAppClientId, string? InstallUrl, string? ProofField);
    private sealed record ChallengeDto(string? Id, string? Code, string? Field, DateTimeOffset ExpiresAt);
    private sealed record ConnectionDto(string? Status, long? RepositoryId, string? Repository, string? Detail, string? InstallUrl);
    private sealed record AccessDto(string? Repository, long RepositoryId, string? CampaignId, List<string>? TierIds, DateTimeOffset UpdatedAt);
    private sealed record TierDto(string? Id, string? Title);
    private sealed record AccessSavedDto(string? CampaignId, List<TierDto>? Tiers);
    private sealed record AssetDto(string? Reference, string? ServerUrl, string? CampaignId, List<string>? TierIds, string? Sha256);
    private sealed record ProblemDto(string? Code, string? Detail);
}
