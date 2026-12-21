using System.Text.Json;
using AccessibilityModManager.AuthorCli;
using AccessibilityModManager.AuthorCli.Console;
using AccessibilityModManager.Authoring.Workflows;
using AccessibilityModManager.AuthorTool.Services;
using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Tests.Authoring;
using AccessibilityModManager.Tests.Helpers;

namespace AccessibilityModManager.Tests.AuthorCli;

public sealed class CatalogCommandTests : IDisposable
{
    private readonly IndexFileService _indexFiles = new(TestLogger.Create());
    private readonly string _root;

    public CatalogCommandTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "amm-catalog-cli-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch { }
    }

    [Fact]
    public async Task Project_init_creates_a_starter_index_and_dry_run_is_non_durable()
    {
        var dryRunProject = Path.Combine(_root, "dry-run-project");
        var dryRun = await InvokeAsync(
            _root,
            string.Empty,
            WithProject(dryRunProject, "--dry-run", "project", "init", "sample-plugin"));

        Assert.Equal((int)CliExitCode.Success, dryRun.ExitCode);
        AssertSuccessOutcome(dryRun.Stdout);
        Assert.False(File.Exists(IndexPath(dryRunProject)));
        AssertNoLock(dryRunProject);

        var projectPath = Path.Combine(_root, "real-project");
        var before = DateTime.UtcNow;
        var created = await InvokeAsync(
            _root,
            string.Empty,
            WithProject(projectPath, "project", "init", "sample-plugin"));
        var after = DateTime.UtcNow;

        Assert.Equal((int)CliExitCode.Success, created.ExitCode);
        AssertSuccessOutcome(created.Stdout);
        var saved = LoadIndex(projectPath);
        AssertSavedIndexMatches(
            CatalogWorkflowTests.CatalogFixture.CreateStarterIndex("sample-plugin"),
            saved,
            before,
            after);
    }

    [Fact]
    public async Task Project_status_reports_the_resolved_project_without_creating_a_lock()
    {
        var index = CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex();
        var projectPath = CreateProject(index);
        var beforeBytes = File.ReadAllBytes(IndexPath(projectPath));

        var run = await InvokeAsync(projectPath, string.Empty, WithProject(projectPath, "project", "status"));

        Assert.Equal((int)CliExitCode.Success, run.ExitCode);
        AssertSuccessOutcome(run.Stdout);
        Assert.True(
            run.Stdout.Contains(index.PluginId, StringComparison.Ordinal) ||
            run.Stdout.Contains(projectPath, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(beforeBytes, File.ReadAllBytes(IndexPath(projectPath)));
        AssertNoLock(projectPath);
    }

    [Fact]
    public async Task Project_dry_run_commands_do_not_touch_config_git_or_the_project()
    {
        var projectPath = CreateProject(CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex());
        var beforeBytes = File.ReadAllBytes(IndexPath(projectPath));
        var configPath = Path.Combine(_root, "author-config", "config.json");

        var open = await InvokeAsync(
            projectPath,
            string.Empty,
            WithProject(projectPath, "--dry-run", "project", "open"));

        Assert.Equal((int)CliExitCode.Success, open.ExitCode);
        AssertSuccessOutcome(open.Stdout);
        Assert.False(File.Exists(configPath));

        var cloneTarget = Path.Combine(_root, "clone-preview");
        var clone = await InvokeAsync(
            _root,
            string.Empty,
            WithProject(cloneTarget, "--dry-run", "project", "clone", "owner/repo"));

        Assert.Equal((int)CliExitCode.Success, clone.ExitCode);
        AssertSuccessOutcome(clone.Stdout);
        Assert.False(Directory.Exists(cloneTarget));

        var pull = await InvokeAsync(
            projectPath,
            string.Empty,
            WithProject(projectPath, "--dry-run", "project", "pull"));

        Assert.Equal((int)CliExitCode.Success, pull.ExitCode);
        AssertSuccessOutcome(pull.Stdout);
        Assert.Equal(beforeBytes, File.ReadAllBytes(IndexPath(projectPath)));
        AssertNoLock(projectPath);
    }

    [Theory]
    [MemberData(nameof(InputCommandCases))]
    public async Task Input_backed_commands_accept_file_and_stdin(InputCommandCase testCase)
    {
        var initial = testCase.CreateInitialIndex();
        var projectPath = CreateProject(initial);
        var (sourceToken, stdin) = PreparePayload(testCase.PayloadSource, testCase.Payload);
        var before = DateTime.UtcNow;

        var run = await InvokeAsync(projectPath, stdin, testCase.BuildArgs(projectPath, sourceToken!));

        var after = DateTime.UtcNow;
        Assert.Equal((int)CliExitCode.Success, run.ExitCode);
        AssertSuccessOutcome(run.Stdout);
        AssertSavedIndexMatches(testCase.BuildExpected(initial), LoadIndex(projectPath), before, after);
    }

    [Fact]
    public async Task Game_add_accepts_field_flags_and_rejects_mixing_them_with_input()
    {
        var initial = CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex();
        var projectPath = CreateProject(initial);
        var before = DateTime.UtcNow;

        var success = await InvokeAsync(
            projectPath,
            string.Empty,
            WithProject(
                projectPath,
                "game",
                "add",
                "--id", CatalogWorkflowTests.CatalogFixture.FlagDrivenGame().GameId,
                "--display-name", CatalogWorkflowTests.CatalogFixture.FlagDrivenGame().DisplayName,
                "--mod-name", CatalogWorkflowTests.CatalogFixture.FlagDrivenGame().ModName!,
                "--description", CatalogWorkflowTests.CatalogFixture.FlagDrivenGame().Description!,
                "--steam-app-id", CatalogWorkflowTests.CatalogFixture.FlagDrivenGame().SteamAppId!,
                "--exe-name", CatalogWorkflowTests.CatalogFixture.FlagDrivenGame().ExeName!,
                "--tag", "screen-reader",
                "--tag", "completable",
                "--language", "en",
                "--language", "fr"));

        var after = DateTime.UtcNow;
        Assert.Equal((int)CliExitCode.Success, success.ExitCode);
        AssertSuccessOutcome(success.Stdout);
        AssertSavedIndexMatches(
            CatalogWorkflowTests.CatalogFixture.WithGameAdded(initial, CatalogWorkflowTests.CatalogFixture.FlagDrivenGame()),
            LoadIndex(projectPath),
            before,
            after);

        var conflictProject = CreateProject(initial, "conflict-project");
        var beforeBytes = File.ReadAllBytes(IndexPath(conflictProject));
        var inputGame = CatalogWorkflowTests.CatalogFixture.CompleteGame("mixing-input", "Mixing Input");
        var (sourceToken, stdin) = PreparePayload(PayloadSource.File, inputGame);

        var usage = await InvokeAsync(
            conflictProject,
            stdin,
            WithProject(
                conflictProject,
                "game",
                "add",
                "--input", sourceToken!,
                "--id", "illegal-extra-flag"));

        Assert.Equal((int)CliExitCode.Usage, usage.ExitCode);
        AssertErrorOutcome(usage.Stderr, WorkflowErrorKind.Usage);
        Assert.Equal(beforeBytes, File.ReadAllBytes(IndexPath(conflictProject)));
        AssertNoLock(conflictProject);
    }

    [Fact]
    public async Task Game_update_refuses_a_safe_rename_that_would_make_published_releases_mismatch()
    {
        var initial = CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex();
        var projectPath = CreateProject(initial);
        var beforeBytes = File.ReadAllBytes(IndexPath(projectPath));
        var renamed = CatalogWorkflowTests.CatalogFixture.CompleteGame(
            CatalogWorkflowTests.CatalogFixture.RenamedPrimaryGameId,
            "Final Fantasy VII Reborn");
        var (sourceToken, stdin) = PreparePayload(PayloadSource.File, renamed);

        var run = await InvokeAsync(
            projectPath,
            stdin,
            WithProject(
                projectPath,
                "--yes",
                "game",
                "update",
                CatalogWorkflowTests.CatalogFixture.PrimaryGameId,
                "--input", sourceToken!));

        Assert.Equal((int)CliExitCode.Conflict, run.ExitCode);
        AssertErrorOutcome(run.Stderr, WorkflowErrorKind.Conflict);
        Assert.Equal(beforeBytes, File.ReadAllBytes(IndexPath(projectPath)));
    }

    [Fact]
    public async Task Game_update_can_explicitly_rewrite_release_game_ids()
    {
        var initial = CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex();
        var projectPath = CreateProject(initial);
        var renamed = CatalogWorkflowTests.CatalogFixture.CompleteGame(
            CatalogWorkflowTests.CatalogFixture.RenamedPrimaryGameId,
            "Final Fantasy VII Reborn");
        var (sourceToken, stdin) = PreparePayload(PayloadSource.File, renamed);
        var before = DateTime.UtcNow;

        var run = await InvokeAsync(
            projectPath,
            stdin,
            WithProject(
                projectPath,
                "--yes",
                "game",
                "update",
                CatalogWorkflowTests.CatalogFixture.PrimaryGameId,
                "--rewrite-release-game-id",
                "--input", sourceToken!));

        var after = DateTime.UtcNow;
        Assert.Equal((int)CliExitCode.Success, run.ExitCode);
        AssertSuccessOutcome(run.Stdout);
        AssertSavedIndexMatches(
            CatalogWorkflowTests.CatalogFixture.WithGameUpdated(
                initial,
                CatalogWorkflowTests.CatalogFixture.PrimaryGameId,
                renamed,
                rewriteReleaseGameIds: true),
            LoadIndex(projectPath),
            before,
            after);
    }

    [Theory]
    [MemberData(nameof(RemovalCommandCases))]
    public async Task Remove_and_clear_commands_apply_expected_mutations(MutationCommandCase testCase)
    {
        var initial = testCase.CreateInitialIndex();
        var projectPath = CreateProject(initial);
        var before = DateTime.UtcNow;

        var run = await InvokeAsync(projectPath, string.Empty, testCase.BuildArgs(projectPath, null));

        var after = DateTime.UtcNow;
        Assert.Equal((int)CliExitCode.Success, run.ExitCode);
        AssertSuccessOutcome(run.Stdout);
        AssertSavedIndexMatches(testCase.BuildExpected(initial), LoadIndex(projectPath), before, after);
    }

    [Theory]
    [MemberData(nameof(DryRunMutationCases))]
    public async Task Mutating_commands_honour_dry_run_without_rewriting_index_or_creating_lock(DryRunCommandCase testCase)
    {
        var initial = testCase.CreateInitialIndex();
        var projectPath = CreateProject(initial);
        var beforeBytes = File.ReadAllBytes(IndexPath(projectPath));
        var (sourceToken, stdin) = PreparePayload(PayloadSource.File, testCase.Payload);

        var run = await InvokeAsync(projectPath, stdin, testCase.BuildArgs(projectPath, sourceToken));

        Assert.Equal((int)CliExitCode.Success, run.ExitCode);
        AssertSuccessOutcome(run.Stdout);
        Assert.Equal(beforeBytes, File.ReadAllBytes(IndexPath(projectPath)));
        AssertNoLock(projectPath);
    }

    [Fact]
    public async Task Script_check_add_list_and_remove_round_trip_through_the_pre_install_script()
    {
        var initial = CatalogWorkflowTests.CatalogFixture.WithCheckOnlyPreInstall();
        var projectPath = CreateProject(initial);
        var gameId = CatalogWorkflowTests.CatalogFixture.PrimaryGameId;
        var required = CatalogWorkflowTests.CatalogFixture.CompleteInstallCheck();
        var absent = new InstallCheck
        {
            Type = "absentOrMatches",
            Path = "winhttp.dll",
            Message = "Remove the other mod loader, then install again."
        };

        var addRequired = await InvokeAsync(projectPath, string.Empty, WithProject(
            projectPath, "script", "check", "add", gameId,
            "--kind", "required-file",
            "--path", required.Path,
            "--sha256", required.Sha256[0].ToUpperInvariant(),
            "--message", required.Message));
        Assert.Equal((int)CliExitCode.Success, addRequired.ExitCode);
        AssertSuccessOutcome(addRequired.Stdout);
        AssertStatus(addRequired.Stdout, "scriptCheckAdded");

        var addAbsent = await InvokeAsync(projectPath, string.Empty, WithProject(
            projectPath, "script", "check", "add", gameId,
            "--kind", "absent-or-matches",
            "--path", absent.Path,
            "--message", absent.Message));
        Assert.Equal((int)CliExitCode.Success, addAbsent.ExitCode);
        CatalogWorkflowTests.CatalogFixture.AssertJsonEquivalent(
            CatalogWorkflowTests.CatalogFixture.CheckOnlyPreInstallScript([required, absent]),
            PreInstallOf(LoadIndex(projectPath)));

        var list = await InvokeAsync(projectPath, string.Empty,
            WithProject(projectPath, "script", "check", "list", gameId));
        Assert.Equal((int)CliExitCode.Success, list.ExitCode);
        using (var listed = JsonDocument.Parse(list.Stdout))
        {
            Assert.Equal("scriptChecksListed", listed.RootElement.GetProperty("status").GetString());
            var checks = listed.RootElement.GetProperty("value").GetProperty("checks");
            Assert.Equal(2, checks.GetArrayLength());
            Assert.Equal("requiredFile", checks[0].GetProperty("type").GetString());
            Assert.Equal(required.Path, checks[0].GetProperty("path").GetString());
            Assert.Equal(absent.Path, checks[1].GetProperty("path").GetString());
            Assert.Contains("2 Linux checks", listed.RootElement.GetProperty("messages")[0].GetString(), StringComparison.Ordinal);
        }

        var removeFirst = await InvokeAsync(projectPath, string.Empty,
            WithProject(projectPath, "script", "check", "remove", gameId, "1"));
        Assert.Equal((int)CliExitCode.Success, removeFirst.ExitCode);
        AssertStatus(removeFirst.Stdout, "scriptCheckRemoved");
        CatalogWorkflowTests.CatalogFixture.AssertJsonEquivalent(
            CatalogWorkflowTests.CatalogFixture.CheckOnlyPreInstallScript([absent]),
            PreInstallOf(LoadIndex(projectPath)));

        var removeLast = await InvokeAsync(projectPath, string.Empty,
            WithProject(projectPath, "script", "check", "remove", gameId, "1"));
        Assert.Equal((int)CliExitCode.Success, removeLast.ExitCode);
        var saved = LoadIndex(projectPath);
        Assert.Null(PreInstallOf(saved).LinuxChecks);
        CatalogWorkflowTests.CatalogFixture.AssertJsonEquivalent(
            CatalogWorkflowTests.CatalogFixture.WithGeneratedAt(initial, saved.GeneratedAt),
            saved);
    }

    [Fact]
    public async Task Script_check_add_hashes_local_files_and_combines_them_with_given_digests()
    {
        var projectPath = CreateProject(CatalogWorkflowTests.CatalogFixture.WithCheckOnlyPreInstall());
        var gameProgram = Path.Combine(_root, "local-copy", "Game.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(gameProgram)!);
        byte[] content = [0x4d, 0x5a, 0x90, 0x00, 0x03];
        File.WriteAllBytes(gameProgram, content);
        var otherVersion = Path.Combine(_root, "local-copy", "Game-1.1.exe");
        File.WriteAllText(otherVersion, "older build");
        var given = CatalogWorkflowTests.CatalogFixture.GameProgramSha256;

        var run = await InvokeAsync(projectPath, string.Empty, WithProject(
            projectPath, "script", "check", "add", CatalogWorkflowTests.CatalogFixture.PrimaryGameId,
            "--kind", "required-file",
            "--path", "Game.exe",
            "--hash-file", gameProgram,
            "--sha256", given,
            "--hash-file", otherVersion,
            "--message", "Update the game, then install again."));

        Assert.Equal((int)CliExitCode.Success, run.ExitCode);
        var check = Assert.Single(PreInstallOf(LoadIndex(projectPath)).LinuxChecks!);
        Assert.Equal(
            [
                given,
                Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(content)),
                Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(otherVersion)))
            ],
            check.Sha256);
        Assert.True(File.Exists(gameProgram));
        Assert.Empty(Directory.EnumerateFiles(projectPath, "Game*.exe", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("required-file", "Game.exe", "0123", "Update the game.")]
    [InlineData("required-file", "Game.exe", null, "Update the game.")]
    [InlineData("required-file", "..\\Game.exe", "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", "Update the game.")]
    [InlineData("absent-or-matches", "../winhttp.dll", null, "Remove the other loader.")]
    [InlineData("absent-or-matches", "winhttp.dll", null, " ")]
    public async Task Script_check_add_refuses_invalid_checks_without_saving(
        string kind, string path, string? sha256, string message)
    {
        var projectPath = CreateProject(CatalogWorkflowTests.CatalogFixture.WithCheckOnlyPreInstall());
        var beforeBytes = File.ReadAllBytes(IndexPath(projectPath));
        List<string> args =
        [
            "script", "check", "add", CatalogWorkflowTests.CatalogFixture.PrimaryGameId,
            "--kind", kind, "--path", path, "--message", message
        ];
        if (sha256 is not null)
            args.AddRange(["--sha256", sha256]);

        var run = await InvokeAsync(projectPath, string.Empty, WithProject(projectPath, [.. args]));

        Assert.Equal((int)CliExitCode.Validation, run.ExitCode);
        AssertErrorOutcome(run.Stderr, WorkflowErrorKind.Validation);
        Assert.Equal(beforeBytes, File.ReadAllBytes(IndexPath(projectPath)));
    }

    [Fact]
    public async Task Script_check_add_refuses_a_message_over_500_characters_and_an_unknown_kind()
    {
        var projectPath = CreateProject(CatalogWorkflowTests.CatalogFixture.WithCheckOnlyPreInstall());
        var beforeBytes = File.ReadAllBytes(IndexPath(projectPath));
        var gameId = CatalogWorkflowTests.CatalogFixture.PrimaryGameId;

        var tooLong = await InvokeAsync(projectPath, string.Empty, WithProject(
            projectPath, "script", "check", "add", gameId,
            "--kind", "absent-or-matches", "--path", "winhttp.dll", "--message", new string('a', 501)));
        Assert.Equal((int)CliExitCode.Validation, tooLong.ExitCode);
        AssertErrorMessageContains(tooLong.Stderr, "at most 500 characters");

        var unknownKind = await InvokeAsync(projectPath, string.Empty, WithProject(
            projectPath, "script", "check", "add", gameId,
            "--kind", "file-exists", "--path", "winhttp.dll", "--message", "Remove the other loader."));
        Assert.Equal((int)CliExitCode.Usage, unknownKind.ExitCode);
        AssertErrorOutcome(unknownKind.Stderr, WorkflowErrorKind.Usage);

        Assert.Equal(beforeBytes, File.ReadAllBytes(IndexPath(projectPath)));
    }

    [Fact]
    public async Task Script_check_add_refuses_a_pre_install_script_that_needs_admin()
    {
        var projectPath = CreateProject(CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex());
        var beforeBytes = File.ReadAllBytes(IndexPath(projectPath));
        var check = CatalogWorkflowTests.CatalogFixture.CompleteInstallCheck();

        var run = await InvokeAsync(projectPath, string.Empty, WithProject(
            projectPath, "script", "check", "add", CatalogWorkflowTests.CatalogFixture.PrimaryGameId,
            "--kind", "required-file", "--path", check.Path, "--sha256", check.Sha256[0], "--message", check.Message));

        Assert.Equal((int)CliExitCode.Validation, run.ExitCode);
        AssertErrorMessageContains(run.Stderr, "needs admin rights");
        Assert.Equal(beforeBytes, File.ReadAllBytes(IndexPath(projectPath)));
    }

    [Fact]
    public async Task Script_set_refuses_linux_checks_outside_the_pre_install_slot()
    {
        var projectPath = CreateProject(CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex());
        var beforeBytes = File.ReadAllBytes(IndexPath(projectPath));
        var (input, _) = PreparePayload(
            PayloadSource.File,
            CatalogWorkflowTests.CatalogFixture.CheckOnlyPreInstallScript(
                [CatalogWorkflowTests.CatalogFixture.CompleteInstallCheck()]));

        var run = await InvokeAsync(projectPath, string.Empty, WithProject(
            projectPath, "script", "set", CatalogWorkflowTests.CatalogFixture.PrimaryGameId,
            SlotToken(LifecycleSlot.PostInstall), "--input", input!));

        Assert.Equal((int)CliExitCode.Validation, run.ExitCode);
        AssertErrorMessageContains(run.Stderr, "linuxChecks belong to a preInstall script.");
        Assert.Equal(beforeBytes, File.ReadAllBytes(IndexPath(projectPath)));
    }

    [Fact]
    public async Task Script_check_commands_report_a_game_without_a_pre_install_script()
    {
        var gameId = CatalogWorkflowTests.CatalogFixture.PrimaryGameId;
        var projectPath = CreateProject(CatalogWorkflowTests.CatalogFixture.WithLifecycleScript(
            CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex(), gameId, LifecycleSlot.PreInstall, null));
        var beforeBytes = File.ReadAllBytes(IndexPath(projectPath));
        string[][] commands =
        [
            ["script", "check", "list", gameId],
            ["script", "check", "add", gameId, "--kind", "absent-or-matches", "--path", "winhttp.dll", "--message", "Remove the other loader."],
            ["script", "check", "remove", gameId, "1"]
        ];

        foreach (var command in commands)
        {
            var run = await InvokeAsync(projectPath, string.Empty, WithProject(projectPath, command));

            Assert.Equal((int)CliExitCode.Validation, run.ExitCode);
            AssertErrorMessageContains(run.Stderr, $"Game '{gameId}' has no pre-install script.");
        }

        Assert.Equal(beforeBytes, File.ReadAllBytes(IndexPath(projectPath)));
    }

    public static IEnumerable<object[]> InputCommandCases()
    {
        foreach (var source in new[] { PayloadSource.File, PayloadSource.Stdin })
        {
            var author = CatalogWorkflowTests.CatalogFixture.AlternateAuthor();
            yield return new object[]
            {
                new InputCommandCase(
                    $"author set ({source})",
                    source,
                    CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex,
                    author,
                    (project, input) => WithProject(project, "author", "set", "--input", input),
                    index => CatalogWorkflowTests.CatalogFixture.WithAuthor(index, author))
            };

            var addedGame = CatalogWorkflowTests.CatalogFixture.CompleteGame(
                CatalogWorkflowTests.CatalogFixture.AddedGameId,
                "Knights of the Old Republic");
            yield return new object[]
            {
                new InputCommandCase(
                    $"game add ({source})",
                    source,
                    CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex,
                    addedGame,
                    (project, input) => WithProject(project, "game", "add", "--input", input),
                    index => CatalogWorkflowTests.CatalogFixture.WithGameAdded(index, addedGame))
            };

            var updatedGame = CatalogWorkflowTests.CatalogFixture.CompleteGame(
                CatalogWorkflowTests.CatalogFixture.SecondaryGameId,
                "Resident Evil 4 HD");
            yield return new object[]
            {
                new InputCommandCase(
                    $"game update ({source})",
                    source,
                    CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex,
                    updatedGame,
                    (project, input) => WithProject(
                        project,
                        "game",
                        "update",
                        CatalogWorkflowTests.CatalogFixture.SecondaryGameId,
                        "--input",
                        input),
                    index => CatalogWorkflowTests.CatalogFixture.WithGameUpdated(
                        index,
                        CatalogWorkflowTests.CatalogFixture.SecondaryGameId,
                        updatedGame))
            };

            var dependency = CatalogWorkflowTests.CatalogFixture.CompleteDependency(
                "RUNTIME-INSTALLER",
                CatalogWorkflowTests.CatalogFixture.CompleteRunInstallerAutoInstall(),
                CatalogWorkflowTests.CatalogFixture.CompleteGitHubReleaseAssetVersionDiscovery());
            yield return new object[]
            {
                new InputCommandCase(
                    $"dependency set ({source})",
                    source,
                    CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex,
                    dependency,
                    (project, input) => WithProject(
                        project,
                        "dependency",
                        "set",
                        CatalogWorkflowTests.CatalogFixture.PrimaryGameId,
                        "--input",
                        input),
                    index => CatalogWorkflowTests.CatalogFixture.WithDependencyUpserted(
                        index,
                        CatalogWorkflowTests.CatalogFixture.PrimaryGameId,
                        dependency))
            };

            var script = CatalogWorkflowTests.CatalogFixture.ReplacementLifecycleScript();
            yield return new object[]
            {
                new InputCommandCase(
                    $"script set ({source})",
                    source,
                    CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex,
                    script,
                    (project, input) => WithProject(
                        project,
                        "script",
                        "set",
                        CatalogWorkflowTests.CatalogFixture.PrimaryGameId,
                        SlotToken(LifecycleSlot.PreInstall),
                        "--input",
                        input),
                    index => CatalogWorkflowTests.CatalogFixture.WithLifecycleScript(
                        index,
                        CatalogWorkflowTests.CatalogFixture.PrimaryGameId,
                        LifecycleSlot.PreInstall,
                        script))
            };
        }
    }

    public static IEnumerable<object[]> RemovalCommandCases()
    {
        yield return new object[]
        {
            new MutationCommandCase(
                "game remove",
                CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex,
                null,
                (project, _) => WithProject(project, "--yes", "game", "remove", CatalogWorkflowTests.CatalogFixture.PrimaryGameId),
                index => CatalogWorkflowTests.CatalogFixture.WithGameRemoved(index, CatalogWorkflowTests.CatalogFixture.PrimaryGameId))
        };

        yield return new object[]
        {
            new MutationCommandCase(
                "dependency remove",
                CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex,
                null,
                (project, _) => WithProject(
                    project,
                    "dependency",
                    "remove",
                    CatalogWorkflowTests.CatalogFixture.PrimaryGameId,
                    "copy-helper"),
                index => CatalogWorkflowTests.CatalogFixture.WithDependencyRemoved(
                    index,
                    CatalogWorkflowTests.CatalogFixture.PrimaryGameId,
                    "copy-helper"))
        };

        yield return new object[]
        {
            new MutationCommandCase(
                "script clear",
                CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex,
                null,
                (project, _) => WithProject(
                    project,
                    "script",
                    "clear",
                    CatalogWorkflowTests.CatalogFixture.PrimaryGameId,
                    SlotToken(LifecycleSlot.PreInstall)),
                index => CatalogWorkflowTests.CatalogFixture.WithLifecycleScript(
                    index,
                    CatalogWorkflowTests.CatalogFixture.PrimaryGameId,
                    LifecycleSlot.PreInstall,
                    null))
        };
    }

    public static IEnumerable<object[]> DryRunMutationCases()
    {
        var author = CatalogWorkflowTests.CatalogFixture.AlternateAuthor();
        yield return new object[]
        {
            new DryRunCommandCase(
                "author set",
                CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex,
                author,
                (project, input) => WithProject(project, "--dry-run", "author", "set", "--input", input!))
        };

        var addedGame = CatalogWorkflowTests.CatalogFixture.CompleteGame(
            CatalogWorkflowTests.CatalogFixture.AddedGameId,
            "Knights of the Old Republic");
        yield return new object[]
        {
            new DryRunCommandCase(
                "game add",
                CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex,
                addedGame,
                (project, input) => WithProject(project, "--dry-run", "game", "add", "--input", input!))
        };

        var updatedGame = CatalogWorkflowTests.CatalogFixture.CompleteGame(
            CatalogWorkflowTests.CatalogFixture.SecondaryGameId,
            "Resident Evil 4 HD");
        yield return new object[]
        {
            new DryRunCommandCase(
                "game update",
                CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex,
                updatedGame,
                (project, input) => WithProject(
                    project,
                    "--dry-run",
                    "game",
                    "update",
                    CatalogWorkflowTests.CatalogFixture.SecondaryGameId,
                    "--input",
                    input!))
        };

        yield return new object[]
        {
            new DryRunCommandCase(
                "game remove",
                CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex,
                null,
                (project, _) => WithProject(project, "--dry-run", "--yes", "game", "remove", CatalogWorkflowTests.CatalogFixture.PrimaryGameId))
        };

        var dependency = CatalogWorkflowTests.CatalogFixture.CompleteDependency(
            "RUNTIME-INSTALLER",
            CatalogWorkflowTests.CatalogFixture.CompleteRunInstallerAutoInstall(),
            CatalogWorkflowTests.CatalogFixture.CompleteGitHubReleaseAssetVersionDiscovery());
        yield return new object[]
        {
            new DryRunCommandCase(
                "dependency set",
                CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex,
                dependency,
                (project, input) => WithProject(
                    project,
                    "--dry-run",
                    "dependency",
                    "set",
                    CatalogWorkflowTests.CatalogFixture.PrimaryGameId,
                    "--input",
                    input!))
        };

        yield return new object[]
        {
            new DryRunCommandCase(
                "dependency remove",
                CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex,
                null,
                (project, _) => WithProject(
                    project,
                    "--dry-run",
                    "dependency",
                    "remove",
                    CatalogWorkflowTests.CatalogFixture.PrimaryGameId,
                    "copy-helper"))
        };

        var script = CatalogWorkflowTests.CatalogFixture.ReplacementLifecycleScript();
        yield return new object[]
        {
            new DryRunCommandCase(
                "script set",
                CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex,
                script,
                (project, input) => WithProject(
                    project,
                    "--dry-run",
                    "script",
                    "set",
                    CatalogWorkflowTests.CatalogFixture.PrimaryGameId,
                    SlotToken(LifecycleSlot.PreInstall),
                    "--input",
                    input!))
        };

        yield return new object[]
        {
            new DryRunCommandCase(
                "script clear",
                CatalogWorkflowTests.CatalogFixture.CreateCompleteIndex,
                null,
                (project, _) => WithProject(
                    project,
                    "--dry-run",
                    "script",
                    "clear",
                    CatalogWorkflowTests.CatalogFixture.PrimaryGameId,
                    SlotToken(LifecycleSlot.PreInstall)))
        };
    }

    private string CreateProject(PluginRepoIndex index, string? folderName = null)
    {
        var projectPath = Path.Combine(_root, folderName ?? Guid.NewGuid().ToString("N"));
        _indexFiles.Save(projectPath, CatalogWorkflowTests.CatalogFixture.Clone(index)!);
        return projectPath;
    }

    private PluginRepoIndex LoadIndex(string projectPath) => _indexFiles.Load(projectPath);

    private static string IndexPath(string projectPath) => Path.Combine(projectPath, "index.json");

    private static LifecycleScript PreInstallOf(PluginRepoIndex index) =>
        index.Games.Single(game => game.GameId == CatalogWorkflowTests.CatalogFixture.PrimaryGameId).DefaultPreInstall!;

    private static void AssertErrorMessageContains(string stderr, string fragment)
    {
        using var document = JsonDocument.Parse(stderr);
        Assert.Contains(
            document.RootElement.GetProperty("messages").EnumerateArray(),
            message => message.GetString()!.Contains(fragment, StringComparison.Ordinal));
    }

    private static void AssertStatus(string stdout, string expected)
    {
        using var document = JsonDocument.Parse(stdout);
        Assert.Equal(expected, document.RootElement.GetProperty("status").GetString());
    }

    private static string LockPath(string projectPath) => Path.Combine(projectPath, ".amm-author.lock");

    private static string[] WithProject(string projectPath, params string[] tail) =>
        ["--project", projectPath, "--json", "--quiet", .. tail];

    private (string? SourceToken, string Stdin) PreparePayload(PayloadSource source, object? payload)
    {
        if (payload is null)
            return (null, string.Empty);

        var json = CatalogWorkflowTests.CatalogFixture.Serialize(payload);
        if (source == PayloadSource.Stdin)
            return ("-", json);

        var file = Path.Combine(_root, "payload-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(file, json);
        return (file, string.Empty);
    }

    private static string SlotToken(LifecycleSlot slot) => slot switch
    {
        LifecycleSlot.PreInstall => "pre-install",
        LifecycleSlot.PostInstall => "post-install",
        LifecycleSlot.PostUninstall => "post-uninstall",
        _ => throw new ArgumentOutOfRangeException(nameof(slot), slot, null)
    };

    private static void AssertSavedIndexMatches(
        PluginRepoIndex expected,
        PluginRepoIndex actual,
        DateTime startedUtc,
        DateTime finishedUtc)
    {
        Assert.InRange(actual.GeneratedAt, startedUtc.AddSeconds(-1), finishedUtc.AddSeconds(1));
        CatalogWorkflowTests.CatalogFixture.AssertJsonEquivalent(
            CatalogWorkflowTests.CatalogFixture.WithGeneratedAt(expected, actual.GeneratedAt),
            actual);
    }

    private static void AssertSuccessOutcome(string stdout)
    {
        Assert.False(string.IsNullOrWhiteSpace(stdout));
        using var document = JsonDocument.Parse(stdout);
        Assert.Equal(JsonValueKind.Object, document.RootElement.ValueKind);
        Assert.True(document.RootElement.TryGetProperty("status", out _));
        Assert.False(document.RootElement.TryGetProperty("errorKind", out _));
    }

    private static void AssertErrorOutcome(string stderr, WorkflowErrorKind expectedKind)
    {
        Assert.False(string.IsNullOrWhiteSpace(stderr));
        using var document = JsonDocument.Parse(stderr);
        Assert.Equal(JsonValueKind.Object, document.RootElement.ValueKind);
        Assert.Equal(ToCamelCase(expectedKind), document.RootElement.GetProperty("errorKind").GetString());
    }

    private static string ToCamelCase(WorkflowErrorKind value)
    {
        var text = value.ToString();
        return char.ToLowerInvariant(text[0]) + text[1..];
    }

    private static void AssertNoLock(string projectPath) => Assert.False(File.Exists(LockPath(projectPath)));

    private async Task<CliRunResult> InvokeAsync(string _, string stdin, string[] args)
    {
        using var stdinReader = new StringReader(stdin);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var console = new TestCliConsole(stdinReader, stdout, stderr);
        using var services = CliServices.Create(new CliServiceOverrides(
            Console: console,
            Logger: TestLogger.Create(),
            AuthorConfigDirectory: Path.Combine(_root, "author-config"),
            LogDirectory: Path.Combine(_root, "logs")));

        var exitCode = await Program.RunAsync(args, services);
        return new CliRunResult(exitCode, stdout.ToString(), stderr.ToString());
    }

    private sealed class TestCliConsole : ICliConsole
    {
        public TestCliConsole(TextReader input, TextWriter output, TextWriter error)
        {
            In = input ?? throw new ArgumentNullException(nameof(input));
            Out = output ?? throw new ArgumentNullException(nameof(output));
            Error = error ?? throw new ArgumentNullException(nameof(error));
        }

        public TextReader In { get; }
        public TextWriter Out { get; }
        public TextWriter Error { get; }
        public bool IsInputRedirected => true;

        public void WriteStatus(string message)
        {
            ArgumentNullException.ThrowIfNull(message);
            Error.WriteLine(message);
            Error.Flush();
        }
    }

    public enum PayloadSource
    {
        File,
        Stdin
    }

    public sealed record InputCommandCase(
        string Name,
        PayloadSource PayloadSource,
        Func<PluginRepoIndex> CreateInitialIndex,
        object Payload,
        Func<string, string, string[]> BuildArgs,
        Func<PluginRepoIndex, PluginRepoIndex> BuildExpected)
    {
        public override string ToString() => Name;
    }

    public sealed record MutationCommandCase(
        string Name,
        Func<PluginRepoIndex> CreateInitialIndex,
        object? Payload,
        Func<string, string?, string[]> BuildArgs,
        Func<PluginRepoIndex, PluginRepoIndex> BuildExpected)
    {
        public override string ToString() => Name;
    }

    public sealed record DryRunCommandCase(
        string Name,
        Func<PluginRepoIndex> CreateInitialIndex,
        object? Payload,
        Func<string, string?, string[]> BuildArgs)
    {
        public override string ToString() => Name;
    }

    private sealed record CliRunResult(int ExitCode, string Stdout, string Stderr)
    {
        public string AllOutput => Stdout + Stderr;
    }
}
