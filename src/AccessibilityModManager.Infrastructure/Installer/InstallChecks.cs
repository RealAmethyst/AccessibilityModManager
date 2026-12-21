using System.Security.Cryptography;
using AccessibilityModManager.Core.Models;
using AccessibilityModManager.Infrastructure.Security;

namespace AccessibilityModManager.Infrastructure.Installer;

/// <summary>
/// Performs the checks a release declares in place of its Windows pre-install script. They only
/// read files inside the game folder.
/// </summary>
public static class InstallChecks
{
    /// <param name="installedModFiles">
    /// Game-relative files the installed version of this mod owns, or null on a first install.
    /// They are not a conflict: the update replaces them.
    /// </param>
    /// <exception cref="InvalidOperationException">A check failed; the message is the author's.</exception>
    public static async Task RunAsync(IReadOnlyList<InstallCheck> checks, string gameFolder,
        IReadOnlySet<string>? installedModFiles, CancellationToken ct = default)
    {
        foreach (var check in checks)
        {
            var path = Find(gameFolder, check.Path);
            var passed = check.Type switch
            {
                "requiredFile" => path is not null && await MatchesAsync(path, check.Sha256, ct),
                "absentOrMatches" => path is null || await MatchesAsync(path, check.Sha256, ct) ||
                    installedModFiles?.Contains(Path.GetRelativePath(gameFolder, path)) == true,
                _ => throw new InvalidOperationException($"Unknown install check type: {check.Type}")
            };
            if (!passed) throw new InvalidOperationException(check.Message);
        }
    }

    /// <summary>
    /// The entry at a relative path, ignoring letter case as Windows does; otherwise a conflicting
    /// file spelled differently would look missing. Several spellings of one name are refused,
    /// because which one the game would load is unclear.
    /// </summary>
    private static string? Find(string gameFolder, string relativePath)
    {
        var current = Path.GetFullPath(gameFolder);
        foreach (var part in relativePath.Split('/'))
        {
            if (!Directory.Exists(current)) return null;
            var matches = Directory.EnumerateFileSystemEntries(current)
                .Where(entry => Path.GetFileName(entry).Equals(part, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToList();
            if (matches.Count == 0) return null;
            if (matches.Count > 1)
                throw new InvalidOperationException(
                    $"The game folder has several entries named '{part}' that differ only in letter case.");
            current = matches[0];
        }
        PathSafety.EnsureNoReparseTraversal(gameFolder, current, "Install check");
        return current;
    }

    private static async Task<bool> MatchesAsync(string path, List<string> hashes, CancellationToken ct)
    {
        if (hashes.Count == 0 || !File.Exists(path)) return false;
        await using var stream = File.OpenRead(path);
        var actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, ct));
        return hashes.Contains(actual, StringComparer.OrdinalIgnoreCase);
    }
}
