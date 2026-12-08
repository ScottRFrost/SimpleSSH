using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SimpleSSH.Core.Abstractions;
using SimpleSSH.Core.Models;
using SimpleSSH.Core.Security;
using SimpleSSH.Core.Services;

namespace SimpleSSH.Core.ViewModels;

/// <summary>
/// ViewModel for the dedicated SSH Key Manager page (create, import, export, copy, and delete SSH keys).
/// </summary>
public partial class KeyManagerViewModel : ObservableObject
{
    private readonly ProfileStorageService _profileStorageService;
    private readonly MainViewModel _mainViewModel;
    private readonly IFilePickerService _filePicker;
    private readonly IClipboardService _clipboard;
    private readonly IInteractiveAuthPrompter _promptService;
    private readonly IKeyExportPrompter _keyExportPrompter;
    private readonly SshKeyService _keyService;

    public KeyManagerViewModel(
        ProfileStorageService profileStorageService,
        MainViewModel mainViewModel,
        IFilePickerService filePicker,
        IClipboardService clipboard,
        IInteractiveAuthPrompter promptService,
        IKeyExportPrompter keyExportPrompter,
        SshKeyService keyService)
    {
        _profileStorageService = profileStorageService;
        _mainViewModel = mainViewModel;
        _filePicker = filePicker;
        _clipboard = clipboard;
        _promptService = promptService;
        _keyExportPrompter = keyExportPrompter;
        _keyService = keyService;

        NewKeyName = string.Empty;
        SelectedKeyType = KeyTypeOptions[0];
        StatusMessage = string.Empty;
        ErrorMessage = string.Empty;
        SummaryText = string.Empty;
        SyncSecurityState();
    }

    public ObservableCollection<ManagedSshKey> ManagedKeys => _mainViewModel.ManagedKeys;

    public string[] KeyTypeOptions { get; } =
    [
        "ML-DSA-44 + Ed25519 (PQ Default)",
        "Ed25519",
        "RSA 4096-bit",
        "RSA 2048-bit",
        "ECDSA P-256",
        "ECDSA P-384",
        "ECDSA P-521"
    ];

    [ObservableProperty]
    public partial string NewKeyName { get; set; }

    [ObservableProperty]
    public partial string SelectedKeyType { get; set; }

    [ObservableProperty]
    public partial bool IsStorageLocked { get; set; }

    [ObservableProperty]
    public partial string SummaryText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    public partial string StatusMessage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string ErrorMessage { get; set; }

    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusMessage);

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public void Refresh()
    {
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        SyncSecurityState();
    }

    public void SyncSecurityState()
    {
        IsStorageLocked = _profileStorageService.IsLocked;
        var count = ManagedKeys.Count;
        var pqCount = ManagedKeys.Count(k => k.IsPostQuantum);
        SummaryText = $"{count} managed key(s) • {pqCount} post-quantum";
    }

    [RelayCommand]
    private async Task UnlockStorageAsync()
    {
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        await _mainViewModel.ReloadProfilesFromStorageAsync(allowInteractiveUnlock: true);
        SyncSecurityState();
        StatusMessage = IsStorageLocked
            ? "Profile storage remained locked."
            : $"Unlocked {ManagedKeys.Count} managed SSH key(s).";
    }

    [RelayCommand]
    private async Task CreateKeyAsync()
    {
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;

        if (_profileStorageService.IsLocked)
        {
            ErrorMessage = "Unlock encrypted profile storage first before creating SSH keys.";
            return;
        }

        var keyType = SelectedKeyType switch
        {
            var s when s.StartsWith("Ed25519", StringComparison.Ordinal) => SshKeyType.Ed25519,
            var s when s.StartsWith("RSA 4096", StringComparison.Ordinal) => SshKeyType.Rsa4096,
            var s when s.StartsWith("RSA 2048", StringComparison.Ordinal) => SshKeyType.Rsa2048,
            var s when s.StartsWith("ECDSA P-256", StringComparison.Ordinal) => SshKeyType.EcdsaP256,
            var s when s.StartsWith("ECDSA P-384", StringComparison.Ordinal) => SshKeyType.EcdsaP384,
            var s when s.StartsWith("ECDSA P-521", StringComparison.Ordinal) => SshKeyType.EcdsaP521,
            _ => SshKeyType.MlDsa44Ed25519
        };

        try
        {
            var name = string.IsNullOrWhiteSpace(NewKeyName)
                ? $"key-{DateTime.Now:yyyyMMdd-HHmmss}"
                : NewKeyName.Trim();

            var created = _keyService.GenerateKey(name, keyType);
            await _mainViewModel.AddManagedKeyAsync(created);
            NewKeyName = string.Empty;
            SyncSecurityState();
            StatusMessage = $"Created {created.AlgorithmDisplay} key '{created.Name}' ({created.Fingerprint}).";
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to create key: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ImportKeyAsync()
    {
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;

        if (_profileStorageService.IsLocked)
        {
            ErrorMessage = "Unlock encrypted profile storage first before importing SSH keys.";
            return;
        }

        try
        {
            var filters = new FilePickerFilter[]
            {
                new("SSH Private Keys (*.pem, *.ppk, *.bpk, *.key)", ["*.pem", "*.ppk", "*.bpk", "*.key"]),
                new("All Files", ["*"])
            };

            var picked = await _filePicker.PickAndReadFileAsync("Import SSH Private Key", filters);
            if (picked is null)
            {
                return;
            }

            var (fileName, rawBytes) = picked.Value;
            string? passphrase = null;

            while (true)
            {
                var (imported, needsPassphrase, error) = _keyService.ImportKey(rawBytes, fileName, passphrase);
                if (imported is not null)
                {
                    if (!string.IsNullOrWhiteSpace(NewKeyName))
                    {
                        imported.Name = NewKeyName.Trim();
                        NewKeyName = string.Empty;
                    }

                    await _mainViewModel.AddManagedKeyAsync(imported);
                    SyncSecurityState();
                    StatusMessage = $"Imported {imported.AlgorithmDisplay} key '{imported.Name}' ({imported.Fingerprint}).";
                    return;
                }

                if (!needsPassphrase)
                {
                    ErrorMessage = error;
                    return;
                }

                var entered = await _promptService.PromptAsync(new AuthPromptRequest(
                    "Decrypt Private Key",
                    fileName,
                    passphrase is null ? "This private key is encrypted. Enter its passphrase to import:" : error,
                    "Key passphrase:",
                    IsSecret: true,
                    IsTotp: false));

                if (entered is null)
                {
                    StatusMessage = "Key import canceled.";
                    return;
                }

                passphrase = entered;
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to import key: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task ExportKeyAsync(ManagedSshKey? key)
    {
        if (key is null)
        {
            return;
        }

        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;

        try
        {
            var choice = await _keyExportPrompter.PromptExportOptionsAsync(key.Name);
            if (choice is null)
            {
                return;
            }

            var safeBaseName = string.Concat(key.Name.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
            if (string.IsNullOrWhiteSpace(safeBaseName))
            {
                safeBaseName = "ssh_key";
            }

            if (choice.ExportPrivateKey)
            {
                var content = _keyService.ExportPrivateKeyPem(key, choice.ExportPassword);
                var filters = new FilePickerFilter[]
                {
                    new("PEM Private Key (*.pem)", ["*.pem"]),
                    new("All Files", ["*"])
                };

                var saved = await _filePicker.SaveTextFileAsync(
                    "Export Private Key",
                    $"{safeBaseName}.pem",
                    "pem",
                    content,
                    filters);

                if (!string.IsNullOrWhiteSpace(saved))
                {
                    var protectedLabel = string.IsNullOrEmpty(choice.ExportPassword) ? "unencrypted" : "password-encrypted";
                    StatusMessage = $"Exported {protectedLabel} private key to {saved}";
                }
            }
            else
            {
                var content = _keyService.ExportPublicKey(key);
                var filters = new FilePickerFilter[]
                {
                    new("SSH Public Key (*.pub)", ["*.pub"]),
                    new("All Files", ["*"])
                };

                var saved = await _filePicker.SaveTextFileAsync(
                    "Export Public Key",
                    $"{safeBaseName}.pub",
                    "pub",
                    content,
                    filters);

                if (!string.IsNullOrWhiteSpace(saved))
                {
                    StatusMessage = $"Exported OpenSSH public key to {saved}";
                }
            }
        }
        catch (Exception ex)
        {
            ErrorMessage = $"Failed to export key: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task CopyPublicKeyAsync(ManagedSshKey? key)
    {
        if (key is null)
        {
            return;
        }

        await _clipboard.SetTextAsync(_keyService.ExportPublicKey(key));
        StatusMessage = $"Copied public key for '{key.Name}' to clipboard.";
    }

    [RelayCommand]
    private async Task DeleteKeyAsync(ManagedSshKey? key)
    {
        if (key is null)
        {
            return;
        }

        await _mainViewModel.DeleteManagedKeyAsync(key);
        SyncSecurityState();
        StatusMessage = $"Removed SSH key '{key.Name}'.";
    }

    [RelayCommand]
    private void GoBack()
    {
        _mainViewModel.GoBack();
    }
}
