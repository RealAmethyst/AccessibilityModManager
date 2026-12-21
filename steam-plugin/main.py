"""Runs the installed Accessibility Mod Manager's headless commands for the Steam panel.

Each command prints JSON lines: progress lines, then one result line. Progress is forwarded to
the frontend as `progress` events; the result is returned from the callable. All install work,
checks and refusals happen in the manager itself.
"""

import asyncio
import json
import os

import decky

# The manager's headless output version this plugin understands.
PROTOCOL = 1
PENDING_FILE = "pending-launch-options.json"
LINE_LIMIT = 16 * 1024 * 1024


def manager_path() -> str:
    # The manager installs itself under XDG_DATA_HOME, or ~/.local/share when that is unset.
    data_home = os.environ.get("XDG_DATA_HOME") or os.path.join(decky.HOME, ".local", "share")
    return os.path.join(data_home, "AccessibilityModManager", "linux-x64", "AccessibilityModManager.LinuxApp")


def manager_environment() -> dict[str, str]:
    env = dict(os.environ)
    # Decky's bundled Python sets LD_LIBRARY_PATH to its own libraries; the manager must load the
    # system's. PyInstaller keeps the original value in LD_LIBRARY_PATH_ORIG.
    original = env.pop("LD_LIBRARY_PATH_ORIG", None)
    if original:
        env["LD_LIBRARY_PATH"] = original
    else:
        env.pop("LD_LIBRARY_PATH", None)
    # Decky starts plugins from a system service, outside the user's login session. The manager
    # reads the Patreon sign-in from the desktop keyring over the user's session bus, which the
    # login session serves at $XDG_RUNTIME_DIR/bus, in the runtime folder logind makes per user.
    if "DBUS_SESSION_BUS_ADDRESS" not in env:
        runtime = env.get("XDG_RUNTIME_DIR") or f"/run/user/{os.getuid()}"
        try:
            owned = os.stat(runtime).st_uid == os.getuid()
        except OSError:
            owned = False
        bus = os.path.join(runtime, "bus")
        if owned and os.path.exists(bus):
            env["XDG_RUNTIME_DIR"] = runtime
            env["DBUS_SESSION_BUS_ADDRESS"] = "unix:path=" + bus
    # For the same reason there is no display. Windows installers the manager runs under Proton,
    # such as the .NET Desktop Runtime's, create a window even when quiet and fail without one.
    if "DISPLAY" not in env:
        env.update(steam_display())
    return env


def steam_display() -> dict[str, str]:
    """The X display of the running Steam client, which is the one of the current session."""
    try:
        with open(os.path.join(decky.HOME, ".steam", "steam.pid"), encoding="ascii") as file:
            process = f"/proc/{int(file.read())}"
        with open(process + "/environ", "rb") as file:
            steam = dict(item.split(b"=", 1) for item in file.read().split(b"\0") if b"=" in item)
    except (OSError, ValueError):
        return {}
    display = os.fsdecode(steam.get(b"DISPLAY", b""))
    if not display:
        return {}
    found = {"DISPLAY": display}
    # Steam can run in a container, where this file has a path that exists only inside it.
    authority = os.fsdecode(steam.get(b"XAUTHORITY", b""))
    if authority and os.access(process + "/root" + authority, os.R_OK):
        found["XAUTHORITY"] = process + "/root" + authority
    return found


def same_mod(a: dict, b: dict) -> bool:
    return a.get("pluginId") == b.get("pluginId") and a.get("gameId") == b.get("gameId")


class Plugin:
    def __init__(self):
        self.lock = asyncio.Lock()

    async def _run_manager(self, *args: str) -> dict:
        executable = manager_path()
        if not os.access(executable, os.X_OK):
            return {"ok": False, "errorCode": "managerMissing"}
        async with self.lock:
            process = await asyncio.create_subprocess_exec(
                executable, "--headless", *args,
                stdin=asyncio.subprocess.DEVNULL, stdout=asyncio.subprocess.PIPE,
                stderr=asyncio.subprocess.PIPE, env=manager_environment(),
                # The catalog listing is one line, far longer than asyncio's 64 KiB default.
                limit=LINE_LIMIT)
            stderr_task = asyncio.create_task(process.stderr.read())
            result = None
            try:
                assert process.stdout is not None
                async for raw in process.stdout:
                    try:
                        line = json.loads(raw)
                    except json.JSONDecodeError:
                        line = None
                    if not isinstance(line, dict):
                        decky.logger.warning("Manager wrote a line that is not a JSON object: %r", raw[:200])
                    elif line.get("type") == "progress":
                        await decky.emit("progress", str(line.get("text", "")))
                    elif line.get("type") == "open-url":
                        await decky.emit("open_url", str(line.get("url", "")))
                    elif line.get("type") == "result":
                        result = line
            finally:
                # A failure while reading must not leave the manager blocked on a full pipe.
                if process.returncode is None and result is None:
                    try:
                        await asyncio.wait_for(process.wait(), timeout=5)
                    except asyncio.TimeoutError:
                        process.kill()
                await process.wait()
            stderr = await stderr_task
        if stderr:
            decky.logger.warning("Manager %s wrote to stderr: %s", args[0], stderr.decode(errors="replace")[:2000])
        if result is None:
            decky.logger.error("Manager %s exited with %s and no result", args[0], process.returncode)
            return {"ok": False, "errorCode": "noResult"}
        if result.get("protocol") != PROTOCOL:
            decky.logger.error("Manager protocol %s, plugin understands %s", result.get("protocol"), PROTOCOL)
            return {"ok": False, "errorCode": "protocol"}
        return result

    async def list_mods(self) -> dict:
        return await self._run_manager("list-mods")

    async def install(self, plugin_id: str, game_id: str, version: str, steam_account: str | None,
                      launch_options: str | None, accept_dependencies: bool) -> dict:
        return await self._change("install", plugin_id, game_id, version, steam_account, launch_options,
                                accept_dependencies)

    async def update(self, plugin_id: str, game_id: str, version: str, steam_account: str | None,
                     launch_options: str | None, accept_dependencies: bool) -> dict:
        return await self._change("update", plugin_id, game_id, version, steam_account, launch_options,
                                accept_dependencies)

    async def _change(self, command: str, plugin_id: str, game_id: str, version: str, steam_account: str | None,
                    launch_options: str | None, accept_dependencies: bool) -> dict:
        args = [command, "--plugin", plugin_id, "--game", game_id, "--version", version]
        if steam_account:
            args += ["--steam-account", steam_account]
        if launch_options is not None:
            args += ["--launch-options", launch_options]
        if accept_dependencies:
            args.append("--accept-dependencies")
        return await self._run_manager(*args)

    async def uninstall(self, plugin_id: str, game_id: str, steam_account: str | None,
                        launch_options: str | None) -> dict:
        args = ["uninstall", "--plugin", plugin_id, "--game", game_id]
        if steam_account:
            args += ["--steam-account", steam_account]
        if launch_options is not None:
            args += ["--launch-options", launch_options]
        return await self._run_manager(*args)

    async def sync_launch_options(self, plugin_id: str, game_id: str, launch_options: str, after: str,
                                  app_id: str) -> dict:
        return await self._run_manager("sync-launch-options", "--plugin", plugin_id, "--game", game_id,
                                       "--launch-options", launch_options, "--after", after, "--app", app_id)

    async def list_sources(self) -> dict:
        return await self._run_manager("list-sources")

    async def preview_source(self, url: str) -> dict:
        return await self._run_manager("preview-source", "--url", url)

    async def add_source(self, url: str, plugin_id: str) -> dict:
        # The developer id the player confirmed; the manager refuses if the source changed since.
        return await self._run_manager("add-source", "--url", url, "--plugin", plugin_id)

    async def remove_source(self, plugin_id: str) -> dict:
        return await self._run_manager("remove-source", "--plugin", plugin_id)

    async def set_channel(self, channel: str) -> dict:
        return await self._run_manager("set-channel", "--channel", channel)

    async def patreon(self, action: str) -> dict:
        if action not in ("status", "sign-in", "sign-out", "refresh"):
            return {"ok": False, "errorCode": "unknown"}
        return await self._run_manager("patreon-" + action)

    # Installs and updates whose Steam launch options are not yet confirmed as applied. Each is
    # recorded before the manager starts, so a hand-off interrupted at any point is finished the
    # next time Steam starts or the panel opens. Each call reads and writes the file without
    # awaiting, so on the backend's event loop additions and removals cannot interleave.
    async def pending_launch_options(self) -> list:
        return self._read_pending() or []

    async def add_pending_launch_options(self, item: dict) -> None:
        pending = self._read_pending()
        if pending is not None:
            self._write_pending([p for p in pending if not same_mod(p, item)] + [item])

    async def remove_pending_launch_options(self, plugin_id: str, game_id: str) -> None:
        key = {"pluginId": plugin_id, "gameId": game_id}
        pending = self._read_pending()
        if pending is not None:
            self._write_pending([p for p in pending if not same_mod(p, key)])

    def _read_pending(self) -> list | None:
        """The pending records, or None when the file cannot be read, so it is never overwritten."""
        try:
            with open(os.path.join(decky.DECKY_PLUGIN_SETTINGS_DIR, PENDING_FILE), encoding="utf-8") as file:
                pending = json.load(file)
        except FileNotFoundError:
            return []
        except (OSError, json.JSONDecodeError):
            decky.logger.exception("Could not read pending launch options; leaving the file as it is")
            return None
        return [p for p in pending if isinstance(p, dict)] if isinstance(pending, list) else None

    def _write_pending(self, pending: list) -> None:
        os.makedirs(decky.DECKY_PLUGIN_SETTINGS_DIR, exist_ok=True)
        path = os.path.join(decky.DECKY_PLUGIN_SETTINGS_DIR, PENDING_FILE)
        temporary = path + ".tmp"
        with open(temporary, "w", encoding="utf-8") as file:
            json.dump(pending, file)
        os.replace(temporary, path)

    async def _main(self):
        decky.logger.info("Accessibility Mod Manager panel started; manager at %s", manager_path())

    async def _unload(self):
        pass
