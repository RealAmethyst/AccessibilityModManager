using System.Net;
using System.Reflection;
using System.Security;
using System.Text.Json;
using AccessibilityModManager.Core.Interfaces;
using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Infrastructure.Patreon;
using AccessibilityModManager.Infrastructure.Security;
using AccessibilityModManager.Infrastructure.Services;
using Serilog;

namespace AccessibilityModManager.PortableTests;

public sealed class PatreonDownloadServerTests
{
    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    [Theory]
    [InlineData("https://accessibilitymods.com/releases/game/1.0/mod.zip", true)]
    [InlineData("https://downloads.accessibilitymods.com/releases/game/1.0/mod.zip", true)]
    [InlineData("https://Downloads.AccessibilityMods.com/releases/game/1.0/mod.zip", true)]
    [InlineData("https://accessibilitymods.com:443/releases/game/1.0/mod.zip", true)]
    [InlineData("http://accessibilitymods.com/releases/game/1.0/mod.zip", false)]
    [InlineData("https://accessibilitymods.com:8443/releases/game/1.0/mod.zip", false)]
    [InlineData("https://user@accessibilitymods.com/releases/game/1.0/mod.zip", false)]
    [InlineData("https://accessibilitymods.com.example.org/mod.zip", false)]
    [InlineData("https://evil-accessibilitymods.com/mod.zip", false)]
    [InlineData("https://other.accessibilitymods.com/mod.zip", false)]
    [InlineData("https://example.org/mod.zip", false)]
    [InlineData("/releases/game/1.0/mod.zip", false)]
    public void Only_the_download_service_may_receive_a_patreon_token(string url, bool trusted) =>
        Assert.Equal(trusted, PatreonDownloadServer.IsTrusted(url));

    [Fact]
    public async Task A_foreign_server_is_refused_before_any_request_is_sent()
    {
        var handler = new RecordingHandler();
        var service = SignedInService(handler, Account(scopes: null));

        var destination = Path.Combine(Path.GetTempPath(), "amm-test-" + Guid.NewGuid().ToString("N") + ".zip");
        var ex = await Assert.ThrowsAsync<SecurityException>(() =>
            service.DownloadFromServerAsync("https://example.org/mod.zip", destination, null, CancellationToken.None));

        Assert.Contains("example.org", ex.Message);
        Assert.Empty(handler.Requests);
        Assert.False(File.Exists(destination));
    }

    [Fact]
    public async Task The_download_service_receives_the_token()
    {
        var handler = new RecordingHandler();
        var service = SignedInService(handler, Account(scopes: null));
        var destination = Path.Combine(Path.GetTempPath(), "amm-test-" + Guid.NewGuid().ToString("N") + ".zip");
        try
        {
            await service.DownloadFromServerAsync("https://downloads.accessibilitymods.com/releases/game/1.0/mod.zip",
                destination, null, CancellationToken.None);

            var request = Assert.Single(handler.Requests);
            Assert.Equal("downloads.accessibilitymods.com", request.Host);
            Assert.Equal("Bearer access-token", request.Authorization);
            Assert.Equal("zip", await File.ReadAllTextAsync(destination));
        }
        finally
        {
            File.Delete(destination);
        }
    }

    [Theory]
    [InlineData("https://downloads.accessibilitymods.com/releases/game/1.0/mod.zip", null, true)]
    [InlineData("https://example.org/mod.zip", null, false)]
    [InlineData("https://downloads.accessibilitymods.com/releases/game/1.0/mod.zip", "https://downloads.accessibilitymods.com/releases/game/1.0/linux.zip", true)]
    [InlineData("https://downloads.accessibilitymods.com/releases/game/1.0/mod.zip", "https://example.org/linux.zip", false)]
    public void A_gated_release_naming_another_server_is_dropped_alone(string serverUrl, string? linuxUrl, bool kept)
    {
        var gated = new ModRelease
        {
            GameId = "game", PluginId = "author", Version = "1.0", Channel = "beta", TargetPlatform = "windows",
            Sha256 = new string('a', 64),
            Patreon = new PatreonGate { CampaignId = "1", TierIds = ["2"], ServerUrl = serverUrl },
            LinuxPackage = linuxUrl is null ? null : new ReleasePackage
            {
                TargetPlatform = "proton", Sha256 = new string('b', 64), PackageUrl = new Uri(linuxUrl)
            }
        };
        var publicRelease = new ModRelease
        {
            GameId = "game", PluginId = "author", Version = "0.9", Channel = "stable", TargetPlatform = "windows",
            Sha256 = new string('c', 64), PackageUrl = new Uri("https://github.com/author/mod/releases/download/v0.9/mod.zip"),
            LinuxPackage = new ReleasePackage
            {
                TargetPlatform = "proton", Sha256 = new string('d', 64),
                PackageUrl = new Uri("https://github.com/author/mod/releases/download/v0.9/linux.zip")
            }
        };
        var index = new PluginRepoIndex
        {
            PluginId = "author", RepoVersion = "1", GeneratedAt = DateTime.UnixEpoch,
            Games = [new GameDefinition { GameId = "game", DisplayName = "Game" }],
            ReleasesByGameId = new() { ["game"] = [gated, publicRelease] }
        };

        var report = PluginIndexValidation.Validate("author", JsonSerializer.Serialize(index, Json));

        Assert.Empty(report.TrustErrors);
        var versions = report.Index.ReleasesByGameId["game"].Select(release => release.Version).ToArray();
        Assert.Equal(kept ? ["1.0", "0.9"] : ["0.9"], versions);
        if (kept) Assert.Empty(report.UnobtainableReleases);
        else Assert.Contains("accessibilitymods.com", Assert.Single(report.UnobtainableReleases));
    }

    [Theory]
    [InlineData(null, "other-campaign", true)]
    [InlineData(null, PatreonAppRegistry.ManagerClientCampaignId, false)]
    [InlineData(new[] { "identity", "campaigns" }, "other-campaign", true)]
    [InlineData(new[] { "identity", PatreonAppRegistry.MembershipsScope }, "other-campaign", false)]
    public void Only_an_older_session_is_asked_to_sign_in_again_for_another_creator(
        string[]? scopes, string campaignId, bool expected)
    {
        var service = SignedInService(new RecordingHandler(), Account(scopes));
        var gate = new PatreonGate { CampaignId = campaignId, TierIds = ["tier"] };

        Assert.Equal(expected, service.NeedsSignInAgainFor(gate));
        Assert.False(service.IsEntitled(gate));
    }

    [Fact]
    public void An_entitled_or_signed_out_user_is_not_asked_to_sign_in_again()
    {
        var gate = new PatreonGate { CampaignId = "other-campaign", TierIds = ["tier"] };
        var entitled = SignedInService(new RecordingHandler(), Account(scopes: null));
        Cache(entitled).Set([new PatreonMembership { CampaignId = "other-campaign", CurrentlyEntitledTierIds = ["tier"] }]);

        Assert.True(entitled.IsEntitled(gate));
        Assert.False(entitled.NeedsSignInAgainFor(gate));
        Assert.False(Service(new RecordingHandler()).NeedsSignInAgainFor(gate));
    }

    [Fact]
    public void The_manager_asks_patreon_for_memberships_in_every_campaign() =>
        Assert.Contains(PatreonAppRegistry.MembershipsScope, PatreonAppRegistry.Manager.Scopes);

    [Fact]
    public async Task A_refreshed_token_keeps_the_scopes_the_session_was_authorized_with()
    {
        var handler = new RecordingHandler("""{"access_token":"new","refresh_token":"r2","expires_in":2678400,"scope":"identity","token_type":"Bearer"}""");
        var client = new PatreonClient(new HttpClient(handler), PatreonAppRegistry.Manager, Logger());
        var scopes = PatreonAppRegistry.Manager.Scopes.ToList();

        var refreshed = await client.RefreshAsync(Account(scopes.ToArray()), CancellationToken.None);

        Assert.Equal("new", refreshed.AccessToken);
        Assert.Equal(scopes, refreshed.AuthorizedScopes);
        var restored = JsonSerializer.Deserialize<PatreonAccount>(JsonSerializer.Serialize(refreshed))!;
        Assert.Equal(scopes, restored.AuthorizedScopes);
    }

    [Fact]
    public void A_linux_release_awaiting_a_new_sign_in_explains_why_it_cannot_install()
    {
        var game = new GameDefinition { GameId = "game", DisplayName = "Game", SteamAppId = "123" };
        var release = new ModRelease
        {
            GameId = "game", PluginId = "author", Version = "1.0", Channel = "beta", TargetPlatform = "proton",
            Sha256 = new string('a', 64),
            Patreon = new PatreonGate { CampaignId = "other", TierIds = ["tier"], ServerUrl = "https://downloads.accessibilitymods.com/x.zip" }
        };
        var author = new LinuxAuthorEntry(CatalogSource.FromUserSource(new UserPluginSource
        {
            PluginId = "author", IndexUrl = "https://example.org/index.json"
        }), null);
        var mod = new LinuxModEntry(author, game, [release], null, null, null, null, null)
        {
            ReleasesNeedingPatreonSignIn = new HashSet<ModRelease> { release }
        };

        Assert.Equal(PatreonService.SignInAgainMessage, mod.InstallUnavailableReason(release));
    }

    [Fact]
    public void A_release_awaiting_a_new_sign_in_is_not_an_update_and_not_the_default_choice()
    {
        var game = new GameDefinition { GameId = "game", DisplayName = "Game", SteamAppId = "123" };
        ModRelease Release(string version, PatreonGate? gate) => new()
        {
            GameId = "game", PluginId = "author", Version = version, Channel = "stable", TargetPlatform = "proton",
            Sha256 = new string('a', 64), Patreon = gate,
            PackageUrl = gate is null ? new Uri("https://example.org/mod.zip") : null
        };
        var publicUpdate = Release("1.1", null);
        var gated = Release("1.2", new PatreonGate
        {
            CampaignId = "other", TierIds = ["tier"], ServerUrl = "https://downloads.accessibilitymods.com/x.zip"
        });
        var author = new LinuxAuthorEntry(CatalogSource.FromUserSource(new UserPluginSource
        {
            PluginId = "author", IndexUrl = "https://example.org/index.json"
        }), null);
        LinuxModEntry Mod(string? installed, params ModRelease[] releases) =>
            new(author, game, releases, null, installed, installed is null ? null : ReleaseTarget.Proton, null, null)
            {
                ReleasesNeedingPatreonSignIn = new HashSet<ModRelease> { gated }
            };

        Assert.Same(publicUpdate, Mod("1.0", gated, publicUpdate).NewestUpdate("stable"));
        Assert.Null(Mod("1.0", gated).NewestUpdate("stable"));
        Assert.Same(publicUpdate, Mod(null, gated, publicUpdate).NewestRelease("stable"));
        Assert.Same(gated, Mod(null, gated).NewestRelease("stable"));
    }

    [Theory]
    [InlineData("123", "Install this game through Steam to install the mod.")]
    [InlineData(null, "Choose the game's installation folder first.")]
    public void An_undetected_steam_game_is_installed_through_steam_not_by_folder(string? steamAppId, string reason)
    {
        var game = new GameDefinition { GameId = "game", DisplayName = "Game", SteamAppId = steamAppId };
        var release = new ModRelease
        {
            GameId = "game", PluginId = "author", Version = "1.0", Channel = "stable", TargetPlatform = "proton",
            Sha256 = new string('a', 64), PackageUrl = new Uri("https://example.org/mod.zip")
        };
        var author = new LinuxAuthorEntry(CatalogSource.FromUserSource(new UserPluginSource
        {
            PluginId = "author", IndexUrl = "https://example.org/index.json"
        }), null);
        var mod = new LinuxModEntry(author, game, [release], null, null, null, null, null);

        Assert.Equal(steamAppId is not null, mod.IsSteamGame);
        Assert.Equal(reason, mod.InstallUnavailableReason(release));
    }

    private static PatreonAccount Account(string[]? scopes) => new()
    {
        AccessToken = "access-token", RefreshToken = "refresh-token",
        ExpiresAt = DateTime.UtcNow.AddDays(30), UserId = "user",
        AuthorizedScopes = scopes?.ToList()
    };

    private static PatreonService Service(RecordingHandler handler)
    {
        var http = new HttpClient(handler);
        return new PatreonService(new PatreonClient(http, PatreonAppRegistry.Manager, Logger()),
            new NoAccountStore(), new PatreonEntitlementCache(), http, Logger());
    }

    private static PatreonService SignedInService(RecordingHandler handler, PatreonAccount account)
    {
        var service = Service(handler);
        typeof(PatreonService).GetField("_currentAccount", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(service, account);
        return service;
    }

    private static IPatreonEntitlementCache Cache(PatreonService service) =>
        (IPatreonEntitlementCache)typeof(PatreonService)
            .GetField("_cache", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service)!;

    private static ILogger Logger() => new LoggerConfiguration().CreateLogger();

    private sealed class NoAccountStore : IPatreonAccountStore
    {
        public Task<PatreonAccount?> LoadAsync() => Task.FromResult<PatreonAccount?>(null);
        public Task SaveAsync(PatreonAccount account) => Task.CompletedTask;
        public Task ClearAsync() => Task.CompletedTask;
    }

    private sealed class RecordingHandler(string body = "zip") : HttpMessageHandler
    {
        public List<(string Host, string? Authorization)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add((request.RequestUri!.Host, request.Headers.Authorization?.ToString()));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }
}
