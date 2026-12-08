using System.Net.Http.Headers;
using System.Text.Json;

namespace AccessibilityModManager.Authoring.Services;

public sealed record DeviceCodeGrant(
    string DeviceCode,
    string UserCode,
    string VerificationUri,
    int ExpiresInSeconds,
    int IntervalSeconds);

public sealed record GitHubUserToken(string AccessToken, DateTimeOffset? ExpiresAt);

/// <summary>A device-flow sign-in that ended without a token, with a reason written for the author.</summary>
public sealed class DeviceFlowException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// GitHub's device flow for a GitHub App, which needs only the App's public client id: request a
/// device and user code, let the author enter the user code on github.com, and poll for the user
/// access token no faster than GitHub's interval. See
/// https://docs.github.com/en/apps/creating-github-apps/authenticating-with-a-github-app/generating-a-user-access-token-for-a-github-app#using-the-device-flow-to-generate-a-user-access-token
/// </summary>
public sealed class GitHubDeviceFlowClient(
    HttpClient http,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    public const string DeviceCodeUrl = "https://github.com/login/device/code";
    public const string AccessTokenUrl = "https://github.com/login/oauth/access_token";
    public const string UserUrl = "https://api.github.com/user";
    private const string DeviceGrantType = "urn:ietf:params:oauth:grant-type:device_code";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    public async Task<DeviceCodeGrant> StartAsync(string clientId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        using var document = await PostFormAsync(DeviceCodeUrl,
            new Dictionary<string, string> { ["client_id"] = clientId }, ct);
        var root = document.RootElement;
        if (Text(root, "error") is { } error)
            throw new DeviceFlowException(error, Text(root, "error_description") ?? $"GitHub refused the sign-in request ({error}).");

        var deviceCode = Text(root, "device_code");
        var userCode = Text(root, "user_code");
        var verification = Text(root, "verification_uri");
        if (string.IsNullOrWhiteSpace(deviceCode) || string.IsNullOrWhiteSpace(userCode) ||
            !Uri.TryCreate(verification, UriKind.Absolute, out var verificationUri) ||
            verificationUri.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(verificationUri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
        {
            throw new DeviceFlowException("invalidResponse", "GitHub returned an unusable sign-in code.");
        }

        return new DeviceCodeGrant(deviceCode, userCode, verificationUri.AbsoluteUri,
            Number(root, "expires_in") is > 0 and var expires ? expires : 900,
            Number(root, "interval") is > 0 and var interval ? interval : 5);
    }

    /// <summary>
    /// Polls until the author approves, declines, or the code expires. <c>slow_down</c> raises the
    /// interval to the value GitHub sends, or by five seconds when it sends none.
    /// </summary>
    public async Task<GitHubUserToken> PollAsync(string clientId, DeviceCodeGrant grant, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(clientId);
        ArgumentNullException.ThrowIfNull(grant);
        var interval = Math.Max(1, grant.IntervalSeconds);
        var waited = 0;
        while (true)
        {
            if (waited + interval > grant.ExpiresInSeconds)
                throw Expired();
            await _delay(TimeSpan.FromSeconds(interval), ct);
            waited += interval;

            using var document = await PostFormAsync(AccessTokenUrl, new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["device_code"] = grant.DeviceCode,
                ["grant_type"] = DeviceGrantType
            }, ct);
            var root = document.RootElement;
            if (Text(root, "access_token") is { Length: > 0 } token)
            {
                DateTimeOffset? expiresAt = Number(root, "expires_in") is > 0 and var seconds
                    ? DateTimeOffset.UtcNow.AddSeconds(seconds)
                    : null;
                return new GitHubUserToken(token, expiresAt);
            }

            switch (Text(root, "error"))
            {
                case "authorization_pending":
                    continue;
                case "slow_down":
                    interval = Number(root, "interval") is > 0 and var next ? Math.Max(next, interval) : interval + 5;
                    continue;
                case "expired_token" or "token_expired":
                    throw Expired();
                case "access_denied":
                    throw new DeviceFlowException("access_denied", "The sign-in was declined on GitHub.");
                case { } other:
                    throw new DeviceFlowException(other,
                        Text(root, "error_description") ?? $"GitHub refused the sign-in ({other}).");
                default:
                    throw new DeviceFlowException("invalidResponse", "GitHub returned an unusable sign-in response.");
            }
        }
    }

    /// <summary>The signed-in account's login, for status output. Null when GitHub does not say.</summary>
    public async Task<string?> GetLoginAsync(string accessToken, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, UserUrl);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.UserAgent.ParseAdd("amm-author");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(RequestTimeout);
        using var response = await http.SendAsync(request, deadline.Token);
        if (!response.IsSuccessStatusCode) return null;
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(deadline.Token));
        return Text(document.RootElement, "login");
    }

    private async Task<JsonDocument> PostFormAsync(string url, Dictionary<string, string> form, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new FormUrlEncodedContent(form)
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.UserAgent.ParseAdd("amm-author");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(RequestTimeout);
        try
        {
            using var response = await http.SendAsync(request, deadline.Token);
            var body = await response.Content.ReadAsStringAsync(deadline.Token);
            try
            {
                var document = JsonDocument.Parse(body);
                if (document.RootElement.ValueKind == JsonValueKind.Object) return document;
                document.Dispose();
            }
            catch (JsonException)
            {
            }

            throw new DeviceFlowException("invalidResponse",
                $"GitHub answered the sign-in request with {(int)response.StatusCode} and no usable response.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new DeviceFlowException("timeout", "GitHub did not answer the sign-in request in time. Try again.");
        }
        catch (HttpRequestException)
        {
            throw new DeviceFlowException("unreachable", "GitHub could not be reached. Try again.");
        }
    }

    private static DeviceFlowException Expired() =>
        new("expired_token", "The sign-in code expired before it was entered. Run the sign-in command again.");

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static int Number(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var number)
            ? number
            : 0;
}
