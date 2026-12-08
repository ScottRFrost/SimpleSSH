using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SimpleSSH.Core.Abstractions;
using SimpleSSH.Core.Models;
using SimpleSSH.Core.Services;

namespace SimpleSSH.Core.ViewModels;

/// <summary>
/// ViewModel for inspecting and managing SSH port forwards across saved/connected profiles.
/// </summary>
public partial class PortForwardsViewModel : ObservableObject
{
    private readonly MainViewModel _mainViewModel;
    private readonly IUiDispatcher _uiDispatcher;
    private readonly IConfirmationPrompter _confirmationPrompter;

    public PortForwardsViewModel(
        MainViewModel mainViewModel,
        IUiDispatcher uiDispatcher,
        IConfirmationPrompter confirmationPrompter)
    {
        _mainViewModel = mainViewModel;
        _uiDispatcher = uiDispatcher;
        _confirmationPrompter = confirmationPrompter;
        _mainViewModel.PropertyChanged += OnMainViewModelPropertyChanged;

        RuleName = string.Empty;
        SelectedForwardType = "Local (-L)";
        BoundHost = "127.0.0.1";
        BoundPort = 8080;
        TargetHost = "127.0.0.1";
        TargetPort = 80;
        AutoStart = true;
        StatusMessage = string.Empty;
        ErrorMessage = string.Empty;
        SummaryText = string.Empty;
    }

    public ObservableCollection<SshPortForwardRule> PortForwards => _mainViewModel.AllPortForwards;

    public ObservableCollection<SshConnectionProfile> AvailableProfiles => _mainViewModel.SavedProfiles;

    public string[] ForwardTypeOptions { get; } =
    [
        "Local (-L)",
        "Remote (-R)",
        "Dynamic SOCKS (-D)"
    ];

    [ObservableProperty]
    public partial SshConnectionProfile? SelectedProfile { get; set; }

    [ObservableProperty]
    public partial string RuleName { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowTargetFields))]
    public partial string SelectedForwardType { get; set; }

    [ObservableProperty]
    public partial string BoundHost { get; set; }

    [ObservableProperty]
    public partial int BoundPort { get; set; }

    [ObservableProperty]
    public partial string TargetHost { get; set; }

    [ObservableProperty]
    public partial int TargetPort { get; set; }

    [ObservableProperty]
    public partial bool AutoStart { get; set; }

    [ObservableProperty]
    public partial string SummaryText { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatus))]
    public partial string StatusMessage { get; set; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasError))]
    public partial string ErrorMessage { get; set; }

    public bool ShowTargetFields => !SelectedForwardType.StartsWith("Dynamic", StringComparison.OrdinalIgnoreCase);

    public bool HasStatus => !string.IsNullOrWhiteSpace(StatusMessage);

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);

    public void Refresh(SshConnectionProfile? preferredProfile = null)
    {
        if (preferredProfile is not null)
        {
            SelectedProfile = AvailableProfiles.FirstOrDefault(p => p.Id == preferredProfile.Id) ?? preferredProfile;
        }
        else if (SelectedProfile is null || !AvailableProfiles.Contains(SelectedProfile))
        {
            var activeTabProfileId = _mainViewModel.SelectedTab?.SourceProfileId;
            SelectedProfile = activeTabProfileId is not null
                ? AvailableProfiles.FirstOrDefault(p => p.Id == activeTabProfileId) ?? AvailableProfiles.FirstOrDefault()
                : AvailableProfiles.FirstOrDefault();
        }

        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;
        UpdateSummary();
    }

    [RelayCommand]
    private async Task AddPortForwardAsync()
    {
        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;

        var (rule, error) = ProfileValidator.ValidateAndBuildPortForward(
            SelectedProfile,
            SelectedForwardType,
            RuleName,
            BoundHost,
            BoundPort,
            TargetHost,
            TargetPort,
            AutoStart);

        if (rule is null || SelectedProfile is null)
        {
            ErrorMessage = error;
            return;
        }

        await _mainViewModel.AddPortForwardRuleAsync(SelectedProfile, rule);

        RuleName = string.Empty;
        if (rule.AutoStart)
        {
            var (success, connectError) = await _mainViewModel.TogglePortForwardAsync(rule);
            if (success)
            {
                StatusMessage = $"Added and connected {rule.TypeBadge} rule '{rule.Name}' to {rule.ProfileName}.";
            }
            else
            {
                ErrorMessage = $"Added rule '{rule.Name}', but immediate connect failed: {connectError}";
            }
        }
        else
        {
            StatusMessage = $"Added {rule.TypeBadge} rule '{rule.Name}' to {rule.ProfileName}.";
        }

        UpdateSummary();
    }

    [RelayCommand]
    private async Task TogglePortForwardAsync(SshPortForwardRule? rule)
    {
        if (rule is null)
        {
            return;
        }

        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;

        var (success, error) = await _mainViewModel.TogglePortForwardAsync(rule);
        if (!success && !string.IsNullOrWhiteSpace(error))
        {
            ErrorMessage = error;
        }
        else
        {
            StatusMessage = rule.IsActive
                ? $"Connected {rule.TypeBadge} '{rule.Name}' over shared SSH connection."
                : $"Disconnected '{rule.Name}'.";
        }

        UpdateSummary();
    }

    [RelayCommand]
    private async Task ToggleAutoStartAsync(SshPortForwardRule? rule)
    {
        if (rule is null)
        {
            return;
        }

        ErrorMessage = string.Empty;
        StatusMessage = string.Empty;

        await _mainViewModel.TogglePortForwardAutoStartAsync(rule);
        StatusMessage = rule.AutoStart
            ? $"Enabled auto-connect on startup for '{rule.Name}'."
            : $"Disabled auto-connect on startup for '{rule.Name}'.";
    }

    [RelayCommand]
    private async Task DeletePortForwardAsync(SshPortForwardRule? rule)
    {
        if (rule is null)
        {
            return;
        }

        var confirmed = await _confirmationPrompter.ConfirmAsync(
            "Delete Port Forward",
            $"Are you sure you want to delete port forward '{rule.Name}' ({rule.MappingSummary})?",
            "Delete",
            isDestructive: true);

        if (!confirmed)
        {
            return;
        }

        await _mainViewModel.DisconnectPortForwardAsync(rule);
        PopulateFormFromRule(rule);
        await _mainViewModel.DeletePortForwardRuleAsync(rule);
        StatusMessage = $"Removed port forward '{rule.Name}' and copied its settings into the form above.";
        UpdateSummary();
    }

    private void PopulateFormFromRule(SshPortForwardRule rule)
    {
        SelectedProfile = AvailableProfiles.FirstOrDefault(p => p.Id == rule.ProfileId) ?? SelectedProfile;
        SelectedForwardType = rule.ForwardType switch
        {
            PortForwardType.Remote => "Remote (-R)",
            PortForwardType.Dynamic => "Dynamic SOCKS (-D)",
            _ => "Local (-L)"
        };
        RuleName = rule.Name;
        BoundHost = rule.BoundHost;
        BoundPort = rule.BoundPort;
        TargetHost = rule.TargetHost;
        TargetPort = rule.TargetPort;
        AutoStart = rule.AutoStart;
    }

    [RelayCommand]
    private void GoBack()
    {
        _mainViewModel.GoBack();
    }

    private void OnMainViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.WindowTitle))
        {
            _uiDispatcher.Post(UpdateSummary);
        }
    }

    private void UpdateSummary()
    {
        var serverConnections = _mainViewModel.ActiveServerConnectionCount;
        var connectedCount = _mainViewModel.Tabs.Count(t => t.IsConnected);
        var activeCount = PortForwards.Count(pf => pf.IsActive);
        SummaryText = $"{serverConnections} SSH connection(s) • {connectedCount} terminal(s) • {activeCount} active forward(s)";
    }
}
