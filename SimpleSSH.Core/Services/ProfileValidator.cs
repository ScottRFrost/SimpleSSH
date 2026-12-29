using SimpleSSH.Core.Models;
using SimpleSSH.Core.Security;

namespace SimpleSSH.Core.Services;

/// <summary>
/// Centralizes validation and normalization of SSH profiles and port-forwarding rules.
/// </summary>
public static class ProfileValidator
{
    public sealed record ProfileInput(
        Guid ProfileId,
        string Name,
        string Host,
        int Port,
        string Username,
        bool UsePasswordAuth,
        string SavedPassword,
        bool UsePrivateKey,
        Guid? PrivateKeyId,
        string PrivateKeyPath,
        string SavedPassphrase,
        bool UseKeyboardInteractive,
        bool UseTotp,
        string TotpSecret,
        int TimeoutSeconds,
        int ChannelCloseTimeoutSeconds,
        int KeepAliveIntervalSeconds,
        int RetryAttempts,
        int MaxSessions,
        string EncodingName,
        string ProxyType,
        string ProxyHost,
        int ProxyPort,
        string ProxyUsername,
        string ProxyPassword,
        string TerminalName,
        int Columns,
        int Rows,
        int TerminalWidthPixels,
        int TerminalHeightPixels,
        int ShellBufferSize,
        List<string> EnabledEncryptions,
        List<string> EnabledKeyExchangeAlgorithms,
        List<string> EnabledHostKeyAlgorithms,
        List<string> EnabledHmacAlgorithms,
        bool EnableCompression,
        bool TrustAllHostKeys,
        string ExpectedHostKeyFingerprint,
        List<SshPortForwardRule> PortForwards,
        DateTimeOffset? LastConnected,
        Guid? JumpHostProfileId = null,
        bool AllowOsc52Write = true,
        bool AllowOsc52Read = false,
        bool EnableDynamicTitle = true,
        bool EnableSynchronizedOutput = true,
        bool EnableFocusReporting = true,
        bool EnableKittyKeyboard = true,
        bool EnableHyperlinks = true,
        bool EnableBellAndNotifications = true,
        bool EnablePtyUtf8Mode = true,
        bool EnableTcpKeepAlive = true,
        bool EnableActiveConnectionProbe = true);

    public static (SshConnectionProfile? Profile, string Error) ValidateAndBuildProfile(ProfileInput input)
    {
        var trimmedHost = input.Host.Trim();
        var trimmedUser = input.Username.Trim();

        if (string.IsNullOrWhiteSpace(trimmedHost))
        {
            return (null, "Host / IP address is required.");
        }

        if (string.IsNullOrWhiteSpace(trimmedUser))
        {
            return (null, "Username is required.");
        }

        if (input.Port is < 1 or > 65535)
        {
            return (null, "Port must be between 1 and 65535.");
        }

        if (!input.UsePasswordAuth && !input.UsePrivateKey && !input.UseKeyboardInteractive && !input.UseTotp)
        {
            return (null, "Enable at least one authentication method.");
        }

        if (input.UseTotp && !string.IsNullOrWhiteSpace(input.TotpSecret) &&
            !TotpGenerator.TryParse(input.TotpSecret, out _, out var totpError))
        {
            return (null, totpError);
        }

        var isProxyEnabled = !string.Equals(input.ProxyType, "None", StringComparison.OrdinalIgnoreCase);
        if (isProxyEnabled && string.IsNullOrWhiteSpace(input.ProxyHost))
        {
            return (null, "Proxy host is required when a proxy type is selected.");
        }

        if (input.EnabledEncryptions.Count == 0 ||
            input.EnabledKeyExchangeAlgorithms.Count == 0 ||
            input.EnabledHostKeyAlgorithms.Count == 0 ||
            input.EnabledHmacAlgorithms.Count == 0)
        {
            return (null, "At least one encryption, key exchange, host key, and HMAC algorithm must be selected.");
        }

        if (input.JumpHostProfileId.HasValue &&
            input.ProfileId != Guid.Empty &&
            input.JumpHostProfileId.Value == input.ProfileId)
        {
            return (null, "A profile cannot use itself as its own SSH jump host.");
        }

        var profileName = string.IsNullOrWhiteSpace(input.Name)
            ? $"{trimmedUser}@{trimmedHost}"
            : input.Name.Trim();

        var profile = new SshConnectionProfile
        {
            Id = input.ProfileId == Guid.Empty ? Guid.NewGuid() : input.ProfileId,
            Name = profileName,
            Host = trimmedHost,
            Port = input.Port,
            Username = trimmedUser,
            UsePasswordAuth = input.UsePasswordAuth,
            SavedPassword = input.SavedPassword ?? string.Empty,
            UsePrivateKey = input.UsePrivateKey,
            PrivateKeyId = input.PrivateKeyId,
            PrivateKeyPath = input.PrivateKeyPath.Trim(),
            SavedPassphrase = input.SavedPassphrase ?? string.Empty,
            UseKeyboardInteractive = input.UseKeyboardInteractive,
            UseTotp = input.UseTotp,
            TotpSecret = input.TotpSecret.Trim(),
            TimeoutSeconds = Math.Clamp(input.TimeoutSeconds, 1, 600),
            ChannelCloseTimeoutSeconds = Math.Clamp(input.ChannelCloseTimeoutSeconds, 1, 120),
            KeepAliveIntervalSeconds = Math.Clamp(input.KeepAliveIntervalSeconds, 0, 3600),
            RetryAttempts = Math.Clamp(input.RetryAttempts, 1, 50),
            MaxSessions = Math.Clamp(input.MaxSessions, 1, 100),
            EncodingName = string.IsNullOrWhiteSpace(input.EncodingName) ? "utf-8" : input.EncodingName,
            ProxyType = string.IsNullOrWhiteSpace(input.ProxyType) ? "None" : input.ProxyType,
            ProxyHost = input.ProxyHost.Trim(),
            ProxyPort = input.ProxyPort is > 0 and <= 65535 ? input.ProxyPort : 1080,
            ProxyUsername = input.ProxyUsername.Trim(),
            ProxyPassword = input.ProxyPassword ?? string.Empty,
            JumpHostProfileId = input.JumpHostProfileId,
            TerminalName = string.IsNullOrWhiteSpace(input.TerminalName) ? "xterm-256color" : input.TerminalName.Trim(),
            Columns = Math.Clamp(input.Columns, 20, 500),
            Rows = Math.Clamp(input.Rows, 5, 200),
            TerminalWidthPixels = Math.Clamp(input.TerminalWidthPixels, 100, 7680),
            TerminalHeightPixels = Math.Clamp(input.TerminalHeightPixels, 100, 4320),
            ShellBufferSize = Math.Clamp(input.ShellBufferSize, 512, 65536),
            AllowOsc52Write = input.AllowOsc52Write,
            AllowOsc52Read = input.AllowOsc52Read,
            EnableDynamicTitle = input.EnableDynamicTitle,
            EnableSynchronizedOutput = input.EnableSynchronizedOutput,
            EnableFocusReporting = input.EnableFocusReporting,
            EnableKittyKeyboard = input.EnableKittyKeyboard,
            EnableHyperlinks = input.EnableHyperlinks,
            EnableBellAndNotifications = input.EnableBellAndNotifications,
            EnablePtyUtf8Mode = input.EnablePtyUtf8Mode,
            EnableTcpKeepAlive = input.EnableTcpKeepAlive,
            EnableActiveConnectionProbe = input.EnableActiveConnectionProbe,
            EnabledEncryptions = [.. input.EnabledEncryptions],
            EnabledKeyExchangeAlgorithms = [.. input.EnabledKeyExchangeAlgorithms],
            EnabledHostKeyAlgorithms = [.. input.EnabledHostKeyAlgorithms],
            EnabledHmacAlgorithms = [.. input.EnabledHmacAlgorithms],
            PreferredEncryption = input.EnabledEncryptions[0],
            PreferredKeyExchange = input.EnabledKeyExchangeAlgorithms[0],
            PreferredHostKeyAlgorithm = input.EnabledHostKeyAlgorithms[0],
            PreferredHmacAlgorithm = input.EnabledHmacAlgorithms[0],
            EnableCompression = input.EnableCompression,
            TrustAllHostKeys = input.TrustAllHostKeys,
            ExpectedHostKeyFingerprint = input.ExpectedHostKeyFingerprint.Trim(),
            PortForwards = input.PortForwards.Select(pf => pf.Clone()).ToList(),
            LastConnected = input.LastConnected
        };

        return (profile, string.Empty);
    }

    public static (SshPortForwardRule? Rule, string Error) ValidateAndBuildPortForward(
        SshConnectionProfile? selectedProfile,
        string selectedForwardType,
        string ruleName,
        string boundHost,
        int boundPort,
        string targetHost,
        int targetPort,
        bool autoStart)
    {
        if (selectedProfile is null)
        {
            return (null, "Select a saved SSH profile to attach this port forward to.");
        }

        if (boundPort is < 1 or > 65535)
        {
            return (null, "Bound port must be between 1 and 65535.");
        }

        var forwardType = selectedForwardType switch
        {
            var s when s.StartsWith("Remote", StringComparison.OrdinalIgnoreCase) => PortForwardType.Remote,
            var s when s.StartsWith("Dynamic", StringComparison.OrdinalIgnoreCase) => PortForwardType.Dynamic,
            _ => PortForwardType.Local
        };

        if (forwardType != PortForwardType.Dynamic)
        {
            if (string.IsNullOrWhiteSpace(targetHost))
            {
                return (null, "Target host is required for local and remote forwards.");
            }

            if (targetPort is < 1 or > 65535)
            {
                return (null, "Target port must be between 1 and 65535.");
            }
        }

        var cleanBoundHost = string.IsNullOrWhiteSpace(boundHost) ? "127.0.0.1" : boundHost.Trim();
        var cleanTargetHost = string.IsNullOrWhiteSpace(targetHost) ? "127.0.0.1" : targetHost.Trim();
        var defaultRuleName = forwardType == PortForwardType.Dynamic
            ? $"SOCKS :{boundPort}"
            : $"{boundPort} -> {cleanTargetHost}:{targetPort}";

        var rule = new SshPortForwardRule
        {
            ProfileId = selectedProfile.Id,
            ProfileName = string.IsNullOrWhiteSpace(selectedProfile.Name)
                ? selectedProfile.DisplayEndpoint
                : selectedProfile.Name,
            Name = string.IsNullOrWhiteSpace(ruleName) ? defaultRuleName : ruleName.Trim(),
            ForwardType = forwardType,
            BoundHost = cleanBoundHost,
            BoundPort = boundPort,
            TargetHost = cleanTargetHost,
            TargetPort = targetPort,
            AutoStart = autoStart
        };

        return (rule, string.Empty);
    }
}
