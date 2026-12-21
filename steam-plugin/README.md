# Accessibility Mod Manager for Steam

A Decky Loader plugin for Steam's Big Picture mode and the Steam Deck's Game Mode. Its Quick Access Menu panel opens a full page with four tabs:

- **Installed:** installed mods, with update and uninstall.
- **Available:** the rest of the catalog, with install.
- **Sources:** the source directory and the user's own sources.
- **Settings:** the default channel and the Patreon sign-in.

All work goes through the Linux Accessibility Mod Manager, which must be installed on the same machine. Setup steps for users are in the repository's main README, under "Use it from Steam on Linux".

## How it works

- The Python backend (`main.py`) runs the installed manager's headless commands (`AccessibilityModManager.LinuxApp --headless ...`, implemented in `src/AccessibilityModManager.LinuxApp/HeadlessCommand.cs`) as the signed-in user, and passes their JSON results to the page.
  - All downloads, SHA-256 checks and install steps happen in the manager.
  - The backend clears the library path that Decky's bundled Python sets.
  - It also gives the manager the user's session bus, so Patreon works while the desktop keyring is unlocked.
  - It also gives the manager the Steam client's display, because Windows installers run under Proton (such as .NET's) need one even when quiet.
- Mods that run through Proton keep their setup in the game's Steam launch options.
  - For an install, update or uninstall, the page reads those options from Steam and gives them to the manager.
  - The backend records a pending hand-off before the manager starts.
  - When the manager is done, the page asks it (`sync-launch-options`) for the value Steam should hold, and applies it through Steam's own app settings.
  - The record is dropped once Steam reports the value back. A hand-off that could not finish is retried when Steam next starts or the page opens.
- Patreon sign-in: the manager writes an `open-url` line, and the page opens that address in Steam's own browser. Patreon then redirects to the manager's listener on this computer.
- All wording is in `src/strings.ts`. Messages from the manager are shown as the manager wrote them.

## Changing the headless protocol

The manager's headless output carries `protocol`, and `main.py` refuses any other value with a message asking for matching versions.

- **Adding a field or command:** the protocol stays the same.
- **Renaming, removing or changing the meaning of a field or command:** raise `HeadlessCommand.ProtocolVersion` and `PROTOCOL` in `main.py` together.

## Build

Run `./build.sh`. It needs Node.js with `npx`, and builds in `~/.cache/accessibility-mod-manager-steam-build`, or in `PLUGIN_BUILD_DIR` when that is set. Dependencies need a filesystem with symlinks, which network shares often lack. The build leaves two things in that folder:

- **`out/accessibility-mod-manager`:** the plugin folder Decky loads.
- **`out/accessibility-mod-manager-steam.zip`:** the file users install.

`installer/linux/build-linux.sh` runs this script and copies the ZIP into `dist/` for each release.

## Install a development build

Decky Loader's plugin folder belongs to root:

```bash
sudo cp -r ~/.cache/accessibility-mod-manager-steam-build/out/accessibility-mod-manager ~/homebrew/plugins/
sudo systemctl restart plugin_loader
```

## License

This plugin started from the Decky plugin template. The template's BSD 3-Clause license is in `LICENSE` and must stay with the plugin.
