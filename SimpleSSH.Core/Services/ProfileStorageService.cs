using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SimpleSSH.Core.Abstractions;
using SimpleSSH.Core.Models;
using SimpleSSH.Core.Security;
using SimpleSSH.Core.Serialization;

namespace SimpleSSH.Core.Services;

public sealed record ProfileStorageLoadResult(
    List<SshConnectionProfile> Profiles,
    List<ManagedSshKey> ManagedKeys,
    bool IsEncrypted,
    bool IsLocked,
    string ErrorMessage);

/// <summary>
/// Persists SSH connection profiles and managed SSH keys in the user-configured JSON file path,
/// with optional AES-256-GCM authenticated encryption.
/// </summary>
public sealed class ProfileStorageService
{
    private readonly AppSettingsService _settingsService;
    private readonly IInteractiveAuthPrompter _promptService;
    private string? _sessionPassword;

    public ProfileStorageService(AppSettingsService settingsService, IInteractiveAuthPrompter promptService)
    {
        _settingsService = settingsService;
        _promptService = promptService;
    }

    public string CurrentStoragePath => _settingsService.Current.ProfilesFilePath;

    public bool IsFileEncrypted { get; private set; }

    public bool IsLocked { get; private set; }

    public bool HasEncryptionPassphrase => IsFileEncrypted && !string.IsNullOrEmpty(_sessionPassword);

    public bool VerifySessionPassword(string? candidate)
    {
        if (!HasEncryptionPassphrase)
        {
            return true;
        }

        if (string.IsNullOrEmpty(candidate))
        {
            return false;
        }

        var expectedBytes = Encoding.UTF8.GetBytes(_sessionPassword!);
        var candidateBytes = Encoding.UTF8.GetBytes(candidate);
        try
        {
            return CryptographicOperations.FixedTimeEquals(expectedBytes, candidateBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(expectedBytes);
            CryptographicOperations.ZeroMemory(candidateBytes);
        }
    }

    public async Task<bool> VerifyEncryptionPassphraseAsync(
        string title,
        string instruction,
        CancellationToken cancellationToken = default)
    {
        if (!HasEncryptionPassphrase)
        {
            return true;
        }

        var currentInstruction = instruction;
        while (true)
        {
            var entered = await _promptService.PromptAsync(
                new AuthPromptRequest(
                    title,
                    Path.GetFileName(CurrentStoragePath),
                    currentInstruction,
                    "Encryption passphrase:",
                    IsSecret: true,
                    IsTotp: false),
                cancellationToken).ConfigureAwait(false);

            if (entered is null)
            {
                return false;
            }

            if (VerifySessionPassword(entered))
            {
                return true;
            }

            currentInstruction = $"Incorrect passphrase. {instruction}";
        }
    }

    public void SetSessionPassword(string? password)
    {
        _sessionPassword = string.IsNullOrEmpty(password) ? null : password;
        IsFileEncrypted = !string.IsNullOrEmpty(_sessionPassword);
        if (IsFileEncrypted)
        {
            IsLocked = false;
        }
    }

    public async Task<ProfileStorageLoadResult> LoadStorageAsync(bool allowInteractiveUnlock = true)
    {
        var path = CurrentStoragePath;
        try
        {
            if (!File.Exists(path))
            {
                var defaults = CreateDefaultProfiles();
                IsFileEncrypted = !string.IsNullOrEmpty(_sessionPassword);
                IsLocked = false;
                await SaveStorageAsync(defaults, []).ConfigureAwait(false);
                return new ProfileStorageLoadResult(defaults, [], IsFileEncrypted, IsLocked: false, string.Empty);
            }

            var rawText = await File.ReadAllTextAsync(path).ConfigureAwait(false);
            string jsonToParse;

            if (ProfileEncryptionService.IsEncryptedJson(rawText))
            {
                IsFileEncrypted = true;

                if (!string.IsNullOrEmpty(_sessionPassword) &&
                    ProfileEncryptionService.TryDecrypt(rawText, _sessionPassword, out var cachedPlaintext, out _))
                {
                    jsonToParse = cachedPlaintext;
                    IsLocked = false;
                }
                else if (!allowInteractiveUnlock)
                {
                    IsLocked = true;
                    return new ProfileStorageLoadResult([], [], IsEncrypted: true, IsLocked: true, "Profile storage is locked.");
                }
                else
                {
                    var decrypted = await PromptAndDecryptAsync(rawText, path).ConfigureAwait(false);
                    if (decrypted is null)
                    {
                        IsLocked = true;
                        return new ProfileStorageLoadResult([], [], IsEncrypted: true, IsLocked: true, "Profile storage remained locked.");
                    }

                    jsonToParse = decrypted;
                    IsLocked = false;
                }
            }
            else
            {
                IsFileEncrypted = false;
                IsLocked = false;
                _sessionPassword = null;
                jsonToParse = rawText;
            }

            var (profiles, keys, mutatedDefaults) = DeserializeDocument(jsonToParse);
            if (mutatedDefaults)
            {
                await SaveStorageAsync(profiles, keys).ConfigureAwait(false);
            }

            return new ProfileStorageLoadResult(profiles, keys, IsFileEncrypted, IsLocked: false, string.Empty);
        }
        catch (Exception ex)
        {
            IsLocked = false;
            return new ProfileStorageLoadResult(CreateDefaultProfiles(), [], IsFileEncrypted, IsLocked: false, ex.Message);
        }
    }

    public async Task SaveStorageAsync(
        IEnumerable<SshConnectionProfile> profiles,
        IEnumerable<ManagedSshKey> managedKeys)
    {
        if (IsLocked)
        {
            // Never overwrite an encrypted vault that has not been unlocked.
            return;
        }

        var path = CurrentStoragePath;
        await WriteDocumentAsync(path, profiles, managedKeys).ConfigureAwait(false);
    }

    public async Task MoveStorageFileAsync(
        string newPath,
        IEnumerable<SshConnectionProfile> currentProfiles,
        IEnumerable<ManagedSshKey> currentKeys)
    {
        var trimmed = newPath.Trim();
        if (string.IsNullOrWhiteSpace(trimmed) || IsLocked)
        {
            return;
        }

        await WriteDocumentAsync(trimmed, currentProfiles, currentKeys).ConfigureAwait(false);
    }

    private async Task WriteDocumentAsync(
        string path,
        IEnumerable<SshConnectionProfile> profiles,
        IEnumerable<ManagedSshKey> managedKeys)
    {
        try
        {
            var directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var doc = new ProfileStorageDocument
            {
                SchemaVersion = 2,
                Profiles = profiles as List<SshConnectionProfile> ?? [.. profiles],
                ManagedKeys = managedKeys as List<ManagedSshKey> ?? [.. managedKeys]
            };

            var plaintextJson = JsonSerializer.Serialize(doc, SimpleSshJsonContext.Default.ProfileStorageDocument);
            var payload = !string.IsNullOrEmpty(_sessionPassword)
                ? ProfileEncryptionService.Encrypt(plaintextJson, _sessionPassword)
                : plaintextJson;

            var tempPath = path + ".tmp";
            await File.WriteAllTextAsync(tempPath, payload).ConfigureAwait(false);
            File.Move(tempPath, path, overwrite: true);
        }
        catch
        {
            // Ignore persistence errors so SSH sessions remain usable.
        }
    }

    private async Task<string?> PromptAndDecryptAsync(string encryptedJson, string path)
    {
        var instruction = $"Enter the password to decrypt profiles and SSH keys stored at:\n{path}";
        while (true)
        {
            var entered = await _promptService.PromptAsync(
                new AuthPromptRequest(
                    "Unlock Encrypted Profiles",
                    Path.GetFileName(path),
                    instruction,
                    "Storage password:",
                    IsSecret: true,
                    IsTotp: false)).ConfigureAwait(false);

            if (entered is null)
            {
                return null;
            }

            if (ProfileEncryptionService.TryDecrypt(encryptedJson, entered, out var plaintext, out var error))
            {
                _sessionPassword = entered;
                return plaintext;
            }

            instruction = $"{error} Try again or cancel to keep profiles locked.\n{path}";
        }
    }

    private static (List<SshConnectionProfile> Profiles, List<ManagedSshKey> Keys, bool Mutated) DeserializeDocument(string json)
    {
        List<SshConnectionProfile>? profiles = null;
        List<ManagedSshKey>? keys = null;

        var trimmed = json.AsSpan().TrimStart();
        if (!trimmed.IsEmpty && trimmed[0] == '[')
        {
            // Legacy v1 array format
            profiles = JsonSerializer.Deserialize(json, SimpleSshJsonContext.Default.ListSshConnectionProfile);
        }
        else
        {
            var doc = JsonSerializer.Deserialize(json, SimpleSshJsonContext.Default.ProfileStorageDocument);
            if (doc is not null)
            {
                profiles = doc.Profiles;
                keys = doc.ManagedKeys;
            }
        }

        keys ??= [];
        var mutated = false;

        if (profiles is not { Count: > 0 })
        {
            profiles = CreateDefaultProfiles();
            mutated = true;
        }
        else
        {
            var removedLegacyDefaults = profiles.RemoveAll(p =>
                p.LastConnected is null &&
                ((p.Name == "Prod Web Server" && p.Host == "prod-web.example.com") ||
                 (p.Name == "Home Lab Router" && p.Host == "192.168.1.1")));

            if (profiles.Count == 0)
            {
                profiles = CreateDefaultProfiles();
                mutated = true;
            }
            else if (removedLegacyDefaults > 0)
            {
                mutated = true;
            }
        }

        foreach (var profile in profiles)
        {
            if (profile.KeepAliveIntervalSeconds < 0)
            {
                profile.KeepAliveIntervalSeconds = AppSettings.DefaultKeepAliveIntervalSeconds;
                mutated = true;
            }
            else if (profile.KeepAliveIntervalSeconds > 3600)
            {
                profile.KeepAliveIntervalSeconds = 3600;
                mutated = true;
            }

            profile.PortForwards ??= [];
            foreach (var rule in profile.PortForwards)
            {
                if (rule.ProfileId == Guid.Empty)
                {
                    rule.ProfileId = profile.Id;
                }
                if (string.IsNullOrWhiteSpace(rule.ProfileName))
                {
                    rule.ProfileName = string.IsNullOrWhiteSpace(profile.Name)
                        ? profile.DisplayEndpoint
                        : profile.Name;
                }
            }
        }

        return (profiles, keys, mutated);
    }

    private static List<SshConnectionProfile> CreateDefaultProfiles()
    {
        var currentUser = Environment.UserName;
        return
        [
            new SshConnectionProfile
            {
                Name = "Localhost SSH",
                Host = "127.0.0.1",
                Port = 22,
                Username = currentUser,
                UsePasswordAuth = true,
                UsePrivateKey = false
            }
        ];
    }
}
