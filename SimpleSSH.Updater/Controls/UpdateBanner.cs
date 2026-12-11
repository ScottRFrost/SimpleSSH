using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using SimpleSSH.Updater.Factories;
using SimpleSSH.Updater.ViewModels;

namespace SimpleSSH.Updater.Controls;

/// <summary>
/// Self-contained "update available" banner. Place it anywhere; it checks once when attached and stays collapsed unless an update exists.
/// </summary>
public sealed class UpdateBanner : UserControl
{
    /// <summary>View model holding the banner state and actions.</summary>
    private readonly UpdateBannerViewModel _viewModel;

    /// <summary>Text showing the update message.</summary>
    private readonly TextBlock _messageText = new() { VerticalAlignment = VerticalAlignment.Center };

    /// <summary>Text showing the last error, hidden when there is none.</summary>
    private readonly TextBlock _errorText = new() { Foreground = Brushes.Salmon, IsVisible = false };

    /// <summary>Button that performs the update action.</summary>
    private readonly Button _actionButton = new() { VerticalAlignment = VerticalAlignment.Center };

    /// <summary>Button that dismisses the banner.</summary>
    private readonly Button _dismissButton = new() { Content = "Later", VerticalAlignment = VerticalAlignment.Center };

    /// <summary>Cancellation source scoped to the banner's lifetime.</summary>
    private readonly CancellationTokenSource _lifetime = new();

    /// <summary>Whether the one-time update check has been started.</summary>
    private bool _checkStarted;

    /// <summary>Creates a banner using the platform-appropriate update service for the shipped repository.</summary>
    public UpdateBanner()
        : this(AppUpdaterFactory.Create(UpdaterOptions.Default, NullLoggerFactory.Instance))
    {
    }

    /// <summary>Creates a banner around the supplied update service.</summary>
    /// <param name="updateService">The update service to drive the banner.</param>
    internal UpdateBanner(IAppUpdateService updateService)
    {
        _viewModel = new UpdateBannerViewModel(updateService, OpenUrlAsync);

        _viewModel.Changed += (_, _) => Dispatcher.UIThread.Post(Render);

        _actionButton.Click += async (_, _) =>
        {
            try
            {
                await _viewModel.ActAsync(_lifetime.Token).ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                // Banner is going away; nothing to report.
            }
        };

        _dismissButton.Click += (_, _) => _viewModel.Dismiss();

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { _messageText, _actionButton, _dismissButton },
        };

        Content = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#1F3A5F")),
            BorderBrush = new SolidColorBrush(Color.Parse("#3C6BA8")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 8),
            Child = new StackPanel
            {
                Spacing = 4,
                Children = { buttons, _errorText },
            },
        };

        IsVisible = false;
    }

    /// <inheritdoc />
    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        if (_checkStarted)
        {
            return;
        }

        _checkStarted = true;

        _ = Task.Run(() => _viewModel.CheckAsync(_lifetime.Token));
    }

    /// <summary>Copies the view model state onto the controls. Must run on the UI thread.</summary>
    private void Render()
    {
        IsVisible = _viewModel.IsVisible;

        _messageText.Text = _viewModel.Message;

        _actionButton.Content = _viewModel.ActionText;

        _actionButton.IsEnabled = !_viewModel.IsBusy;

        _errorText.Text = _viewModel.ErrorText;

        _errorText.IsVisible = !string.IsNullOrEmpty(_viewModel.ErrorText);
    }

    /// <summary>Opens the given URL in the system browser.</summary>
    /// <param name="url">The URL to open.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    private async Task OpenUrlAsync(string url, CancellationToken cancellationToken)
    {
        var topLevel = await Dispatcher.UIThread.InvokeAsync(() => TopLevel.GetTopLevel(this)).GetTask().ConfigureAwait(false);

        if (topLevel is null)
        {
            return;
        }

        _ = await Dispatcher.UIThread.InvokeAsync(() => topLevel.Launcher.LaunchUriAsync(new Uri(url))).ConfigureAwait(false);
    }
}
