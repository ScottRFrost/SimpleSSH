using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace SimpleSSH.Core.Models;

/// <summary>
/// Represents a saved or active SSH connection configuration including all SSH.NET options.
/// </summary>
public class SshConnectionProfile : INotifyPropertyChanged
{
    private bool _isConnected;
    private bool _isSelectedInWorkbench;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Name { get; set; } = string.Empty;

    public string Host { get; set; } = string.Empty;

    public int Port { get; set; } = 22;

    public string Username { get; set; } = string.Empty;

    // Authentication options
    public bool UsePasswordAuth { get; set; } = true;

    public string SavedPassword { get; set; } = string.Empty;

    public bool UsePrivateKey { get; set; }

    public Guid? PrivateKeyId { get; set; }

    public string PrivateKeyPath { get; set; } = string.Empty;

    public string SavedPassphrase { get; set; } = string.Empty;

    public bool UseKeyboardInteractive { get; set; }

    public bool UseTotp { get; set; }

    public string TotpSecret { get; set; } = string.Empty;

    [JsonIgnore]
    public string Passphrase
    {
        get => SavedPassphrase;
        set => SavedPassphrase = value;
    }

    // ConnectionInfo & BaseClient options
    public int TimeoutSeconds { get; set; } = 30;

    public int ChannelCloseTimeoutSeconds { get; set; } = 1;

    public int KeepAliveIntervalSeconds { get; set; } = 30;

    public int RetryAttempts { get; set; } = 10;

    public int MaxSessions { get; set; } = 10;

    public string EncodingName { get; set; } = "utf-8";

    // Proxy settings (Renci.SshNet.ProxyTypes)
    public string ProxyType { get; set; } = "None";

    public string ProxyHost { get; set; } = string.Empty;

    public int ProxyPort { get; set; } = 1080;

    public string ProxyUsername { get; set; } = string.Empty;

    public string ProxyPassword { get; set; } = string.Empty;

    public Guid? JumpHostProfileId { get; set; }

    // ShellStream / PTY options
    public string TerminalName { get; set; } = "xterm-256color";

    public int Columns { get; set; } = 120;

    public int Rows { get; set; } = 40;

    public int TerminalWidthPixels { get; set; } = 800;

    public int TerminalHeightPixels { get; set; } = 600;

    public int ShellBufferSize { get; set; } = 4096;

    // Terminal feature toggles
    public bool AllowOsc52Write { get; set; } = true;

    public bool AllowOsc52Read { get; set; }

    public bool EnableDynamicTitle { get; set; } = true;

    public bool EnableSynchronizedOutput { get; set; } = true;

    public bool EnableFocusReporting { get; set; } = true;

    public bool EnableKittyKeyboard { get; set; } = true;

    public bool EnableHyperlinks { get; set; } = true;

    public bool EnableBellAndNotifications { get; set; } = true;

    public bool EnablePtyUtf8Mode { get; set; } = true;

    public bool EnableTcpKeepAlive { get; set; } = true;

    public bool EnableActiveConnectionProbe { get; set; } = true;

    public Terminal.TerminalFeatureOptions ToTerminalFeatureOptions() => new(
        AllowOsc52Write: AllowOsc52Write,
        AllowOsc52Read: AllowOsc52Read,
        EnableDynamicTitle: EnableDynamicTitle,
        EnableSynchronizedOutput: EnableSynchronizedOutput,
        EnableFocusReporting: EnableFocusReporting,
        EnableKittyKeyboard: EnableKittyKeyboard,
        EnableHyperlinks: EnableHyperlinks,
        EnableBellAndNotifications: EnableBellAndNotifications);

    // Algorithms & Host Key Verification
    public List<string> EnabledEncryptions { get; set; } = [];

    public List<string> EnabledKeyExchangeAlgorithms { get; set; } = [];

    public List<string> EnabledHostKeyAlgorithms { get; set; } = [];

    public List<string> EnabledHmacAlgorithms { get; set; } = [];

    public string PreferredEncryption { get; set; } = "Any (Default)";

    public string PreferredKeyExchange { get; set; } = "Any (Default)";

    public string PreferredHostKeyAlgorithm { get; set; } = "Any (Default)";

    public string PreferredHmacAlgorithm { get; set; } = "Any (Default)";

    public bool EnableCompression { get; set; }

    public bool TrustAllHostKeys { get; set; } = true;

    public string ExpectedHostKeyFingerprint { get; set; } = string.Empty;

    // Port forwarding rules attached to this profile
    public List<SshPortForwardRule> PortForwards { get; set; } = [];

    public DateTimeOffset? LastConnected { get; set; }

    [JsonIgnore]
    public bool IsConnected
    {
        get => _isConnected;
        set
        {
            if (_isConnected != value)
            {
                _isConnected = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonIgnore]
    public bool IsSelectedInWorkbench
    {
        get => _isSelectedInWorkbench;
        set
        {
            if (_isSelectedInWorkbench != value)
            {
                _isSelectedInWorkbench = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonIgnore]
    public string DisplayEndpoint => string.IsNullOrWhiteSpace(Username)
        ? $"{Host}:{Port}"
        : $"{Username}@{Host}:{Port}";

    [JsonIgnore]
    public string AuthSummary
    {
        get
        {
            var parts = new List<string>(4);
            if (UsePrivateKey)
            {
                parts.Add("Key");
            }
            if (UsePasswordAuth)
            {
                parts.Add("Password");
            }
            if (UseTotp)
            {
                parts.Add("TOTP");
            }
            if (UseKeyboardInteractive && !UseTotp)
            {
                parts.Add("Interactive");
            }

            return parts.Count switch
            {
                0 => "Password",
                1 => parts[0] switch
                {
                    "Key" => "Private Key",
                    "Interactive" => "Keyboard-Interactive",
                    _ => parts[0]
                },
                _ => string.Join(" + ", parts)
            };
        }
    }

    /// <summary>
    /// Parses quick-connect strings such as:
    /// "ssh user@host -p 2222", "user@host:2222", "user@host", or "host".
    /// </summary>
    public static bool TryParseQuickConnect(
        string? input,
        out string host,
        out int port,
        out string username)
    {
        host = string.Empty;
        port = 22;
        username = string.Empty;

        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var tokens = input.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            return false;
        }

        var index = 0;
        if (tokens[0].Equals("ssh", StringComparison.OrdinalIgnoreCase))
        {
            index++;
        }

        string? target = null;
        for (var i = index; i < tokens.Length; i++)
        {
            var token = tokens[i];
            if (token == "-p" && i + 1 < tokens.Length)
            {
                if (int.TryParse(tokens[i + 1], out var parsedFlagPort) && parsedFlagPort is > 0 and <= 65535)
                {
                    port = parsedFlagPort;
                }
                i++;
                continue;
            }

            if (token.StartsWith("-p", StringComparison.Ordinal) && token.Length > 2)
            {
                if (int.TryParse(token[2..], out var inlinePort) && inlinePort is > 0 and <= 65535)
                {
                    port = inlinePort;
                }
                continue;
            }

            if (token.StartsWith("-", StringComparison.Ordinal))
            {
                continue;
            }

            target ??= token;
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            return false;
        }

        var atIndex = target.LastIndexOf('@');
        if (atIndex > 0)
        {
            username = target[..atIndex];
            target = target[(atIndex + 1)..];
        }

        var colonIndex = target.LastIndexOf(':');
        if (colonIndex > 0 && target.Count(c => c == ':') == 1)
        {
            var portPart = target[(colonIndex + 1)..];
            if (int.TryParse(portPart, out var parsedColonPort) && parsedColonPort is > 0 and <= 65535)
            {
                port = parsedColonPort;
                target = target[..colonIndex];
            }
        }

        host = target.Trim('[', ']');
        return !string.IsNullOrWhiteSpace(host);
    }

    public SshConnectionProfile Clone() => new()
    {
        Id = Id,
        Name = Name,
        Host = Host,
        Port = Port,
        Username = Username,
        UsePasswordAuth = UsePasswordAuth,
        SavedPassword = SavedPassword,
        UsePrivateKey = UsePrivateKey,
        PrivateKeyId = PrivateKeyId,
        PrivateKeyPath = PrivateKeyPath,
        SavedPassphrase = SavedPassphrase,
        UseKeyboardInteractive = UseKeyboardInteractive,
        UseTotp = UseTotp,
        TotpSecret = TotpSecret,
        TimeoutSeconds = TimeoutSeconds,
        ChannelCloseTimeoutSeconds = ChannelCloseTimeoutSeconds,
        KeepAliveIntervalSeconds = KeepAliveIntervalSeconds,
        RetryAttempts = RetryAttempts,
        MaxSessions = MaxSessions,
        EncodingName = EncodingName,
        ProxyType = ProxyType,
        ProxyHost = ProxyHost,
        ProxyPort = ProxyPort,
        ProxyUsername = ProxyUsername,
        ProxyPassword = ProxyPassword,
        JumpHostProfileId = JumpHostProfileId,
        TerminalName = TerminalName,
        Columns = Columns,
        Rows = Rows,
        TerminalWidthPixels = TerminalWidthPixels,
        TerminalHeightPixels = TerminalHeightPixels,
        ShellBufferSize = ShellBufferSize,
        AllowOsc52Write = AllowOsc52Write,
        AllowOsc52Read = AllowOsc52Read,
        EnableDynamicTitle = EnableDynamicTitle,
        EnableSynchronizedOutput = EnableSynchronizedOutput,
        EnableFocusReporting = EnableFocusReporting,
        EnableKittyKeyboard = EnableKittyKeyboard,
        EnableHyperlinks = EnableHyperlinks,
        EnableBellAndNotifications = EnableBellAndNotifications,
        EnablePtyUtf8Mode = EnablePtyUtf8Mode,
        EnableTcpKeepAlive = EnableTcpKeepAlive,
        EnableActiveConnectionProbe = EnableActiveConnectionProbe,
        EnabledEncryptions = [.. EnabledEncryptions],
        EnabledKeyExchangeAlgorithms = [.. EnabledKeyExchangeAlgorithms],
        EnabledHostKeyAlgorithms = [.. EnabledHostKeyAlgorithms],
        EnabledHmacAlgorithms = [.. EnabledHmacAlgorithms],
        PreferredEncryption = PreferredEncryption,
        PreferredKeyExchange = PreferredKeyExchange,
        PreferredHostKeyAlgorithm = PreferredHostKeyAlgorithm,
        PreferredHmacAlgorithm = PreferredHmacAlgorithm,
        EnableCompression = EnableCompression,
        TrustAllHostKeys = TrustAllHostKeys,
        ExpectedHostKeyFingerprint = ExpectedHostKeyFingerprint,
        PortForwards = PortForwards.Select(pf => pf.Clone()).ToList(),
        LastConnected = LastConnected
    };
}
