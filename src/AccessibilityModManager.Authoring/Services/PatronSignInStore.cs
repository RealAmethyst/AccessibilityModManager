using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AccessibilityModManager.AuthorTool.Services;
using AccessibilityModManager.Infrastructure.Security;
using Serilog;

namespace AccessibilityModManager.Authoring.Services;

/// <summary>
/// The author's GitHub App user token for the patron builds service. GitHub issues it for eight
/// hours; it cannot be refreshed without the App's client secret, which authors never have, so an
/// expired session means signing in again. <see cref="Service"/> is the origin of the service it was
/// made for; the token is sent only there.
/// </summary>
public sealed record PatronSignIn(string AccessToken, DateTimeOffset? ExpiresAt, string? Login, string? Service = null)
{
    public bool IsExpired(DateTimeOffset now, TimeSpan margin) => ExpiresAt is { } expires && expires - margin <= now;

    /// <summary>Never print the token, even through a record's generated ToString.</summary>
    public override string ToString() => $"PatronSignIn {{ Login = {Login}, ExpiresAt = {ExpiresAt}, Service = {Service} }}";

    public bool IsFor(Uri service) => string.Equals(Service, service.AbsoluteUri, StringComparison.Ordinal);
}

public interface IPatronSignInStore
{
    Task<PatronSignIn?> LoadAsync();
    Task SaveAsync(PatronSignIn signIn);
    Task ClearAsync();
}

/// <summary>
/// Keeps the sign-in in the same protected per-user storage as the CLI's other secrets: DPAPI for
/// the current Windows user, or the Secret Service password store on Linux. On Linux a locked login
/// collection falls back to the session collection, which lasts until the desktop session ends.
/// The location follows the author configuration directory, so isolated jobs stay isolated.
/// </summary>
public sealed class PatronSignInStore(AuthorConfigService config, ILogger logger) : IPatronSignInStore
{
    private const string Label = "Accessibility Mod Manager patron builds sign-in";
    private const string SessionCollection = "/org/freedesktop/secrets/collection/session";
    private static readonly byte[] Entropy = "AMM-Author:PatronBuilds:GitHub:v1"u8.ToArray();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private string TokenFile => Path.Combine(config.StorageDirectory, "patron-github.dat");

    private string Account => "author-" + Convert.ToHexStringLower(
        SHA256.HashData(Encoding.UTF8.GetBytes(config.StorageDirectory)))[..16] + "-patron-github";

    private string SessionAccount => Account + "-session";

    public async Task<PatronSignIn?> LoadAsync()
    {
        string? value;
        if (OperatingSystem.IsWindows()) value = LoadWindows();
        else if (OperatingSystem.IsLinux())
        {
            value = null;
            try { value = await Task.Run(() => SecretServiceValueStore.Lookup(Account)); }
            catch (Exception ex) when (IsStoreUnavailable(ex))
            {
                logger.Warning("The login password collection is unavailable; checking the session collection");
            }
            if (string.IsNullOrWhiteSpace(value))
                value = await Task.Run(() => SecretServiceValueStore.Lookup(SessionAccount));
        }
        else throw Unsupported();

        if (string.IsNullOrWhiteSpace(value)) return null;
        try
        {
            var stored = JsonSerializer.Deserialize<PatronSignIn>(value, Json);
            return string.IsNullOrWhiteSpace(stored?.AccessToken) ? null : stored;
        }
        catch (JsonException)
        {
            logger.Warning("The saved patron builds sign-in is unreadable; treating it as signed out");
            return null;
        }
    }

    public async Task SaveAsync(PatronSignIn signIn)
    {
        ArgumentNullException.ThrowIfNull(signIn);
        var value = JsonSerializer.Serialize(signIn, Json);
        if (OperatingSystem.IsWindows())
        {
            SaveWindows(value);
            return;
        }
        if (!OperatingSystem.IsLinux()) throw Unsupported();

        try
        {
            await Task.Run(() => SecretServiceValueStore.Store(Account, Label, value));
            try { await Task.Run(() => SecretServiceValueStore.Clear(SessionAccount)); }
            catch (Exception ex) when (IsStoreUnavailable(ex)) { }
            return;
        }
        catch (Exception ex) when (IsStoreUnavailable(ex))
        {
            logger.Warning("The login password collection is locked; keeping the patron builds sign-in for this desktop session only");
        }
        await Task.Run(() => SecretServiceValueStore.Store(SessionAccount, Label, value, SessionCollection));
    }

    public async Task ClearAsync()
    {
        if (OperatingSystem.IsWindows())
        {
            ClearWindows();
            return;
        }
        if (!OperatingSystem.IsLinux()) throw Unsupported();

        // Both are attempted; either failure is reported, because a sign-out that leaves a usable
        // token behind must not be described as complete.
        Exception? failure = null;
        foreach (var account in new[] { Account, SessionAccount })
        {
            try { await Task.Run(() => SecretServiceValueStore.Clear(account)); }
            catch (Exception ex) when (IsStoreUnavailable(ex)) { failure ??= ex; }
        }
        if (failure is not null)
            throw new InvalidOperationException("The Linux password store did not remove the saved sign-in.", failure);
    }

    [SupportedOSPlatform("windows")]
    private string? LoadWindows()
    {
        if (!File.Exists(TokenFile)) return null;
        try
        {
            var json = ProtectedData.Unprotect(File.ReadAllBytes(TokenFile), Entropy, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(json);
        }
        catch (CryptographicException ex)
        {
            logger.Warning(ex, "Couldn't decrypt the saved patron builds sign-in; treating it as signed out");
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    private void SaveWindows(string value)
    {
        Directory.CreateDirectory(config.StorageDirectory);
        var encrypted = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), Entropy, DataProtectionScope.CurrentUser);
        DurableFile.Write(TokenFile, encrypted);
    }

    [SupportedOSPlatform("windows")]
    private void ClearWindows()
    {
        if (!File.Exists(TokenFile)) return;
        // Overwritten first, so a file that cannot be deleted no longer decrypts to a token.
        File.WriteAllBytes(TokenFile, "signed-out"u8.ToArray());
        File.Delete(TokenFile);
    }

    private static PlatformNotSupportedException Unsupported() =>
        new("The patron builds sign-in can be stored only on Windows and Linux.");

    private static bool IsStoreUnavailable(Exception ex) =>
        ex is TimeoutException or InvalidOperationException or System.ComponentModel.Win32Exception;
}
