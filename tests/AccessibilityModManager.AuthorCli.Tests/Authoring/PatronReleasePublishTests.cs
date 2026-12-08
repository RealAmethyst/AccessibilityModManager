using System.Net;
using System.Text.Json;
using AccessibilityModManager.Authoring.Services;
using AccessibilityModManager.Authoring.Workflows;
using AccessibilityModManager.AuthorTool.Services;
using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Tests.Helpers;

namespace AccessibilityModManager.Tests.Authoring;

public sealed class PatronReleasePublishTests : IDisposable
{
    private const string Game = CatalogWorkflowTests.CatalogFixture.PrimaryGameId;
    private const string Tag = Game + "--beta--v9.9.9";
    private const string AssetName = Tag + "--windows.zip";

    private static readonly string[] SuccessPhases =
    [
        "projectLocked", "catalogReconciled", "packageValidated", "patronAccessConfirmed", "privateAssetUploaded",
        "patronAssetRegistered", "releaseRecorded", "indexValidated", "indexSaved", "indexPublished", "liveVerified"
    ];

    private readonly string _root;
    private readonly string _project;
    private readonly IndexFileService _indexFiles = new(TestLogger.Create());
    private readonly PatronFixture _server = new();
    private readonly FakePatronGitHub _gitHub = new();
    private readonly RecordingIndexWorkflow _indexes;
    private FakeSignInStore _signIn = FakeSignInStore.SignedIn();

    public PatronReleasePublishTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "amm-patron-release-" + Guid.NewGuid().ToString("N"));
        _project = Path.Combine(_root, "project");
        Directory.CreateDirectory(_root);
        _indexFiles.Save(_project, CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex());
        _indexes = new RecordingIndexWorkflow(_indexFiles);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task Patron_build_uploads_privately_registers_and_publishes_a_gated_release()
    {
        var package = await BuildPackageAsync();

        var result = await CreateWorkflow().PublishAsync(Request(package), confirmed: true, CancellationToken.None);

        Assert.Equal(WorkflowErrorKind.None, result.ErrorKind);
        Assert.Equal(SuccessPhases, result.CompletedPhases);
        Assert.Equal(1, _gitHub.CreateCalls);
        Assert.Equal(Tag, _gitHub.LastCreatedTag);
        Assert.Equal([AssetName], _gitHub.UploadedNames);
        Assert.Equal([PatronFixture.Repository], _gitHub.WrittenRepositories);

        var register = Assert.Single(_server.Http.Requests, request => request.Url.EndsWith("/patron/api/assets", StringComparison.Ordinal));
        using var body = JsonDocument.Parse(register.Body!);
        var asset = _gitHub.Release!.Assets.Single();
        Assert.Equal(asset.Id, body.RootElement.GetProperty("assetId").GetInt64());
        Assert.Equal(asset.Size, body.RootElement.GetProperty("size").GetInt64());
        Assert.Equal(asset.Sha256, body.RootElement.GetProperty("sha256").GetString());
        Assert.Equal(Tag, body.RootElement.GetProperty("tag").GetString());
        Assert.Equal("windows", body.RootElement.GetProperty("targetPlatform").GetString());
        Assert.Equal(PatronFixture.CatalogUrl, body.RootElement.GetProperty("catalogUrl").GetString());

        var release = _indexFiles.Load(_project).ReleasesByGameId[Game].Single(r => r.Version == "9.9.9");
        Assert.Null(release.PackageUrl);
        Assert.Equal("campaign-1", release.Patreon!.CampaignId);
        Assert.Equal(["111"], release.Patreon.TierIds);
        Assert.Equal("https://downloads.accessibilitymods.com/patron/ref" + asset.Id, release.Patreon.ServerUrl);
        Assert.Null(release.Patreon.PostId);
        Assert.Null(release.LinuxPackage);
        Assert.Single(_indexes.Published);
    }

    [Fact]
    public async Task Missing_patron_access_stops_before_any_upload_and_never_falls_back_to_public()
    {
        _server.AccessAnswer = PatronFixture.Problem(HttpStatusCode.NotFound, "noPatronAccess", "This game has no patron access set up.");

        var result = await CreateWorkflow().PublishAsync(Request(await BuildPackageAsync()), true, CancellationToken.None);

        Assert.Equal(("noPatronAccess", WorkflowErrorKind.Validation), (result.Status, result.ErrorKind));
        Assert.Equal(["projectLocked", "catalogReconciled", "packageValidated"], result.CompletedPhases);
        AssertNothingUploadedOrPublished();
    }

    [Fact]
    public async Task A_public_or_disconnected_repository_is_refused_before_upload()
    {
        _gitHub.Repository = _gitHub.Repository! with { IsPrivate = false };
        var publicRepo = await CreateWorkflow().PublishAsync(Request(await BuildPackageAsync()), true, CancellationToken.None);

        _gitHub.Repository = _gitHub.Repository with { IsPrivate = true };
        _server.AccessAnswer = (HttpStatusCode.OK, PatronFixture.Json(new
        {
            repository = (string?)null, repositoryId = 4242, campaignId = "campaign-1", tierIds = new[] { "111" },
            updatedAt = DateTimeOffset.UtcNow
        }));
        var disconnected = await CreateWorkflow().PublishAsync(Request(await BuildPackageAsync()), true, CancellationToken.None);

        Assert.Equal(("privateRepositoryRequired", WorkflowErrorKind.Validation), (publicRepo.Status, publicRepo.ErrorKind));
        Assert.Equal(("repositoryNotConnected", WorkflowErrorKind.Conflict), (disconnected.Status, disconnected.ErrorKind));
        AssertNothingUploadedOrPublished();
    }

    [Fact]
    public async Task A_repo_option_that_differs_from_the_game_access_is_refused()
    {
        var request = Request(await BuildPackageAsync());
        request = request with { Release = request.Release with { SourceRepo = "author/public-mod" } };

        var result = await CreateWorkflow().PublishAsync(request, true, CancellationToken.None);

        Assert.Equal(("wrongRepository", WorkflowErrorKind.Validation), (result.Status, result.ErrorKind));
        AssertNothingUploadedOrPublished();
    }

    [Fact]
    public async Task A_sign_in_close_to_expiry_is_refused_before_uploading()
    {
        _signIn = FakeSignInStore.SignedIn(TimeSpan.FromMinutes(5));

        var result = await CreateWorkflow().PublishAsync(Request(await BuildPackageAsync()), true, CancellationToken.None);

        Assert.Equal(("patronSignInExpiring", WorkflowErrorKind.Authentication), (result.Status, result.ErrorKind));
        AssertNothingUploadedOrPublished();
    }

    [Fact]
    public async Task A_failed_catalog_push_is_resumed_without_uploading_again()
    {
        var package = await BuildPackageAsync();
        _indexes.FailPublish = true;
        var failed = await CreateWorkflow().PublishAsync(Request(package), true, CancellationToken.None);

        Assert.Equal(WorkflowErrorKind.Conflict, failed.ErrorKind);
        Assert.Contains("privateAssetUploaded", failed.CompletedPhases!);
        Assert.Contains("patronAssetRegistered", failed.CompletedPhases!);
        Assert.DoesNotContain("indexPublished", failed.CompletedPhases!);

        _indexes.FailPublish = false;
        var retried = await CreateWorkflow().PublishAsync(Request(package), true, CancellationToken.None);

        Assert.Equal(WorkflowErrorKind.None, retried.ErrorKind);
        Assert.Equal(SuccessPhases, retried.CompletedPhases);
        Assert.Equal(1, _gitHub.CreateCalls);
        Assert.Equal(0, _gitHub.UploadCalls);
        var registrations = _server.Http.Requests.Where(request => request.Url.EndsWith("/patron/api/assets", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, registrations.Count);
        Assert.Equal(registrations[0].Body, registrations[1].Body);
        Assert.Single(_server.References);
    }

    [Fact]
    public async Task A_different_file_already_under_the_same_name_is_refused()
    {
        var package = await BuildPackageAsync();
        var other = await BuildPackageAsync("different");
        _gitHub.Release = new GitHubReleaseDetails(1, Tag, false, [FakePatronGitHub.AssetFor(77, other, AssetName)]);

        var result = await CreateWorkflow().PublishAsync(Request(package), true, CancellationToken.None);

        Assert.Equal(("differentAssetExists", WorkflowErrorKind.Conflict), (result.Status, result.ErrorKind));
        AssertNothingUploadedOrPublished();
    }

    [Fact]
    public async Task Dry_run_reports_the_destination_and_audience_without_uploading_or_registering()
    {
        var before = await File.ReadAllBytesAsync(Path.Combine(_project, "index.json"));

        var preview = await CreateWorkflow().PreviewAsync(Request(await BuildPackageAsync()) with { DryRun = true }, CancellationToken.None);

        Assert.Equal(WorkflowErrorKind.None, preview.ErrorKind);
        var plan = preview.Value!.Patron!;
        Assert.Equal((PatronFixture.Repository, Tag), (plan.Repository, plan.Tag));
        Assert.Equal(AssetName, Assert.Single(plan.Assets).AssetName);
        Assert.Equal("Gold", Assert.Single(plan.Audience).Title);
        Assert.Contains("Gold (111)", preview.Value.Release.DestinationDescription);
        Assert.Equal(ReleaseAssetDestination.GitHubPrivate, preview.Value.Release.Destination);
        Assert.Contains(preview.Value.Candidate.ReleasesByGameId[Game], release => release.Version == "9.9.9" && release.PackageUrl is null);
        AssertNothingUploadedOrPublished();
        Assert.Equal(before, await File.ReadAllBytesAsync(Path.Combine(_project, "index.json")));
    }

    [Fact]
    public async Task A_separate_Linux_package_is_uploaded_and_registered_as_its_own_asset()
    {
        var windows = await BuildPackageAsync();
        var linux = await BuildPackageAsync("linux", ReleaseTarget.Linux);

        var result = await CreateWorkflow().PublishAsync(Request(windows) with { LinuxZipPath = linux }, true, CancellationToken.None);

        Assert.Equal(WorkflowErrorKind.None, result.ErrorKind);
        Assert.Equal([AssetName, Tag + "--linux.zip"], _gitHub.UploadedNames);
        var registrations = _server.Http.Requests.Where(request => request.Url.EndsWith("/patron/api/assets", StringComparison.Ordinal))
            .Select(request => JsonDocument.Parse(request.Body!).RootElement.GetProperty("targetPlatform").GetString()).ToList();
        Assert.Equal(["windows", "linux"], registrations);

        var release = _indexFiles.Load(_project).ReleasesByGameId[Game].Single(r => r.Version == "9.9.9");
        var linuxAsset = _gitHub.Release!.Assets.Single(asset => asset.Name.EndsWith("--linux.zip", StringComparison.Ordinal));
        Assert.Equal(ReleaseTarget.Linux, release.LinuxPackage!.TargetPlatform);
        Assert.Equal(new Uri("https://downloads.accessibilitymods.com/patron/ref" + linuxAsset.Id), release.LinuxPackage.PackageUrl);
        Assert.Equal(linuxAsset.Sha256, release.LinuxPackage.Sha256);
        Assert.Equal("https://downloads.accessibilitymods.com/patron/ref" + linuxAsset.Id,
            ReleasePackages.ForPlatform(release, linux: true).Patreon!.ServerUrl);
    }

    [Fact]
    public async Task A_Linux_package_needs_a_Linux_target()
    {
        var windows = await BuildPackageAsync();
        var notLinux = await BuildPackageAsync("second-windows");

        var result = await CreateWorkflow().PublishAsync(Request(windows) with { LinuxZipPath = notLinux }, true, CancellationToken.None);

        Assert.Equal(("linuxPackageInvalid", WorkflowErrorKind.Validation), (result.Status, result.ErrorKind));
        AssertNothingUploadedOrPublished();
    }

    [Fact]
    public void Private_names_split_back_into_one_game_channel_version_and_platform()
    {
        Assert.Equal("ff7--beta--v1.2.3", PatronAssetNaming.Tag("ff7", "beta", "1.2.3"));
        Assert.Equal("ff7--beta--v1.2.3--windows-linux.zip", PatronAssetNaming.AssetName("ff7", "1.2.3", "beta", "windows-linux"));
        // Single dashes inside parts cannot reproduce another split.
        Assert.NotEqual(PatronAssetNaming.Tag("a-b", "c", "1"), PatronAssetNaming.Tag("a", "b-c", "1"));
        Assert.NotEqual(PatronAssetNaming.Tag("ff7", "beta", "1.0"), PatronAssetNaming.Tag("ff7", "stable", "1.0"));
        Assert.Null(PatronAssetNaming.Problem("final-fantasy-7", "early-access", "1.2.3-rc.1"));
        Assert.NotNull(PatronAssetNaming.Problem("a--b", "beta", "1"));
        Assert.NotNull(PatronAssetNaming.Problem("ff7-", "beta", "1"));
        Assert.NotNull(PatronAssetNaming.Problem("ff7", "-beta", "1"));
        Assert.NotNull(PatronAssetNaming.Problem("ff7", "beta", "1.0 beta"));
        Assert.NotNull(PatronAssetNaming.Problem("ff7", "beta", "1.0+build"));
    }

    [Fact]
    public async Task An_unusable_channel_name_is_refused_before_anything_else()
    {
        var request = Request(await BuildPackageAsync());
        request = request with { Release = request.Release with { Channel = "beta--2" } };

        var result = await CreateWorkflow().PublishAsync(request, true, CancellationToken.None);

        Assert.Equal(("patronNameInvalid", WorkflowErrorKind.Validation), (result.Status, result.ErrorKind));
        AssertNothingUploadedOrPublished();
    }

    [Fact]
    public async Task An_unpublished_draft_for_the_tag_stops_publication_with_guidance()
    {
        _gitHub.Release = new GitHubReleaseDetails(1, Tag, true, []);

        var result = await CreateWorkflow().PublishAsync(Request(await BuildPackageAsync()), true, CancellationToken.None);

        Assert.Equal(("releaseIsDraft", WorkflowErrorKind.Conflict), (result.Status, result.ErrorKind));
        Assert.Contains("Delete that draft", result.Messages[0]);
        AssertNothingUploadedOrPublished();
    }

    [Fact]
    public async Task A_repository_recreated_under_the_same_name_is_refused()
    {
        _gitHub.Repository = _gitHub.Repository! with { Id = 5555 };

        var result = await CreateWorkflow().PublishAsync(Request(await BuildPackageAsync()), true, CancellationToken.None);

        Assert.Equal(("repositoryChanged", WorkflowErrorKind.Conflict), (result.Status, result.ErrorKind));
        AssertNothingUploadedOrPublished();
    }

    [Fact]
    public async Task A_malformed_repository_from_the_service_is_refused()
    {
        _server.AccessAnswer = (HttpStatusCode.OK, PatronFixture.Json(new
        {
            repository = "author/patron builds/../x", repositoryId = 4242, campaignId = "campaign-1", tierIds = new[] { "111" },
            updatedAt = DateTimeOffset.UtcNow
        }));

        var result = await CreateWorkflow().PublishAsync(Request(await BuildPackageAsync()), true, CancellationToken.None);

        Assert.Equal(("repositoryNotConnected", WorkflowErrorKind.Conflict), (result.Status, result.ErrorKind));
        AssertNothingUploadedOrPublished();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_repository_is_checked_again_immediately_before_upload(bool replaced)
    {
        // Lookup 1 is planning; lookup 2 is the check just before uploading.
        _gitHub.OnRepositoryLookup = lookup =>
        {
            if (lookup == 2)
                _gitHub.Repository = replaced ? _gitHub.Repository! with { Id = 5555 } : _gitHub.Repository! with { IsPrivate = false };
        };

        var result = await CreateWorkflow().PublishAsync(Request(await BuildPackageAsync()), true, CancellationToken.None);

        Assert.Equal(replaced ? "repositoryChanged" : "privateRepositoryRequired", result.Status);
        Assert.Contains("patronAccessConfirmed", result.CompletedPhases!);
        AssertNothingUploadedOrPublished();
    }

    [Fact]
    public async Task An_incomplete_earlier_upload_is_replaced_with_clobber()
    {
        var package = await BuildPackageAsync();
        _gitHub.Release = new GitHubReleaseDetails(1, Tag, false,
            [FakePatronGitHub.AssetFor(77, package, AssetName) with { State = "starter" }]);

        var result = await CreateWorkflow().PublishAsync(Request(package), true, CancellationToken.None);

        Assert.Equal(WorkflowErrorKind.None, result.ErrorKind);
        Assert.Equal(0, _gitHub.CreateCalls);
        Assert.Equal(1, _gitHub.UploadCalls);
        Assert.True(_gitHub.LastClobber);
        Assert.Equal([PatronFixture.Repository], _gitHub.WrittenRepositories);
    }

    [Fact]
    public async Task An_upload_that_GitHub_reports_differently_is_not_registered()
    {
        _gitHub.CorruptUploads = true;

        var result = await CreateWorkflow().PublishAsync(Request(await BuildPackageAsync()), true, CancellationToken.None);

        Assert.Equal(("uploadedAssetMismatch", WorkflowErrorKind.Conflict), (result.Status, result.ErrorKind));
        Assert.DoesNotContain("privateAssetUploaded", result.CompletedPhases!);
        Assert.Equal(0, _server.Http.Count(HttpMethod.Post, "/patron/api/assets"));
        Assert.Empty(_indexes.Published);
    }

    [Fact]
    public async Task A_registration_that_does_not_match_the_upload_is_not_published()
    {
        _server.RegisteredServerUrl = "https://downloads.accessibilitymods.com/patron/someone-else";

        var result = await CreateWorkflow().PublishAsync(Request(await BuildPackageAsync()), true, CancellationToken.None);

        Assert.Equal(("registrationMismatch", WorkflowErrorKind.Conflict), (result.Status, result.ErrorKind));
        Assert.Contains("privateAssetUploaded", result.CompletedPhases!);
        Assert.DoesNotContain("patronAssetRegistered", result.CompletedPhases!);
        Assert.Empty(_indexes.Published);
        Assert.Equal(0, _indexes.SaveCalls);
    }

    [Fact]
    public async Task Packages_registered_with_different_audiences_are_not_published()
    {
        var calls = 0;
        _server.RegisteredTierIds = _ => ++calls == 1 ? ["111"] : ["222"];

        var result = await CreateWorkflow().PublishAsync(
            Request(await BuildPackageAsync()) with { LinuxZipPath = await BuildPackageAsync("linux", ReleaseTarget.Linux) },
            true, CancellationToken.None);

        Assert.Equal(("audienceChanged", WorkflowErrorKind.Conflict), (result.Status, result.ErrorKind));
        Assert.Empty(_indexes.Published);
        Assert.Equal(0, _indexes.SaveCalls);
    }

    private void AssertNothingUploadedOrPublished()
    {
        Assert.Equal(0, _gitHub.CreateCalls);
        Assert.Equal(0, _gitHub.UploadCalls);
        Assert.Equal(0, _server.Http.Count(HttpMethod.Post, "/patron/api/assets"));
        Assert.Empty(_indexes.Published);
        Assert.Equal(0, _indexes.SaveCalls);
    }

    private CompleteReleasePublishWorkflow CreateWorkflow()
    {
        var logger = TestLogger.Create();
        var config = new AuthorConfigService(logger, Path.Combine(_root, "config"));
        var releases = new ReleaseWorkflow(_gitHub, new ReleaseWorkflowTests.FakePublishedAssetProbe(), logger);
        var patron = new PatronReleasePublisher(releases, _gitHub, _server.Client(), _signIn, new FakeCatalogAddress(),
            new FakePatreonSession(), logger);
        return new CompleteReleasePublishWorkflow(new AuthorProjectContext(config, _indexFiles), new CatalogWorkflow(),
            releases, _indexes, publishedAssets: null, patron);
    }

    private CompleteReleasePublishRequest Request(string package) =>
        new(new ReleasePublishRequest(_project, CatalogWorkflowTests.CatalogFixture.PluginId, Game, "9.9.9", "beta",
                "", package, null, "Patron notes", null, null),
            PublishDestination.GitHub, "Publish patron build", DryRun: false, ReleaseAssetDestination.GitHubPrivate);

    private async Task<string> BuildPackageAsync(string content = "accessible", string? target = null)
    {
        var source = Path.Combine(_root, "source-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(source);
        await File.WriteAllTextAsync(Path.Combine(source, "reader.dll"), content);
        var output = Path.Combine(_root, "package-" + Guid.NewGuid().ToString("N") + ".zip");
        var logger = TestLogger.Create();
        var built = await new PackageWorkflow(new ManifestBuilderService(logger), new Sha256HashService(), logger).BuildAsync(
            new PackageBuildRequest(source, output, CatalogWorkflowTests.CatalogFixture.PluginId, Game, "9.9.9",
                target is null ? CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex().Games[0].Dependencies : [],
                new LifecycleScriptInputs(), target),
            CancellationToken.None);
        return built.ZipPath;
    }
}
