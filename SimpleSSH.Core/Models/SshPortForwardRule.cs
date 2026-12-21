using System.Text.Json.Serialization;
using CommunityToolkit.Mvvm.ComponentModel;

namespace SimpleSSH.Core.Models;

public enum PortForwardType
{
    Local,
    Remote,
    Dynamic
}

/// <summary>
/// Represents an SSH port forwarding tunnel (-L, -R, or -D) associated with a profile.
/// </summary>
public partial class SshPortForwardRule : ObservableObject
{
    public SshPortForwardRule()
    {
        StatusText = "Stopped";
    }

    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ProfileId { get; set; }

    public string ProfileName { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public PortForwardType ForwardType { get; set; } = PortForwardType.Local;

    public string BoundHost { get; set; } = "127.0.0.1";

    public int BoundPort { get; set; } = 8080;

    public string TargetHost { get; set; } = "127.0.0.1";

    public int TargetPort { get; set; } = 80;

    private bool _autoStart = true;

    public bool AutoStart
    {
        get => _autoStart;
        set
        {
            if (SetProperty(ref _autoStart, value))
            {
                OnPropertyChanged(nameof(AutoStartButtonText));
            }
        }
    }

    [JsonIgnore]
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToggleButtonText))]
    [NotifyPropertyChangedFor(nameof(StatusColor))]
    public partial bool IsActive { get; set; }

    [JsonIgnore]
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ToggleButtonText))]
    [NotifyPropertyChangedFor(nameof(StatusColor))]
    public partial bool IsReconnecting { get; set; }

    [JsonIgnore]
    [ObservableProperty]
    public partial string StatusText { get; set; }

    [JsonIgnore]
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConnectionBadgeText))]
    [NotifyPropertyChangedFor(nameof(ConnectionBadgeColor))]
    public partial bool IsProfileConnected { get; set; }

    [JsonIgnore]
    public string TypeBadge => ForwardType switch
    {
        PortForwardType.Remote => "REMOTE (-R)",
        PortForwardType.Dynamic => "DYNAMIC (-D)",
        _ => "LOCAL (-L)"
    };

    [JsonIgnore]
    public string MappingSummary => ForwardType switch
    {
        PortForwardType.Dynamic => $"SOCKS5 {BoundHost}:{BoundPort}",
        PortForwardType.Remote => $"Remote {BoundHost}:{BoundPort} ➔ {TargetHost}:{TargetPort}",
        _ => $"{BoundHost}:{BoundPort} ➔ {TargetHost}:{TargetPort}"
    };

    [JsonIgnore]
    public string CliEquivalent => ForwardType switch
    {
        PortForwardType.Dynamic => $"-D {BoundHost}:{BoundPort}",
        PortForwardType.Remote => $"-R {BoundHost}:{BoundPort}:{TargetHost}:{TargetPort}",
        _ => $"-L {BoundHost}:{BoundPort}:{TargetHost}:{TargetPort}"
    };

    [JsonIgnore]
    public string ToggleButtonText => (IsActive || IsReconnecting) ? "Disconnect" : "Connect";

    [JsonIgnore]
    public string AutoStartButtonText => AutoStart ? "Auto-Connect: On" : "Auto-Connect: Off";

    [JsonIgnore]
    public string StatusColor => IsActive ? "#6CCB5F" : (IsReconnecting ? "#FCE100" : "#8A8A8A");

    [JsonIgnore]
    public string ConnectionBadgeText => IsProfileConnected ? "Connected" : "Offline";

    [JsonIgnore]
    public string ConnectionBadgeColor => IsProfileConnected ? "#6CCB5F" : "#858585";

    public SshPortForwardRule Clone() => new()
    {
        Id = Id,
        ProfileId = ProfileId,
        ProfileName = ProfileName,
        Name = Name,
        ForwardType = ForwardType,
        BoundHost = BoundHost,
        BoundPort = BoundPort,
        TargetHost = TargetHost,
        TargetPort = TargetPort,
        AutoStart = AutoStart
    };
}
