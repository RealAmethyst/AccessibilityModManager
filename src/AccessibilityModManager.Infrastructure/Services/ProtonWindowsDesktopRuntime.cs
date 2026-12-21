using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AccessibilityModManager.Infrastructure.Services;

public sealed record ProtonContext(
    string ProtonExecutable,
    string SteamRoot,
    string CompatDataPath,
    string AppId);

/// <summary>
/// Installs a hash-pinned Windows Desktop Runtime inside one game's Proton prefix as the ordinary
/// Unix user. The host Linux .NET runtime is not visible to Windows code running under Proton.
/// The runtime loads into the game's own process, so it is installed for the game's architecture:
/// x64 into <c>Program Files\dotnet</c>, or x86 into <c>Program Files (x86)\dotnet</c>, as the
/// official installers place them on Windows.
/// </summary>
public sealed class ProtonWindowsDesktopRuntime(HttpClient httpClient, string cacheDirectory)
{
    public const string Version = "9.0.20";
    public static readonly Uri InstallerUrl = new(
        "https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/9.0.20/windowsdesktop-runtime-9.0.20-win-x64.exe");
    public const string InstallerSha512 =
        "5c7caacef8bd65a7631ff0be6cd1059b523eb9ab4e1021078921926da0bdc05b468bcbdf1f95fc12cb984bc4e97df9fbc40f942a618c716902c7c99150c4de7e";

    private const long MaxInstallerBytes = 128L * 1024 * 1024;
    private static readonly Regex RuntimeLine = new(
        @"^(Microsoft\.(?:NETCore|WindowsDesktop)\.App) (\d+\.\d+\.\d+) \[",
        RegexOptions.Compiled | RegexOptions.Multiline);

    private const long MaxReleaseMetadataBytes = 16L * 1024 * 1024;

    /// <summary>
    /// Chooses the official x64 Windows Desktop Runtime for <paramref name="minimumVersion"/>, or
    /// the newest later patch of that major.minor channel when Microsoft does not list it, with its
    /// SHA-512 from Microsoft's release metadata. A prefix that already has the requirement or a
    /// later patch keeps it. The already pinned legacy runtime is used without a metadata request.
    /// </summary>
    public static Task<(string Version, string Sha512)> ResolveAsync(
        HttpClient httpClient, string minimumVersion, CancellationToken ct = default)
        => ResolveAsync(httpClient, minimumVersion, Machine.Amd64, ct);

    /// <summary>
    /// As <see cref="ResolveAsync(HttpClient, string, CancellationToken)"/>, for the installer of
    /// the given architecture. The pinned legacy runtime is x64 only, so an x86 runtime always
    /// takes its SHA-512 from Microsoft's release metadata.
    /// </summary>
    public static async Task<(string Version, string Sha512)> ResolveAsync(
        HttpClient httpClient, string minimumVersion, Machine architecture, CancellationToken ct)
    {
        ValidateRuntimeVersion(minimumVersion);
        var rid = RuntimeIdentifier(architecture);
        var minimum = new System.Version(minimumVersion);
        if (architecture == Machine.Amd64 &&
            minimum.Major == 9 && minimum.Minor == 0 && minimum <= new System.Version(Version))
            return (Version, InstallerSha512);

        var channel = $"{minimum.Major}.{minimum.Minor}";
        var metadataUrl = new Uri(
            $"https://builds.dotnet.microsoft.com/dotnet/release-metadata/{channel}/releases.json");
        using var response = await httpClient.GetAsync(metadataUrl, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();
        if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps ||
            response.RequestMessage.RequestUri.Host != "builds.dotnet.microsoft.com" ||
            response.Content.Headers.ContentLength > MaxReleaseMetadataBytes)
            throw new InvalidDataException(".NET release metadata is not safe to accept.");
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        using var bounded = new MemoryStream();
        var buffer = new byte[81920];
        int length;
        while ((length = await input.ReadAsync(buffer, ct)) != 0)
        {
            if (bounded.Length + length > MaxReleaseMetadataBytes)
                throw new InvalidDataException(".NET release metadata exceeds the size limit.");
            bounded.Write(buffer, 0, length);
        }
        bounded.Position = 0;
        using var metadata = await System.Text.Json.JsonDocument.ParseAsync(bounded, cancellationToken: ct);

        var candidates = new List<(System.Version Version, string Sha512)>();
        foreach (var release in metadata.RootElement.GetProperty("releases").EnumerateArray())
        {
            if (!release.TryGetProperty("windowsdesktop", out var desktop) ||
                desktop.ValueKind != System.Text.Json.JsonValueKind.Object ||
                !desktop.TryGetProperty("version", out var versionText) ||
                !System.Version.TryParse(versionText.GetString(), out var version) ||
                version.Build < 0 || version.Revision >= 0 ||
                version.Major != minimum.Major || version.Minor != minimum.Minor || version < minimum)
                continue;
            var expectedUrl = InstallerAddress(version.ToString(3), architecture).AbsoluteUri;
            foreach (var file in desktop.GetProperty("files").EnumerateArray())
            {
                if (file.TryGetProperty("url", out var url) && url.GetString() == expectedUrl &&
                    file.TryGetProperty("hash", out var hash) &&
                    hash.GetString() is { Length: 128 } sha512 && sha512.All(Uri.IsHexDigit))
                    candidates.Add((version, sha512.ToLowerInvariant()));
            }
        }
        if (candidates.Count == 0)
            throw new InvalidOperationException(
                $"Microsoft lists no {rid} Windows Desktop Runtime {channel} at or above {minimumVersion}.");
        var chosen = candidates.FirstOrDefault(candidate => candidate.Version == minimum) is { Sha512: not null } exact
            ? exact
            : candidates.MaxBy(candidate => candidate.Version);
        return (chosen.Version.ToString(3), chosen.Sha512);
    }

    public async Task<bool> EnsureAsync(ProtonContext context, CancellationToken ct = default)
        => await EnsureAsync(context, Version, InstallerSha512, ct);

    public Task<bool> EnsureAsync(
        ProtonContext context, string version, string sha512, CancellationToken ct = default)
        => EnsureAsync(context, version, sha512, Machine.Amd64, ct);

    /// <summary>
    /// Installs the runtime for <paramref name="architecture"/> (the game's) unless the prefix
    /// already has it. <paramref name="sha512"/> must be the official installer's digest for that
    /// architecture; an x64 digest given for an x86 game fails the download check.
    /// </summary>
    public async Task<bool> EnsureAsync(
        ProtonContext context, string version, string sha512, Machine architecture, CancellationToken ct)
    {
        Validate(context);
        ValidateRuntime(version, sha512);
        var rid = RuntimeIdentifier(architecture);
        if (await IsInstalledAsync(context, version, architecture, ct)) return false;

        var installer = await EnsureInstallerAsync(version, sha512, architecture, ct);
        var result = await RunProtonAsync(context,
            ["runinprefix", installer, "/install", "/quiet", "/norestart"], ct);
        if (result.ExitCode != 0)
            throw new InvalidOperationException(
                $"The {rid} Windows Desktop Runtime installer exited with code {result.ExitCode} in " +
                $"Proton prefix '{context.CompatDataPath}'.");
        if (!await IsInstalledAsync(context, version, architecture, ct))
            throw new InvalidOperationException(
                $"The {rid} Windows Desktop Runtime installer exited successfully, but .NET {version} " +
                "was not available inside the game's Proton prefix.");
        return true;
    }

    public async Task<bool> IsInstalledAsync(ProtonContext context, CancellationToken ct = default)
        => await IsInstalledAsync(context, Version, ct);

    public Task<bool> IsInstalledAsync(
        ProtonContext context, string version, CancellationToken ct = default)
        => IsInstalledAsync(context, version, Machine.Amd64, ct);

    /// <summary>
    /// Asks the prefix's own dotnet.exe of <paramref name="architecture"/> which runtimes it has.
    /// Each architecture has its own dotnet.exe that lists only its own runtimes.
    /// </summary>
    public async Task<bool> IsInstalledAsync(
        ProtonContext context, string version, Machine architecture, CancellationToken ct)
    {
        Validate(context);
        ValidateRuntimeVersion(version);
        var dotnet = Path.Combine(context.CompatDataPath, "pfx", "drive_c",
            ProgramFilesFolder(architecture), "dotnet", "dotnet.exe");
        if (!File.Exists(dotnet)) return false;

        var result = await RunProtonAsync(context, ["runinprefix", dotnet, "--list-runtimes"], ct);
        if (result.ExitCode != 0) return false;

        var found = RuntimeLine.Matches(result.Output)
            .Select(m => (Name: m.Groups[1].Value, Version: System.Version.Parse(m.Groups[2].Value)))
            .ToArray();
        var minimum = new System.Version(version);
        return found.Any(r => r.Name == "Microsoft.NETCore.App" &&
                              r.Version.Major == minimum.Major && r.Version.Minor == minimum.Minor &&
                              r.Version >= minimum) &&
               found.Any(r => r.Name == "Microsoft.WindowsDesktop.App" &&
                              r.Version.Major == minimum.Major && r.Version.Minor == minimum.Minor &&
                              r.Version >= minimum);
    }

    private async Task<string> EnsureInstallerAsync(string version, string sha512, Machine architecture,
        CancellationToken ct)
    {
        Directory.CreateDirectory(cacheDirectory);
        var installerUrl = InstallerAddress(version, architecture);
        var path = Path.Combine(cacheDirectory, Path.GetFileName(installerUrl.AbsolutePath));
        if (File.Exists(path))
        {
            await VerifyInstallerAsync(path, sha512, ct);
            return path;
        }

        var temp = path + ".download-" + Guid.NewGuid().ToString("N");
        try
        {
            using var response = await httpClient.GetAsync(installerUrl,
                HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            if (response.RequestMessage?.RequestUri?.Scheme != Uri.UriSchemeHttps ||
                response.RequestMessage.RequestUri.Host != "builds.dotnet.microsoft.com" ||
                response.Content.Headers.ContentLength > MaxInstallerBytes)
                throw new InvalidDataException("Windows Desktop Runtime download is not safe to accept.");

            await using var input = await response.Content.ReadAsStreamAsync(ct);
            await using (var output = File.Create(temp))
            {
                var buffer = new byte[81920];
                long count = 0;
                int length;
                while ((length = await input.ReadAsync(buffer, ct)) != 0)
                {
                    count += length;
                    if (count > MaxInstallerBytes)
                        throw new InvalidDataException("Windows Desktop Runtime download exceeds the size limit.");
                    await output.WriteAsync(buffer.AsMemory(0, length), ct);
                }
            }
            await VerifyInstallerAsync(temp, sha512, ct);
            File.Move(temp, path, overwrite: false);
            return path;
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    private static async Task VerifyInstallerAsync(string path, string sha512, CancellationToken ct)
    {
        if (new FileInfo(path).Length > MaxInstallerBytes)
            throw new InvalidDataException("Windows Desktop Runtime installer exceeds the size limit.");
        await using var stream = File.OpenRead(path);
        var actual = Convert.ToHexStringLower(await SHA512.HashDataAsync(stream, ct));
        if (!actual.Equals(sha512, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Windows Desktop Runtime installer SHA-512 mismatch.");
    }

    /// <summary>The .NET runtime identifier of a game architecture the manager can serve.</summary>
    private static string RuntimeIdentifier(Machine architecture) => architecture switch
    {
        Machine.Amd64 => "x64",
        Machine.I386 => "x86",
        _ => throw new InvalidOperationException(
            "The manager installs the Windows .NET runtime only for x64 and x86 games.")
    };

    /// <summary>Microsoft's versioned download address, the only one the manager accepts.</summary>
    private static Uri InstallerAddress(string version, Machine architecture) => new(
        $"https://builds.dotnet.microsoft.com/dotnet/WindowsDesktop/{version}/" +
        $"windowsdesktop-runtime-{version}-win-{RuntimeIdentifier(architecture)}.exe");

    private static string ProgramFilesFolder(Machine architecture) =>
        RuntimeIdentifier(architecture) == "x86" ? "Program Files (x86)" : "Program Files";

    private static void ValidateRuntime(string version, string sha512)
    {
        ValidateRuntimeVersion(version);
        if (sha512.Length != 128 || !sha512.All(Uri.IsHexDigit))
            throw new InvalidDataException("Windows Desktop Runtime needs a valid SHA-512 digest.");
    }

    private static void ValidateRuntimeVersion(string version)
    {
        if (!System.Version.TryParse(version, out var parsed) || parsed.Build < 0 || parsed.Revision >= 0 ||
            version != parsed.ToString(3))
            throw new InvalidDataException("Windows Desktop Runtime needs a major.minor.patch version.");
    }

    internal static async Task<(int ExitCode, string Output)> RunProtonAsync(
        ProtonContext context, IReadOnlyList<string> arguments, CancellationToken ct)
    {
        var start = new ProcessStartInfo(context.ProtonExecutable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = context.SteamRoot
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        start.Environment["STEAM_COMPAT_DATA_PATH"] = context.CompatDataPath;
        start.Environment["STEAM_COMPAT_CLIENT_INSTALL_PATH"] = context.SteamRoot;
        start.Environment["STEAM_COMPAT_APP_ID"] = context.AppId;
        start.Environment["DOTNET_ROOT"] = string.Empty;

        // The wait ends when Proton itself exits, not when its output ends. Wine's background
        // processes in the prefix (wineserver, services, and helpers a screen reader such as Linda
        // starts in every prefix) inherit the output pipes and can keep them open long after the
        // command finished, so waiting for the end of the output never returned. Output written
        // before Proton exited is already in the pipes and is read during a short grace period.
        // The Wine session the command started is then ended: kept alive by such a helper it
        // never ends by itself, and Steam's next start of the game waits for it (wineserver -w).
        using var process = new Process { StartInfo = start, EnableRaisingEvents = true };
        var exited = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        process.Exited += (_, _) => exited.TrySetResult();
        if (!process.Start())
            throw new InvalidOperationException("Could not start Proton for runtime setup.");
        var stdout = new StringBuilder();
        var stderr = new StringBuilder();
        var readers = Task.WhenAll(Collect(process.StandardOutput, stdout), Collect(process.StandardError, stderr));
        try
        {
            await exited.Task.WaitAsync(TimeSpan.FromMinutes(10), ct);
            await EndWineSessionAsync(context, ct);
            await Task.WhenAny(readers, Task.Delay(TimeSpan.FromSeconds(2), ct));
            lock (stdout) lock (stderr)
                return (process.ExitCode, stdout + "\n" + stderr);
        }
        catch
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
    }

    /// <summary>
    /// Ends every Wine process in this game's prefix with the selected Proton's own wineserver.
    /// Only this prefix is affected; the manager runs here only while the game is not running.
    /// A Proton build without a wineserver at <c>files/bin</c> is left as it is.
    /// </summary>
    private static async Task EndWineSessionAsync(ProtonContext context, CancellationToken ct)
    {
        var wineserver = Path.Combine(Path.GetDirectoryName(context.ProtonExecutable)!, "files", "bin", "wineserver");
        if (!File.Exists(wineserver)) return;
        var start = new ProcessStartInfo(wineserver) { UseShellExecute = false };
        start.ArgumentList.Add("-k");
        start.Environment["WINEPREFIX"] = Path.Combine(context.CompatDataPath, "pfx");
        using var process = Process.Start(start);
        if (process is null) return;
        try
        {
            await process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
        catch (TimeoutException)
        {
            process.Kill(entireProcessTree: true);
        }
    }

    /// <summary>Appends everything read until the stream ends or the process object is disposed.</summary>
    private static async Task Collect(StreamReader reader, StringBuilder text)
    {
        var buffer = new char[4096];
        try
        {
            int read;
            while ((read = await reader.ReadAsync(buffer)) > 0)
                lock (text) text.Append(buffer, 0, read);
        }
        catch (Exception ex) when (ex is ObjectDisposedException or IOException or InvalidOperationException)
        {
            // Disposing the process closes a pipe that Wine's background processes still hold.
        }
    }

    internal static void Validate(ProtonContext context)
    {
        if (!OperatingSystem.IsLinux())
            throw new PlatformNotSupportedException("Proton runtime setup requires Linux.");
        if (string.IsNullOrWhiteSpace(context.AppId) || !context.AppId.All(char.IsAsciiDigit) ||
            !Path.IsPathFullyQualified(context.ProtonExecutable) || !File.Exists(context.ProtonExecutable) ||
            !Path.IsPathFullyQualified(context.SteamRoot) || !Directory.Exists(context.SteamRoot) ||
            !Path.IsPathFullyQualified(context.CompatDataPath) ||
            Path.GetFileName(Path.TrimEndingDirectorySeparator(context.CompatDataPath)) != context.AppId ||
            Path.GetFileName(Path.GetDirectoryName(context.CompatDataPath)) != "compatdata" ||
            !Directory.Exists(Path.Combine(context.CompatDataPath, "pfx")))
            throw new InvalidOperationException("Proton runtime setup needs a valid Steam game prefix and Proton executable.");
    }
}
