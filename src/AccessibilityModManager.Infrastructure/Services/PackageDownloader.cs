using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Security;
using System.Text.Json;
using System.Text.Json.Nodes;
using AccessibilityModManager.Core.Interfaces;
using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Infrastructure.Patreon;
using AccessibilityModManager.Infrastructure.Security;
using Serilog;

namespace AccessibilityModManager.Infrastructure.Services;

/// <summary>A download did not happen. The message is written for the player.</summary>
public sealed class DownloadFailedException(string message, Exception? inner = null)
    : InvalidOperationException(message, inner);

/// <summary>
/// Downloads a public release. A package hosted anywhere else, GitHub most commonly, is fetched
/// from its catalog address as it is. One on the Accessibility Mods download service is requested
/// from the service first, which answers with the address to download from.
/// </summary>
public sealed class PackageDownloader
{
    private const int Protocol = 1;
    private const string Service = "https://accessibilitymods.com/api/v1/downloads/";

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly ProductInfoHeaderValue UserAgent = new("AccessibilityModManager",
        (Assembly.GetEntryAssembly() ?? typeof(PackageDownloader).Assembly).GetName().Version?.ToString(3));

    private readonly IPluginRepoClient _repo;
    private readonly HttpClient _http;
    private readonly PatreonService _patreon;
    private readonly ILogger _logger;
    private readonly string _installationPath;
    private readonly TimeSpan[] _retryDelays;
    private readonly TimeProvider _time;

    public PackageDownloader(IPluginRepoClient repo, HttpClient http, PatreonService patreon, ILogger logger,
        string? stateRootOverride = null, TimeSpan[]? retryDelaysOverride = null,
        TimeProvider? time = null)
    {
        _repo = repo;
        _http = http;
        _patreon = patreon;
        _logger = logger;
        _time = time ?? TimeProvider.System;
        // Long enough together for the service to finish a restart.
        _retryDelays = retryDelaysOverride ?? [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10)];
        _installationPath = Path.Combine(stateRootOverride ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "AccessibilityModManager"), "download-installation.json");
    }

    /// <summary>Lets the running program add to a download request. Receives the request and the current time.</summary>
    public static Action<JsonObject, DateTimeOffset>? RequestExtension { get; set; }

    /// <summary>Whether <paramref name="packageUrl"/> is a release on the download service.</summary>
    public static bool NeedsLink(Uri packageUrl) =>
        PatreonDownloadServer.IsTrusted(packageUrl) &&
        packageUrl.AbsolutePath.StartsWith("/releases/", StringComparison.Ordinal);

    public async Task<string> DownloadAsync(Uri packageUrl, string destFile,
        IProgress<ProgressInfo>? progress = null, CancellationToken ct = default)
    {
        if (!NeedsLink(packageUrl))
            return await _repo.DownloadPackageAsync(packageUrl, destFile, progress, ct);

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // A link is spent by the attempt that uses it, so every attempt asks for its own.
                var link = await RequestLinkAsync(packageUrl, ct);
                return await _repo.DownloadPackageAsync(link, destFile, progress, ct);
            }
            catch (Exception ex) when (IsInterrupted(ex, ct))
            {
                _logger.Warning(ex, "Download attempt {Attempt} for {Url} was interrupted", attempt + 1, packageUrl);
                if (attempt == _retryDelays.Length)
                    throw new DownloadFailedException(
                        "The download was interrupted. Check your internet connection and try again.", ex);
                progress?.Report(new ProgressInfo
                {
                    Percentage = 0,
                    StatusText = "The download was interrupted. Starting it again.",
                    StepDescription = "Downloading package"
                });
                await Task.Delay(_retryDelays[attempt], ct);
            }
        }
    }

    private static bool IsInterrupted(Exception ex, CancellationToken ct) => ex switch
    {
        HttpRequestException http => http.StatusCode is null or HttpStatusCode.Gone or
            HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or HttpStatusCode.GatewayTimeout,
        HttpIOException => true,
        // A timeout arrives as a cancellation that nobody asked for.
        OperationCanceledException => !ct.IsCancellationRequested,
        _ => false
    };

    private async Task<Uri> RequestLinkAsync(Uri packageUrl, CancellationToken ct)
    {
        var installation = await LoadInstallationAsync(ct);
        var registeredNow = installation is null;
        installation ??= await RegisterAsync(ct);
        string? patreonToken = null;
        var patreonRefreshed = false;
        TimeSpan? clockDifference = null;

        while (true)
        {
            var body = new JsonObject
            {
                ["protocol"] = Protocol, ["installation"] = installation, ["packageUrl"] = packageUrl.AbsoluteUri
            };
            RequestExtension?.Invoke(body, _time.GetUtcNow() + (clockDifference ?? TimeSpan.Zero));
            using var request = new HttpRequestMessage(HttpMethod.Post, Service + "links") { Content = JsonContent.Create(body) };
            if (patreonToken is not null)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", patreonToken);
            using var response = await SendAsync(request, ct);

            if (response.IsSuccessStatusCode)
            {
                var link = (await response.Content.ReadFromJsonAsync<LinkResponse>(Json, ct))?.Url;
                return Uri.TryCreate(link, UriKind.Absolute, out var url) && PatreonDownloadServer.IsTrusted(url)
                    ? url
                    : throw new SecurityException("The download service returned a link to another server.");
            }

            var problem = await ReadProblemAsync(response, ct);
            switch (problem?.Code)
            {
                // The server's secret changed since this installation registered.
                case "unknown_installation" when !registeredNow:
                    installation = await RegisterAsync(ct);
                    registeredNow = true;
                    continue;
                // This computer's clock is wrong, so go by the service's.
                case "request_expired" when clockDifference is null && response.Headers.Date is { } serverTime:
                    clockDifference = serverTime - _time.GetUtcNow();
                    continue;
                // The Patreon token is sent only when the service says it needs a sign-in.
                case "sign_in_required" when patreonToken is null &&
                                             await ReadPatreonTokenAsync(ct) is { } token:
                    patreonToken = token;
                    continue;
                // Patreon ended this token early. Refreshing replaces it, or signs out if it cannot.
                case "sign_in_required" when patreonToken is not null && !patreonRefreshed &&
                                             await _patreon.RefreshEntitlementsAsync(ct):
                    patreonRefreshed = true;
                    patreonToken = _patreon.CurrentAccount?.AccessToken;
                    continue;
            }

            if (problem is null) ThrowIfUnavailable(response);
            _logger.Warning("The download service declined {Url}: {Status} {Code}",
                packageUrl, (int)response.StatusCode, problem?.Code);
            throw new DownloadFailedException(problem?.Title is { Length: > 0 } title
                ? title
                : $"The download service could not provide this mod. It answered {(int)response.StatusCode}.");
        }
    }

    private async Task<string?> ReadPatreonTokenAsync(CancellationToken ct)
    {
        try { return await _patreon.GetAccessTokenAsync(ct); }
        catch (PatreonUnauthorizedException) { return null; }
    }

    private async Task<string> RegisterAsync(CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, Service + "installations");
        using var response = await SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
            throw new DownloadFailedException("The download service is busy. Try again later.");
        ThrowIfUnavailable(response);
        if (!response.IsSuccessStatusCode)
            throw new DownloadFailedException(
                $"The download service could not provide this mod. It answered {(int)response.StatusCode}.");
        var record = await response.Content.ReadFromJsonAsync<InstallationRecord>(Json, ct);
        if (string.IsNullOrEmpty(record?.Installation))
            throw new InvalidDataException("The download service did not register this installation.");

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_installationPath)!);
            await AtomicJson.WriteAtomicAsync(_installationPath, JsonSerializer.SerializeToUtf8Bytes(record, Json));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.Warning(ex, "Couldn't save the download registration; it will be requested again next time");
        }
        return record.Installation;
    }

    private async Task<string?> LoadInstallationAsync(CancellationToken ct)
    {
        try
        {
            if (!File.Exists(_installationPath)) return null;
            await using var stream = File.OpenRead(_installationPath);
            var record = await JsonSerializer.DeserializeAsync<InstallationRecord>(stream, Json, ct);
            return string.IsNullOrEmpty(record?.Installation) ? null : record.Installation;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.Warning(ex, "Couldn't read the download registration; registering again");
            return null;
        }
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        request.Headers.UserAgent.Add(UserAgent);
        // These answers are small. The limit only has to outlast the service's own check with Patreon.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        return await _http.SendAsync(request, deadline.Token);
    }

    /// <summary>The service itself did not answer, as while it restarts. Worth another attempt.</summary>
    private static void ThrowIfUnavailable(HttpResponseMessage response)
    {
        if (response.StatusCode is HttpStatusCode.BadGateway or HttpStatusCode.ServiceUnavailable or
            HttpStatusCode.GatewayTimeout)
            response.EnsureSuccessStatusCode();
    }

    private static async Task<ProblemResponse?> ReadProblemAsync(HttpResponseMessage response, CancellationToken ct)
    {
        if (response.Content.Headers.ContentType?.MediaType != "application/json") return null;
        try { return await response.Content.ReadFromJsonAsync<ProblemResponse>(Json, ct); }
        catch (JsonException) { return null; }
    }

    private sealed record InstallationRecord(string? Installation);

    private sealed record LinkResponse(string? Url);

    private sealed record ProblemResponse(string? Code, string? Title);
}
