using System.Text.RegularExpressions;
using AccessibilityModManager.Authoring.Services;
using AccessibilityModManager.AuthorTool.Services;
using AccessibilityModManager.Core.Models;
using Serilog;

namespace AccessibilityModManager.Authoring.Workflows;

/// <summary>
/// Release and asset names in an author's private patron repository. Parts are joined with a double
/// dash, and no part may contain one or start or end with a dash, so a name splits back into exactly
/// one game, channel, version and platform: two games or channels can never share a tag or asset.
/// The public <c>vVERSION</c> tags are a separate convention and are unchanged.
/// </summary>
public static partial class PatronAssetNaming
{
    private const string Separator = "--";

    public static string Tag(string gameId, string channel, string version) =>
        $"{gameId}{Separator}{channel}{Separator}v{version}";

    public static string AssetName(string gameId, string version, string channel, string targetPlatform) =>
        $"{Tag(gameId, channel, version)}{Separator}{targetPlatform}.zip";

    /// <summary>
    /// Why these parts cannot name a patron build, or null. Only letters, digits, dots, dashes and
    /// underscores are allowed, because GitHub may rename an asset with other characters and the CLI
    /// finds the uploaded asset by name.
    /// </summary>
    public static string? Problem(string gameId, string channel, string version)
    {
        foreach (var (label, part) in new[] { ("game id", gameId), ("channel", channel), ("version", version) })
        {
            if (!SafePart().IsMatch(part) || part.Contains(Separator, StringComparison.Ordinal) || part.EndsWith('-'))
                return $"The {label} '{part}' cannot be used in a patron build's release name. Use letters, digits, dots, single dashes and underscores, not starting or ending with a dash.";
        }
        return Tag(gameId, channel, version).Length > 100
            ? "The game id, channel and version together are too long for a patron build's release name."
            : null;
    }

    [GeneratedRegex("^[A-Za-z0-9._][A-Za-z0-9._-]*$")]
    private static partial Regex SafePart();
}

public sealed record PatronAssetPlan(
    string AssetName,
    string TargetPlatform,
    string Sha256,
    long Size,
    bool IsLinuxPackage,
    string Action);

/// <summary>What a private publication would do, without the sign-in token.</summary>
public sealed record PatronReleasePlan(
    string Repository,
    long RepositoryId,
    string Tag,
    string CatalogUrl,
    string CampaignId,
    IReadOnlyList<PatronTierView> Audience,
    bool CreatesRelease,
    IReadOnlyList<PatronAssetPlan> Assets)
{
    public string Describe() =>
        $"private GitHub repository {Repository}, tag {Tag}, " +
        $"{(Assets.Count == 1 ? "asset" : "assets")} {string.Join(" and ", Assets.Select(asset => asset.AssetName))}, " +
        $"for {PatronBuildsWorkflow.DescribeTiers(Audience)}";
}

public sealed record PatronRegisteredAsset(
    string AssetName,
    string TargetPlatform,
    bool IsLinuxPackage,
    long AssetId,
    string Sha256,
    string Reference,
    string ServerUrl,
    string CampaignId,
    IReadOnlyList<string> TierIds);

/// <summary>A primary package and an optional separate Linux package, staged and validated for upload.</summary>
public sealed class PatronStagedPackages(PreparedRelease primary, string primaryTarget, PreparedRelease? linux, string? linuxTarget)
    : IAsyncDisposable
{
    public PreparedRelease Primary { get; } = primary;
    public string PrimaryTarget { get; } = primaryTarget;
    public PreparedRelease? Linux { get; } = linux;
    public string? LinuxTarget { get; } = linuxTarget;

    public IEnumerable<(PreparedRelease Package, string Target, bool IsLinux)> All()
    {
        yield return (Primary, PrimaryTarget, false);
        if (Linux is not null) yield return (Linux, LinuxTarget!, true);
    }

    public async ValueTask DisposeAsync()
    {
        await Primary.DisposeAsync();
        if (Linux is not null) await Linux.DisposeAsync();
    }
}

/// <summary>
/// Publishes a patron build: the package goes to the author's own private GitHub repository through
/// their <c>gh</c> session, and the patron builds service registers it after reading it back through
/// its GitHub App. Every step that can stop does so before anything is uploaded, and nothing here
/// ever falls back to a public upload: the repository is checked to be private immediately before
/// the upload.
/// </summary>
public sealed class PatronReleasePublisher(
    IReleaseWorkflow releases,
    IGitHubService gitHub,
    PatronBuildsClient service,
    IPatronSignInStore signIns,
    ICatalogAddressResolver catalogAddresses,
    IPatreonAuthorSession patreon,
    ILogger logger)
{
    /// <summary>Uploading a large package takes time; a sign-in closer than this to expiry is renewed first.</summary>
    private static readonly TimeSpan PublicationMargin = TimeSpan.FromMinutes(15);

    private readonly PatronSession _session = new(signIns, () => service.BaseAddress);

    public async Task<WorkflowResult<PatronStagedPackages>> StageAsync(
        ReleasePublishRequest request, string? linuxZipPath, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var primary = await StageOneAsync(request, request.LocalZipPath, isLinux: false, ct);
        if (primary.Error is not null) return primary.Error;
        if (linuxZipPath is null)
            return new WorkflowResult<PatronStagedPackages>("patronPackagesStaged",
                new PatronStagedPackages(primary.Package!, primary.Target!, null, null), primary.Messages);

        if (primary.Target is not (ReleaseTarget.Windows or ReleaseTarget.WindowsLinux))
        {
            await primary.Package!.DisposeAsync();
            return Failure<PatronStagedPackages>(WorkflowErrorKind.Validation, "linuxPackageInvalid",
                "A separate Linux package needs a Windows or shared Windows and Linux primary package.");
        }

        var linux = await StageOneAsync(request, linuxZipPath, isLinux: true, ct);
        if (linux.Error is not null)
        {
            await primary.Package!.DisposeAsync();
            return linux.Error;
        }
        return new WorkflowResult<PatronStagedPackages>("patronPackagesStaged",
            new PatronStagedPackages(primary.Package!, primary.Target!, linux.Package, linux.Target),
            primary.Messages.Concat(linux.Messages).ToArray());
    }

    /// <summary>
    /// Read-only: the game's patron access, the repository's visibility and the release's current
    /// assets. Fails when access is not set, the repository is not connected, or it is not private.
    /// </summary>
    public async Task<WorkflowResult<PatronReleasePlan>> PlanAsync(
        ReleasePublishRequest request, PatronStagedPackages staged, bool forPublication, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(staged);
        try
        {
            var token = await _session.RequireTokenAsync(forPublication ? PublicationMargin : TimeSpan.FromMinutes(1));
            var address = await catalogAddresses.ResolveAsync(request.ProjectPath, ct);
            if (address.Url is null)
                return Failure<PatronReleasePlan>(WorkflowErrorKind.Validation, "catalogAddressUnavailable", address.Error!);

            var policy = await service.GetAccessAsync(token, request.PluginId, address.Url, request.GameId, ct);
            if (policy is null)
                return new WorkflowResult<PatronReleasePlan>("noPatronAccess", null,
                [
                    $"No patron access is set for {request.GameId}, so there is no audience for this build. Nothing was uploaded.",
                    $"Choose who can download with 'amm-author game patron-access {request.GameId} --repo OWNER/NAME --tier-id ID'."
                ], WorkflowErrorKind.Validation);
            if (string.IsNullOrWhiteSpace(policy.Repository) || !PatronSession.IsRepositoryName(policy.Repository))
                return Failure<PatronReleasePlan>(WorkflowErrorKind.Conflict, "repositoryNotConnected",
                    $"The repository chosen for {request.GameId}'s patron builds is no longer connected. Connect it with 'amm-author patron-builds connect --repo OWNER/NAME', then save the game's patron access again. Nothing was uploaded.");
            if (!string.IsNullOrWhiteSpace(request.SourceRepo) &&
                !string.Equals(GitHubService.NormalizeRepository(request.SourceRepo), policy.Repository, StringComparison.OrdinalIgnoreCase))
                return Failure<PatronReleasePlan>(WorkflowErrorKind.Validation, "wrongRepository",
                    $"{request.GameId}'s patron builds go to {policy.Repository}, not {request.SourceRepo}. Save the game's patron access again to change it. Nothing was uploaded.");

            if (!await gitHub.IsAvailableAsync(ct))
                return Failure<PatronReleasePlan>(WorkflowErrorKind.Authentication, "githubUnavailable", "GitHub CLI isn't installed or available on PATH.");
            if (!await gitHub.IsAuthenticatedAsync(ct))
                return Failure<PatronReleasePlan>(WorkflowErrorKind.Authentication, "githubAuthenticationRequired", "GitHub CLI isn't signed in. Run 'gh auth login' and try again.");
            var repo = await gitHub.GetRepositoryInfoAsync(policy.Repository, ct);
            if (repo is null)
                return Failure<PatronReleasePlan>(WorkflowErrorKind.Validation, "repositoryNotFound",
                    $"{policy.Repository} was not found, or your GitHub CLI account cannot see it. Nothing was uploaded.");
            if (!repo.IsPrivate)
                return Failure<PatronReleasePlan>(WorkflowErrorKind.Validation, "privateRepositoryRequired",
                    $"{repo.FullName} is not private. Patron builds are uploaded only to a private repository. Nothing was uploaded.");
            if (repo.Id != policy.RepositoryId)
                return Failure<PatronReleasePlan>(WorkflowErrorKind.Conflict, "repositoryChanged",
                    RepositoryChanged(repo.FullName, request.GameId));

            var tag = PatronAssetNaming.Tag(request.GameId, request.Channel, request.Version);
            var release = await gitHub.GetReleaseByTagAsync(repo.FullName, tag, ct);
            if (release is { IsDraft: true })
                return Failure<PatronReleasePlan>(WorkflowErrorKind.Conflict, "releaseIsDraft",
                    $"{repo.FullName} has an unpublished draft release for {tag}, probably left by an interrupted upload. Delete that draft on the repository's Releases page, then run this command again. Nothing was uploaded.");

            var assets = new List<PatronAssetPlan>();
            foreach (var (package, target, isLinux) in staged.All())
            {
                var name = package.Preview.AssetFileName;
                var size = package.Stream.Length;
                var existing = release?.Assets.FirstOrDefault(asset => asset.Name == name);
                string action;
                if (existing is null) action = "upload";
                else if (existing.State != "uploaded") action = "replaceIncomplete";
                else if (existing.Size != size || existing.Sha256 is { } digest && !string.Equals(digest, package.Sha256, StringComparison.OrdinalIgnoreCase))
                    return Failure<PatronReleasePlan>(WorkflowErrorKind.Conflict, "differentAssetExists",
                        $"Release {tag} in {repo.FullName} already has a different {name}. Publish a new version; nothing was uploaded.");
                else action = "reuse";
                assets.Add(new PatronAssetPlan(name, target, package.Sha256, size, isLinux, action));
            }

            var audience = await PatronSession.NameTiersAsync(patreon, logger, policy.CampaignId, policy.TierIds);
            var plan = new PatronReleasePlan(repo.FullName, repo.Id, tag, address.Url, policy.CampaignId, audience,
                release is null, assets);
            return new WorkflowResult<PatronReleasePlan>("patronReleasePlanned", plan,
                [$"The package destination is {plan.Describe()}."]);
        }
        catch (WorkflowException ex)
        {
            return new WorkflowResult<PatronReleasePlan>(ex.Status, null, ex.Messages, ex.ErrorKind);
        }
        catch (PatronServiceException ex)
        {
            return PatronSession.Refused<PatronReleasePlan>(ex);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Text.Json.JsonException)
        {
            logger.Warning(ex, "Patron release planning failed");
            return Failure<PatronReleasePlan>(WorkflowErrorKind.Conflict, "patronReleasePlanFailed", ex.Message);
        }
    }

    /// <summary>
    /// Uploads what the plan needs and reads the release back for each asset's id. An identical
    /// asset already in the release is reused, so a retry after a later failure uploads nothing.
    /// </summary>
    public async Task<WorkflowResult<IReadOnlyList<(PatronAssetPlan Plan, long AssetId)>>> UploadAsync(
        ReleasePublishRequest request, PatronReleasePlan plan, PatronStagedPackages staged, CancellationToken ct)
    {
        try
        {
            // Checked again at the last moment: the repository could have been made public, or
            // replaced by another of the same name, since planning.
            var repo = await gitHub.GetRepositoryInfoAsync(plan.Repository, ct);
            if (repo is not { IsPrivate: true })
                return Failure<IReadOnlyList<(PatronAssetPlan, long)>>(WorkflowErrorKind.Validation, "privateRepositoryRequired",
                    $"{plan.Repository} is no longer a private repository this account can see. Nothing was uploaded.");
            if (repo.Id != plan.RepositoryId)
                return Failure<IReadOnlyList<(PatronAssetPlan, long)>>(WorkflowErrorKind.Conflict, "repositoryChanged",
                    RepositoryChanged(repo.FullName, request.GameId));

            var packages = staged.All().ToDictionary(item => item.Package.Preview.AssetFileName, item => item.Package);
            var pending = plan.Assets.Where(asset => asset.Action != "reuse").ToList();
            if (plan.CreatesRelease)
            {
                var created = await gitHub.CreateReleaseAsync(plan.Repository, plan.Tag,
                    $"{request.GameId} {request.Version} ({request.Channel})",
                    string.IsNullOrWhiteSpace(request.Notes) ? $"Patron build {request.Version} for the Accessibility Mod Manager." : request.Notes,
                    pending.Select(asset => packages[asset.AssetName].StagedPath), ct);
                if (!created.Success)
                    return Failure<IReadOnlyList<(PatronAssetPlan, long)>>(WorkflowErrorKind.Conflict, "githubReleaseCreateFailed",
                        $"GitHub release creation failed: {created.Combined}");
            }
            else
            {
                foreach (var asset in pending)
                {
                    var uploaded = await gitHub.UploadReleaseAssetAsync(plan.Repository, plan.Tag,
                        packages[asset.AssetName].StagedPath, clobber: asset.Action == "replaceIncomplete", ct);
                    if (!uploaded.Success)
                        return Failure<IReadOnlyList<(PatronAssetPlan, long)>>(WorkflowErrorKind.Conflict, "githubAssetUploadFailed",
                            $"GitHub asset upload failed: {uploaded.Combined}");
                }
            }

            var release = await gitHub.GetReleaseByTagAsync(plan.Repository, plan.Tag, ct);
            if (release is null || release.IsDraft)
                return Failure<IReadOnlyList<(PatronAssetPlan, long)>>(WorkflowErrorKind.Conflict, "releaseNotPublished",
                    $"Release {plan.Tag} in {plan.Repository} is not published, so the service cannot find it.");
            var result = new List<(PatronAssetPlan, long)>();
            foreach (var asset in plan.Assets)
            {
                var found = release.Assets.FirstOrDefault(candidate => candidate.Name == asset.AssetName);
                if (found is null || found.State != "uploaded" || found.Size != asset.Size ||
                    found.Sha256 is { } digest && !string.Equals(digest, asset.Sha256, StringComparison.OrdinalIgnoreCase))
                    return Failure<IReadOnlyList<(PatronAssetPlan, long)>>(WorkflowErrorKind.Conflict, "uploadedAssetMismatch",
                        $"{asset.AssetName} in {plan.Tag} is missing, incomplete or different from the validated package.");
                result.Add((asset, found.Id));
            }
            return new WorkflowResult<IReadOnlyList<(PatronAssetPlan, long)>>("privateAssetUploaded", result,
                [pending.Count == 0
                    ? $"The release {plan.Tag} in {plan.Repository} already holds these exact packages; nothing was uploaded again."
                    : $"Uploaded {string.Join(" and ", pending.Select(asset => asset.AssetName))} to {plan.Repository}, tag {plan.Tag}."]);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or System.Text.Json.JsonException)
        {
            logger.Warning(ex, "Private patron upload failed");
            return Failure<IReadOnlyList<(PatronAssetPlan, long)>>(WorkflowErrorKind.Conflict, "privateAssetUploadFailed", ex.Message);
        }
    }

    /// <summary>
    /// Registers each uploaded asset. The service answers a repeat of the same upload with the same
    /// reference, so this is safe to retry.
    /// </summary>
    public async Task<WorkflowResult<IReadOnlyList<PatronRegisteredAsset>>> RegisterAsync(
        ReleasePublishRequest request,
        PatronReleasePlan plan,
        IReadOnlyList<(PatronAssetPlan Plan, long AssetId)> uploaded,
        CancellationToken ct)
    {
        try
        {
            var token = await _session.RequireTokenAsync(TimeSpan.FromMinutes(1));
            var registered = new List<PatronRegisteredAsset>();
            foreach (var (asset, assetId) in uploaded)
            {
                var registration = await service.RegisterAssetAsync(token, new PatronAssetRegistrationRequest(
                    request.PluginId, plan.CatalogUrl, request.GameId, request.Version, request.Channel,
                    asset.TargetPlatform, plan.Repository, plan.Tag, assetId, asset.Size, asset.Sha256), ct);
                var expectedUrl = new Uri(service.BaseAddress, "patron/" + Uri.EscapeDataString(registration.Reference)).AbsoluteUri;
                if (!string.Equals(registration.ServerUrl, expectedUrl, StringComparison.Ordinal) ||
                    !string.Equals(registration.Sha256, asset.Sha256, StringComparison.OrdinalIgnoreCase))
                    return Failure<IReadOnlyList<PatronRegisteredAsset>>(WorkflowErrorKind.Conflict, "registrationMismatch",
                        $"The service's registration of {asset.AssetName} does not match the uploaded package.");
                registered.Add(new PatronRegisteredAsset(asset.AssetName, asset.TargetPlatform, asset.IsLinuxPackage, assetId,
                    asset.Sha256, registration.Reference, registration.ServerUrl, registration.CampaignId, registration.TierIds));
            }

            // Both packages of one release share one gate, so their audiences must agree.
            if (registered.Select(asset => asset.CampaignId + "|" + string.Join(',', asset.TierIds.Order(StringComparer.Ordinal)))
                    .Distinct().Count() != 1)
                return Failure<IReadOnlyList<PatronRegisteredAsset>>(WorkflowErrorKind.Conflict, "audienceChanged",
                    "The game's patron access changed between the two packages' registrations. Publish a new version.");
            return new WorkflowResult<IReadOnlyList<PatronRegisteredAsset>>("patronAssetRegistered", registered,
                [$"Registered {string.Join(" and ", registered.Select(asset => asset.AssetName))} with the patron builds service."]);
        }
        catch (WorkflowException ex)
        {
            return new WorkflowResult<IReadOnlyList<PatronRegisteredAsset>>(ex.Status, null,
                ex.Messages.Append("The upload is kept; running the same command again registers it without uploading.").ToArray(), ex.ErrorKind);
        }
        catch (PatronServiceException ex)
        {
            return PatronSession.Refused<IReadOnlyList<PatronRegisteredAsset>>(ex);
        }
    }

    /// <summary>The catalog release: no public package address, and a gate whose server is the registered reference.</summary>
    public static ModRelease BuildRelease(
        ReleasePublishRequest request,
        PatronStagedPackages staged,
        string campaignId,
        IReadOnlyList<string> tierIds,
        string primaryServerUrl,
        string? linuxServerUrl) =>
        new()
        {
            GameId = request.GameId,
            PluginId = request.PluginId,
            Version = request.Version,
            Channel = request.Channel,
            TargetPlatform = staged.Primary.Preview.TargetPlatform,
            PackageUrl = null,
            Sha256 = staged.Primary.Sha256,
            ChangelogUrl = string.IsNullOrWhiteSpace(request.ChangelogUrl) ? null : request.ChangelogUrl.Trim(),
            Notes = string.IsNullOrWhiteSpace(request.Notes) ? null : request.Notes.Trim(),
            Patreon = new PatreonGate { CampaignId = campaignId, TierIds = tierIds.ToList(), ServerUrl = primaryServerUrl },
            LinuxPackage = staged.Linux is null ? null : new ReleasePackage
            {
                TargetPlatform = staged.LinuxTarget!,
                PackageUrl = new Uri(linuxServerUrl!),
                Sha256 = staged.Linux.Sha256
            }
        };

    /// <summary>The address a registration will have, used to validate the catalog before anything is uploaded.</summary>
    public string PlaceholderServerUrl => new Uri(service.BaseAddress, "patron/assigned-at-registration").AbsoluteUri;

    private async Task<(PreparedRelease? Package, string? Target, IReadOnlyList<string> Messages, WorkflowResult<PatronStagedPackages>? Error)>
        StageOneAsync(ReleasePublishRequest request, string zipPath, bool isLinux, CancellationToken ct)
    {
        string target;
        try
        {
            await using var stream = File.OpenRead(Path.GetFullPath(zipPath));
            target = ReleaseTarget.Normalize(ReleaseWorkflow.ReadTargetPlatform(stream));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or System.Text.Json.JsonException)
        {
            return (null, null, [], Failure<PatronStagedPackages>(WorkflowErrorKind.Validation, "packageManifestUnreadable",
                $"Could not read the target platform from {Path.GetFileName(zipPath)}: {ex.Message} Check it with 'amm-author package validate'."));
        }

        if (isLinux && target is not (ReleaseTarget.Linux or ReleaseTarget.Proton or ReleaseTarget.XivLauncher))
            return (null, null, [], Failure<PatronStagedPackages>(WorkflowErrorKind.Validation, "linuxPackageInvalid",
                "The separate Linux package must target native Linux, Proton or XIVLauncher."));

        if (PatronAssetNaming.Problem(request.GameId, request.Channel, request.Version) is { } problem)
            return (null, null, [], Failure<PatronStagedPackages>(WorkflowErrorKind.Validation, "patronNameInvalid", problem));
        var name = PatronAssetNaming.AssetName(request.GameId, request.Version, request.Channel, target);

        var staged = await releases.StagePackageAsync(
            new PackageStageRequest(request.PluginId, request.GameId, request.Version, zipPath, name), ct);
        if (staged.ErrorKind != WorkflowErrorKind.None || staged.Value is null)
            return (null, null, [], new WorkflowResult<PatronStagedPackages>(staged.Status, null, staged.Messages,
                staged.ErrorKind == WorkflowErrorKind.None ? WorkflowErrorKind.Validation : staged.ErrorKind));
        if (ReleaseTarget.Normalize(staged.Value.Preview.TargetPlatform) != target)
        {
            await staged.Value.DisposeAsync();
            return (null, null, [], Failure<PatronStagedPackages>(WorkflowErrorKind.Conflict, "packageChanged",
                $"{Path.GetFileName(zipPath)} changed while it was being read. Run the command again."));
        }
        return (staged.Value, target, staged.Messages, null);
    }

    private static string RepositoryChanged(string repository, string gameId) =>
        $"{repository} is not the repository that was connected for {gameId}'s patron builds; it may have been deleted and created again. Connect it again with 'amm-author patron-builds connect --repo {repository}', then save the game's patron access again. Nothing was uploaded.";

    private static WorkflowResult<T> Failure<T>(WorkflowErrorKind kind, string status, string message) =>
        new(status, default, [message], kind);
}
