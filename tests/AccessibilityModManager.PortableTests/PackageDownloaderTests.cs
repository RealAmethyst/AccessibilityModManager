using System.Net;
using System.Reflection;
using System.Security;
using System.Text.Json;
using AccessibilityModManager.Core.Interfaces;
using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Infrastructure.Patreon;
using AccessibilityModManager.Infrastructure.Services;
using Serilog;

namespace AccessibilityModManager.PortableTests;

public sealed class PackageDownloaderTests : IDisposable
{
    private static readonly Uri Hosted = new("https://accessibilitymods.com/releases/game/1.0/mod.zip");
    private const string Link = "https://downloads.accessibilitymods.com/api/v1/downloads/links/";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "amm-downloads-" + Guid.NewGuid().ToString("N"));
    private readonly FakeService _service = new();

    private string Destination => Path.Combine(_root, "package.zip");

    public PackageDownloaderTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("https://github.com/author/mod/releases/download/v1/mod.zip")]
    [InlineData("https://example.org/releases/game/1.0/mod.zip")]
    [InlineData("https://accessibilitymods.com.example.org/releases/game/1.0/mod.zip")]
    public async Task A_package_hosted_elsewhere_is_downloaded_from_its_own_address(string address)
    {
        await Downloader().DownloadAsync(new Uri(address), Destination);

        Assert.Equal([$"GET {address}"], _service.Requests);
        Assert.Equal("package", await File.ReadAllTextAsync(Destination));
        Assert.False(File.Exists(Path.Combine(_root, "download-installation.json")));
    }

    [Theory]
    [InlineData("https://accessibilitymods.com/releases/game/1.0/mod.zip")]
    [InlineData("https://downloads.accessibilitymods.com/releases/game/1.0/mod.zip")]
    public async Task A_package_on_the_service_is_downloaded_from_a_new_link(string address)
    {
        await Downloader().DownloadAsync(new Uri(address), Destination);

        Assert.Equal(["POST installations", "POST links", $"GET {Link}1"], _service.Requests);
        Assert.Equal(address, _service.LinkBodies.Single().GetProperty("packageUrl").GetString());
        Assert.Equal("package", await File.ReadAllTextAsync(Destination));
    }

    [Fact]
    public async Task The_installation_is_registered_once_and_every_download_gets_its_own_link()
    {
        await Downloader().DownloadAsync(Hosted, Destination);
        await Downloader().DownloadAsync(Hosted, Destination);

        Assert.Single(_service.Requests, "POST installations");
        Assert.Contains($"GET {Link}1", _service.Requests);
        Assert.Contains($"GET {Link}2", _service.Requests);
        Assert.All(_service.LinkBodies, body => Assert.Equal("installation-1", body.GetProperty("installation").GetString()));
    }

    [Fact]
    public async Task A_registration_the_service_no_longer_knows_is_replaced()
    {
        await Downloader().DownloadAsync(Hosted, Destination);
        _service.KnownInstallation = "installation-2";
        await Downloader().DownloadAsync(Hosted, Destination);

        Assert.Equal(2, _service.Requests.Count(r => r == "POST installations"));
        Assert.Equal("installation-2", _service.LinkBodies[^1].GetProperty("installation").GetString());
    }

    [Fact]
    public async Task A_service_that_rejects_new_registrations_does_not_loop()
    {
        _service.KnownInstallation = "never issued";
        await Assert.ThrowsAsync<DownloadFailedException>(() => Downloader().DownloadAsync(Hosted, Destination));
        Assert.Single(_service.Requests, "POST installations");
    }

    [Fact]
    public async Task A_damaged_registration_file_is_replaced()
    {
        await File.WriteAllTextAsync(Path.Combine(_root, "download-installation.json"), "{ not json");
        await Downloader().DownloadAsync(Hosted, Destination);
        Assert.Equal("package", await File.ReadAllTextAsync(Destination));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_interrupted_download_starts_over_with_a_new_link(bool midTransfer)
    {
        _service.FailDownloads = 2;
        _service.FailMidTransfer = midTransfer;
        await Downloader().DownloadAsync(Hosted, Destination);

        Assert.Equal([$"GET {Link}1", $"GET {Link}2", $"GET {Link}3"], _service.Requests.Where(r => r.StartsWith("GET")));
        Assert.Equal("package", await File.ReadAllTextAsync(Destination));
    }

    [Fact]
    public async Task A_download_that_keeps_failing_stops_after_three_attempts()
    {
        _service.FailDownloads = 10;
        var ex = await Assert.ThrowsAsync<DownloadFailedException>(() => Downloader().DownloadAsync(Hosted, Destination));
        Assert.StartsWith("The download was interrupted.", ex.Message);
        Assert.Equal(3, _service.Requests.Count(r => r.StartsWith("GET")));
    }

    [Theory]
    [InlineData("offline")]
    [InlineData("restarting")]
    [InlineData("timeout")]
    public async Task A_service_that_is_briefly_unavailable_is_asked_again(string outage)
    {
        await Downloader().DownloadAsync(Hosted, Destination);
        _service.Outages = new Queue<string>([outage, outage]);
        var steps = new List<ProgressInfo>();
        await Downloader().DownloadAsync(Hosted, Destination, new Recorder(steps));

        Assert.Equal("package", await File.ReadAllTextAsync(Destination));
        Assert.Equal(2, steps.Count(s => s.StatusText == "The download was interrupted. Starting it again."));
    }

    [Fact]
    public async Task Cancelling_stops_without_another_attempt()
    {
        using var cancel = new CancellationTokenSource();
        _service.OnDownload = cancel.Cancel;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Downloader().DownloadAsync(Hosted, Destination, ct: cancel.Token));
        Assert.Single(_service.Requests, r => r.StartsWith("GET"));
    }

    [Fact]
    public async Task A_problem_writing_the_file_is_not_retried()
    {
        Directory.CreateDirectory(Destination);
        await Assert.ThrowsAnyAsync<Exception>(() => Downloader().DownloadAsync(Hosted, Destination));
        Assert.Single(_service.Requests, r => r.StartsWith("GET"));
    }

    [Theory]
    [InlineData(-400)]
    [InlineData(3)]
    public async Task A_computer_with_the_wrong_time_uses_the_service_time(int daysWrong)
    {
        _service.CheckTime = true;
        PackageDownloader.RequestExtension = (body, now) => body["sentAt"] = now.ToUnixTimeSeconds();
        try
        {
            await Downloader(clock: new WrongClock(TimeSpan.FromDays(daysWrong))).DownloadAsync(Hosted, Destination);
        }
        finally { PackageDownloader.RequestExtension = null; }
        Assert.Equal("package", await File.ReadAllTextAsync(Destination));
        Assert.Equal(2, _service.LinkBodies.Count);
    }

    private sealed class WrongClock(TimeSpan difference) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + difference;
    }

    [Fact]
    public async Task A_refusal_gives_the_service_reason_and_is_not_retried()
    {
        _service.Refusal = (HttpStatusCode.TooManyRequests, "too_many_downloads", "Too many downloads in the last hour. Try again later.");
        var ex = await Assert.ThrowsAsync<DownloadFailedException>(() => Downloader().DownloadAsync(Hosted, Destination));
        Assert.Equal("Too many downloads in the last hour. Try again later.", ex.Message);
        Assert.Single(_service.Requests, "POST links");
    }

    [Fact]
    public async Task A_link_to_another_server_is_not_followed()
    {
        _service.LinkBase = "https://example.org/";
        await Assert.ThrowsAsync<SecurityException>(() => Downloader().DownloadAsync(Hosted, Destination));
        Assert.DoesNotContain(_service.Requests, r => r.StartsWith("GET"));
    }

    [Fact]
    public async Task The_patreon_sign_in_is_sent_only_when_the_service_requires_it()
    {
        await Downloader(signedIn: true).DownloadAsync(Hosted, Destination);
        Assert.All(_service.Authorizations, Assert.Null);

        _service.RequireSignIn = true;
        await Downloader(signedIn: true).DownloadAsync(Hosted, Destination);
        // The link request is the only one that carries it; the download itself does not.
        Assert.Equal("Bearer access-token", Assert.Single(_service.Authorizations, a => a is not null));
        Assert.Null(_service.Authorizations[^1]);
    }

    [Fact]
    public async Task A_patreon_token_that_ended_early_is_refreshed_once()
    {
        _service.RequireSignIn = true;
        _service.ValidToken = "Bearer new-token";
        await Downloader(signedIn: true).DownloadAsync(Hosted, Destination);
        Assert.Equal("package", await File.ReadAllTextAsync(Destination));

        _service.ValidToken = "Bearer nothing";
        var ex = await Assert.ThrowsAsync<DownloadFailedException>(() =>
            Downloader(signedIn: true).DownloadAsync(Hosted, Destination));
        Assert.Equal("Sign in to Patreon to download this mod.", ex.Message);
    }

    [Fact]
    public async Task A_signed_out_player_is_told_to_sign_in_when_the_service_requires_it()
    {
        _service.RequireSignIn = true;
        var ex = await Assert.ThrowsAsync<DownloadFailedException>(() => Downloader().DownloadAsync(Hosted, Destination));
        Assert.Equal("Sign in to Patreon to download this mod.", ex.Message);
    }

    private PackageDownloader Downloader(bool signedIn = false, TimeProvider? clock = null)
    {
        var logger = new LoggerConfiguration().CreateLogger();
        var http = new HttpClient(_service, disposeHandler: false);
        var patreon = new PatreonService(new PatreonClient(http, PatreonAppRegistry.Manager, logger),
            new NoAccountStore(), new PatreonEntitlementCache(), http, logger);
        if (signedIn)
            typeof(PatreonService).GetField("_currentAccount", BindingFlags.NonPublic | BindingFlags.Instance)!
                .SetValue(patreon, new PatreonAccount
                {
                    AccessToken = "access-token", RefreshToken = "refresh-token",
                    ExpiresAt = DateTime.UtcNow.AddDays(30), UserId = "user"
                });
        return new PackageDownloader(new PluginRepoClient(http, logger, _root), http, patreon, logger, _root, [TimeSpan.Zero, TimeSpan.Zero],
            clock);
    }

    private sealed class Recorder(List<ProgressInfo> steps) : IProgress<ProgressInfo>
    {
        public void Report(ProgressInfo value) => steps.Add(value);
    }

    private sealed class NoAccountStore : IPatreonAccountStore
    {
        public Task<PatreonAccount?> LoadAsync() => Task.FromResult<PatreonAccount?>(null);
        public Task SaveAsync(PatreonAccount account) => Task.CompletedTask;
        public Task ClearAsync() => Task.CompletedTask;
    }

    /// <summary>The download service's answers.</summary>
    private sealed class FakeService : HttpMessageHandler
    {
        private int _registrations, _links;

        public List<string> Requests { get; } = [];
        public List<string?> Authorizations { get; } = [];
        public List<JsonElement> LinkBodies { get; } = [];
        public string? KnownInstallation { get; set; }
        public string LinkBase { get; set; } = Link;
        public bool RequireSignIn { get; set; }
        public bool CheckTime { get; set; }
        public string? ValidToken { get; set; }
        public Queue<string> Outages { get; set; } = [];
        public Action? OnDownload { get; set; }
        public int FailDownloads { get; set; }
        public bool FailMidTransfer { get; set; }
        public (HttpStatusCode Status, string Code, string Title)? Refusal { get; set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            const string service = "https://accessibilitymods.com/api/v1/downloads/";
            var address = request.RequestUri!.AbsoluteUri;
            if (request.RequestUri.Host.EndsWith("patreon.com")) return Patreon(request);
            Requests.Add($"{request.Method} {(request.Method == HttpMethod.Post ? address.Replace(service, "") : address)}");
            Authorizations.Add(request.Headers.Authorization?.ToString());

            if (Outages.TryDequeue(out var outage))
                return outage switch
                {
                    "offline" => throw new HttpRequestException("no network"),
                    "timeout" => throw new TaskCanceledException("timeout", new TimeoutException()),
                    _ => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>", null, "text/html") }
                };

            if (address == service + "installations") return Answer(new { installation = $"installation-{++_registrations}" });
            if (address == service + "links")
            {
                var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)).RootElement;
                LinkBodies.Add(body);
                if (CheckTime && Math.Abs(body.GetProperty("sentAt").GetInt64() - DateTimeOffset.UtcNow.ToUnixTimeSeconds()) > 300)
                {
                    var expired = Problem(HttpStatusCode.BadRequest, "request_expired", "Out of date.");
                    expired.Headers.Date = DateTimeOffset.UtcNow;
                    return expired;
                }
                if (Refusal is { } refusal) return Problem(refusal.Status, refusal.Code, refusal.Title);
                if (KnownInstallation is not null && body.GetProperty("installation").GetString() != KnownInstallation)
                    return Problem(HttpStatusCode.Unauthorized, "unknown_installation", "Not registered.");
                if (RequireSignIn && (request.Headers.Authorization is null ||
                                      (ValidToken is not null && Authorizations[^1] != ValidToken)))
                    return Problem(HttpStatusCode.Unauthorized, "sign_in_required", "Sign in to Patreon to download this mod.");
                return Answer(new { url = LinkBase + ++_links, startWithinSeconds = 120 });
            }

            OnDownload?.Invoke();
            ct.ThrowIfCancellationRequested();
            if (FailDownloads-- > 0)
                return FailMidTransfer
                    ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new DroppedStream()) }
                    : throw new HttpRequestException("connection failed");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("package") };
        }

        /// <summary>Accepts only a refreshed token, as Patreon does after ending the old one.</summary>
        private static HttpResponseMessage Patreon(HttpRequestMessage request) =>
            request.RequestUri!.AbsolutePath.EndsWith("/token")
                ? Answer(new { access_token = "new-token", refresh_token = "r2", expires_in = 2678400, scope = "identity", token_type = "Bearer" })
                : request.Headers.Authorization?.Parameter == "new-token"
                    ? Answer(new { data = new { id = "user", type = "user", attributes = new { full_name = "Player" } }, included = Array.Empty<object>() })
                    : new HttpResponseMessage(HttpStatusCode.Unauthorized);

        private static HttpResponseMessage Problem(HttpStatusCode status, string code, string title) =>
            Answer(new { code, title }, status);

        private static HttpResponseMessage Answer(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = System.Net.Http.Json.JsonContent.Create(body) };
    }

    /// <summary>A body whose connection drops after the first bytes.</summary>
    private sealed class DroppedStream : MemoryStream
    {
        private bool _started;

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_started) throw new IOException("Received an unexpected EOF from the transport stream.");
            _started = true;
            buffer.Span[0] = (byte)'p';
            return ValueTask.FromResult(1);
        }
    }
}
