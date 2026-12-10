using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using SimpleSSH.Core.Models;

namespace SimpleSSH.Views;

/// <summary>
/// Modal desktop dialog displaying per-profile sync diffs and deletions so users can confirm before applying changes.
/// </summary>
public partial class ProfileSyncReviewDialog : Window
{
    private readonly Dictionary<Guid, ProfileSyncDecision> _decisions = [];

    public ProfileSyncReviewDialog()
    {
        InitializeComponent();
    }

    public ProfileSyncReviewDialog(ProfileSyncReviewRequest request) : this()
    {
        TargetLabelText.Text = $"Target: {request.SyncTargetLabel}";
        _decisions = PopulateReviewCards(ItemsHost, request, AutoAddBannerText);

        Opened += (_, _) => ConfirmButton.Focus();
    }

    /// <summary>
    /// Populates <paramref name="host"/> with interactive change/deletion cards for <paramref name="request"/>
    /// and returns a mutable per-profile decision dictionary updated live as the user chooses radio actions.
    /// </summary>
    internal static Dictionary<Guid, ProfileSyncDecision> PopulateReviewCards(
        StackPanel host,
        ProfileSyncReviewRequest request,
        TextBlock? autoAddBannerText)
    {
        host.Children.Clear();
        var decisions = new Dictionary<Guid, ProfileSyncDecision>(request.PendingItems.Count);

        if (autoAddBannerText is not null)
        {
            var autoParts = new List<string>(2);
            if (request.AutoAddedToRemoteCount > 0)
            {
                autoParts.Add($"{request.AutoAddedToRemoteCount} new local profile(s) will be added to remote");
            }
            if (request.AutoAddedToLocalCount > 0)
            {
                autoParts.Add($"{request.AutoAddedToLocalCount} new remote profile(s) will be added locally");
            }

            if (autoParts.Count > 0)
            {
                autoAddBannerText.Text = $"Auto-merge: {string.Join("; ", autoParts)} (no confirmation needed).";
                autoAddBannerText.IsVisible = true;
            }
            else
            {
                autoAddBannerText.IsVisible = false;
            }
        }

        var monoFont = FindFont("MonoFontFamily");
        var surfaceLowBrush = FindBrush("SurfaceLowBrush");
        var outlineBrush = FindBrush("OutlineVariantBrush");
        var onSurfaceVariantBrush = FindBrush("OnSurfaceVariantBrush");
        var primaryBrush = FindBrush("PrimaryBrush");
        var warningBrush = FindBrush("WarningBrush");
        var errorBrush = FindBrush("ErrorBrush");
        var errorContainerBrush = FindBrush("ErrorContainerBrush");
        var successBrush = FindBrush("SuccessBrush");

        foreach (var item in request.PendingItems)
        {
            decisions[item.ProfileId] = item.DefaultDecision;

            var card = new Border();
            card.Classes.Add("fluent-item");
            card.Padding = new Thickness(14, 12);

            var body = new StackPanel { Spacing = 10 };
            card.Child = body;

            // Header row: Profile Name + Endpoint + Kind Badge
            var headerGrid = new Grid
            {
                ColumnDefinitions = ColumnDefinitions.Parse("*,Auto"),
                ColumnSpacing = 10
            };

            var titleStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            titleStack.Children.Add(new TextBlock
            {
                Text = item.ProfileName,
                FontSize = 14,
                FontWeight = FontWeight.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            titleStack.Children.Add(new TextBlock
            {
                Text = item.Endpoint,
                FontFamily = monoFont ?? FontFamily.Default,
                FontSize = 11,
                Foreground = primaryBrush,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            headerGrid.Children.Add(titleStack);

            var (badgeText, badgeFg, badgeBg) = item.Kind switch
            {
                ProfileSyncChangeKind.UpdateLocal => ("UPDATE LOCAL", primaryBrush, surfaceLowBrush),
                ProfileSyncChangeKind.UpdateRemote => ("UPDATE REMOTE", primaryBrush, surfaceLowBrush),
                ProfileSyncChangeKind.Conflict => ("CONFLICT", warningBrush, surfaceLowBrush),
                ProfileSyncChangeKind.DeleteLocal => ("DELETE LOCAL?", errorBrush, errorContainerBrush),
                ProfileSyncChangeKind.DeleteRemote => ("DELETE REMOTE?", errorBrush, errorContainerBrush),
                _ => ("REVIEW", primaryBrush, surfaceLowBrush)
            };

            var badge = new Border
            {
                Background = badgeBg,
                BorderBrush = badgeFg ?? outlineBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 3),
                VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = badgeText,
                    FontSize = 10,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = badgeFg
                }
            };
            Grid.SetColumn(badge, 1);
            headerGrid.Children.Add(badge);
            body.Children.Add(headerGrid);

            body.Children.Add(new TextBlock
            {
                Text = item.Summary,
                FontSize = 12,
                Foreground = onSurfaceVariantBrush,
                TextWrapping = TextWrapping.Wrap
            });

            // Field diffs (UpdateLocal, UpdateRemote, Conflict)
            if (item.FieldChanges.Count > 0)
            {
                var diffBox = new Border
                {
                    Background = surfaceLowBrush,
                    BorderBrush = outlineBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 8)
                };

                var diffGrid = new Grid
                {
                    ColumnDefinitions = ColumnDefinitions.Parse("Auto,*,Auto,*"),
                    ColumnSpacing = 10,
                    RowSpacing = 5
                };

                var (beforeHeader, afterHeader) = item.Kind switch
                {
                    ProfileSyncChangeKind.UpdateLocal => ("Local (Current)", "Remote (Incoming)"),
                    ProfileSyncChangeKind.UpdateRemote => ("Remote (Current)", "Local (Incoming)"),
                    ProfileSyncChangeKind.Conflict => ("Remote", "Local"),
                    _ => ("Before", "After")
                };

                diffGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                AddDiffCell(diffGrid, 0, 0, "Field", FontWeight.SemiBold, 11, onSurfaceVariantBrush, null);
                AddDiffCell(diffGrid, 0, 1, beforeHeader, FontWeight.SemiBold, 11, onSurfaceVariantBrush, null);
                AddDiffCell(diffGrid, 0, 3, afterHeader, FontWeight.SemiBold, 11, onSurfaceVariantBrush, null);

                var rowIndex = 1;
                foreach (var diff in item.FieldChanges)
                {
                    diffGrid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
                    AddDiffCell(diffGrid, rowIndex, 0, diff.FieldName, FontWeight.Medium, 12, onSurfaceVariantBrush, null);
                    AddDiffCell(diffGrid, rowIndex, 1, diff.BeforeValue, FontWeight.Normal, 11, onSurfaceVariantBrush, monoFont);
                    AddDiffCell(diffGrid, rowIndex, 2, "->", FontWeight.Normal, 11, primaryBrush, monoFont);
                    AddDiffCell(diffGrid, rowIndex, 3, diff.AfterValue, FontWeight.Normal, 11, successBrush, monoFont);
                    rowIndex++;
                }

                diffBox.Child = diffGrid;
                body.Children.Add(diffBox);
            }

            // Profile metadata details (DeleteLocal, DeleteRemote)
            if (item.ProfileDetails.Count > 0)
            {
                var detailBox = new Border
                {
                    Background = surfaceLowBrush,
                    BorderBrush = outlineBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(6),
                    Padding = new Thickness(10, 8)
                };

                var detailStack = new StackPanel { Spacing = 3 };
                foreach (var line in item.ProfileDetails)
                {
                    detailStack.Children.Add(new TextBlock
                    {
                        Text = line,
                        FontFamily = monoFont ?? FontFamily.Default,
                        FontSize = 11,
                        Foreground = onSurfaceVariantBrush,
                        TextWrapping = TextWrapping.Wrap
                    });
                }

                detailBox.Child = detailStack;
                body.Children.Add(detailBox);
            }

            // Decision radio buttons
            var groupName = $"SyncDecision_{item.ProfileId:N}";
            var choicesStack = new StackPanel { Spacing = 4, Margin = new Thickness(2, 2, 0, 0) };

            foreach (var (optionDecision, optionText) in GetDecisionOptions(item.Kind))
            {
                var capturedId = item.ProfileId;
                var capturedDecision = optionDecision;
                var rb = new RadioButton
                {
                    GroupName = groupName,
                    IsChecked = item.DefaultDecision == optionDecision,
                    Content = new TextBlock
                    {
                        Text = optionText,
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap
                    }
                };
                rb.IsCheckedChanged += (_, _) =>
                {
                    if (rb.IsChecked == true)
                    {
                        decisions[capturedId] = capturedDecision;
                    }
                };
                choicesStack.Children.Add(rb);
            }

            body.Children.Add(choicesStack);
            host.Children.Add(card);
        }

        return decisions;
    }

    private static IReadOnlyList<(ProfileSyncDecision Decision, string Label)> GetDecisionOptions(ProfileSyncChangeKind kind) => kind switch
    {
        ProfileSyncChangeKind.UpdateLocal =>
        [
            (ProfileSyncDecision.ApplyUpdateLocal, "Apply remote changes to local profile"),
            (ProfileSyncDecision.Skip, "Skip for now (leave both unchanged)")
        ],
        ProfileSyncChangeKind.UpdateRemote =>
        [
            (ProfileSyncDecision.ApplyUpdateRemote, "Apply local changes to remote profile"),
            (ProfileSyncDecision.Skip, "Skip for now (leave both unchanged)")
        ],
        ProfileSyncChangeKind.Conflict =>
        [
            (ProfileSyncDecision.ApplyUpdateRemote, "Keep Local version (overwrite remote profile)"),
            (ProfileSyncDecision.ApplyUpdateLocal, "Keep Remote version (overwrite local profile)"),
            (ProfileSyncDecision.Skip, "Skip for now (leave both unchanged)")
        ],
        ProfileSyncChangeKind.DeleteLocal =>
        [
            (ProfileSyncDecision.DeclineDeleteAndRestore, "Keep profile and ADD it back to remote (decline delete)"),
            (ProfileSyncDecision.AcceptDelete, "Delete local profile (accept delete)")
        ],
        ProfileSyncChangeKind.DeleteRemote =>
        [
            (ProfileSyncDecision.DeclineDeleteAndRestore, "Keep profile and ADD it back to local (decline delete)"),
            (ProfileSyncDecision.AcceptDelete, "Delete remote profile (accept delete)")
        ],
        _ =>
        [
            (ProfileSyncDecision.Skip, "Skip")
        ]
    };

    private static void AddDiffCell(
        Grid grid,
        int row,
        int col,
        string text,
        FontWeight weight,
        double fontSize,
        IBrush? foreground,
        FontFamily? fontFamily)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontWeight = weight,
            FontSize = fontSize,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Top
        };
        if (foreground is not null)
        {
            tb.Foreground = foreground;
        }
        if (fontFamily is not null)
        {
            tb.FontFamily = fontFamily;
        }
        Grid.SetRow(tb, row);
        Grid.SetColumn(tb, col);
        grid.Children.Add(tb);
    }

    private static IBrush? FindBrush(string key) =>
        Application.Current?.TryFindResource(key, out var val) == true ? val as IBrush : null;

    private static FontFamily? FindFont(string key) =>
        Application.Current?.TryFindResource(key, out var val) == true ? val as FontFamily : null;

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close(null);
        }
    }

    private void OnConfirmClicked(object? sender, RoutedEventArgs e)
    {
        Close(new ProfileSyncReviewResponse(new Dictionary<Guid, ProfileSyncDecision>(_decisions)));
    }

    private void OnCancelClicked(object? sender, RoutedEventArgs e)
    {
        Close(null);
    }
}
