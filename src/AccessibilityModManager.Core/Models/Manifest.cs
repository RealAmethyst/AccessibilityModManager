using System.Text.Json.Serialization;

namespace AccessibilityModManager.Core.Models;

/// <summary>
/// The manifest.json inside a mod package ZIP. Drives the entire install process.
/// </summary>
public sealed class Manifest
{
    /// <summary>
    /// The folder inside the ZIP that install-action sources are relative to.
    ///
    /// <para>A <c>copyFolder</c> whose <c>sourceDir</c> is <c>BepInEx</c> reads
    /// <c>files/BepInEx/</c> out of the archive — the engine extracts the whole ZIP and then hands
    /// the executor <c>&lt;extracted&gt;/files</c> as the package root, so the prefix never appears
    /// in a manifest.</para>
    ///
    /// <para><b>Lifecycle scripts are the exception</b> and are relative to the ZIP ROOT, because
    /// they are validated and run against the staging directory rather than the files folder. The
    /// split is not obvious, which is exactly why it is written down here and referenced from both
    /// sides instead of being spelled <c>"files"</c> in each of them.</para>
    /// </summary>
    public const string PackageFilesFolder = "files";

    public required string GameId { get; init; }
    public required string PluginId { get; init; }
    public required string ModVersion { get; init; }
    /// <summary>Must match the selected release target. Absent in older packages means Windows.</summary>
    public string? TargetPlatform { get; init; }
    /// <summary>Steam launch setup for a Proton package. Paths are relative to the game folder.</summary>
    public ProtonLaunchConfig? ProtonLaunch { get; init; }
    public XivLauncherConfig? XivLauncher { get; init; }
    public List<InstallAction> InstallActions { get; init; } = [];
    public List<Dependency> Dependencies { get; init; } = [];
    public List<VerifyRule> Verify { get; init; } = [];

    /// <summary>
    /// Optional script run after backup is taken but before the file-copy install actions.
    /// If <see cref="LifecycleScript.FailureFatal"/> is true, a non-zero exit aborts the
    /// install and rolls back from the backup.
    /// </summary>
    public LifecycleScript? PreInstall { get; init; }

    /// <summary>
    /// Optional script run after install actions complete successfully. Same failure
    /// semantics as <see cref="PreInstall"/>.
    /// </summary>
    public LifecycleScript? PostInstall { get; init; }

    /// <summary>
    /// Optional script run during uninstall, before file removal and backup restore. Cached
    /// alongside the receipt at install time so it can run offline. Best-effort — failure
    /// logs but doesn't block the uninstall.
    /// </summary>
    public LifecycleScript? PostUninstall { get; init; }
}

/// <summary>Plugin payload installed under XIVLauncher user data, outside the Steam game folder.</summary>
public sealed class XivLauncherConfig
{
    public required string PluginAssembly { get; init; }
    public required string InternalName { get; init; }
    /// <summary>Stable Dalamud dev-plugin identity, retained across releases.</summary>
    public required string WorkingPluginId { get; init; }
    /// <summary>Optional package-relative Wine host modules for the plugin's speech library.</summary>
    public string? BridgeDirectory { get; init; }
}

public sealed class ProtonLaunchConfig
{
    public required string SteamAppId { get; init; }
    public required string GameDisplayName { get; init; }
    /// <summary>
    /// The game's program, game-relative. When omitted, the Linux manager uses the program it
    /// detects for the Steam game, as for Windows releases; managers before 2.0.24 refuse that.
    /// </summary>
    public string? GameExecutable { get; init; }
    /// <summary>"replaceExecutable" is the legacy Reloaded II behavior; "direct" keeps Steam's game command intact.</summary>
    public string LaunchMode { get; init; } = "replaceExecutable";
    public string? LauncherPath { get; init; }
    /// <summary>Optional game-relative directory containing Prism's Wine host modules.</summary>
    public string? BridgeDirectory { get; init; }
    /// <summary>Wine DLL load rules such as "version=n,b" or "winhttp.dll=n,b".</summary>
    public List<string> WineDllOverrides { get; init; } = [];
    /// <summary>Optional game-relative proxy path for an override name; absent means a DLL beside the game executable.</summary>
    public Dictionary<string, string> WineDllProxyPaths { get; init; } = [];
    /// <summary>Use a matching loader already installed beside the game; never claim ownership of it.</summary>
    public bool UseInstalledWineDllProxy { get; init; }
    /// <summary>Use a matching proxy from a pinned, game-relative ZIP dependency in this manifest.</summary>
    public bool WineDllProxyFromDependency { get; init; }
    /// <summary>
    /// Windows Desktop Runtime installed in the game's prefix, for the architecture of
    /// <see cref="GameExecutable"/> (x64 or x86), because the runtime loads into the game process.
    /// </summary>
    public string? WindowsDesktopRuntimeVersion { get; init; }
    /// <summary>
    /// Official Windows Desktop Runtime installer SHA-512 for the game's architecture. Required
    /// except for legacy x64 9.0.20 packages.
    /// </summary>
    public string? WindowsDesktopRuntimeSha512 { get; init; }
    /// <summary>Relative loader root for a Reloaded II launcher managed inside this prefix.</summary>
    public string? ReloadedRoot { get; init; }
    public string? ReloadedModId { get; init; }
}

/// <summary>
/// A script the manager runs at one of the install/uninstall lifecycle points. Author-
/// supplied, arbitrary code — the manager warns the user before running. See
/// POST_INSTALL_SCRIPT_DESIGN.md.
/// </summary>
public sealed class LifecycleScript
{
    /// <summary>
    /// Path inside the wrapped ZIP to the executable. Must end in .exe, .ps1, .cmd, or
    /// .bat — the manager picks the runner by extension.
    /// </summary>
    public required string Executable { get; init; }

    /// <summary>
    /// True if the script needs admin rights. Manager surfaces a red "needs admin" warning
    /// and spawns the process via UAC.
    /// </summary>
    public bool NeedsAdmin { get; init; }

    /// <summary>
    /// If true, a non-zero exit aborts the install and triggers a rollback. If false, the
    /// manager logs the failure but keeps the install in place.
    /// </summary>
    public bool FailureFatal { get; init; } = true;

    public required string What { get; init; }
    public required string Why { get; init; }
    public required string Modifies { get; init; }

    /// <summary>
    /// Pre-install hook only: the same checks as this script, as data. Windows runs the script.
    /// When the Linux manager converts the release for Proton, it performs these checks instead
    /// and never runs the script. Declare them only for a script that changes nothing the mod
    /// needs, and list everything it checks. The manager already requires a closed game and
    /// installs the .NET runtime the package asks for.
    /// </summary>
    public List<InstallCheck>? LinuxChecks { get; init; }

    /// <summary>
    /// When true, the manifest builder also emits a copyFile install action so this script
    /// lands in the game folder root permanently. The script still runs from the temp staging
    /// folder during install — the installed copy is for users who want to re-run it later
    /// or for scripts that other game files reference relatively. Default false: scripts are
    /// transient install-time utilities and don't survive into the game folder.
    /// </summary>
    public bool InstallToGameFolder { get; init; }

    /// <summary>
    /// Pre/post-install hooks: when true, the script runs on every install AND every update
    /// of this mod. When false (default), it only runs on a true first install — the update
    /// path skips it. Post-uninstall is unaffected; it always runs on uninstall regardless
    /// of this flag.
    /// </summary>
    public bool RunOnUpdate { get; init; }

    /// <summary>
    /// When true, the manager copies the script to the game folder before running and points
    /// the process at that copy. Use this when the script reads files relative to its own
    /// location (e.g. <c>Assembly.GetExecutingAssembly().Location</c>) — passing
    /// <c>--gameFolder</c> as an arg or setting the working directory doesn't help in that
    /// case, the script's own folder has to be the game folder. After the script runs, the
    /// manager removes the copy unless <see cref="InstallToGameFolder"/> is also true.
    /// </summary>
    public bool RunFromGameFolder { get; init; }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(CopyFileAction), "copyFile")]
[JsonDerivedType(typeof(CopyFolderAction), "copyFolder")]
[JsonDerivedType(typeof(ReplaceFileAction), "replaceFile")]
public abstract class InstallAction;

public sealed class CopyFileAction : InstallAction
{
    public required string Source { get; init; }
    public required string Target { get; init; }
}

public sealed class CopyFolderAction : InstallAction
{
    public required string SourceDir { get; init; }
    public required string TargetDir { get; init; }
}

public sealed class ReplaceFileAction : InstallAction
{
    public required string Source { get; init; }
    public required string Target { get; init; }
    public bool Backup { get; init; } = true;
}

public sealed class Dependency
{
    public required string Id { get; init; }
    public required string Type { get; init; } // "system" or "framework"
    /// <summary>
    /// Explicit release targets for this dependency. Null preserves older catalogs: the
    /// Windows rule is also tried under Proton, where the Linux installer checks whether its
    /// file check and install action are usable. Native Linux requires an explicit entry.
    /// </summary>
    public List<string>? TargetPlatforms { get; init; }
    public string? MinVersion { get; init; }
    public DependencyCheck? Check { get; init; }
    public DependencyFix? Fix { get; init; }
    public bool Required { get; init; } = true;

    /// <summary>
    /// When true, this dependency <em>is the game itself</em>, not a loader installed into the
    /// game folder. If the game isn't detected, the manager runs this dependency's installer (a
    /// <see cref="RunInstallerAutoInstall"/>) as a pre-step, then detects where the game landed
    /// and continues the mod install. "Installed?" is answered by the game's
    /// <see cref="GameDefinition.RegistryProbe"/> detection, not a file/registry
    /// <see cref="Check"/>. See GAME_INSTALLER_QUESTIONS.md.
    /// </summary>
    public bool IsGameInstaller { get; init; }

    /// <summary>
    /// Optional rule the AuthorTool uses to refresh <see cref="Fix"/>.AutoInstall to the
    /// latest upstream version. Has no effect at runtime — it's purely an authoring hint.
    /// </summary>
    public DependencyVersionDiscovery? VersionDiscovery { get; init; }
}

public sealed class DependencyCheck
{
    public string? RegistryKey { get; init; }
    public string? RegistryValue { get; init; }

    /// <summary>
    /// Registry hive for <see cref="RegistryKey"/>: "HKLM" (default) or "HKCU" — same values the
    /// game <see cref="RegistryProbe"/> accepts. Absent in existing indexes → HKLM, the old
    /// behavior. Both the 64-bit and 32-bit (WOW6432Node) views of the hive are probed either
    /// way (audit finding 35), unless <see cref="RegistryView"/> narrows it.
    /// </summary>
    public string? RegistryHive { get; init; }

    /// <summary>
    /// Which registry view(s) to check: "both" (default when absent), "64", or "32". Pinning
    /// matters when a component installs per-architecture under the same key shape — .NET can
    /// have the x86 and x64 runtimes side by side, and a mod that needs the 64-bit one must not
    /// pass because the 32-bit view happens to satisfy the version rule (Amethyst, 2026-07-24,
    /// questions_wave5_residuals.md answer 2).
    /// </summary>
    public string? RegistryView { get; init; }

    public string? FilePath { get; init; }
}

public sealed class DependencyFix
{
    public string? DownloadUrl { get; init; }
    public string? BundledPath { get; init; }

    /// <summary>
    /// When set, the manager will download + apply this dependency automatically as a step in
    /// the mod install flow instead of relying on the user to follow <see cref="DownloadUrl"/>.
    /// SHA256 verification is mandatory and HTTPS is enforced — same security model as the
    /// mod ZIP itself.
    /// </summary>
    public DependencyAutoInstall? AutoInstall { get; init; }
    /// <summary>Linux host tool metadata, separate from legacy autoInstall kinds for catalog compatibility.</summary>
    public XlmAutoInstall? Xlm { get; init; }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(ExtractZipAutoInstall), "extractZip")]
[JsonDerivedType(typeof(RunInstallerAutoInstall), "runInstaller")]
[JsonDerivedType(typeof(CopyFileAutoInstall), "copyFile")]
[JsonDerivedType(typeof(ExtractAppAutoInstall), "extractApp")]
public abstract class DependencyAutoInstall
{
    /// <summary>
    /// Mandatory SHA256 of the downloaded artifact. Hard gate — mismatched downloads abort.
    /// </summary>
    public required string Sha256 { get; init; }
}

/// <summary>Pinned XLM executable installed as a Steam compatibility tool by the XIVLauncher coordinator.</summary>
public sealed class XlmAutoInstall : DependencyAutoInstall;

public sealed class ExtractZipAutoInstall : DependencyAutoInstall
{
    /// <summary>
    /// Where inside the game folder to extract the ZIP. Empty / null means game root. Path
    /// traversal outside the game folder is rejected at install time.
    /// </summary>
    public string? TargetDir { get; init; }

    /// <summary>
    /// Optional list of entry-path globs to skip when extracting. Useful for stripping
    /// READMEs, examples, etc. that some loader ZIPs include. Matched case-insensitively.
    /// </summary>
    public List<string> Blocklist { get; init; } = [];
}

public sealed class RunInstallerAutoInstall : DependencyAutoInstall
{
    /// <summary>
    /// Optional command-line arguments passed to the installer executable.
    /// </summary>
    public List<string> Args { get; init; } = [];

    /// <summary>
    /// True when the installer requires elevation. Manager spawns it via UAC (Verb=runas) and
    /// surfaces it in the warning dialog. Same semantics as <see cref="LifecycleScript.NeedsAdmin"/>.
    /// </summary>
    public bool NeedsAdmin { get; init; }
}

public sealed class CopyFileAutoInstall : DependencyAutoInstall
{
    /// <summary>
    /// Where inside the game folder to drop the downloaded file. Empty / null means game root.
    /// </summary>
    public string? TargetDir { get; init; }

    /// <summary>
    /// File name to use inside <see cref="TargetDir"/>. If null, the URL's last path segment
    /// is used.
    /// </summary>
    public string? TargetFileName { get; init; }
}

/// <summary>
/// The dependency is a <em>portable app</em> — an emulator (or similar program) that the game
/// definition represents. Unlike the other kinds, this doesn't install into an existing game
/// folder: the manager downloads the ZIP, asks the user where to put it, extracts it there, and
/// records that folder as the game's install path (a <c>KnownGameOverrides</c> entry). Pairs with
/// <see cref="Dependency.IsGameInstaller"/> = true. A second game that runs on the same emulator
/// (matched by the game's <c>ExeName</c>) reuses the existing install instead of downloading again.
/// See EMULATOR_INSTALL_QUESTIONS.md. SHA256 + HTTPS gates apply exactly as for every other kind.
/// </summary>
public sealed class ExtractAppAutoInstall : DependencyAutoInstall
{
    // Deliberately minimal: the whole app goes into the folder the user picks, so there's no
    // TargetDir, and there's no blocklist for v1 (a portable emulator ZIP is clean).

    /// <summary>
    /// Optional folder to create inside the one the user picks, e.g. <c>My Emulator</c>, so the
    /// app's files don't end up loose among other files. Not used when the picked folder is
    /// empty, already has this name, or already holds the app. Null extracts straight into the
    /// picked folder.
    /// </summary>
    public string? FolderName { get; init; }
}

[JsonPolymorphic(TypeDiscriminatorPropertyName = "kind")]
[JsonDerivedType(typeof(GitHubReleaseVersionDiscovery), "githubRelease")]
[JsonDerivedType(typeof(GitHubReleaseAssetVersionDiscovery), "githubReleaseAsset")]
[JsonDerivedType(typeof(StaticVersionDiscovery), "static")]
public abstract class DependencyVersionDiscovery;

/// <summary>
/// "Refresh to latest" walks the GitHub release list for <see cref="Repo"/> and uses the
/// newest non-prerelease tag — useful when the dependency is the release page itself.
/// </summary>
public sealed class GitHubReleaseVersionDiscovery : DependencyVersionDiscovery
{
    public required string Repo { get; init; }
}

/// <summary>
/// Same as <see cref="GitHubReleaseVersionDiscovery"/> but resolves to a specific asset on
/// the release whose filename matches <see cref="AssetGlob"/> — the typical loader case.
/// </summary>
public sealed class GitHubReleaseAssetVersionDiscovery : DependencyVersionDiscovery
{
    public required string Repo { get; init; }
    public required string AssetGlob { get; init; }
}

/// <summary>
/// Author has pinned the URL/SHA manually and doesn't want the AuthorTool's "refresh to
/// latest" button to touch it. Equivalent to omitting VersionDiscovery — included as an
/// explicit kind so the editor can distinguish "intentionally pinned" from "never set".
/// </summary>
public sealed class StaticVersionDiscovery : DependencyVersionDiscovery;

/// <summary>A check of one game file before installing. See <see cref="LifecycleScript.LinuxChecks"/>.</summary>
public sealed class InstallCheck
{
    /// <summary>
    /// "requiredFile": the file must exist and match one of <see cref="Sha256"/>.
    /// "absentOrMatches": the file may be missing; otherwise it must match one of them, or belong
    /// to the installed version of this mod. An empty list means it must be missing.
    /// </summary>
    public required string Type { get; init; }
    /// <summary>Path below the game folder, with forward slashes. Letter case is ignored, as on Windows.</summary>
    public required string Path { get; init; }
    public List<string> Sha256 { get; init; } = [];
    /// <summary>Shown to the user when the check fails, so say what to do about it.</summary>
    public required string Message { get; init; }
}

public sealed class VerifyRule
{
    public required string Type { get; init; } // "fileExists", "folderExists", "hashEquals"
    public required string Path { get; init; }
    public string? Sha256 { get; init; }
}
