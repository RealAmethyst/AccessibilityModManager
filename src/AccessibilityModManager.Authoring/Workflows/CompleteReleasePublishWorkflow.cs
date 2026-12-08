using AccessibilityModManager.AuthorTool.Services;
using AccessibilityModManager.Core.Models;

namespace AccessibilityModManager.Authoring.Workflows;

public enum ReleaseAssetDestination
{
    GitHub,
    PatreonPost,

    /// <summary>A patron build in the author's private GitHub repository, served through the patron builds service.</summary>
    GitHubPrivate
}

public sealed record CompleteReleasePublishRequest(
    ReleasePublishRequest Release,
    PublishDestination IndexDestination,
    string IndexCommitMessage,
    bool DryRun,
    ReleaseAssetDestination AssetDestination = ReleaseAssetDestination.GitHub,
    string? LinuxZipPath = null);

public sealed record CompleteReleasePublishPreview(
    ReleasePublishPreview Release,
    IndexPublishPreview Index,
    PluginRepoIndex Candidate)
{
    /// <summary>For a patron build: repository, tag, asset names and audience.</summary>
    public PatronReleasePlan? Patron { get; init; }
}

public sealed record CompleteReleasePublishResult(
    ModRelease Release,
    string PublishedIndexSha256,
    string IndexDestination,
    IReadOnlyList<string> CompletedPhases);

public interface ICompleteReleasePublishWorkflow
{
    Task<WorkflowResult<CompleteReleasePublishPreview>> PreviewAsync(
        CompleteReleasePublishRequest request,
        CancellationToken ct);

    Task<WorkflowResult<CompleteReleasePublishResult>> PublishAsync(
        CompleteReleasePublishRequest request,
        bool confirmed,
        CancellationToken ct);
}

/// <summary>
/// Composes release publication without hiding partial completion. Package publication precedes
/// the catalog. GitHub assets are verified through their public URL before publishing the index.
/// Patreon records describe a manually uploaded attachment and never claim remote verification.
/// </summary>
public sealed class CompleteReleasePublishWorkflow(
    AuthorProjectContext projects,
    CatalogWorkflow catalog,
    IReleaseWorkflow releases,
    IIndexWorkflow indexes,
    IPublishedAssetProbe? publishedAssets = null,
    PatronReleasePublisher? patronReleases = null) : ICompleteReleasePublishWorkflow
{
    private sealed record AssetPreview(
        ReleasePublishPreview Preview,
        ModRelease Release)
    {
        public PatronReleasePlan? Patron { get; init; }
    }

    private sealed record AssetPublication(
        ModRelease Release,
        string AssetPhase,
        string? PublicUrl,
        bool VerifyPublicBeforeCatalog);

    public async Task<WorkflowResult<CompleteReleasePublishPreview>> PreviewAsync(
        CompleteReleasePublishRequest request,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            var normalized = Normalize(request);
            var reconciled = await indexes.ReconcileAsync(
                normalized.Release.ProjectPath,
                dryRun: true,
                ct);
            if (reconciled.ErrorKind != WorkflowErrorKind.None || reconciled.Value is null)
                return ForwardFailure<PluginRepoIndex, CompleteReleasePublishPreview>(reconciled);

            var asset = await PreviewAssetAsync(normalized, ct);
            if (asset.ErrorKind != WorkflowErrorKind.None || asset.Value is null)
                return ForwardFailure<AssetPreview, CompleteReleasePublishPreview>(asset);

            var candidate = StampGeneratedAt(catalog.AddRelease(
                reconciled.Value,
                normalized.Release.GameId,
                asset.Value.Release));

            var validation = indexes.Validate(candidate);
            if (validation.PublishBlockers.Count > 0)
            {
                return new WorkflowResult<CompleteReleasePublishPreview>(
                    "indexValidationFailed",
                    null,
                    new[] { "The complete catalog would not be publishable." }
                        .Concat(validation.PublishBlockers)
                        .ToArray(),
                    WorkflowErrorKind.Validation);
            }

            var indexPreview = await indexes.PreviewPublishAsync(
                new IndexPublishRequest(
                    normalized.Release.ProjectPath,
                    candidate,
                    normalized.IndexDestination,
                    normalized.IndexCommitMessage,
                    DryRun: true,
                    PreserveExistingReleaseIdentities: true),
                ct);
            if (indexPreview.ErrorKind != WorkflowErrorKind.None || indexPreview.Value is null)
                return ForwardFailure<IndexPublishPreview, CompleteReleasePublishPreview>(indexPreview);

            var preview = new CompleteReleasePublishPreview(
                asset.Value.Preview,
                indexPreview.Value,
                candidate) { Patron = asset.Value.Patron };
            return new WorkflowResult<CompleteReleasePublishPreview>(
                "completeReleasePreviewed",
                preview,
                new[]
                {
                    $"The package destination is {asset.Value.Preview.DestinationDescription}.",
                    $"The updated catalog would publish to {indexPreview.Value.DestinationDescription}."
                });
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return Failure<CompleteReleasePublishPreview>(
                WorkflowErrorKind.Validation,
                "completeReleasePreviewFailed",
                ex.Message,
                []);
        }
    }

    public async Task<WorkflowResult<CompleteReleasePublishResult>> PublishAsync(
        CompleteReleasePublishRequest request,
        bool confirmed,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        var phases = new List<string>();

        if (request.DryRun)
        {
            var preview = await PreviewAsync(request, ct);
            if (preview.ErrorKind != WorkflowErrorKind.None || preview.Value is null)
                return ForwardFailure<CompleteReleasePublishPreview, CompleteReleasePublishResult>(preview);

            var release = FindRelease(preview.Value.Candidate, request.Release.GameId, request.Release.Version, request.Release.Channel);
            return new WorkflowResult<CompleteReleasePublishResult>(
                "completeReleaseDryRun",
                new CompleteReleasePublishResult(
                    release,
                    string.Empty,
                    preview.Value.Index.DestinationDescription,
                    []),
                new[] { "Dry run completed; no lock, file write, commit, upload, gate change, or configuration change occurred." });
        }

        if (!confirmed)
        {
            return Failure<CompleteReleasePublishResult>(
                WorkflowErrorKind.Conflict,
                "confirmationRequired",
                "Complete release publication requires confirmation after reviewing both the package and catalog destinations.",
                phases);
        }

        try
        {
            var normalized = Normalize(request);
            await using var lease = await projects.AcquireWriteLeaseAsync(normalized.Release.ProjectPath, ct);
            phases.Add("projectLocked");

            var reconciled = await indexes.ReconcileAsync(normalized.Release.ProjectPath, dryRun: false, ct);
            if (reconciled.ErrorKind != WorkflowErrorKind.None || reconciled.Value is null)
                return ForwardFailure<PluginRepoIndex, CompleteReleasePublishResult>(reconciled, phases);
            phases.Add("catalogReconciled");

            if (normalized.AssetDestination == ReleaseAssetDestination.GitHubPrivate)
                return await PublishPatronReleaseAsync(normalized, reconciled.Value, phases, ct);

            var preparedResult = await PreparePackageAsync(normalized, ct);
            if (preparedResult.ErrorKind != WorkflowErrorKind.None || preparedResult.Value is null)
                return ForwardFailure<PreparedRelease, CompleteReleasePublishResult>(preparedResult, phases);

            await using var prepared = preparedResult.Value;
            phases.Add("packageValidated");

            // Refuse known catalog defects before uploading any release asset.
            ModRelease prospective;
            if (normalized.AssetDestination == ReleaseAssetDestination.GitHub)
                prospective = BuildGitHubRelease(normalized.Release, prepared.Preview);
            else
            {
                var metadata = await ValidatePatreonAttachmentAsync(normalized, ct);
                if (metadata.ErrorKind != WorkflowErrorKind.None || metadata.Value is null)
                    return ForwardFailure<PatreonAttachmentInfo, CompleteReleasePublishResult>(metadata, phases);
                prospective = BuildPatreonRelease(normalized.Release, prepared.Sha256, metadata.Value, prepared.Preview.TargetPlatform);
            }
            var prospectiveCatalog = StampGeneratedAt(catalog.AddRelease(
                reconciled.Value, normalized.Release.GameId, prospective));
            var preflight = indexes.Validate(prospectiveCatalog);
            if (preflight.PublishBlockers.Count > 0)
                return new WorkflowResult<CompleteReleasePublishResult>("indexValidationFailed", null,
                    new[] { "The complete catalog would not be publishable; no asset was uploaded." }
                        .Concat(preflight.PublishBlockers).ToArray(), WorkflowErrorKind.Validation, phases.ToArray());

            var destinationPreview = await indexes.PreviewPublishAsync(new IndexPublishRequest(
                normalized.Release.ProjectPath, prospectiveCatalog, normalized.IndexDestination,
                normalized.IndexCommitMessage, DryRun: true, PreserveExistingReleaseIdentities: true), ct);
            if (destinationPreview.ErrorKind != WorkflowErrorKind.None || destinationPreview.Value is null)
                return ForwardFailure<IndexPublishPreview, CompleteReleasePublishResult>(destinationPreview, phases);

            var publishedAsset = await PublishAssetAsync(normalized, prepared, ct);
            if (publishedAsset.ErrorKind != WorkflowErrorKind.None || publishedAsset.Value is null)
            {
                AddRemoteAssetPhaseIfCompleted(phases, publishedAsset.CompletedPhases);
                return ForwardFailure<AssetPublication, CompleteReleasePublishResult>(publishedAsset, phases);
            }

            var asset = publishedAsset.Value;
            phases.Add(asset.AssetPhase);

            if (asset.VerifyPublicBeforeCatalog)
            {
                var verified = await VerifyPublicAssetAsync(asset.PublicUrl, prepared.Sha256, ct);
                if (verified.ErrorKind != WorkflowErrorKind.None)
                    return ForwardFailure<bool, CompleteReleasePublishResult>(verified, phases);
                phases.Add("publicAssetVerified");
            }

            return await RecordAndPublishCatalogAsync(
                normalized,
                reconciled.Value,
                asset.Release,
                phases,
                ExpectedAssetPhases(normalized.AssetDestination, asset.VerifyPublicBeforeCatalog),
                normalized.AssetDestination == ReleaseAssetDestination.PatreonPost
                    ? "The Patreon attachment was not remotely verified. The post must contain the exact local ZIP whose hash was recorded."
                    : "The public GitHub asset matches the validated package hash.",
                ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return Failure<CompleteReleasePublishResult>(
                ex is IOException or UnauthorizedAccessException
                    ? WorkflowErrorKind.Conflict
                    : WorkflowErrorKind.Validation,
                "completeReleasePublishFailed",
                ex.Message,
                phases);
        }
    }

    /// <summary>
    /// A patron build: validate locally, confirm the game's patron access and a private connected
    /// repository, validate the catalog with the gate it will carry, and only then upload to the
    /// private repository and register the upload. Never falls back to a public upload.
    /// </summary>
    private async Task<WorkflowResult<CompleteReleasePublishResult>> PublishPatronReleaseAsync(
        CompleteReleasePublishRequest request,
        PluginRepoIndex reconciled,
        List<string> phases,
        CancellationToken ct)
    {
        if (patronReleases is null)
            return Failure<CompleteReleasePublishResult>(WorkflowErrorKind.Validation, "patronBuildsUnavailable",
                "Patron builds are not available in this build of the CLI.", phases);

        var stagedResult = await patronReleases.StageAsync(request.Release, request.LinuxZipPath, ct);
        if (stagedResult.ErrorKind != WorkflowErrorKind.None || stagedResult.Value is null)
            return ForwardFailure<PatronStagedPackages, CompleteReleasePublishResult>(stagedResult, phases);
        await using var staged = stagedResult.Value;
        phases.Add("packageValidated");

        var planResult = await patronReleases.PlanAsync(request.Release, staged, forPublication: true, ct);
        if (planResult.ErrorKind != WorkflowErrorKind.None || planResult.Value is null)
            return ForwardFailure<PatronReleasePlan, CompleteReleasePublishResult>(planResult, phases);
        var plan = planResult.Value;
        phases.Add("patronAccessConfirmed");

        // Refuse known catalog defects before uploading anything.
        var placeholder = patronReleases.PlaceholderServerUrl;
        var prospective = PatronReleasePublisher.BuildRelease(request.Release, staged, plan.CampaignId,
            plan.Audience.Select(tier => tier.Id).ToArray(), placeholder, staged.Linux is null ? null : placeholder);
        var preflight = PreflightPatronRelease(prospective, reconciled, request.Release.GameId);
        if (preflight is not null)
            return new WorkflowResult<CompleteReleasePublishResult>("indexValidationFailed", null,
                new[] { "The complete catalog would not be publishable; nothing was uploaded." }.Concat(preflight).ToArray(),
                WorkflowErrorKind.Validation, phases.ToArray());
        var destinationPreview = await indexes.PreviewPublishAsync(new IndexPublishRequest(
            request.Release.ProjectPath, StampGeneratedAt(catalog.AddRelease(reconciled, request.Release.GameId, prospective)),
            request.IndexDestination, request.IndexCommitMessage, DryRun: true, PreserveExistingReleaseIdentities: true), ct);
        if (destinationPreview.ErrorKind != WorkflowErrorKind.None || destinationPreview.Value is null)
            return ForwardFailure<IndexPublishPreview, CompleteReleasePublishResult>(destinationPreview, phases);

        var uploaded = await patronReleases.UploadAsync(request.Release, plan, staged, ct);
        if (uploaded.ErrorKind != WorkflowErrorKind.None || uploaded.Value is null)
            return ForwardFailure<IReadOnlyList<(PatronAssetPlan Plan, long AssetId)>, CompleteReleasePublishResult>(uploaded, phases);
        phases.Add("privateAssetUploaded");

        var registered = await patronReleases.RegisterAsync(request.Release, plan, uploaded.Value, ct);
        if (registered.ErrorKind != WorkflowErrorKind.None || registered.Value is null)
            return ForwardFailure<IReadOnlyList<PatronRegisteredAsset>, CompleteReleasePublishResult>(registered, phases);
        phases.Add("patronAssetRegistered");

        var primary = registered.Value.Single(asset => !asset.IsLinuxPackage);
        var linux = registered.Value.SingleOrDefault(asset => asset.IsLinuxPackage);
        var release = PatronReleasePublisher.BuildRelease(request.Release, staged, primary.CampaignId, primary.TierIds,
            primary.ServerUrl, linux?.ServerUrl);
        return await RecordAndPublishCatalogAsync(request, reconciled, release, phases,
            ["packageValidated", "patronAccessConfirmed", "privateAssetUploaded", "patronAssetRegistered"],
            $"The package is in {plan.Repository}, tag {plan.Tag}, and patrons of {PatronBuildsWorkflow.DescribeTiers(plan.Audience)} can download it through the patron builds service.",
            ct);
    }

    private IReadOnlyList<string>? PreflightPatronRelease(ModRelease prospective, PluginRepoIndex reconciled, string gameId)
    {
        try
        {
            ReleasePackages.Validate(prospective);
        }
        catch (InvalidOperationException ex)
        {
            return [ex.Message];
        }
        var validation = indexes.Validate(StampGeneratedAt(catalog.AddRelease(reconciled, gameId, prospective)));
        return validation.PublishBlockers.Count > 0 ? validation.PublishBlockers : null;
    }

    /// <summary>Records the release in the catalog, saves it, publishes it and checks the phase order.</summary>
    private async Task<WorkflowResult<CompleteReleasePublishResult>> RecordAndPublishCatalogAsync(
        CompleteReleasePublishRequest normalized,
        PluginRepoIndex reconciled,
        ModRelease release,
        List<string> phases,
        IReadOnlyList<string> assetPhases,
        string assetMessage,
        CancellationToken ct)
    {
        var candidate = StampGeneratedAt(catalog.AddRelease(
            reconciled,
            normalized.Release.GameId,
            release));
        phases.Add("releaseRecorded");

        var validation = indexes.Validate(candidate);
        if (validation.PublishBlockers.Count > 0)
        {
            return new WorkflowResult<CompleteReleasePublishResult>(
                "indexValidationFailed",
                null,
                new[] { "The package destination is ready, but the updated catalog is invalid." }
                    .Concat(validation.PublishBlockers)
                    .ToArray(),
                WorkflowErrorKind.Validation,
                phases.ToArray());
        }
        phases.Add("indexValidated");

        var saved = await indexes.SaveAsync(
            normalized.Release.ProjectPath,
            candidate,
            dryRun: false,
            ct);
        if (saved.ErrorKind != WorkflowErrorKind.None)
            return ForwardFailure<string, CompleteReleasePublishResult>(saved, phases);
        phases.Add("indexSaved");

        var publishedIndex = await indexes.PublishAsync(
            new IndexPublishRequest(
                normalized.Release.ProjectPath,
                candidate,
                normalized.IndexDestination,
                normalized.IndexCommitMessage,
                DryRun: false,
                PreserveExistingReleaseIdentities: true),
            confirmed: true,
            ct);

        if (publishedIndex.ErrorKind != WorkflowErrorKind.None || publishedIndex.Value is null)
        {
            AddIndexPhases(phases, publishedIndex.CompletedPhases);
            return ForwardFailure<IndexPublishResult, CompleteReleasePublishResult>(publishedIndex, phases);
        }

        AddIndexPhases(phases, publishedIndex.Value.CompletedPhases);

        EnsureExactOrder(phases, assetPhases);

        var result = new CompleteReleasePublishResult(
            release,
            publishedIndex.Value.PublishedSha256,
            publishedIndex.Value.DestinationDescription,
            phases.ToArray());
        return new WorkflowResult<CompleteReleasePublishResult>(
            "completeReleasePublished",
            result,
            new[]
            {
                $"Published release {release.Version} ({release.Channel}) and verified the live catalog.",
                assetMessage
            },
            completedPhases: result.CompletedPhases);
    }

    private async Task<WorkflowResult<AssetPreview>> PreviewAssetAsync(
        CompleteReleasePublishRequest request,
        CancellationToken ct)
    {
        if (request.AssetDestination == ReleaseAssetDestination.GitHubPrivate)
            return await PreviewPatronAssetAsync(request, ct);

        if (request.AssetDestination == ReleaseAssetDestination.GitHub)
        {
            var preview = await releases.PreviewAsync(request.Release, ct);
            if (preview.ErrorKind != WorkflowErrorKind.None || preview.Value is null)
                return ForwardFailure<ReleasePublishPreview, AssetPreview>(preview);
            return Success(
                "releaseDestinationPreviewed",
                new AssetPreview(preview.Value, BuildGitHubRelease(request.Release, preview.Value)),
                preview.Messages);
        }

        var stagedResult = await releases.StagePackageAsync(ToPackageRequest(request.Release), ct);
        if (stagedResult.ErrorKind != WorkflowErrorKind.None || stagedResult.Value is null)
            return ForwardFailure<PreparedRelease, AssetPreview>(stagedResult);

        await using var staged = stagedResult.Value;
        var attachment = await ValidatePatreonAttachmentAsync(request, ct);
        if (attachment.ErrorKind != WorkflowErrorKind.None || attachment.Value is null)
            return ForwardFailure<PatreonAttachmentInfo, AssetPreview>(attachment);
        var patreonRelease = BuildPatreonRelease(request.Release, staged.Sha256, attachment.Value, staged.Preview.TargetPlatform);
        var patreonPreview = new ReleasePublishPreview(
            "patreon",
            request.Release.Patreon!.PostId!,
            attachment.Value.FileName,
            staged.Sha256,
            CreatesRelease: false,
            ReplacesAsset: false)
        {
            Destination = ReleaseAssetDestination.PatreonPost,
            DestinationDescription = $"Patreon post {request.Release.Patreon.PostId}, attachment {attachment.Value.FileName}"
        };
        return Success("releaseDestinationPreviewed", new AssetPreview(patreonPreview, patreonRelease), attachment.Messages);
    }

    private async Task<WorkflowResult<AssetPreview>> PreviewPatronAssetAsync(
        CompleteReleasePublishRequest request,
        CancellationToken ct)
    {
        if (patronReleases is null)
            return Failure<AssetPreview>(WorkflowErrorKind.Validation, "patronBuildsUnavailable",
                "Patron builds are not available in this build of the CLI.", []);
        var stagedResult = await patronReleases.StageAsync(request.Release, request.LinuxZipPath, ct);
        if (stagedResult.ErrorKind != WorkflowErrorKind.None || stagedResult.Value is null)
            return ForwardFailure<PatronStagedPackages, AssetPreview>(stagedResult);
        await using var staged = stagedResult.Value;
        var plan = await patronReleases.PlanAsync(request.Release, staged, forPublication: false, ct);
        if (plan.ErrorKind != WorkflowErrorKind.None || plan.Value is null)
            return ForwardFailure<PatronReleasePlan, AssetPreview>(plan);

        var placeholder = patronReleases.PlaceholderServerUrl;
        var release = PatronReleasePublisher.BuildRelease(request.Release, staged, plan.Value.CampaignId,
            plan.Value.Audience.Select(tier => tier.Id).ToArray(), placeholder, staged.Linux is null ? null : placeholder);
        try
        {
            ReleasePackages.Validate(release);
        }
        catch (InvalidOperationException ex)
        {
            return Failure<AssetPreview>(WorkflowErrorKind.Validation, "linuxPackageInvalid", ex.Message, []);
        }
        var preview = new ReleasePublishPreview(
            plan.Value.Repository,
            plan.Value.Tag,
            staged.Primary.Preview.AssetFileName,
            staged.Primary.Sha256,
            plan.Value.CreatesRelease,
            ReplacesAsset: false)
        {
            TargetPlatform = staged.Primary.Preview.TargetPlatform,
            Destination = ReleaseAssetDestination.GitHubPrivate,
            DestinationDescription = plan.Value.Describe()
        };
        return Success("releaseDestinationPreviewed", new AssetPreview(preview, release) { Patron = plan.Value },
            plan.Messages.Append("Dry run: nothing was uploaded or registered, and the catalog's server address is assigned at registration.").ToArray());
    }

    private Task<WorkflowResult<PreparedRelease>> PreparePackageAsync(
        CompleteReleasePublishRequest request,
        CancellationToken ct) =>
        request.AssetDestination == ReleaseAssetDestination.GitHub
            ? releases.PrepareAsync(request.Release, ct)
            : releases.StagePackageAsync(ToPackageRequest(request.Release), ct);

    private async Task<WorkflowResult<AssetPublication>> PublishAssetAsync(
        CompleteReleasePublishRequest request,
        PreparedRelease prepared,
        CancellationToken ct)
    {
        if (request.AssetDestination == ReleaseAssetDestination.GitHub)
        {
            var uploaded = await releases.PublishAsync(prepared, request.Release, confirmed: true, ct);
            if (uploaded.ErrorKind != WorkflowErrorKind.None || uploaded.Value is null)
                return ForwardFailure<ReleasePublishResult, AssetPublication>(uploaded);
            return new WorkflowResult<AssetPublication>(
                "assetPublished",
                new AssetPublication(
                    uploaded.Value.Release,
                    "assetUploaded",
                    uploaded.Value.AssetUrl,
                    VerifyPublicBeforeCatalog: true),
                uploaded.Messages,
                completedPhases: uploaded.CompletedPhases);
        }

        var attachment = await ValidatePatreonAttachmentAsync(request, ct);
        if (attachment.ErrorKind != WorkflowErrorKind.None || attachment.Value is null)
            return ForwardFailure<PatreonAttachmentInfo, AssetPublication>(attachment);
        return new WorkflowResult<AssetPublication>(
            "patreonMetadataRecorded",
            new AssetPublication(
                BuildPatreonRelease(request.Release, prepared.Sha256, attachment.Value, prepared.Preview.TargetPlatform),
                "patreonMetadataRecorded",
                PublicUrl: null,
                VerifyPublicBeforeCatalog: false),
            attachment.Messages);
    }

    private static Task<WorkflowResult<PatreonAttachmentInfo>> ValidatePatreonAttachmentAsync(
        CompleteReleasePublishRequest request,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var gate = request.Release.Patreon;
        var error = gate is null ? "A Patreon-post release requires Patreon metadata."
            : ValidateGate(gate, requirePost: true);
        if (error is null && !string.IsNullOrWhiteSpace(gate!.ServerUrl))
            error = "Custom download servers are not supported by the author CLI.";
        if (error is null && string.IsNullOrWhiteSpace(gate!.AttachmentFileName))
            error = "The exact attachment filename is required for browser downloads.";
        if (error is not null)
            return Task.FromResult(Failure<PatreonAttachmentInfo>(WorkflowErrorKind.Validation,
                "patreonGateInvalid", error, []));
        var fileName = AccessibilityModManager.Infrastructure.Security.PathSafety.EnsureLeafFileName(
            gate!.AttachmentFileName!, "Patreon attachment filename");
        return Task.FromResult(Success("patreonMetadataValidated",
            new PatreonAttachmentInfo(fileName, fileName, null),
            new[] { "Local package and post metadata validated. Upload this exact ZIP to the post yourself; the Patreon attachment has not been remotely verified." }));
    }

    private async Task<WorkflowResult<bool>> VerifyPublicAssetAsync(
        string? publicUrl,
        string expectedSha256,
        CancellationToken ct)
    {
        if (publishedAssets is null)
            return Failure<bool>(WorkflowErrorKind.Conflict, "publishedAssetProbeUnavailable", "Public-asset verification is unavailable.", []);
        if (!Uri.TryCreate(publicUrl, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return Failure<bool>(WorkflowErrorKind.Validation, "publicAssetUrlInvalid", "No valid HTTPS public package URL was returned.", []);
        }

        var state = await publishedAssets.ProbeAsync(uri, ct);
        if (state.Status != PublishedAssetStatus.Found)
        {
            return Failure<bool>(
                WorkflowErrorKind.Conflict,
                "publicAssetUnreachable",
                $"The package was published, but {uri} could not be read through the public web address.",
                []);
        }
        if (!string.Equals(state.Sha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            return Failure<bool>(
                WorkflowErrorKind.Conflict,
                "publicAssetMismatch",
                $"The public web address {uri} serves different bytes than the validated package.",
                []);
        }

        return Success("publicAssetVerified", true, new[] { "The public web address serves the exact validated package bytes." });
    }

    private static CompleteReleasePublishRequest Normalize(CompleteReleasePublishRequest request)
    {
        ArgumentNullException.ThrowIfNull(request.Release);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Release.ProjectPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Release.PluginId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Release.GameId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Release.Version);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Release.Channel);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.Release.LocalZipPath);
        if (request.IndexDestination != PublishDestination.GitHub)
            throw new InvalidOperationException("The author CLI publishes catalogs to GitHub only.");
        if (request.Release.ChangelogUrl is { Length: > 0 } changelog &&
            (!Uri.TryCreate(changelog, UriKind.Absolute, out var changelogUri) ||
             !string.Equals(changelogUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)))
        {
            throw new InvalidOperationException("Changelog URL must be an absolute https:// URL.");
        }
        if (request.AssetDestination == ReleaseAssetDestination.GitHub && request.Release.Patreon is not null)
            throw new InvalidOperationException("Patreon-gated bytes cannot be published on a public GitHub release.");
        if (request.AssetDestination == ReleaseAssetDestination.PatreonPost && request.Release.Patreon is null)
            throw new InvalidOperationException("A Patreon-post destination requires Patreon gate metadata.");
        if (request.AssetDestination == ReleaseAssetDestination.GitHubPrivate && request.Release.Patreon is not null)
            throw new InvalidOperationException("A patron build's gate comes from the patron builds service; do not supply Patreon gate metadata.");
        if (request.AssetDestination == ReleaseAssetDestination.GitHubPrivate && request.Release.AssetFileName is not null)
            throw new InvalidOperationException("Patron builds use a fixed asset name per game, version, channel and platform; do not set an asset name.");
        if (request.AssetDestination != ReleaseAssetDestination.GitHubPrivate && request.LinuxZipPath is not null)
            throw new InvalidOperationException("A separate Linux package is supported only for patron builds in a private repository.");

        return request with
        {
            Release = request.Release with
            {
                ProjectPath = Path.GetFullPath(request.Release.ProjectPath),
                PluginId = request.Release.PluginId.Trim(),
                GameId = request.Release.GameId.Trim(),
                Version = request.Release.Version.Trim(),
                Channel = request.Release.Channel.Trim(),
                SourceRepo = request.Release.SourceRepo?.Trim() ?? string.Empty,
                LocalZipPath = Path.GetFullPath(request.Release.LocalZipPath),
                AssetFileName = NullIfBlank(request.Release.AssetFileName),
                Notes = NullIfBlank(request.Release.Notes),
                ChangelogUrl = NullIfBlank(request.Release.ChangelogUrl)
            },
            LinuxZipPath = request.LinuxZipPath is null ? null : Path.GetFullPath(request.LinuxZipPath),
            IndexCommitMessage = string.IsNullOrWhiteSpace(request.IndexCommitMessage)
                ? "Update accessibility mod index"
                : request.IndexCommitMessage.Trim()
        };
    }

    private static PackageStageRequest ToPackageRequest(ReleasePublishRequest request) =>
        new(request.PluginId, request.GameId, request.Version, request.LocalZipPath, request.AssetFileName);

    private static ModRelease BuildGitHubRelease(
        ReleasePublishRequest request,
        ReleasePublishPreview preview) =>
        BuildBaseRelease(
            request,
            preview.Sha256,
            GitHubService.BuildAssetUrl(preview.Repository, preview.Tag, preview.AssetFileName),
            patreonGate: null, preview.TargetPlatform);

    private static ModRelease BuildPatreonRelease(
        ReleasePublishRequest request,
        string sha256,
        PatreonAttachmentInfo attachment,
        string? targetPlatform)
    {
        var input = request.Patreon!;
        var gate = new PatreonGate
        {
            CampaignId = input.CampaignId.Trim(),
            TierIds = input.TierIds.Select(value => value.Trim()).ToList(),
            PostId = input.PostId,
            AttachmentFileName = attachment.FileName,
            ServerUrl = null
        };
        return BuildBaseRelease(request, sha256, packageUrl: null, gate, targetPlatform);
    }

    private static ModRelease BuildBaseRelease(
        ReleasePublishRequest request,
        string sha256,
        Uri? packageUrl,
        PatreonGate? patreonGate,
        string? targetPlatform) =>
        new()
        {
            GameId = request.GameId,
            PluginId = request.PluginId,
            Version = request.Version,
            Channel = request.Channel,
            TargetPlatform = targetPlatform,
            PackageUrl = packageUrl,
            Sha256 = sha256,
            ChangelogUrl = NullIfBlank(request.ChangelogUrl),
            Notes = NullIfBlank(request.Notes),
            Patreon = patreonGate
        };

    private static string? ValidateGate(PatreonGate gate, bool requirePost)
    {
        if (string.IsNullOrWhiteSpace(gate.CampaignId))
            return "Patreon campaign id is required.";
        if (gate.TierIds.Count == 0 || gate.TierIds.Any(string.IsNullOrWhiteSpace))
            return "At least one nonempty Patreon tier id is required.";
        if (gate.TierIds.Distinct(StringComparer.Ordinal).Count() != gate.TierIds.Count)
            return "Patreon tier ids must be unique.";
        if (requirePost && (string.IsNullOrWhiteSpace(gate.PostId) || !gate.PostId.All(char.IsAsciiDigit)))
            return "A numeric Patreon post id is required for Patreon-post delivery.";
        return null;
    }

    private static PluginRepoIndex StampGeneratedAt(PluginRepoIndex candidate) =>
        new()
        {
            PluginId = candidate.PluginId,
            RepoVersion = candidate.RepoVersion,
            GeneratedAt = DateTime.UtcNow,
            Games = candidate.Games,
            ReleasesByGameId = candidate.ReleasesByGameId,
            Author = candidate.Author,
            DependencyPresets = candidate.DependencyPresets
        };

    private static ModRelease FindRelease(
        PluginRepoIndex candidate,
        string gameId,
        string version,
        string channel) =>
        candidate.ReleasesByGameId[gameId].Single(release =>
            string.Equals(release.Version, version, StringComparison.Ordinal) &&
            string.Equals(release.Channel, channel, StringComparison.Ordinal));

    private static string? NullIfBlank(string? value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static void AddRemoteAssetPhaseIfCompleted(
        ICollection<string> phases,
        IReadOnlyList<string>? releasePhases)
    {
        if (releasePhases?.Any(phase => phase is
                "githubReleaseCreated" or
                "githubAssetUploaded" or
                "githubAssetAlreadyMatched") == true)
        {
            phases.Add("assetUploaded");
        }
    }

    private static void AddIndexPhases(
        ICollection<string> phases,
        IReadOnlyList<string>? indexPhases)
    {
        if (indexPhases?.Contains("indexPublished", StringComparer.Ordinal) == true)
            phases.Add("indexPublished");
        if (indexPhases?.Contains("liveVerified", StringComparer.Ordinal) == true)
            phases.Add("liveVerified");
        if (indexPhases?.Contains("directorySubmitted", StringComparer.Ordinal) == true)
            phases.Add("directorySubmitted");
    }

    private static IReadOnlyList<string> ExpectedAssetPhases(ReleaseAssetDestination destination, bool verifyPublic)
    {
        var phases = new List<string>
        {
            "packageValidated",
            destination == ReleaseAssetDestination.PatreonPost ? "patreonMetadataRecorded" : "assetUploaded"
        };
        if (verifyPublic)
            phases.Add("publicAssetVerified");
        return phases;
    }

    private static void EnsureExactOrder(
        IReadOnlyList<string> phases,
        IReadOnlyList<string> assetPhases)
    {
        var expected = new List<string> { "projectLocked", "catalogReconciled" };
        expected.AddRange(assetPhases);
        expected.AddRange(
        [
            "releaseRecorded",
            "indexValidated",
            "indexSaved",
            "indexPublished",
            "liveVerified"
        ]);
        if (phases.Contains("directorySubmitted")) expected.Add("directorySubmitted");
        if (!phases.SequenceEqual(expected, StringComparer.Ordinal))
        {
            throw new InvalidOperationException(
                "The complete release transaction reported phases out of order; refusing to call it complete.");
        }
    }

    private static WorkflowResult<T> Success<T>(
        string status,
        T value,
        IReadOnlyList<string> messages) =>
        new(status, value, messages);

    private static WorkflowResult<TOut> ForwardFailure<TIn, TOut>(
        WorkflowResult<TIn> result,
        IReadOnlyList<string>? completedPhases = null) =>
        new(
            result.Status,
            default,
            result.Messages,
            result.ErrorKind == WorkflowErrorKind.None ? WorkflowErrorKind.Conflict : result.ErrorKind,
            completedPhases ?? result.CompletedPhases);

    private static WorkflowResult<T> Failure<T>(
        WorkflowErrorKind kind,
        string status,
        string message,
        IReadOnlyList<string> phases) =>
        new(status, default, new[] { message }, kind, phases.ToArray());
}
