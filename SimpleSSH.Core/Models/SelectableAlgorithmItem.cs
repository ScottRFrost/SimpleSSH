using CommunityToolkit.Mvvm.ComponentModel;

namespace SimpleSSH.Core.Models;

/// <summary>
/// Represents an ordered, checkable SSH algorithm entry for profile negotiation preferences.
/// </summary>
public partial class SelectableAlgorithmItem : ObservableObject
{
    public SelectableAlgorithmItem(
        string name,
        bool isSelected = true,
        bool isInsecure = false,
        bool isPostQuantum = false)
    {
        Name = name;
        IsSelected = isSelected;
        IsInsecure = isInsecure;
        IsPostQuantum = isPostQuantum;
    }

    public string Name { get; }

    public bool IsInsecure { get; }

    public bool IsPostQuantum { get; }

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}
