using AccessibilityModManager.Authoring.Services;
using AccessibilityModManager.AuthorTool.Services;
using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Infrastructure.Patreon;
using AccessibilityModManager.Infrastructure.Security;
using Serilog;

namespace AccessibilityModManager.Authoring.Workflows;

/// <summary>The published catalog address players' managers read, or why it cannot be worked out.</summary>
public sealed record CatalogAddress(string? Url, string? Destination, string? Error);

public interface ICatalogAddressResolver
{
    Task<CatalogAddress> ResolveAsync(string projectPath, CancellationToken ct);
}

/// <summary>
/// The same address the CLI verifies after publishing and submits to the directory: the raw
/// <c>index.json</c> on the branch being pushed.
/// </summary>
public sealed class GitHubCatalogAddressResolver(GitHubIndexPublisher publisher) : ICatalogAddressResolver
{
    public async Task<CatalogAddress> ResolveAsync(string projectPath, CancellationToken ct)
    {
        var (target, error) = await publisher.ResolveTargetAsync(projectPath, ct);
        return target is null
            ? new CatalogAddress(null, null, error ?? "The catalog's GitHub address could not be worked out.")
            : new CatalogAddress(target.BranchRawUrl, target.Describe, null);
    }
}

public interface IUrlOpener
{
    bool TryOpen(string url);
}

public sealed class BrowserUrlOpener(ILogger logger) : IUrlOpener
{
    public bool TryOpen(string url) => ExternalLink.TryOpen(url, logger);
}

/// <summary>
/// Loads the patron builds sign-in and refuses, with the next step, when it is missing, too old, or
/// was made for a different service origin than the one in use: a token is only ever sent to the
/// service it was issued for.
/// </summary>
public sealed class PatronSession(IPatronSignInStore store, Func<Uri> service)
{
    public const string LoginCommand = "amm-author patron-builds login";

    public Task<PatronSignIn?> LoadAsync() => store.LoadAsync();

    public async Task<string> RequireTokenAsync(TimeSpan minimumRemaining)
    {
        var signIn = await store.LoadAsync();
        if (signIn is null)
            throw new WorkflowException(WorkflowErrorKind.Authentication, "patronSignInRequired",
                [$"Sign in to the patron builds service first with '{LoginCommand}'."]);
        var current = service();
        if (!signIn.IsFor(current))
            throw new WorkflowException(WorkflowErrorKind.Authentication, "patronSignInOtherService",
                [$"The saved patron builds sign-in is for {HostOf(signIn.Service)}, not {current.Host}. Run '{LoginCommand}' to sign in to {current.Host}."]);
        if (signIn.IsExpired(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1)))
            throw new WorkflowException(WorkflowErrorKind.Authentication, "patronSignInExpired",
                [$"Your patron builds sign-in has expired; it lasts 8 hours. Run '{LoginCommand}' again."]);
        if (signIn.IsExpired(DateTimeOffset.UtcNow, minimumRemaining))
            throw new WorkflowException(WorkflowErrorKind.Authentication, "patronSignInExpiring",
                [$"Your patron builds sign-in expires at {signIn.ExpiresAt:u}, too soon to finish safely. Run '{LoginCommand}' again first."]);
        return signIn.AccessToken;
    }

    public static string HostOf(string? service) =>
        Uri.TryCreate(service, UriKind.Absolute, out var uri) ? uri.Host : "another service";

    /// <summary>OWNER/NAME as GitHub allows it, the same pattern the service accepts.</summary>
    public static bool IsRepositoryName(string? value) =>
        value is not null && System.Text.RegularExpressions.Regex.IsMatch(value, "^[A-Za-z0-9-]{1,39}/[A-Za-z0-9._-]{1,100}$");

    /// <summary>Tier ids with their titles when the signed-in Patreon campaign is the one the ids belong to.</summary>
    public static async Task<IReadOnlyList<PatronTierView>> NameTiersAsync(
        IPatreonAuthorSession patreon, ILogger logger, string campaignId, IReadOnlyList<string> tierIds)
    {
        PatreonOwnCampaign? campaign = null;
        try
        {
            await patreon.LoadAsync();
            campaign = patreon.IsSignedIn ? patreon.OwnCampaign : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.Warning(ex, "Patreon tier names could not be loaded");
        }

        return tierIds.Select(id => new PatronTierView(id,
            campaign?.CampaignId == campaignId ? campaign.Tiers.FirstOrDefault(tier => tier.Id == id)?.Title : null)).ToArray();
    }

    /// <summary>Turns a refusal from the service into a result that shows its detail and the next step.</summary>
    public static WorkflowResult<T> Refused<T>(PatronServiceException ex, IReadOnlyList<string>? phases = null)
    {
        var kind = ex.StatusCode switch
        {
            401 or 403 => WorkflowErrorKind.Authentication,
            400 => WorkflowErrorKind.Validation,
            _ => WorkflowErrorKind.Conflict
        };
        var messages = new List<string> { ex.Detail };
        var hint = ex.Code switch
        {
            "signInRequired" => $"Run '{LoginCommand}' again.",
            "catalogNotVerified" or "policyOwnedByAnother" =>
                "Prove control of the catalog with 'amm-author patron-builds verify-catalog --yes'.",
            "repositoryNotConnected" or "repositoryUnavailable" or "wrongRepository" =>
                "Connect the repository with 'amm-author patron-builds connect --repo OWNER/NAME', then save the game's patron access again if it changed.",
            "noPatronAccess" =>
                "Choose who can download with 'amm-author game patron-access GAME-ID --repo OWNER/NAME --tier-id ID'.",
            "versionExists" => "Publish a new version; a registered patron build cannot be replaced.",
            _ => null
        };
        if (hint is not null) messages.Add(hint);
        return new WorkflowResult<T>(ex.Code, default, messages, kind, phases?.ToArray());
    }
}

public sealed record PatronSignInStatus(
    bool SignedIn,
    bool Expired,
    string? Login,
    DateTimeOffset? ExpiresAt,
    string Service,
    string? SignedInToOtherService = null);

public sealed record PatronDeviceCode(string VerificationUri, string UserCode, DateTimeOffset ExpiresAt);

public sealed record PatronCatalogProof(
    string PluginId,
    string CatalogUrl,
    string Field,
    bool Verified,
    bool CatalogPublished,
    DateTimeOffset? CodeExpiresAt,
    string? CatalogDestination,
    IReadOnlyList<string>? CatalogChanges);

public sealed record PatronConnection(
    string Repository,
    bool Connected,
    long? RepositoryId,
    string? InstallUrl);

public sealed record PatronTierView(string Id, string? Title);

public sealed record PatronAccessView(
    string GameId,
    bool Configured,
    string? Repository,
    string? CampaignId,
    IReadOnlyList<PatronTierView> Tiers,
    DateTimeOffset? UpdatedAt);

/// <summary>How long verification of a published proof code is retried, and how often.</summary>
public sealed record PatronProofTiming(TimeSpan RetryInterval, TimeSpan MaxWait)
{
    public static PatronProofTiming Default { get; } = new(TimeSpan.FromSeconds(20), TimeSpan.FromMinutes(6));
}

public interface IPatronBuildsWorkflow
{
    Task<WorkflowResult<PatronSignInStatus>> GetStatusAsync(CancellationToken ct);
    Task<WorkflowResult<PatronSignInStatus>> SignInAsync(Action<string> notify, CancellationToken ct);
    Task<WorkflowResult<bool>> SignOutAsync(CancellationToken ct);
    Task<WorkflowResult<PatronCatalogProof>> VerifyCatalogAsync(
        string projectPath, bool dryRun, bool confirmed, Action<string> notify, CancellationToken ct);
    Task<WorkflowResult<PatronConnection>> ConnectRepositoryAsync(
        string repository, bool dryRun, Action<string> notify, CancellationToken ct);
    Task<WorkflowResult<PatronAccessView>> GetAccessAsync(string projectPath, string gameId, CancellationToken ct);
    Task<WorkflowResult<PatronAccessView>> SetAccessAsync(
        string projectPath, string gameId, string? repository, IReadOnlyList<string> tierIds, bool dryRun, CancellationToken ct);
}

/// <summary>
/// The author's side of patron builds from private GitHub releases: signing in to the service's
/// GitHub App, proving control of the catalog, connecting a private repository, and choosing which
/// Patreon tiers may download a game's builds. Publication itself is in
/// <see cref="PatronReleasePublisher"/>.
/// </summary>
public sealed class PatronBuildsWorkflow(
    PatronBuildsClient service,
    GitHubDeviceFlowClient deviceFlow,
    IPatronSignInStore signIns,
    IGitHubService gitHub,
    IPatreonAuthorSession patreon,
    IIndexWorkflow indexes,
    AuthorProjectContext projects,
    AuthorConfigService config,
    ICatalogAddressResolver catalogAddresses,
    IUrlOpener browser,
    ILogger logger,
    PatronProofTiming? proofTiming = null,
    Func<TimeSpan, CancellationToken, Task>? delay = null) : IPatronBuildsWorkflow
{
    private readonly PatronSession _session = new(signIns, () => service.BaseAddress);
    private readonly PatronProofTiming _timing = proofTiming ?? PatronProofTiming.Default;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    public async Task<WorkflowResult<PatronSignInStatus>> GetStatusAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await Guard(async () =>
        {
            var status = await StatusAsync();
            return Success("patronBuildsStatus", status,
                status.SignedInToOtherService is { } other
                    ? $"The saved patron builds sign-in is for {other}, not {status.Service}. Run '{PatronSession.LoginCommand}' to sign in to {status.Service}."
                : !status.SignedIn ? "Not signed in to the patron builds service."
                : status.Expired ? $"The patron builds sign-in has expired. Run '{PatronSession.LoginCommand}' again."
                : status.ExpiresAt is { } expires
                    ? $"Signed in to the patron builds service{As(status.Login)} until {expires:u}."
                    : $"Signed in to the patron builds service{As(status.Login)}.");
        });
    }

    public async Task<WorkflowResult<PatronSignInStatus>> SignInAsync(Action<string> notify, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(notify);
        return await Guard(async () =>
        {
            var serviceConfig = await service.GetConfigAsync(ct);
            var grant = await deviceFlow.StartAsync(serviceConfig.GitHubAppClientId, ct);
            notify($"To sign in, open {grant.VerificationUri} and enter the code {grant.UserCode}.");
            notify($"The code expires in {Math.Max(1, grant.ExpiresInSeconds / 60)} minutes. Waiting for GitHub.");
            if (!browser.TryOpen(grant.VerificationUri))
                notify("The browser could not be opened. Open the address yourself, on any device.");

            var token = await deviceFlow.PollAsync(serviceConfig.GitHubAppClientId, grant, ct);
            string? login = null;
            try { login = await deviceFlow.GetLoginAsync(token.AccessToken, ct); }
            catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                logger.Warning(ex, "Signed in, but the GitHub account name could not be read");
            }

            await signIns.SaveAsync(new PatronSignIn(token.AccessToken, token.ExpiresAt, login, service.BaseAddress.AbsoluteUri));
            var status = await StatusAsync();
            return Success("patronBuildsSignedIn", status,
                status.ExpiresAt is { } expires
                    ? $"Signed in to the patron builds service{As(login)}. The sign-in lasts until {expires:u}."
                    : $"Signed in to the patron builds service{As(login)}.");
        });
    }

    public async Task<WorkflowResult<bool>> SignOutAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await Guard(async () =>
        {
            await signIns.ClearAsync();
            return Success("patronBuildsSignedOut", true,
                "Removed the saved patron builds sign-in from this computer.",
                "GitHub keeps the authorization until it expires. To revoke it now, open GitHub settings, Applications, Authorized GitHub Apps.");
        });
    }

    public async Task<WorkflowResult<PatronCatalogProof>> VerifyCatalogAsync(
        string projectPath, bool dryRun, bool confirmed, Action<string> notify, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(projectPath);
        ArgumentNullException.ThrowIfNull(notify);
        var phases = new List<string>();
        return await Guard(async () =>
        {
            var resolved = await projects.ResolveAsync(projectPath, projectPath, ct);
            var pluginId = resolved.Index.PluginId;
            var address = await catalogAddresses.ResolveAsync(resolved.ProjectPath, ct);
            if (address.Url is null)
                return Failure<PatronCatalogProof>(WorkflowErrorKind.Validation, "catalogAddressUnavailable", address.Error!);
            var token = await _session.RequireTokenAsync(TimeSpan.FromMinutes(10));

            var pending = config.GetPendingPatronProof(resolved.ProjectPath);
            if (pending is not null && (pending.PluginId != pluginId || pending.CatalogUrl != address.Url ||
                                        pending.ExpiresAt <= DateTimeOffset.UtcNow.AddMinutes(2)))
            {
                config.SetPendingPatronProof(resolved.ProjectPath, null);
                pending = null;
            }

            if (dryRun)
            {
                var reconciled = await indexes.ReconcileAsync(resolved.ProjectPath, dryRun: true, ct);
                if (reconciled.ErrorKind != WorkflowErrorKind.None || reconciled.Value is null)
                    return Forward<PluginRepoIndex, PatronCatalogProof>(reconciled);
                var field = pending?.Field ?? (await service.GetConfigAsync(ct)).ProofField;
                var preview = await indexes.PreviewPublishAsync(new IndexPublishRequest(
                    resolved.ProjectPath, reconciled.Value, PublishDestination.GitHub, ProofCommitMessage,
                    DryRun: true, PreserveExistingReleaseIdentities: true,
                    AdditionalTopLevelFields: new Dictionary<string, string> { [field] = pending?.Code ?? "pending" }), ct);
                if (preview.ErrorKind != WorkflowErrorKind.None || preview.Value is null)
                    return Forward<IndexPublishPreview, PatronCatalogProof>(preview);
                var proof = new PatronCatalogProof(pluginId, address.Url, field, false, pending?.Published == true,
                    pending?.ExpiresAt, preview.Value.DestinationDescription, preview.Value.CatalogChanges);
                return Success("catalogProofPreviewed", proof,
                    pending is { Published: true }
                        ? $"The proof code for {address.Url} is already published. Verification would be checked again; nothing would be published."
                        : $"A proof code would be requested for {pluginId} at {address.Url}, added to index.json as {field}, and published to {preview.Value.DestinationDescription}. The service would then read the catalog to verify it.",
                    "Dry run: no code was requested and nothing was published.");
            }

            if (!confirmed)
                return Failure<PatronCatalogProof>(WorkflowErrorKind.Conflict, "confirmationRequired",
                    "Proving catalog control publishes index.json with a proof code. Review it with --dry-run, then run again with --yes.");

            if (pending is null)
            {
                var challenge = await service.CreateChallengeAsync(token, pluginId, address.Url, ct);
                pending = new PendingPatronProof
                {
                    PluginId = pluginId, CatalogUrl = address.Url, ChallengeId = challenge.Id, Code = challenge.Code,
                    Field = challenge.Field, ExpiresAt = challenge.ExpiresAt, Published = false
                };
                config.SetPendingPatronProof(resolved.ProjectPath, pending);
            }
            phases.Add("proofCodeIssued");

            string? destination = null;
            if (!pending.Published)
            {
                notify($"Publishing index.json with the proof code in {pending.Field}.");
                await using (await projects.AcquireWriteLeaseAsync(resolved.ProjectPath, ct))
                {
                    var reconciled = await indexes.ReconcileAsync(resolved.ProjectPath, dryRun: false, ct);
                    if (reconciled.ErrorKind != WorkflowErrorKind.None || reconciled.Value is null)
                        return Forward<PluginRepoIndex, PatronCatalogProof>(reconciled, phases);
                    var published = await indexes.PublishAsync(new IndexPublishRequest(
                        resolved.ProjectPath, reconciled.Value, PublishDestination.GitHub, ProofCommitMessage,
                        DryRun: false, PreserveExistingReleaseIdentities: true,
                        AdditionalTopLevelFields: new Dictionary<string, string> { [pending.Field] = pending.Code }),
                        confirmed: true, ct);
                    var indexPhases = published.Value?.CompletedPhases ?? published.CompletedPhases ?? [];
                    // The proof needs the catalog published and read back; a failed directory
                    // submission afterwards does not affect it.
                    if (!indexPhases.Contains("liveVerified"))
                    {
                        phases.AddRange(indexPhases.Where(phase => phase == "indexPublished"));
                        return Forward<IndexPublishResult, PatronCatalogProof>(published, phases);
                    }
                    phases.AddRange(indexPhases);
                    destination = published.Value?.DestinationDescription;
                }
                pending.Published = true;
                config.SetPendingPatronProof(resolved.ProjectPath, pending);
            }

            var waited = TimeSpan.Zero;
            while (true)
            {
                try
                {
                    await service.VerifyChallengeAsync(token, pending.ChallengeId, ct);
                    break;
                }
                catch (PatronServiceException ex) when (ex.Code == "proofNotFound")
                {
                    if (waited + _timing.RetryInterval > _timing.MaxWait ||
                        DateTimeOffset.UtcNow + _timing.RetryInterval >= pending.ExpiresAt)
                    {
                        return new WorkflowResult<PatronCatalogProof>("catalogProofPending",
                            new PatronCatalogProof(pluginId, address.Url, pending.Field, false, true, pending.ExpiresAt, destination, null),
                            [
                                $"The catalog is published with the proof code, but the service has not read it yet: {ex.Detail}",
                                $"GitHub can serve the previous copy for several minutes. Run 'amm-author patron-builds verify-catalog --yes' again before {pending.ExpiresAt:u} to check again without publishing."
                            ],
                            WorkflowErrorKind.Conflict, phases.ToArray());
                    }
                    notify($"The service has not seen the code yet. Checking again in {(int)_timing.RetryInterval.TotalSeconds} seconds.");
                    await _delay(_timing.RetryInterval, ct);
                    waited += _timing.RetryInterval;
                }
                catch (PatronServiceException ex) when (ex.Code == "challengeNotFound")
                {
                    config.SetPendingPatronProof(resolved.ProjectPath, null);
                    return new WorkflowResult<PatronCatalogProof>(ex.Code, null,
                        [ex.Detail, "Run 'amm-author patron-builds verify-catalog --yes' again for a new code."],
                        WorkflowErrorKind.Conflict, phases.ToArray());
                }
            }

            config.SetPendingPatronProof(resolved.ProjectPath, null);
            phases.Add("catalogVerified");
            return new WorkflowResult<PatronCatalogProof>("catalogVerified",
                new PatronCatalogProof(pluginId, address.Url, pending.Field, true, true, null, destination, null),
                [
                    $"The patron builds service verified that you control {pluginId} at {address.Url}.",
                    $"The next catalog publication removes the {pending.Field} field from index.json; the service keeps the verification."
                ],
                completedPhases: phases.ToArray());
        }, phases);
    }

    public async Task<WorkflowResult<PatronConnection>> ConnectRepositoryAsync(
        string repository, bool dryRun, Action<string> notify, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(notify);
        return await Guard(async () =>
        {
            var repo = GitHubService.NormalizeRepository(repository);
            var token = await _session.RequireTokenAsync(TimeSpan.FromMinutes(2));
            var info = await RequirePrivateRepositoryAsync(repo, ct);
            if (info.Error is not null) return Forward<bool, PatronConnection>(info.Error);

            if (dryRun)
                return Success("repositoryConnectionPreviewed", new PatronConnection(info.Value!.FullName, false, info.Value.Id, null),
                    $"{info.Value.FullName} is private and would be connected to the patron builds service. Dry run: nothing was sent.");

            var connection = await service.ConnectRepositoryAsync(token, info.Value!.FullName, ct);
            if (connection.Connected && (connection.RepositoryId != info.Value.Id ||
                                         !string.Equals(connection.Repository, info.Value.FullName, StringComparison.OrdinalIgnoreCase)))
                return Failure<PatronConnection>(WorkflowErrorKind.Conflict, "repositoryMismatch",
                    $"The service connected a different repository than {info.Value.FullName} as GitHub CLI sees it. Check the repository name and run this command again.");
            if (connection.Connected)
            {
                return Success("repositoryConnected",
                    new PatronConnection(connection.Repository!, true, connection.RepositoryId, null),
                    $"Connected {connection.Repository} to the patron builds service.");
            }

            var installUrl = InstallUrlFor(connection.InstallUrl, info.Value);
            if (installUrl is null)
                return Failure<PatronConnection>(WorkflowErrorKind.Conflict, "installUrlInvalid",
                    "The service asked for the app to be installed but gave no usable GitHub address.");
            if (!browser.TryOpen(installUrl))
                notify("The browser could not be opened. Open the installation address yourself.");
            return new WorkflowResult<PatronConnection>("repositoryConnectionPending",
                new PatronConnection(info.Value.FullName, false, info.Value.Id, installUrl),
                [
                    connection.Detail ?? "Install the app on that repository.",
                    $"Open the installation address, choose only {info.Value.FullName} when GitHub asks which repositories the app may read, then run this command again."
                ],
                WorkflowErrorKind.Conflict);
        });
    }

    public async Task<WorkflowResult<PatronAccessView>> GetAccessAsync(string projectPath, string gameId, CancellationToken ct)
    {
        return await Guard(async () =>
        {
            var (resolved, address, failure) = await ResolveCatalogAsync(projectPath, gameId, ct);
            if (failure is not null) return Forward<bool, PatronAccessView>(failure);
            var token = await _session.RequireTokenAsync(TimeSpan.FromMinutes(2));
            var policy = await service.GetAccessAsync(token, resolved!.Index.PluginId, address!, gameId, ct);
            if (policy is null)
                return Success("patronAccessNotSet",
                    new PatronAccessView(gameId, false, config.GetGamePatronRepo(resolved.ProjectPath, gameId), null, [], null),
                    $"No patron access is set for {gameId}.");

            var tiers = await PatronSession.NameTiersAsync(patreon, logger, policy.CampaignId, policy.TierIds);
            return Success("patronAccessShown",
                new PatronAccessView(gameId, true, policy.Repository, policy.CampaignId, tiers, policy.UpdatedAt),
                $"Patron builds of {gameId} come from {policy.Repository ?? "a repository that is no longer connected"} and are available to: {DescribeTiers(tiers)}.");
        });
    }

    public async Task<WorkflowResult<PatronAccessView>> SetAccessAsync(
        string projectPath, string gameId, string? repository, IReadOnlyList<string> tierIds, bool dryRun, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(tierIds);
        return await Guard(async () =>
        {
            var tiers = tierIds.Select(id => id?.Trim() ?? "").ToList();
            if (tiers.Count == 0 || tiers.Any(string.IsNullOrEmpty))
                return Failure<PatronAccessView>(WorkflowErrorKind.Validation, "tierRequired",
                    "Choose at least one Patreon tier with --tier-id. List them with 'amm-author patreon tiers'.");
            tiers = tiers.Distinct(StringComparer.Ordinal).ToList();

            var (resolved, address, failure) = await ResolveCatalogAsync(projectPath, gameId, ct);
            if (failure is not null) return Forward<bool, PatronAccessView>(failure);
            var repo = repository is not null ? GitHubService.NormalizeRepository(repository)
                : config.GetGamePatronRepo(resolved!.ProjectPath, gameId);
            if (repo is null)
                return Failure<PatronAccessView>(WorkflowErrorKind.Validation, "repositoryRequired",
                    $"No private repository is saved for {gameId}'s patron builds. Pass --repo OWNER/NAME.");

            await patreon.LoadAsync();
            if (!patreon.IsSignedIn || patreon.CurrentAccount is not { } account)
                return Failure<PatronAccessView>(WorkflowErrorKind.Authentication, "patreonSignInRequired",
                    "Sign in to Patreon as the campaign's creator first with 'amm-author patreon login'.");
            if (account.ExpiresAt <= DateTime.UtcNow.AddMinutes(1))
                return Failure<PatronAccessView>(WorkflowErrorKind.Authentication, "patreonSignInExpired",
                    "Your Patreon sign-in has expired. Run 'amm-author patreon login' again.");
            var campaign = await patreon.RefreshOwnCampaignAsync(ct);
            if (campaign is null)
                return Failure<PatronAccessView>(WorkflowErrorKind.Validation, "patreonCampaignMissing",
                    "The signed-in Patreon account has no creator campaign.");
            var unknown = tiers.Where(id => campaign.Tiers.All(tier => tier.Id != id)).ToList();
            if (unknown.Count > 0)
                return Failure<PatronAccessView>(WorkflowErrorKind.Validation, "unknownTiers",
                    $"These tier ids are not in your campaign: {string.Join(", ", unknown)}. List them with 'amm-author patreon tiers'.");
            var named = tiers.Select(id => new PatronTierView(id, campaign.Tiers.First(tier => tier.Id == id).Title)).ToArray();
            if (!PatronSession.IsRepositoryName(repo))
                return Failure<PatronAccessView>(WorkflowErrorKind.Validation, "repositoryInvalid", $"'{repo}' is not an OWNER/NAME repository.");

            if (dryRun)
                return Success("patronAccessPreviewed",
                    new PatronAccessView(gameId, false, repo, campaign.CampaignId, named, null),
                    $"Patron builds of {gameId} from {repo} would be available to: {DescribeTiers(named)}.",
                    "Dry run: nothing was sent to the patron builds service.");

            // Checked before the creator token goes anywhere: it is sent only with a sign-in made
            // for the service in use.
            var token = await _session.RequireTokenAsync(TimeSpan.FromMinutes(2));
            // The creator token goes to the service for this call only, so it can confirm the
            // campaign and tiers belong to the author; the service does not keep it.
            var saved = await service.SaveAccessAsync(token, resolved!.Index.PluginId, address!, gameId, repo, tiers,
                account.AccessToken, ct);
            config.SetGamePatronRepo(resolved.ProjectPath, gameId, repo);
            var result = saved.Tiers.Select(tier => new PatronTierView(tier.Id, tier.Title)).ToArray();
            return Success("patronAccessSaved",
                new PatronAccessView(gameId, true, repo, saved.CampaignId, result, DateTimeOffset.UtcNow),
                $"Patron builds of {gameId} from {repo} are now available to: {DescribeTiers(result)}.",
                "Already published builds keep the tiers they were registered with.");
        });
    }

    private const string ProofCommitMessage = "Publish patron builds verification code";

    private async Task<PatronSignInStatus> StatusAsync()
    {
        var stored = await signIns.LoadAsync();
        var signIn = stored is not null && stored.IsFor(service.BaseAddress) ? stored : null;
        return new PatronSignInStatus(signIn is not null,
            signIn?.IsExpired(DateTimeOffset.UtcNow, TimeSpan.Zero) == true,
            signIn?.Login, signIn?.ExpiresAt, service.BaseAddress.Host,
            stored is not null && signIn is null ? PatronSession.HostOf(stored.Service) : null);
    }

    private async Task<(ResolvedAuthorProject? Project, string? CatalogUrl, WorkflowResult<bool>? Failure)> ResolveCatalogAsync(
        string projectPath, string gameId, CancellationToken ct)
    {
        var resolved = await projects.ResolveAsync(projectPath, projectPath, ct);
        if (!resolved.Index.Games.Any(game => string.Equals(game.GameId, gameId, StringComparison.Ordinal)))
            return (null, null, Failure<bool>(WorkflowErrorKind.Validation, "gameNotFound", $"Game '{gameId}' was not found."));
        var address = await catalogAddresses.ResolveAsync(resolved.ProjectPath, ct);
        return address.Url is null
            ? (null, null, Failure<bool>(WorkflowErrorKind.Validation, "catalogAddressUnavailable", address.Error!))
            : (resolved, address.Url, null);
    }

    private async Task<(GitHubRepositoryInfo? Value, WorkflowResult<bool>? Error)> RequirePrivateRepositoryAsync(
        string repo, CancellationToken ct)
    {
        if (!await gitHub.IsAvailableAsync(ct))
            return (null, Failure<bool>(WorkflowErrorKind.Authentication, "githubUnavailable", "GitHub CLI isn't installed or available on PATH."));
        if (!await gitHub.IsAuthenticatedAsync(ct))
            return (null, Failure<bool>(WorkflowErrorKind.Authentication, "githubAuthenticationRequired", "GitHub CLI isn't signed in. Run 'gh auth login' and try again."));
        var info = await gitHub.GetRepositoryInfoAsync(repo, ct);
        if (info is null)
            return (null, Failure<bool>(WorkflowErrorKind.Validation, "repositoryNotFound",
                $"{repo} was not found, or your GitHub CLI account cannot see it."));
        if (!info.IsPrivate)
            return (null, Failure<bool>(WorkflowErrorKind.Validation, "privateRepositoryRequired",
                $"{info.FullName} is not private. Patron builds must be in a private repository. Nothing was sent to the service."));
        return (info, null);
    }

    /// <summary>
    /// The installation page with the account and repository preselected, using GitHub's documented
    /// <c>/permissions?suggested_target_id=&amp;repository_ids[]=</c> parameters. Only a github.com
    /// app installation page is accepted from the service.
    /// </summary>
    internal static string? InstallUrlFor(string? serviceUrl, GitHubRepositoryInfo repository)
    {
        if (!Uri.TryCreate(serviceUrl, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase) || !uri.IsDefaultPort ||
            !string.IsNullOrEmpty(uri.UserInfo) || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
            return null;
        var segments = uri.AbsolutePath.Trim('/').Split('/');
        if (segments is not ["apps", { Length: > 0 } slug, "installations", "new"] ||
            !slug.All(c => char.IsAsciiLetterOrDigit(c) || c == '-'))
            return null;
        return $"https://github.com/apps/{slug}/installations/new/permissions?suggested_target_id={repository.OwnerId}&repository_ids[]={repository.Id}";
    }

    internal static string DescribeTiers(IEnumerable<PatronTierView> tiers) =>
        string.Join(", ", tiers.Select(tier => string.IsNullOrWhiteSpace(tier.Title) ? $"tier {tier.Id}" : $"{tier.Title} ({tier.Id})"));

    private static string As(string? login) => string.IsNullOrWhiteSpace(login) ? "" : $" as {login}";

    private static async Task<WorkflowResult<T>> Guard<T>(Func<Task<WorkflowResult<T>>> body, IReadOnlyList<string>? phases = null)
    {
        try
        {
            return await body();
        }
        catch (WorkflowException ex)
        {
            return new WorkflowResult<T>(ex.Status, default, ex.Messages, ex.ErrorKind, phases?.ToArray() ?? ex.CompletedPhases);
        }
        catch (PatronServiceException ex)
        {
            return PatronSession.Refused<T>(ex, phases);
        }
        catch (DeviceFlowException ex)
        {
            return new WorkflowResult<T>("patronSignInFailed", default, [ex.Message], WorkflowErrorKind.Authentication);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                       or ArgumentException or PlatformNotSupportedException or System.Text.Json.JsonException)
        {
            return new WorkflowResult<T>("patronBuildsFailed", default, [ex.Message], WorkflowErrorKind.Validation, phases?.ToArray());
        }
    }

    private static WorkflowResult<T> Success<T>(string status, T value, params string[] messages) => new(status, value, messages);

    private static WorkflowResult<T> Failure<T>(WorkflowErrorKind kind, string status, string message) =>
        new(status, default, [message], kind);

    private static WorkflowResult<TOut> Forward<TIn, TOut>(WorkflowResult<TIn> result, IReadOnlyList<string>? phases = null) =>
        new(result.Status, default, result.Messages,
            result.ErrorKind == WorkflowErrorKind.None ? WorkflowErrorKind.Conflict : result.ErrorKind,
            phases?.ToArray() ?? result.CompletedPhases);
}
