# Lifecycle scripts

## When to use a script

Most mods only need file-copy actions and dependencies. A script is useful when setup requires a configuration change, registration, migration, or cleanup that ordinary file actions cannot express.

Scripts run code on the user's machine. Explain their actual behavior precisely. The manager shows the executable, what it does, why it is required, what it modifies, and whether it needs administrator rights before asking the user to consent.

## Lifecycle slots

- `pre-install`: setup before the package's normal installation actions.
- `post-install`: setup after the files are installed.
- `post-uninstall`: cleanup after uninstalling.

Each game has one default script per slot. The builder copies the chosen defaults into that release's manifest. Editing the defaults later does not change an already-published ZIP.

## Script fields

- `executable`: path inside the package, such as `files/scripts/setup.ps1`. Supported extensions are `.exe`, `.ps1`, `.cmd`, and `.bat`.
- `what`: the action the script performs.
- `why`: why normal installation is insufficient.
- `modifies`: the files, settings, registrations, or other state it changes.
- `needsAdmin`: requests elevation when required; avoid requesting it for ordinary game-file operations.
- `failureFatal`: whether a script failure aborts the operation. Fatal installation failures enter the manager's rollback path.
- `runOnUpdate`: whether the script should also run for a mod update.
- `installToGameFolder`: copy the script into the game folder so it remains available when needed later.
- `runFromGameFolder`: run with the game folder as the working directory.
- `linuxChecks`: pre-install only. The script's checks written as data, so the Linux manager can install the Windows package under Proton. See [Linux checks](#linux-checks).

Do not assume file rollback reverses arbitrary registry or external changes made by your script. Make setup repeatable, implement the appropriate cleanup, and test failure recovery.

## Configure and bundle a script

Copy and edit `docs/examples/script.json`, and place the actual executable under your package source folder, omitting the manifest’s `files/` prefix. For `files/scripts/setup.ps1`, that is `mod-files/scripts/setup.ps1`.

```sh
amm-author script set example-game post-install --input ./script.json --project ./catalog
amm-author script show example-game post-install --project ./catalog
amm-author package build --source ./mod-files --game example-game --version 1.0.0 --output ./packages/example-game-1.0.0.zip --project ./catalog
```

The builder checks that each declared executable exists and puts it at the path the manifest declares. Missing files, unsupported extensions, unsafe paths, and absent explanations prevent publication. The CLI builds and inspects scripts; it does not execute them as an authoring test.

Remove a default with `script clear example-game post-install --project ./catalog` and rebuild affected packages. A script-only package is allowed when it satisfies the manager's validation.

## Linux checks

When the Linux manager installs a Windows package under Proton, it does not run Windows lifecycle scripts, and it refuses a package whose pre-install script has no Linux checks. Many pre-install scripts change nothing: they only check the game version or look for another mod's loader. Such a script can declare the same checks in `linuxChecks`. Windows still runs the script. The Linux manager performs the checks instead, and stops with the check's message when one fails.

Each check has these fields:

- `type`: `requiredFile` or `absentOrMatches`.
  - `requiredFile`: the file must exist and match one of the listed digests.
  - `absentOrMatches`: the file may be missing; otherwise it must match one of the listed digests or belong to the installed version of this mod. With no digest, the file must be missing.
- `path`: the file below the game folder, with forward slashes, such as `bin/Game.exe`. Letter case is ignored, as on Windows.
- `sha256`: the accepted SHA-256 digests, each 64 hexadecimal characters. List one for each accepted version of the file.
- `message`: shown to the player when the check fails, at most 500 characters. Say what to do, such as which game version to install.

Rules:

- Declare checks only for a script that changes nothing the mod needs, and list everything it checks. The Linux manager already requires a closed game and installs the .NET runtime the package asks for, so those need no check.
- A script with `needsAdmin` cannot declare checks.
- A script declares 1 to 64 checks. With none, leave `linuxChecks` out.
- On an update, the checks run only when the script has `runOnUpdate`, as the script does on Windows.

The CLI refuses a script that breaks these rules when it is saved. Add and remove checks one at a time with `script check`:

```sh
amm-author script check add example-game --kind required-file --path bin/Game.exe --hash-file ./game-copy/bin/Game.exe --message "This mod needs game version 1.2. Update the game, then install again." --project ./catalog
amm-author script check add example-game --kind absent-or-matches --path bin/dxgi.dll --message "Another mod loader is installed. Remove it, then install again." --project ./catalog
amm-author script check list example-game --project ./catalog
amm-author script check remove example-game 2 --project ./catalog
```

`--kind` is `required-file` or `absent-or-matches`. `--sha256 DIGEST` adds a digest you already have. `--hash-file FILE` computes the digest of a file on your own computer, such as your copy of the game program; only the digest is saved, and the file is never uploaded or copied. Both options may be repeated and combined. Checks are numbered from 1 in the order `script check list` shows them. Removing the last check leaves the script without `linuxChecks`. The pre-install script must exist first; set it with `script set`.

As with other script fields, rebuild the package after changing checks: a published ZIP keeps the checks it was built with.

## Testing

Test first installation, update, uninstall, refusal of the script consent prompt, and a controlled script failure. Check the actual changes against `what`, `why`, and `modifies`. Test the intended platform: Windows scripts cannot be assumed to work under Proton or native Linux. When the script declares Linux checks, test each check under Proton: once with a game that passes and once with one that fails, to confirm its message.
