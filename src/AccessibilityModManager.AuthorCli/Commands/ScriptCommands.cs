using System.CommandLine;
using AccessibilityModManager.AuthorCli.Console;
using AccessibilityModManager.AuthorTool.Services;
using AccessibilityModManager.Authoring.Workflows;
using AccessibilityModManager.Core.Models;
using Microsoft.Extensions.DependencyInjection;

namespace AccessibilityModManager.AuthorCli.Commands;

public static class ScriptCommands
{
    public static Command Create(IServiceProvider services)
    {
        ArgumentNullException.ThrowIfNull(services);

        var outcomeWriter = services.GetRequiredService<OutcomeWriter>();
        var console = services.GetRequiredService<ICliConsole>();
        var projectContext = services.GetRequiredService<AuthorProjectContext>();
        var indexFiles = services.GetRequiredService<IndexFileService>();
        var jsonPayloads = services.GetRequiredService<JsonPayloadService>();
        var catalogWorkflow = services.GetRequiredService<CatalogWorkflow>();

        var script = new Command("script", "Read or update default lifecycle scripts on a game.");

        var show = new Command("show", "Show one lifecycle script slot.");
        var showGameIdArgument = new Argument<string>("game-id")
        {
            Description = "Game id."
        };
        var showSlotArgument = new Argument<string>("slot")
        {
            Description = "Lifecycle slot: pre-install, post-install, or post-uninstall."
        };
        show.Arguments.Add(showGameIdArgument);
        show.Arguments.Add(showSlotArgument);
        show.SetAction(async (parseResult, cancellationToken) =>
        {
            var resolved = await CatalogCommandSupport.ResolveProjectAsync(projectContext, parseResult, cancellationToken);
            var game = CatalogCommandSupport.FindGame(resolved.Index, parseResult.GetValue(showGameIdArgument)!);
            var slot = CatalogCommandSupport.ParseSlot(parseResult.GetValue(showSlotArgument)!);
            var selectedScript = GetSlot(game, slot);

            var result = CatalogCommandSupport.Success(
                "scriptShown",
                new
                {
                    projectPath = resolved.ProjectPath,
                    pluginId = resolved.Index.PluginId,
                    gameId = game.GameId,
                    slot = ToToken(slot),
                    script = selectedScript
                },
                selectedScript is null
                    ? $"Game '{game.GameId}' has no {ToToken(slot)} script."
                    : $"Loaded the {ToToken(slot)} script for '{game.GameId}'.");

            return CatalogCommandSupport.Complete(outcomeWriter, parseResult, result);
        });

        var set = new Command("set", "Replace one lifecycle script slot from a camelCase JSON document.");
        var setGameIdArgument = new Argument<string>("game-id")
        {
            Description = "Game id."
        };
        var setSlotArgument = new Argument<string>("slot")
        {
            Description = "Lifecycle slot: pre-install, post-install, or post-uninstall."
        };
        var inputOption = new Option<string>(CatalogCommandSupport.InputOptionName)
        {
            Description = "Path to a camelCase JSON file, or - for standard input."
        };
        set.Arguments.Add(setGameIdArgument);
        set.Arguments.Add(setSlotArgument);
        set.Options.Add(inputOption);
        set.SetAction(async (parseResult, cancellationToken) =>
        {
            var inputSource = parseResult.GetValue(inputOption);
            if (string.IsNullOrWhiteSpace(inputSource))
            {
                throw CatalogCommandSupport.Usage(
                    "script set requires --input <file-or-dash>.");
            }

            var gameId = parseResult.GetValue(setGameIdArgument)!;
            var slot = CatalogCommandSupport.ParseSlot(parseResult.GetValue(setSlotArgument)!);
            var scriptModel = await CatalogCommandSupport.ReadInputModelAsync<LifecycleScript>(
                jsonPayloads,
                console,
                inputSource,
                cancellationToken);

            var result = await CatalogCommandSupport.SaveMutationAsync(
                parseResult,
                projectContext,
                indexFiles,
                index => catalogWorkflow.SetLifecycleScript(index, gameId, slot, scriptModel),
                "scriptSet",
                $"Saved the {ToToken(slot)} script for '{gameId}'.",
                $"Dry run: would save the {ToToken(slot)} script for '{gameId}'.",
                cancellationToken);

            return CatalogCommandSupport.Complete(outcomeWriter, parseResult, result);
        });

        var clear = new Command("clear", "Remove one lifecycle script slot.");
        var clearGameIdArgument = new Argument<string>("game-id")
        {
            Description = "Game id."
        };
        var clearSlotArgument = new Argument<string>("slot")
        {
            Description = "Lifecycle slot: pre-install, post-install, or post-uninstall."
        };
        clear.Arguments.Add(clearGameIdArgument);
        clear.Arguments.Add(clearSlotArgument);
        clear.SetAction(async (parseResult, cancellationToken) =>
        {
            var gameId = parseResult.GetValue(clearGameIdArgument)!;
            var slot = CatalogCommandSupport.ParseSlot(parseResult.GetValue(clearSlotArgument)!);

            var result = await CatalogCommandSupport.SaveMutationAsync(
                parseResult,
                projectContext,
                indexFiles,
                index => catalogWorkflow.ClearLifecycleScript(index, gameId, slot),
                "scriptCleared",
                $"Cleared the {ToToken(slot)} script for '{gameId}'.",
                $"Dry run: would clear the {ToToken(slot)} script for '{gameId}'.",
                cancellationToken);

            return CatalogCommandSupport.Complete(outcomeWriter, parseResult, result);
        });

        script.Subcommands.Add(show);
        script.Subcommands.Add(set);
        script.Subcommands.Add(clear);
        script.Subcommands.Add(CreateCheckCommand(services));
        return script;
    }

    private static Command CreateCheckCommand(IServiceProvider services)
    {
        var outcomeWriter = services.GetRequiredService<OutcomeWriter>();
        var projectContext = services.GetRequiredService<AuthorProjectContext>();
        var indexFiles = services.GetRequiredService<IndexFileService>();
        var catalogWorkflow = services.GetRequiredService<CatalogWorkflow>();
        var hashes = services.GetRequiredService<Sha256HashService>();

        var check = new Command(
            "check",
            "Read or change the Linux checks of a game's pre-install script. When the Linux manager installs the Windows package under Proton, it performs these checks instead of running the script.");

        var list = new Command("list", "List the Linux checks of the pre-install script in order. script check remove takes their number, counting from 1.");
        var listGameIdArgument = GameIdArgument();
        list.Arguments.Add(listGameIdArgument);
        list.SetAction(async (parseResult, cancellationToken) =>
        {
            var resolved = await CatalogCommandSupport.ResolveProjectAsync(projectContext, parseResult, cancellationToken);
            var game = CatalogCommandSupport.FindGame(resolved.Index, parseResult.GetValue(listGameIdArgument)!);
            var preInstall = game.DefaultPreInstall
                ?? throw CatalogCommandSupport.Validation($"Game '{game.GameId}' has no pre-install script.");
            var checks = preInstall.LinuxChecks ?? [];

            var result = CatalogCommandSupport.Success(
                "scriptChecksListed",
                new
                {
                    projectPath = resolved.ProjectPath,
                    pluginId = resolved.Index.PluginId,
                    gameId = game.GameId,
                    checks
                },
                checks.Count switch
                {
                    0 => $"The pre-install script for '{game.GameId}' has no Linux checks.",
                    1 => $"The pre-install script for '{game.GameId}' has 1 Linux check.",
                    _ => $"The pre-install script for '{game.GameId}' has {checks.Count} Linux checks."
                });

            return CatalogCommandSupport.Complete(outcomeWriter, parseResult, result);
        });

        var add = new Command("add", "Add a Linux check to the end of the pre-install script's checks.");
        var addGameIdArgument = GameIdArgument();
        var kindOption = new Option<string>("--kind")
        {
            Description = "required-file: the file must exist and match one of the digests. absent-or-matches: the file may be missing; otherwise it must match one of the digests. With no digest it must be missing.",
            Required = true
        };
        var pathOption = new Option<string>("--path")
        {
            Description = "File path below the game folder, with forward slashes.",
            Required = true
        };
        var messageOption = new Option<string>("--message")
        {
            Description = "Shown to the player when the check fails. Say what to do about it. At most 500 characters.",
            Required = true
        };
        var sha256Option = new Option<string[]>("--sha256")
        {
            Description = "Accepted SHA-256 digest as 64 hexadecimal characters; repeat for each accepted version of the file.",
            AllowMultipleArgumentsPerToken = false
        };
        var hashFileOption = new Option<string[]>("--hash-file")
        {
            Description = "Local file whose SHA-256 is computed and accepted, such as your copy of the game program; repeat for each file. Only the digest is saved; the file is not uploaded or copied.",
            AllowMultipleArgumentsPerToken = false
        };
        add.Arguments.Add(addGameIdArgument);
        add.Options.Add(kindOption);
        add.Options.Add(pathOption);
        add.Options.Add(messageOption);
        add.Options.Add(sha256Option);
        add.Options.Add(hashFileOption);
        add.SetAction(async (parseResult, cancellationToken) =>
        {
            var gameId = parseResult.GetValue(addGameIdArgument)!;
            var type = ParseKind(parseResult.GetValue(kindOption)!);
            var digests = (parseResult.GetValue(sha256Option) ?? [])
                .Select(value => value.Trim().ToLowerInvariant())
                .ToList();
            foreach (var file in parseResult.GetValue(hashFileOption) ?? [])
            {
                var path = Path.GetFullPath(file);
                if (!File.Exists(path))
                    throw CatalogCommandSupport.Validation($"File not found: {path}");
                digests.Add(await hashes.ComputeAsync(path, cancellationToken));
            }

            var installCheck = new InstallCheck
            {
                Type = type,
                Path = parseResult.GetValue(pathOption)!,
                Sha256 = digests,
                Message = parseResult.GetValue(messageOption)!
            };

            var result = await CatalogCommandSupport.SaveMutationAsync(
                parseResult,
                projectContext,
                indexFiles,
                index => catalogWorkflow.AddLinuxCheck(index, gameId, installCheck),
                "scriptCheckAdded",
                $"Added a Linux check for {installCheck.Path} to the pre-install script for '{gameId}'.",
                $"Dry run: would add a Linux check for {installCheck.Path} to the pre-install script for '{gameId}'.",
                cancellationToken);

            return CatalogCommandSupport.Complete(outcomeWriter, parseResult, result);
        });

        var remove = new Command("remove", "Remove one Linux check from the pre-install script by its number.");
        var removeGameIdArgument = GameIdArgument();
        var numberArgument = new Argument<int>("number")
        {
            Description = "Check number, as shown by script check list."
        };
        remove.Arguments.Add(removeGameIdArgument);
        remove.Arguments.Add(numberArgument);
        remove.SetAction(async (parseResult, cancellationToken) =>
        {
            var gameId = parseResult.GetValue(removeGameIdArgument)!;
            var number = parseResult.GetValue(numberArgument);

            var result = await CatalogCommandSupport.SaveMutationAsync(
                parseResult,
                projectContext,
                indexFiles,
                index => catalogWorkflow.RemoveLinuxCheck(index, gameId, number),
                "scriptCheckRemoved",
                $"Removed Linux check {number} from the pre-install script for '{gameId}'.",
                $"Dry run: would remove Linux check {number} from the pre-install script for '{gameId}'.",
                cancellationToken);

            return CatalogCommandSupport.Complete(outcomeWriter, parseResult, result);
        });

        check.Subcommands.Add(list);
        check.Subcommands.Add(add);
        check.Subcommands.Add(remove);
        return check;
    }

    private static Argument<string> GameIdArgument() => new("game-id") { Description = "Game id." };

    private static string ParseKind(string token) =>
        token switch
        {
            "required-file" => "requiredFile",
            "absent-or-matches" => "absentOrMatches",
            _ => throw CatalogCommandSupport.Usage(
                $"Unknown check kind '{token}'. Use required-file or absent-or-matches.")
        };

    private static LifecycleScript? GetSlot(GameDefinition game, LifecycleSlot slot) =>
        slot switch
        {
            LifecycleSlot.PreInstall => game.DefaultPreInstall,
            LifecycleSlot.PostInstall => game.DefaultPostInstall,
            LifecycleSlot.PostUninstall => game.DefaultPostUninstall,
            _ => throw new ArgumentOutOfRangeException(nameof(slot), slot, null)
        };

    private static string ToToken(LifecycleSlot slot) =>
        slot switch
        {
            LifecycleSlot.PreInstall => "pre-install",
            LifecycleSlot.PostInstall => "post-install",
            LifecycleSlot.PostUninstall => "post-uninstall",
            _ => throw new ArgumentOutOfRangeException(nameof(slot), slot, null)
        };
}
