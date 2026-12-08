using System.Net;
using System.Text.Json;
using AccessibilityModManager.Authoring.Services;
using AccessibilityModManager.Authoring.Workflows;
using AccessibilityModManager.AuthorTool.Services;
using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Infrastructure.Services;
using AccessibilityModManager.Tests.Helpers;

namespace AccessibilityModManager.Tests.Authoring;

public sealed class PatronBuildsWorkflowTests : IDisposable
{
    private readonly string _root;
    private readonly string _project;
    private readonly IndexFileService _indexFiles = new(TestLogger.Create());
    private readonly AuthorConfigService _config;
    private readonly PatronFixture _server = new();
    private readonly FakePatronGitHub _gitHub = new();
    private readonly FakePatreonSession _patreon = new();
    private readonly FakeUrlOpener _browser = new();
    private readonly RecordingIndexWorkflow _indexes;
    private readonly List<TimeSpan> _delays = [];
    private readonly List<string> _notices = [];

    public PatronBuildsWorkflowTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "amm-patron-" + Guid.NewGuid().ToString("N"));
        _project = Path.Combine(_root, "project");
        Directory.CreateDirectory(_root);
        _indexFiles.Save(_project, CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex());
        _config = new AuthorConfigService(TestLogger.Create(), Path.Combine(_root, "config"));
        _indexes = new RecordingIndexWorkflow(_indexFiles);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    private const string Game = CatalogWorkflowTests.CatalogFixture.PrimaryGameId;

    // ---- device flow -------------------------------------------------------------------------

    [Fact]
    public async Task Device_flow_waits_for_pending_honours_slow_down_and_returns_the_token()
    {
        var answers = new Queue<string>([
            """{"error":"authorization_pending"}""",
            """{"error":"slow_down","interval":10}""",
            """{"error":"authorization_pending"}""",
            """{"access_token":"ghu_abc","expires_in":28800,"token_type":"bearer","scope":""}"""
        ]);
        var http = new FakeHttp(_ => (HttpStatusCode.OK, answers.Dequeue()));
        var delays = new List<TimeSpan>();
        var client = new GitHubDeviceFlowClient(new HttpClient(http), (span, _) => { delays.Add(span); return Task.CompletedTask; });

        var token = await client.PollAsync("Iv1.test", new DeviceCodeGrant("dev", "ABCD-1234", "https://github.com/login/device", 900, 5),
            CancellationToken.None);

        Assert.Equal("ghu_abc", token.AccessToken);
        Assert.InRange(token.ExpiresAt!.Value, DateTimeOffset.UtcNow.AddHours(7.9), DateTimeOffset.UtcNow.AddHours(8.1));
        Assert.Equal([5, 5, 10, 10], delays.Select(span => (int)span.TotalSeconds));
        Assert.All(http.Requests, request =>
        {
            Assert.Equal(GitHubDeviceFlowClient.AccessTokenUrl, request.Url);
            Assert.Contains("grant_type=urn%3Aietf%3Aparams%3Aoauth%3Agrant-type%3Adevice_code", request.Body);
            Assert.DoesNotContain("client_secret", request.Body);
        });
    }

    [Fact]
    public async Task Device_flow_slow_down_without_an_interval_adds_five_seconds()
    {
        var answers = new Queue<string>([
            """{"error":"slow_down"}""",
            """{"access_token":"ghu_abc"}"""
        ]);
        var delays = new List<TimeSpan>();
        var client = new GitHubDeviceFlowClient(new HttpClient(new FakeHttp(_ => (HttpStatusCode.OK, answers.Dequeue()))),
            (span, _) => { delays.Add(span); return Task.CompletedTask; });

        var token = await client.PollAsync("Iv1.test", new DeviceCodeGrant("dev", "CODE", "https://github.com/login/device", 900, 5),
            CancellationToken.None);

        Assert.Null(token.ExpiresAt);
        Assert.Equal([5, 10], delays.Select(span => (int)span.TotalSeconds));
    }

    [Theory]
    [InlineData("expired_token", "expired_token")]
    [InlineData("access_denied", "access_denied")]
    public async Task Device_flow_stops_on_expiry_and_refusal(string error, string expectedCode)
    {
        var client = new GitHubDeviceFlowClient(
            new HttpClient(new FakeHttp(_ => (HttpStatusCode.BadRequest, $$"""{"error":"{{error}}"}"""))),
            (_, _) => Task.CompletedTask);

        var ex = await Assert.ThrowsAsync<DeviceFlowException>(() => client.PollAsync("Iv1.test",
            new DeviceCodeGrant("dev", "CODE", "https://github.com/login/device", 900, 5), CancellationToken.None));

        Assert.Equal(expectedCode, ex.Code);
    }

    [Fact]
    public async Task Device_flow_stops_polling_when_the_code_lifetime_is_used_up()
    {
        var http = new FakeHttp(_ => (HttpStatusCode.OK, """{"error":"authorization_pending"}"""));
        var client = new GitHubDeviceFlowClient(new HttpClient(http), (_, _) => Task.CompletedTask);

        var ex = await Assert.ThrowsAsync<DeviceFlowException>(() => client.PollAsync("Iv1.test",
            new DeviceCodeGrant("dev", "CODE", "https://github.com/login/device", 12, 5), CancellationToken.None));

        Assert.Equal("expired_token", ex.Code);
        Assert.Equal(2, http.Requests.Count);
    }

    [Fact]
    public async Task Device_flow_refuses_a_verification_address_outside_github()
    {
        var client = new GitHubDeviceFlowClient(new HttpClient(new FakeHttp(_ => (HttpStatusCode.OK,
            """{"device_code":"d","user_code":"U","verification_uri":"https://evil.example/login","expires_in":900,"interval":5}"""))));

        await Assert.ThrowsAsync<DeviceFlowException>(() => client.StartAsync("Iv1.test", CancellationToken.None));
    }

    [Fact]
    public async Task Sign_in_shows_the_code_opens_the_browser_and_stores_the_token_without_printing_it()
    {
        var store = new FakeSignInStore();
        var http = new FakeHttp(request => request.Url switch
        {
            var url when url.EndsWith("/patron/api/config", StringComparison.Ordinal) =>
                (HttpStatusCode.OK, """{"gitHubAppClientId":"Iv1.test","installUrl":"https://github.com/apps/x/installations/new","proofField":"patronBuildsVerification"}"""),
            GitHubDeviceFlowClient.DeviceCodeUrl =>
                (HttpStatusCode.OK, """{"device_code":"dev","user_code":"WDJB-MJHT","verification_uri":"https://github.com/login/device","expires_in":900,"interval":5}"""),
            GitHubDeviceFlowClient.AccessTokenUrl => (HttpStatusCode.OK, """{"access_token":"ghu_secret","expires_in":28800}"""),
            GitHubDeviceFlowClient.UserUrl => (HttpStatusCode.OK, """{"login":"author"}"""),
            _ => (HttpStatusCode.NotFound, "")
        });
        var httpClient = new HttpClient(http);
        var workflow = CreateWorkflow(store, new PatronBuildsClient(httpClient, PatronFixture.Base),
            new GitHubDeviceFlowClient(httpClient, (_, _) => Task.CompletedTask));

        var result = await workflow.SignInAsync(_notices.Add, CancellationToken.None);

        Assert.Equal(WorkflowErrorKind.None, result.ErrorKind);
        Assert.Equal("ghu_secret", store.Value!.AccessToken);
        Assert.Equal(PatronFixture.Base.AbsoluteUri, store.Value.Service);
        Assert.Equal("author", result.Value!.Login);
        Assert.Contains(_notices, notice => notice.Contains("https://github.com/login/device", StringComparison.Ordinal) &&
                                            notice.Contains("WDJB-MJHT", StringComparison.Ordinal));
        Assert.Equal(["https://github.com/login/device"], _browser.Opened);
        var everything = string.Join(" ", _notices.Concat(result.Messages)) + JsonSerializer.Serialize(result.Value) + store.Value;
        Assert.DoesNotContain("ghu_secret", everything);
        Assert.Contains(http.Requests, request => request.Url == GitHubDeviceFlowClient.DeviceCodeUrl && request.Body == "client_id=Iv1.test");
    }

    [Fact]
    public void Service_address_override_must_be_an_https_origin()
    {
        Assert.Equal(PatronServerEndpoint.Default, PatronServerEndpoint.Resolve(null));
        Assert.Equal(new Uri("https://staging.example.com/"), PatronServerEndpoint.Resolve("https://staging.example.com"));
        Assert.Throws<InvalidOperationException>(() => PatronServerEndpoint.Resolve("http://staging.example.com"));
        Assert.Throws<InvalidOperationException>(() => PatronServerEndpoint.Resolve("https://staging.example.com/api"));
        Assert.Throws<InvalidOperationException>(() => PatronServerEndpoint.Resolve("https://user:pw@staging.example.com"));
    }

    // ---- sign-in state -----------------------------------------------------------------------

    [Fact]
    public async Task Commands_ask_for_a_new_sign_in_when_missing_or_expired()
    {
        var missing = await CreateWorkflow(new FakeSignInStore()).ConnectRepositoryAsync(PatronFixture.Repository, false, _notices.Add, CancellationToken.None);
        var expired = await CreateWorkflow(FakeSignInStore.SignedIn(TimeSpan.FromMinutes(-5)))
            .ConnectRepositoryAsync(PatronFixture.Repository, false, _notices.Add, CancellationToken.None);

        Assert.Equal(("patronSignInRequired", WorkflowErrorKind.Authentication), (missing.Status, missing.ErrorKind));
        Assert.Equal(("patronSignInExpired", WorkflowErrorKind.Authentication), (expired.Status, expired.ErrorKind));
        Assert.Contains("patron-builds login", string.Join(" ", expired.Messages));
        Assert.Empty(_server.Http.Requests);
    }

    [Fact]
    public async Task A_rejected_token_tells_the_author_to_sign_in_again()
    {
        var store = new FakeSignInStore { Value = new PatronSignIn("ghu_revoked", DateTimeOffset.UtcNow.AddHours(2), null, PatronFixture.Base.AbsoluteUri) };

        var result = await CreateWorkflow(store).ConnectRepositoryAsync(PatronFixture.Repository, false, _notices.Add, CancellationToken.None);

        Assert.Equal(("signInRequired", WorkflowErrorKind.Authentication), (result.Status, result.ErrorKind));
        Assert.Contains("Sign in to GitHub with the author CLI.", result.Messages);
        Assert.Contains(result.Messages, message => message.Contains("patron-builds login", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_sign_in_made_for_another_service_is_never_sent_to_this_one()
    {
        var store = new FakeSignInStore
        {
            Value = new PatronSignIn(PatronFixture.GitHubToken, DateTimeOffset.UtcNow.AddHours(7), "author", "https://staging.example.com/")
        };
        var workflow = CreateWorkflow(store);

        var connect = await workflow.ConnectRepositoryAsync(PatronFixture.Repository, false, _notices.Add, CancellationToken.None);
        var access = await workflow.SetAccessAsync(_project, Game, PatronFixture.Repository, ["111"], false, CancellationToken.None);
        var status = await workflow.GetStatusAsync(CancellationToken.None);

        Assert.Equal(("patronSignInOtherService", WorkflowErrorKind.Authentication), (connect.Status, connect.ErrorKind));
        Assert.Equal(("patronSignInOtherService", WorkflowErrorKind.Authentication), (access.Status, access.ErrorKind));
        Assert.Contains("staging.example.com", connect.Messages[0]);
        Assert.Empty(_server.Http.Requests);
        Assert.False(status.Value!.SignedIn);
        Assert.Equal("staging.example.com", status.Value.SignedInToOtherService);
    }

    [Fact]
    public async Task A_sign_in_without_a_recorded_service_is_not_used()
    {
        var store = new FakeSignInStore { Value = new PatronSignIn(PatronFixture.GitHubToken, DateTimeOffset.UtcNow.AddHours(7), "author") };

        var result = await CreateWorkflow(store).GetAccessAsync(_project, Game, CancellationToken.None);

        Assert.Equal("patronSignInOtherService", result.Status);
        Assert.Empty(_server.Http.Requests);
    }

    // ---- GitHub CLI responses -----------------------------------------------------------------

    [Theory]
    [InlineData("""{"id":1,"owner":{"id":2},"full_name":"a/b","private":true,"visibility":"private"}""", true)]
    [InlineData("""{"id":1,"owner":{"id":2},"full_name":"a/b","private":true,"visibility":"internal"}""", false)]
    [InlineData("""{"id":1,"owner":{"id":2},"full_name":"a/b","private":false,"visibility":"public"}""", false)]
    [InlineData("""{"id":1,"owner":{"id":2},"full_name":"a/b","private":true}""", true)]
    public void Only_private_visibility_counts_as_private(string json, bool expected)
    {
        Assert.Equal(expected, GitHubService.ParseRepository(json, "a/b").IsPrivate);
    }

    [Fact]
    public void Release_list_lookup_finds_drafts_and_prefers_a_published_release()
    {
        const string draftOnly = """[{"id":5,"tag_name":"ff7--beta--v1","draft":true,"assets":[]},{"id":6,"tag_name":"other","draft":false,"assets":[]}]""";
        const string both = """[{"id":5,"tag_name":"ff7--beta--v1","draft":true,"assets":[]},{"id":7,"tag_name":"ff7--beta--v1","draft":false,"assets":[{"id":9,"name":"a.zip","size":3,"state":"uploaded","digest":"sha256:ABCD"}]}]""";

        var (draft, count) = GitHubService.FindRelease(draftOnly, "ff7--beta--v1");
        var (published, _) = GitHubService.FindRelease(both, "ff7--beta--v1");
        var (missing, _) = GitHubService.FindRelease(draftOnly, "ff7--beta--v2");

        Assert.Equal((5L, true, 2), (draft!.Id, draft.IsDraft, count));
        Assert.Equal((7L, false), (published!.Id, published.IsDraft));
        Assert.Equal("abcd", Assert.Single(published.Assets).Sha256);
        Assert.Null(missing);
    }

    // ---- catalog proof -----------------------------------------------------------------------

    [Fact]
    public async Task Catalog_proof_publishes_the_code_and_retries_verification_until_seen()
    {
        _server.VerifyAnswers.Enqueue(PatronFixture.Problem(HttpStatusCode.Conflict, "proofNotFound", "Not there yet."));
        _server.VerifyAnswers.Enqueue(PatronFixture.Problem(HttpStatusCode.Conflict, "proofNotFound", "Not there yet."));

        var result = await CreateWorkflow().VerifyCatalogAsync(_project, false, true, _notices.Add, CancellationToken.None);

        Assert.Equal(WorkflowErrorKind.None, result.ErrorKind);
        Assert.Equal(["proofCodeIssued", "indexPublished", "liveVerified", "catalogVerified"], result.CompletedPhases);
        var published = Assert.Single(_indexes.Published);
        Assert.Equal("amm-0123456789", published.AdditionalTopLevelFields!["patronBuildsVerification"]);
        Assert.True(published.PreserveExistingReleaseIdentities);
        Assert.Equal(3, _server.Http.Count(HttpMethod.Post, "/verify"));
        Assert.Equal(2, _delays.Count);
        Assert.Contains(_server.Http.Requests, request => request.Url.EndsWith("/challenges", StringComparison.Ordinal) &&
            request.Body!.Contains(JsonSerializer.Serialize(PatronFixture.CatalogUrl), StringComparison.Ordinal));
        Assert.Null(_config.GetPendingPatronProof(_project));
    }

    [Fact]
    public async Task Catalog_proof_that_is_not_seen_in_time_resumes_without_a_new_code_or_publication()
    {
        for (var i = 0; i < 4; i++)
            _server.VerifyAnswers.Enqueue(PatronFixture.Problem(HttpStatusCode.Conflict, "proofNotFound", "Not there yet."));

        var first = await CreateWorkflow().VerifyCatalogAsync(_project, false, true, _notices.Add, CancellationToken.None);

        Assert.Equal(("catalogProofPending", WorkflowErrorKind.Conflict), (first.Status, first.ErrorKind));
        Assert.Equal(["proofCodeIssued", "indexPublished", "liveVerified"], first.CompletedPhases);
        Assert.True(_config.GetPendingPatronProof(_project)!.Published);

        _server.VerifyAnswers.Clear();
        var second = await CreateWorkflow().VerifyCatalogAsync(_project, false, true, _notices.Add, CancellationToken.None);

        Assert.Equal(WorkflowErrorKind.None, second.ErrorKind);
        Assert.Single(_server.Http.Requests, request => request.Url.EndsWith("/catalogs/challenges", StringComparison.Ordinal));
        Assert.Equal(5, _server.Http.Count(HttpMethod.Post, "/verify"));
        Assert.Single(_indexes.Published);
        Assert.Null(_config.GetPendingPatronProof(_project));
    }

    [Fact]
    public async Task Catalog_proof_dry_run_and_unconfirmed_runs_request_and_publish_nothing()
    {
        var dryRun = await CreateWorkflow().VerifyCatalogAsync(_project, true, false, _notices.Add, CancellationToken.None);
        var unconfirmed = await CreateWorkflow().VerifyCatalogAsync(_project, false, false, _notices.Add, CancellationToken.None);

        Assert.Equal(WorkflowErrorKind.None, dryRun.ErrorKind);
        Assert.Equal("author/catalog, branch main", dryRun.Value!.CatalogDestination);
        Assert.Equal(("confirmationRequired", WorkflowErrorKind.Conflict), (unconfirmed.Status, unconfirmed.ErrorKind));
        Assert.Equal(0, _server.Http.Count(HttpMethod.Post, "/patron/api"));
        Assert.Empty(_indexes.Published);
    }

    [Fact]
    public void Extra_catalog_fields_are_written_and_ignored_by_manager_validation()
    {
        var index = CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex();
        var bytes = IndexWorkflow.SerializeBytes(index, new Dictionary<string, string> { ["patronBuildsVerification"] = "amm-1" });

        using var document = JsonDocument.Parse(bytes);
        Assert.Equal("amm-1", document.RootElement.GetProperty("patronBuildsVerification").GetString());
        Assert.Empty(PluginIndexValidation.Validate(index.PluginId, System.Text.Encoding.UTF8.GetString(bytes)).PublishBlockers);
        Assert.Throws<ArgumentException>(() =>
            IndexWorkflow.SerializeBytes(index, new Dictionary<string, string> { ["pluginId"] = "other" }));
    }

    // ---- repository connection ---------------------------------------------------------------

    [Fact]
    public async Task Connect_refuses_a_public_repository_before_asking_the_service()
    {
        _gitHub.Repository = _gitHub.Repository! with { IsPrivate = false };

        var result = await CreateWorkflow().ConnectRepositoryAsync(PatronFixture.Repository, false, _notices.Add, CancellationToken.None);

        Assert.Equal(("privateRepositoryRequired", WorkflowErrorKind.Validation), (result.Status, result.ErrorKind));
        Assert.Empty(_server.Http.Requests);
    }

    [Fact]
    public async Task Connect_reports_pending_installation_with_the_repository_preselected()
    {
        _server.ConnectAnswer = (HttpStatusCode.Conflict, PatronFixture.Json(new
        {
            status = "notInstalled", detail = "Install the app on that repository.", installUrl = PatronFixture.InstallUrl
        }));

        var result = await CreateWorkflow().ConnectRepositoryAsync(PatronFixture.Repository, false, _notices.Add, CancellationToken.None);

        Assert.Equal(("repositoryConnectionPending", WorkflowErrorKind.Conflict), (result.Status, result.ErrorKind));
        const string expected = "https://github.com/apps/amm-patron-builds/installations/new/permissions?suggested_target_id=77&repository_ids[]=4242";
        Assert.Equal(expected, result.Value!.InstallUrl);
        Assert.Equal([expected], _browser.Opened);
        Assert.False(result.Value.Connected);
    }

    [Fact]
    public async Task Connect_refuses_an_answer_about_a_different_repository()
    {
        _server.ConnectAnswer = (HttpStatusCode.OK, PatronFixture.Json(new { status = "connected", repositoryId = 999, repository = PatronFixture.Repository }));

        var result = await CreateWorkflow().ConnectRepositoryAsync(PatronFixture.Repository, false, _notices.Add, CancellationToken.None);

        Assert.Equal(("repositoryMismatch", WorkflowErrorKind.Conflict), (result.Status, result.ErrorKind));
    }

    [Fact]
    public async Task Connect_refuses_an_internal_repository()
    {
        _gitHub.Repository = GitHubService.ParseRepository(
            """{"id":4242,"owner":{"id":77},"full_name":"author/patron-builds","private":true,"visibility":"internal"}""", "x");

        var result = await CreateWorkflow().ConnectRepositoryAsync(PatronFixture.Repository, false, _notices.Add, CancellationToken.None);

        Assert.Equal("privateRepositoryRequired", result.Status);
        Assert.Empty(_server.Http.Requests);
    }

    [Fact]
    public async Task Connect_succeeds_and_is_idempotent()
    {
        var workflow = CreateWorkflow();
        var first = await workflow.ConnectRepositoryAsync("https://github.com/author/patron-builds", false, _notices.Add, CancellationToken.None);
        var second = await workflow.ConnectRepositoryAsync(PatronFixture.Repository, false, _notices.Add, CancellationToken.None);

        Assert.Equal(("repositoryConnected", true), (first.Status, first.Value!.Connected));
        Assert.Equal(("repositoryConnected", true), (second.Status, second.Value!.Connected));
        Assert.All(_server.Http.Requests, request => Assert.Contains("\"repository\":\"author/patron-builds\"", request.Body));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://github.com/apps/x/installations/new")]
    [InlineData("https://evil.example/apps/x/installations/new")]
    [InlineData("https://github.com/login/oauth/authorize")]
    public void Install_page_must_be_a_github_app_installation_address(string? url)
    {
        Assert.Null(PatronBuildsWorkflow.InstallUrlFor(url, new GitHubRepositoryInfo(1, 2, "a/b", true)));
    }

    // ---- game access -------------------------------------------------------------------------

    [Fact]
    public async Task Access_requires_a_tier_that_belongs_to_the_campaign()
    {
        var workflow = CreateWorkflow();
        var empty = await workflow.SetAccessAsync(_project, Game, PatronFixture.Repository, [], false, CancellationToken.None);
        var blank = await workflow.SetAccessAsync(_project, Game, PatronFixture.Repository, [" "], false, CancellationToken.None);
        var unknown = await workflow.SetAccessAsync(_project, Game, PatronFixture.Repository, ["999"], false, CancellationToken.None);

        Assert.Equal(("tierRequired", WorkflowErrorKind.Validation), (empty.Status, empty.ErrorKind));
        Assert.Equal(("tierRequired", WorkflowErrorKind.Validation), (blank.Status, blank.ErrorKind));
        Assert.Equal(("unknownTiers", WorkflowErrorKind.Validation), (unknown.Status, unknown.ErrorKind));
        Assert.Equal(0, _server.Http.Count(HttpMethod.Put, "/access"));
    }

    [Fact]
    public async Task Access_requires_the_Patreon_creator_sign_in()
    {
        _patreon.CurrentAccount = null;

        var result = await CreateWorkflow().SetAccessAsync(_project, Game, PatronFixture.Repository, ["111"], false, CancellationToken.None);

        Assert.Equal(("patreonSignInRequired", WorkflowErrorKind.Authentication), (result.Status, result.ErrorKind));
        Assert.Empty(_server.Http.Requests);
    }

    [Fact]
    public async Task Access_sends_the_creator_token_once_names_the_tiers_and_remembers_the_repository()
    {
        var result = await CreateWorkflow().SetAccessAsync(_project, Game, PatronFixture.Repository, ["111", "111"], false, CancellationToken.None);

        Assert.Equal(WorkflowErrorKind.None, result.ErrorKind);
        var put = Assert.Single(_server.Http.Requests, request => request.Method == HttpMethod.Put);
        using var body = JsonDocument.Parse(put.Body!);
        Assert.Equal(PatronFixture.PatreonToken, body.RootElement.GetProperty("patreonToken").GetString());
        Assert.Equal(["111"], body.RootElement.GetProperty("tierIds").EnumerateArray().Select(item => item.GetString()));
        Assert.Equal(PatronFixture.CatalogUrl, body.RootElement.GetProperty("catalogUrl").GetString());
        Assert.Single(_server.Http.Requests, request => request.Body?.Contains(PatronFixture.PatreonToken, StringComparison.Ordinal) == true);
        Assert.Contains("Gold (111)", result.Messages[0]);
        Assert.Equal(PatronFixture.Repository, _config.GetGamePatronRepo(_project, Game));
        Assert.Null(_config.GetGameSourceRepo(_project, Game));
        Assert.DoesNotContain(PatronFixture.PatreonToken, string.Join(" ", result.Messages) + JsonSerializer.Serialize(result.Value));
    }

    [Fact]
    public async Task Access_dry_run_sends_nothing()
    {
        var result = await CreateWorkflow().SetAccessAsync(_project, Game, PatronFixture.Repository, ["222"], true, CancellationToken.None);

        Assert.Equal(WorkflowErrorKind.None, result.ErrorKind);
        Assert.Contains("Silver (222)", result.Messages[0]);
        Assert.Empty(_server.Http.Requests);
    }

    [Fact]
    public async Task Showing_access_reports_unset_and_unverified_catalogs()
    {
        _server.AccessAnswer = PatronFixture.Problem(HttpStatusCode.NotFound, "noPatronAccess", "This game has no patron access set up.");
        var unset = await CreateWorkflow().GetAccessAsync(_project, Game, CancellationToken.None);
        _server.AccessAnswer = PatronFixture.Problem(HttpStatusCode.Forbidden, "catalogNotVerified", "Prove control of this catalog first.");
        var unverified = await CreateWorkflow().GetAccessAsync(_project, Game, CancellationToken.None);
        _server.AccessAnswer = null;
        var shown = await CreateWorkflow().GetAccessAsync(_project, Game, CancellationToken.None);

        Assert.Equal(("patronAccessNotSet", false), (unset.Status, unset.Value!.Configured));
        Assert.Equal(("catalogNotVerified", WorkflowErrorKind.Authentication), (unverified.Status, unverified.ErrorKind));
        Assert.Contains(unverified.Messages, message => message.Contains("verify-catalog", StringComparison.Ordinal));
        Assert.Equal("Gold", Assert.Single(shown.Value!.Tiers).Title);
    }

    private PatronBuildsWorkflow CreateWorkflow(
        FakeSignInStore? store = null,
        PatronBuildsClient? client = null,
        GitHubDeviceFlowClient? deviceFlow = null) =>
        new(
            client ?? _server.Client(),
            deviceFlow ?? new GitHubDeviceFlowClient(new HttpClient(_server.Http), (_, _) => Task.CompletedTask),
            store ?? FakeSignInStore.SignedIn(),
            _gitHub,
            _patreon,
            _indexes,
            new AuthorProjectContext(_config, _indexFiles),
            _config,
            new FakeCatalogAddress(),
            _browser,
            TestLogger.Create(),
            new PatronProofTiming(TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(60)),
            (span, _) => { _delays.Add(span); return Task.CompletedTask; });
}
