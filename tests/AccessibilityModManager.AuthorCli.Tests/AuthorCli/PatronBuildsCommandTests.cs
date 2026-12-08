using System.Net;
using System.Text.Json;
using AccessibilityModManager.AuthorCli;
using AccessibilityModManager.AuthorCli.Console;
using AccessibilityModManager.Authoring.Workflows;
using AccessibilityModManager.AuthorTool.Services;
using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Tests.Authoring;
using AccessibilityModManager.Tests.Helpers;

namespace AccessibilityModManager.Tests.AuthorCli;

public sealed class PatronBuildsCommandTests : IDisposable
{
    private const string Game = CatalogWorkflowTests.CatalogFixture.PrimaryGameId;
    private readonly string _root;
    private readonly string _project;
    private readonly PatronFixture _server = new();
    private readonly FakePatronGitHub _gitHub = new();
    private readonly FakeUrlOpener _browser = new();
    private readonly RecordingCompleteRelease _complete = new();

    public PatronBuildsCommandTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "amm-patron-cli-" + Guid.NewGuid().ToString("N"));
        _project = Path.Combine(_root, "project");
        Directory.CreateDirectory(_root);
        new IndexFileService(TestLogger.Create()).Save(_project, CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex());
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Theory]
    [InlineData("--asset-name", "renamed.zip")]
    [InlineData("--patreon-gate", "gate.json")]
    public async Task Private_publication_refuses_a_chosen_asset_name_or_gate(string option, string value)
    {
        if (option == "--patreon-gate")
        {
            value = Path.Combine(_root, value);
            await File.WriteAllTextAsync(value, """{"campaignId":"1","tierIds":["2"]}""");
        }

        var run = await InvokeAsync(Args("--yes", "release", "publish", "--game", Game, "--version", "1.0.0",
            "--channel", "beta", "--zip", "package.zip", "--asset-destination", "github-private", option, value));

        Assert.Equal((int)CliExitCode.Validation, run.ExitCode);
        Assert.Equal(0, _complete.Calls);
    }

    [Fact]
    public async Task A_Linux_package_is_refused_for_public_publication()
    {
        var run = await InvokeAsync(Args("--yes", "release", "publish", "--game", Game, "--version", "1.0.0",
            "--channel", "beta", "--repo", "owner/public", "--zip", "package.zip", "--linux-zip", "linux.zip"));

        Assert.Equal((int)CliExitCode.Validation, run.ExitCode);
        Assert.Equal(0, _complete.Calls);
    }

    [Fact]
    public async Task Private_publication_never_uses_the_public_release_repository()
    {
        var config = new AuthorConfigService(TestLogger.Create(), Path.Combine(_root, "config"));
        config.RecordRecent(_project);
        config.SetGameSourceRepo(_project, Game, "owner/public-releases");

        var run = await InvokeAsync(Args("--yes", "release", "publish", "--game", Game, "--version", "1.0.0",
            "--channel", "beta", "--zip", "package.zip", "--linux-zip", "linux.zip", "--asset-destination", "github-private"));

        Assert.Equal((int)CliExitCode.Success, run.ExitCode);
        var request = _complete.LastRequest!;
        Assert.Equal(ReleaseAssetDestination.GitHubPrivate, request.AssetDestination);
        Assert.Equal("", request.Release.SourceRepo);
        Assert.Equal("linux.zip", request.LinuxZipPath);
        Assert.Equal("owner/public-releases", new AuthorConfigService(TestLogger.Create(), Path.Combine(_root, "config"))
            .GetGameSourceRepo(_project, Game));
    }

    [Fact]
    public async Task Patron_access_needs_a_tier_when_a_repository_is_given()
    {
        var run = await InvokeAsync(Args("game", "patron-access", Game, "--repo", PatronFixture.Repository));

        Assert.Equal((int)CliExitCode.Validation, run.ExitCode);
        Assert.Empty(_server.Http.Requests);
    }

    [Fact]
    public async Task Patron_access_sets_and_shows_tiers_by_name()
    {
        var set = await InvokeAsync(Args("game", "patron-access", Game, "--repo", PatronFixture.Repository, "--tier-id", "111"));
        var shown = await InvokeAsync(Args("game", "patron-access", Game));

        Assert.Equal((int)CliExitCode.Success, set.ExitCode);
        Assert.Equal((int)CliExitCode.Success, shown.ExitCode);
        using var document = JsonDocument.Parse(shown.Stdout);
        var tier = document.RootElement.GetProperty("value").GetProperty("tiers")[0];
        Assert.Equal(("111", "Gold"), (tier.GetProperty("id").GetString(), tier.GetProperty("title").GetString()));
        Assert.DoesNotContain(PatronFixture.PatreonToken, set.Stdout + set.Stderr + shown.Stdout);
    }

    [Fact]
    public async Task Pending_connection_exits_with_conflict_and_keeps_the_installation_address()
    {
        _server.ConnectAnswer = (HttpStatusCode.Conflict, PatronFixture.Json(new
        {
            status = "notInstalled", detail = "Install the app on that repository.", installUrl = PatronFixture.InstallUrl
        }));

        var run = await InvokeAsync(Args("patron-builds", "connect", "--repo", PatronFixture.Repository));

        Assert.Equal((int)CliExitCode.Conflict, run.ExitCode);
        using var document = JsonDocument.Parse(run.Stderr.Trim().Split('\n').Last());
        Assert.Equal("repositoryConnectionPending", document.RootElement.GetProperty("status").GetString());
        Assert.Contains("repository_ids[]=4242", document.RootElement.GetProperty("value").GetProperty("installUrl").GetString());
    }

    [Fact]
    public async Task Login_dry_run_requests_nothing()
    {
        var run = await InvokeAsync(Args("--dry-run", "patron-builds", "login"));

        Assert.Equal((int)CliExitCode.Success, run.ExitCode);
        Assert.Empty(_server.Http.Requests);
        Assert.Empty(_browser.Opened);
    }

    [Fact]
    public async Task A_non_default_service_is_named_on_every_patron_command()
    {
        _serviceAddress = new Uri("https://staging.example.com/");
        var status = await InvokeAsync(Args("patron-builds", "status"));
        var access = await InvokeAsync(Args("game", "patron-access", Game));
        _serviceAddress = null;
        var normal = await InvokeAsync(Args("patron-builds", "status"));

        const string notice = "Using the patron builds service at https://staging.example.com, not the default service.";
        Assert.Contains(notice, status.Stderr);
        Assert.Contains(notice, access.Stderr);
        Assert.DoesNotContain("Using the patron builds service", normal.Stderr);
        using var document = JsonDocument.Parse(status.Stdout);
        Assert.Equal("downloads.accessibilitymods.com",
            document.RootElement.GetProperty("value").GetProperty("signedInToOtherService").GetString());
        Assert.Equal((int)CliExitCode.Authentication, access.ExitCode);
        Assert.Empty(_server.Http.Requests);
    }

    private Uri? _serviceAddress;

    private string[] Args(params string[] tail) => ["--project", _project, "--json", "--quiet", .. tail];

    private async Task<(int ExitCode, string Stdout, string Stderr)> InvokeAsync(params string[] args)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var services = CliServices.Create(new CliServiceOverrides(
            Console: new TestConsole(output, error),
            Logger: TestLogger.Create(),
            AuthorConfigDirectory: Path.Combine(_root, "config"),
            LogDirectory: Path.Combine(_root, "logs"),
            GitHubService: _gitHub,
            CompleteReleasePublishWorkflow: _complete,
            PatreonAuthorSession: new FakePatreonSession(),
            HttpClient: new HttpClient(_server.Http),
            PatronSignInStore: FakeSignInStore.SignedIn(),
            CatalogAddressResolver: new FakeCatalogAddress(),
            UrlOpener: _browser,
            PatronServiceAddress: _serviceAddress));
        var exit = await Program.RunAsync(args, services);
        return (exit, output.ToString(), error.ToString());
    }

    private sealed class TestConsole(TextWriter output, TextWriter error) : ICliConsole
    {
        public TextReader In { get; } = new StringReader("");
        public TextWriter Out { get; } = output;
        public TextWriter Error { get; } = error;
        public bool IsInputRedirected => true;
        public void WriteStatus(string message) => Error.WriteLine(message);
    }

    private sealed class RecordingCompleteRelease : ICompleteReleasePublishWorkflow
    {
        public int Calls { get; private set; }
        public CompleteReleasePublishRequest? LastRequest { get; private set; }

        public Task<WorkflowResult<CompleteReleasePublishPreview>> PreviewAsync(
            CompleteReleasePublishRequest request, CancellationToken ct) => throw new NotSupportedException();

        public Task<WorkflowResult<CompleteReleasePublishResult>> PublishAsync(
            CompleteReleasePublishRequest request, bool confirmed, CancellationToken ct)
        {
            Calls++;
            LastRequest = request;
            var release = new ModRelease
            {
                GameId = request.Release.GameId, PluginId = request.Release.PluginId, Version = request.Release.Version,
                Channel = request.Release.Channel, Sha256 = new string('a', 64),
                Patreon = new PatreonGate { CampaignId = "1", TierIds = ["2"], ServerUrl = "https://downloads.accessibilitymods.com/patron/x" }
            };
            return Task.FromResult(new WorkflowResult<CompleteReleasePublishResult>("completeReleasePublished",
                new CompleteReleasePublishResult(release, new string('b', 64), "test", []), ["Published."]));
        }
    }
}
