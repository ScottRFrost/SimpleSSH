using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SimpleSSH.Core.Abstractions;
using SimpleSSH.Core.Models;
using SimpleSSH.Core.ViewModels;

namespace SimpleSSH.Views;

/// <summary>
/// Root workspace shell managing the tab strip, sidebar navigation, terminal viewport, and mobile modal overlays.
/// </summary>
public partial class MainView : UserControl
{
    private readonly AppCompositionRoot _root;
    private readonly bool _isMobileSingleView;
    private SshTabViewModel? _observedTab;
    private TaskCompletionSource<string?>? _overlayAuthTcs;
    private TaskCompletionSource<KeyExportChoice?>? _overlayExportTcs;
    private TaskCompletionSource<ConnectionExportChoice?>? _overlayConnExportTcs;
    private TaskCompletionSource<ProfileSyncReviewResponse?>? _overlaySyncReviewTcs;
    private Dictionary<Guid, ProfileSyncDecision>? _overlaySyncDecisions;
    private TaskCompletionSource<bool>? _overlayConfirmTcs;
    private bool _wasNarrowLayout;
    private SshTabViewModel? _draggedTab;
    private Point _tabDragStartPoint;
    private bool _isDraggingTab;
    private const double TabDragThreshold = 6.0;

    public MainView()
        : this(new AppCompositionRoot(), isMobileSingleView: false)
    {
    }

    public MainView(AppCompositionRoot root, bool isMobileSingleView)
    {
        _root = root;
        _isMobileSingleView = isMobileSingleView;

        InitializeComponent();

        // Assign each strongly typed subview's DataContext BEFORE setting MainView.DataContext
        // so MainViewModel/SshTabViewModel never transiently cascades into child UserControls.
        EditProfileSubView.DataContext = root.MainViewModel.EditProfile;
        SettingsSubView.DataContext = root.MainViewModel.Settings;
        PortForwardsSubView.DataContext = root.MainViewModel.PortForwards;
        KeyManagerSubView.DataContext = root.MainViewModel.KeyManager;
        TabPortForwardsSubView.DataContext = root.MainViewModel.PortForwards;

        DataContext = root.MainViewModel;

        TerminalViewport.ClipboardService = root.ClipboardService;
        MobileKeysBar.IsVisible = isMobileSingleView;

        if (isMobileSingleView)
        {
            root.AuthPromptService.RegisterSingleViewFallback(ShowOverlayAuthPromptAsync);
            root.KeyExportPrompter.RegisterSingleViewFallback(ShowOverlayKeyExportAsync);
            root.ConnectionExportPrompter.RegisterSingleViewFallback(ShowOverlayConnectionExportAsync);
            root.ProfileSyncReviewPrompter.RegisterSingleViewFallback(ShowOverlaySyncReviewAsync);
            root.ConfirmationService.RegisterSingleViewFallback(ShowOverlayConfirmAsync);
            root.MainViewModel.IsSessionSidebarExpanded = false;
        }

        AddHandler(KeyDownEvent, OnRootKeyDown, RoutingStrategies.Tunnel);
        AddHandler(TextInputEvent, OnRootTextInput, RoutingStrategies.Tunnel);

        SidebarProfilesScrollViewer.PropertyChanged += OnSidebarScrollViewerPropertyChanged;
        root.MainViewModel.PropertyChanged += OnMainViewModelPropertyChanged;
        root.MainViewModel.ActiveTabFocusRequested += OnActiveTabFocusRequested;
        AttachToTab(root.MainViewModel.SelectedTab);
    }

    /// <summary>
    /// Detaches event handlers and disposes the terminal Skia renderer on desktop shutdown.
    /// </summary>
    public void Shutdown()
    {
        SidebarProfilesScrollViewer.PropertyChanged -= OnSidebarScrollViewerPropertyChanged;
        _root.MainViewModel.PropertyChanged -= OnMainViewModelPropertyChanged;
        _root.MainViewModel.ActiveTabFocusRequested -= OnActiveTabFocusRequested;
        AttachToTab(null);
        TerminalViewport.DisposeRenderer();
    }

    private void OnSidebarScrollViewerPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == ScrollViewer.ExtentProperty || e.Property == ScrollViewer.ViewportProperty)
        {
            var isScrollable = SidebarProfilesScrollViewer.Extent.Height > SidebarProfilesScrollViewer.Viewport.Height + 2.0;
            if (_root.MainViewModel.IsProfileListScrollable != isScrollable)
            {
                _root.MainViewModel.IsProfileListScrollable = isScrollable;
            }
        }
    }

    private TopLevel? _attachedTopLevel;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (_isMobileSingleView)
        {
            _attachedTopLevel = TopLevel.GetTopLevel(this);
            if (_attachedTopLevel is not null)
            {
                _attachedTopLevel.BackRequested += OnMobileBackRequested;
            }

            _ = _root.MainViewModel.InitializeAsync();
        }
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        if (_attachedTopLevel is not null)
        {
            _attachedTopLevel.BackRequested -= OnMobileBackRequested;
            _attachedTopLevel = null;
        }
        base.OnDetachedFromVisualTree(e);
    }

    private void OnMobileBackRequested(object? sender, RoutedEventArgs e)
    {
        if (SingleViewConfirmOverlay.IsVisible)
        {
            e.Handled = true;
            OnOverlayConfirmCancelClicked(sender, e);
            return;
        }

        if (SingleViewConnectionExportOverlay.IsVisible)
        {
            e.Handled = true;
            OnOverlayConnExportCancelClicked(sender, e);
            return;
        }

        if (SingleViewSyncReviewOverlay.IsVisible)
        {
            e.Handled = true;
            OnOverlaySyncReviewCancelClicked(sender, e);
            return;
        }

        if (SingleViewKeyExportOverlay.IsVisible)
        {
            e.Handled = true;
            OnOverlayExportCancelClicked(sender, e);
            return;
        }

        if (SingleViewAuthOverlay.IsVisible)
        {
            e.Handled = true;
            OnOverlayAuthCancelClicked(sender, e);
            return;
        }

        if (_root.MainViewModel.GoBack())
        {
            e.Handled = true;
        }
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);

        var narrow = e.NewSize.Width < 860;
        if (narrow != _wasNarrowLayout)
        {
            _wasNarrowLayout = narrow;
            NavSidebarBorder.Width = narrow ? 220 : 288;
        }
    }

    private void OnMainViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.SelectedTab))
        {
            AttachToTab(_root.MainViewModel.SelectedTab);
            FocusActiveWorkspace();
        }
        else if (e.PropertyName == nameof(MainViewModel.CurrentRoute) &&
                 _root.MainViewModel.IsMainRoute)
        {
            FocusActiveWorkspace();
        }
    }

    private void OnActiveTabFocusRequested(object? sender, EventArgs e)
    {
        FocusActiveWorkspace();
    }

    private void AttachToTab(SshTabViewModel? tab)
    {
        if (_observedTab is not null)
        {
            _observedTab.PropertyChanged -= OnObservedTabPropertyChanged;
            _observedTab.AuthPromptShown -= OnTabAuthPromptShown;
            _observedTab.FocusTerminalRequested -= OnTabFocusTerminalRequested;
            _observedTab.SearchBoxFocusRequested -= OnTabSearchBoxFocusRequested;
            _observedTab.QuickExecFocusRequested -= OnTabQuickExecFocusRequested;
        }

        _observedTab = tab;

        if (_observedTab is not null)
        {
            _observedTab.PropertyChanged += OnObservedTabPropertyChanged;
            _observedTab.AuthPromptShown += OnTabAuthPromptShown;
            _observedTab.FocusTerminalRequested += OnTabFocusTerminalRequested;
            _observedTab.SearchBoxFocusRequested += OnTabSearchBoxFocusRequested;
            _observedTab.QuickExecFocusRequested += OnTabQuickExecFocusRequested;
            UpdateInlineAuthPasswordMask(_observedTab);
        }

        SyncDynamicTabHosts(_observedTab);
    }

    private void SyncDynamicTabHosts(SshTabViewModel? tab)
    {
        if (tab?.SftpSession is { } sftpVm)
        {
            if (SftpTabHost.Child is not SftpBrowserView existing || !ReferenceEquals(existing.DataContext, sftpVm))
            {
                SftpTabHost.Child = new SftpBrowserView { DataContext = sftpVm };
            }
        }
        else
        {
            SftpTabHost.Child = null;
        }

        if (tab?.EditProfileSession is { } editVm)
        {
            if (EditProfileTabHost.Child is not EditProfileView existing || !ReferenceEquals(existing.DataContext, editVm))
            {
                EditProfileTabHost.Child = new EditProfileView { DataContext = editVm };
            }
        }
        else
        {
            EditProfileTabHost.Child = null;
        }
    }

    private void OnTabFocusTerminalRequested(object? sender, EventArgs e)
    {
        if (ReferenceEquals(sender, _root.MainViewModel.SelectedTab))
        {
            FocusTerminalViewport();
        }
    }

    private void OnObservedTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not SshTabViewModel tab)
        {
            return;
        }

        if (e.PropertyName == nameof(SshTabViewModel.IsAuthPromptSecret))
        {
            UpdateInlineAuthPasswordMask(tab);
        }

        if (e.PropertyName is nameof(SshTabViewModel.ShowTerminalView) or nameof(SshTabViewModel.State) &&
            tab.ShowTerminalView &&
            tab.IsConnected &&
            _root.MainViewModel.IsMainRoute)
        {
            FocusTerminalViewport();
        }
    }

    private void OnTabAuthPromptShown(object? sender, EventArgs e)
    {
        if (sender is SshTabViewModel tab && ReferenceEquals(tab, _root.MainViewModel.SelectedTab))
        {
            UpdateInlineAuthPasswordMask(tab);
            FocusAuthPromptEntry();
        }
    }

    private void OnTabSearchBoxFocusRequested(object? sender, EventArgs e)
    {
        if (ReferenceEquals(sender, _root.MainViewModel.SelectedTab))
        {
            Dispatcher.UIThread.Post(() =>
            {
                TerminalSearchEntry.Focus();
                TerminalSearchEntry.SelectAll();
            });
        }
    }

    private void OnTabQuickExecFocusRequested(object? sender, EventArgs e)
    {
        if (ReferenceEquals(sender, _root.MainViewModel.SelectedTab))
        {
            Dispatcher.UIThread.Post(() =>
            {
                QuickExecEntry.Focus();
                QuickExecEntry.SelectAll();
            });
        }
    }

    private void OnTerminalSearchKeyDown(object? sender, KeyEventArgs e)
    {
        if (_root.MainViewModel.SelectedTab is not { } tab)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            tab.CloseTerminalSearchCommand.Execute(null);
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift))
            {
                tab.FindPreviousSearchMatchCommand.Execute(null);
            }
            else
            {
                tab.FindNextSearchMatchCommand.Execute(null);
            }
        }
    }

    private void OnQuickExecKeyDown(object? sender, KeyEventArgs e)
    {
        if (_root.MainViewModel.SelectedTab is not { } tab)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            tab.CloseQuickExecCommand.Execute(null);
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            if (tab.RunQuickExecCommand.CanExecute(null))
            {
                tab.RunQuickExecCommand.Execute(null);
            }
        }
    }

    private void UpdateInlineAuthPasswordMask(SshTabViewModel tab)
    {
        Dispatcher.UIThread.Post(() =>
        {
            AuthPromptEntry.PasswordChar = tab.IsAuthPromptSecret ? '●' : '\0';
        });
    }

    private void FocusAuthPromptEntry()
    {
        Dispatcher.UIThread.Post(() => AuthPromptEntry.Focus());
    }

    private void FocusTerminalViewport()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_root.MainViewModel.IsMainRoute &&
                _root.MainViewModel.SelectedTab is { ShowTerminalView: true })
            {
                if (!TerminalViewport.Focus())
                {
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (_root.MainViewModel.IsMainRoute &&
                            _root.MainViewModel.SelectedTab is { ShowTerminalView: true })
                        {
                            TerminalViewport.Focus();
                        }
                    }, DispatcherPriority.Background);
                }
            }
        }, DispatcherPriority.Loaded);
    }

    private void FocusActiveWorkspace()
    {
        var selectedTab = _root.MainViewModel.SelectedTab;
        if (selectedTab is null)
        {
            return;
        }

        // Ensure the selected tab is scrolled into view inside the top tab strip.
        var tabIndex = _root.MainViewModel.Tabs.IndexOf(selectedTab);
        if (tabIndex >= 0)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (TabStripItemsControl.ContainerFromIndex(tabIndex) is Control tabContainer)
                {
                    tabContainer.BringIntoView();
                }
            }, DispatcherPriority.Loaded);
        }

        if (!_root.MainViewModel.IsMainRoute)
        {
            return;
        }

        if (selectedTab is { ShowTerminalView: true, IsAuthPromptVisible: true })
        {
            FocusAuthPromptEntry();
        }
        else if (selectedTab is { ShowTerminalView: true })
        {
            FocusTerminalViewport();
        }
        else if (selectedTab.IsConnectionFormVisible)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!_root.MainViewModel.IsMainRoute ||
                    !ReferenceEquals(_root.MainViewModel.SelectedTab, selectedTab) ||
                    !selectedTab.IsConnectionFormVisible)
                {
                    return;
                }

                // Shift keyboard focus out of Settings/PortForwards/KeyManager onto the active tab's form.
                if (selectedTab.SourceProfileId is not null)
                {
                    WorkbenchConnectButton.Focus();
                }
                else
                {
                    WorkbenchHostTextBox.Focus();
                }
            }, DispatcherPriority.Loaded);
        }
    }

    private bool ShouldRouteKeyboardToTerminal([NotNullWhen(true)] out SshTabViewModel? tab)
    {
        tab = null;
        if (!_root.MainViewModel.IsMainRoute ||
            SingleViewAuthOverlay.IsVisible ||
            SingleViewKeyExportOverlay.IsVisible ||
            SingleViewConnectionExportOverlay.IsVisible ||
            SingleViewSyncReviewOverlay.IsVisible ||
            SingleViewConfirmOverlay.IsVisible)
        {
            return false;
        }

        if (_root.MainViewModel.SelectedTab is not { IsSftpTab: false, ShowTerminalView: true, IsConnected: true, IsAuthPromptVisible: false } activeTab)
        {
            return false;
        }

        var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
        if (focused is TextBox or ComboBox)
        {
            return false;
        }

        tab = activeTab;
        return true;
    }

    private void OnRootKeyDown(object? sender, KeyEventArgs e)
    {
        if (_root.MainViewModel.IsMainRoute &&
            _root.MainViewModel.SelectedTab is { ShowTerminalView: true, IsAuthPromptVisible: true } promptTab &&
            e.Key == Key.Escape)
        {
            e.Handled = true;
            promptTab.CancelAuthPromptCommand.Execute(null);
            return;
        }

        if (ShouldRouteKeyboardToTerminal(out _))
        {
            TerminalViewport.HandleKeyDown(e);
        }
    }

    private void OnRootTextInput(object? sender, TextInputEventArgs e)
    {
        if (ShouldRouteKeyboardToTerminal(out _))
        {
            TerminalViewport.HandleTextInput(e);
        }
    }

    private void OnTabBorderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (HasButtonAncestor(e.Source as Visual))
        {
            return;
        }

        if (sender is Control { DataContext: SshTabViewModel tab } &&
            e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _root.MainViewModel.NavigateToMain();
            _root.MainViewModel.SelectTabCommand.Execute(tab);

            if (_root.MainViewModel.Tabs.Count > 1)
            {
                _draggedTab = tab;
                _tabDragStartPoint = e.GetPosition(TabStripItemsControl);
                _isDraggingTab = false;
                // Capture on the ItemsControl container (not the item border) so Tabs.Move preserves capture.
                e.Pointer.Capture(TabStripItemsControl);
            }
        }
    }

    private void OnTabStripPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_draggedTab is null)
        {
            return;
        }

        var point = e.GetCurrentPoint(TabStripItemsControl);
        if (!point.Properties.IsLeftButtonPressed)
        {
            EndTabDrag(e.Pointer);
            return;
        }

        if (!_isDraggingTab)
        {
            if (Math.Abs(point.Position.X - _tabDragStartPoint.X) < TabDragThreshold)
            {
                return;
            }

            _isDraggingTab = true;
            _draggedTab.IsDragging = true;
        }

        var tabs = _root.MainViewModel.Tabs;
        var currentIndex = tabs.IndexOf(_draggedTab);
        if (currentIndex < 0)
        {
            EndTabDrag(e.Pointer);
            return;
        }

        var pointerX = point.Position.X;
        var targetIndex = currentIndex;

        for (var i = 0; i < tabs.Count; i++)
        {
            if (i == currentIndex || TabStripItemsControl.ContainerFromIndex(i) is not Control container)
            {
                continue;
            }

            var bounds = container.Bounds;
            var midX = bounds.X + bounds.Width * 0.5;
            if (i < currentIndex && pointerX < midX)
            {
                targetIndex = i;
                break;
            }
            if (i > currentIndex && pointerX > midX)
            {
                targetIndex = i;
            }
        }

        if (targetIndex != currentIndex)
        {
            _root.MainViewModel.MoveTab(currentIndex, targetIndex);
        }

        // Gently pan the tab strip when dragging close to either edge of the scrollable viewport.
        var scrollPos = e.GetPosition(TabStripScrollViewer);
        var viewportW = TabStripScrollViewer.Viewport.Width;
        const double edgeZone = 32.0;
        if (scrollPos.X < edgeZone && TabStripScrollViewer.Offset.X > 0)
        {
            TabStripScrollViewer.Offset = new Vector(
                Math.Max(0, TabStripScrollViewer.Offset.X - 14),
                TabStripScrollViewer.Offset.Y);
        }
        else if (scrollPos.X > viewportW - edgeZone)
        {
            var maxOffset = Math.Max(0, TabStripScrollViewer.Extent.Width - viewportW);
            if (TabStripScrollViewer.Offset.X < maxOffset)
            {
                TabStripScrollViewer.Offset = new Vector(
                    Math.Min(maxOffset, TabStripScrollViewer.Offset.X + 14),
                    TabStripScrollViewer.Offset.Y);
            }
        }
    }

    private void OnTabStripPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_draggedTab is not null)
        {
            EndTabDrag(e.Pointer);
        }
    }

    private void OnTabStripPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_draggedTab is not null)
        {
            EndTabDrag(e.Pointer);
        }
    }

    private void EndTabDrag(IPointer pointer)
    {
        if (_draggedTab is not null)
        {
            _draggedTab.IsDragging = false;
            _draggedTab = null;
        }

        _isDraggingTab = false;
        if (ReferenceEquals(pointer.Captured, TabStripItemsControl))
        {
            pointer.Capture(null);
        }
    }

    private void OnConnectionsHeaderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _root.MainViewModel.NavigateToConnectionsCommand.Execute(null);
        }
    }

    private void OnProfileCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (HasButtonAncestor(e.Source as Visual))
        {
            return;
        }

        if (sender is Control { DataContext: SshConnectionProfile profile } &&
            e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _root.MainViewModel.OpenProfileInActiveTabCommand.Execute(profile);
            e.Handled = true;
        }
    }

    private void OnLocalShellCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (HasButtonAncestor(e.Source as Visual))
        {
            return;
        }

        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _root.MainViewModel.OpenLocalTerminalCommand.Execute(null);
            e.Handled = true;
        }
    }

    private static bool HasButtonAncestor(Visual? source)
    {
        for (var current = source; current is not null; current = current.GetVisualParent())
        {
            if (current is Button)
            {
                return true;
            }
        }

        return false;
    }

    private void OnQuickCommandKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel { SelectedTab: { } tab })
        {
            e.Handled = true;
            tab.ParseQuickCommandCommand.Execute(null);
        }
    }

    private void OnConnectFieldKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel { SelectedTab: { } tab } && tab.CanConnect)
        {
            e.Handled = true;
            tab.ConnectCommand.Execute(null);
        }
    }

    private void OnAuthPromptKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && DataContext is MainViewModel { SelectedTab: { } tab })
        {
            e.Handled = true;
            tab.SubmitAuthPromptCommand.Execute(null);
        }
    }

    private async void OnCopyTerminalOutputClicked(object? sender, RoutedEventArgs e)
    {
        await TerminalViewport.CopySelectionOrBufferAsync();
        FocusTerminalViewport();
    }

    private async void OnPasteToTerminalClicked(object? sender, RoutedEventArgs e)
    {
        await TerminalViewport.PasteFromClipboardAsync();
        FocusTerminalViewport();
    }

    private void OnMobileHelperKeyClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { Tag: string keyTag } ||
            _root.MainViewModel.SelectedTab is not { IsConnected: true } tab)
        {
            return;
        }

        var seq = keyTag switch
        {
            "ESC" => "\x1b",
            "TAB" => "\t",
            "CTRL_C" => "\x03",
            "CTRL_D" => "\x04",
            "CTRL_Z" => "\x1a",
            "UP" => tab.Buffer.ApplicationCursorKeys ? "\x1bOA" : "\x1b[A",
            "DOWN" => tab.Buffer.ApplicationCursorKeys ? "\x1bOB" : "\x1b[B",
            "RIGHT" => tab.Buffer.ApplicationCursorKeys ? "\x1bOC" : "\x1b[C",
            "LEFT" => tab.Buffer.ApplicationCursorKeys ? "\x1bOD" : "\x1b[D",
            _ => null
        };

        if (seq is not null)
        {
            tab.SendRawInput(seq);
        }
        FocusTerminalViewport();
    }

    private async Task<string?> ShowOverlayAuthPromptAsync(AuthPromptRequest request, CancellationToken cancellationToken)
    {
        var stale = Interlocked.Exchange(ref _overlayAuthTcs, null);
        stale?.TrySetResult(null);

        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _overlayAuthTcs = tcs;

        Dispatcher.UIThread.Post(() =>
        {
            OverlayAuthTitle.Text = request.Title;
            OverlayAuthEndpoint.Text = request.Endpoint;
            if (!string.IsNullOrWhiteSpace(request.Instruction))
            {
                OverlayAuthInstruction.Text = request.Instruction.Trim();
                OverlayAuthInstruction.IsVisible = true;
            }
            else
            {
                OverlayAuthInstruction.Text = string.Empty;
                OverlayAuthInstruction.IsVisible = false;
            }

            OverlayAuthPromptLabel.Text = string.IsNullOrWhiteSpace(request.PromptText)
                ? "Input:"
                : request.PromptText.Trim();
            OverlayAuthInputBox.Text = request.InitialValue ?? string.Empty;
            OverlayAuthInputBox.PasswordChar = request.IsSecret && !request.IsTotp ? '●' : '\0';
            OverlayAuthInputBox.PlaceholderText = request.IsTotp
                ? "Enter 6-digit code"
                : (request.IsSecret ? "Enter password" : string.Empty);
            OverlayAuthSubmitButton.Content = !string.IsNullOrWhiteSpace(request.SubmitButtonText)
                ? request.SubmitButtonText.Trim()
                : (request.IsTotp ? "Verify" : "Submit");

            SingleViewAuthOverlay.IsVisible = true;
            OverlayAuthInputBox.Focus();
            if (!string.IsNullOrEmpty(request.InitialValue))
            {
                OverlayAuthInputBox.SelectAll();
            }
        });

        using var reg = cancellationToken.Register(() =>
        {
            tcs.TrySetResult(null);
            Dispatcher.UIThread.Post(() => SingleViewAuthOverlay.IsVisible = false);
        });

        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            Interlocked.CompareExchange(ref _overlayAuthTcs, null, tcs);
            Dispatcher.UIThread.Post(() => SingleViewAuthOverlay.IsVisible = false);
        }
    }

    private void OnOverlayAuthKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            OnOverlayAuthSubmitClicked(sender, e);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            OnOverlayAuthCancelClicked(sender, e);
        }
    }

    private void OnOverlayAuthSubmitClicked(object? sender, RoutedEventArgs e)
    {
        var value = OverlayAuthInputBox.Text ?? string.Empty;
        SingleViewAuthOverlay.IsVisible = false;
        Interlocked.Exchange(ref _overlayAuthTcs, null)?.TrySetResult(value);
    }

    private void OnOverlayAuthCancelClicked(object? sender, RoutedEventArgs e)
    {
        SingleViewAuthOverlay.IsVisible = false;
        Interlocked.Exchange(ref _overlayAuthTcs, null)?.TrySetResult(null);
    }

    private async Task<KeyExportChoice?> ShowOverlayKeyExportAsync(string keyName, CancellationToken cancellationToken)
    {
        var stale = Interlocked.Exchange(ref _overlayExportTcs, null);
        stale?.TrySetResult(null);

        var tcs = new TaskCompletionSource<KeyExportChoice?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _overlayExportTcs = tcs;

        Dispatcher.UIThread.Post(() =>
        {
            OverlayExportKeyTitle.Text = $"Export Key: {keyName}";
            OverlayPublicKeyRadio.IsChecked = true;
            OverlayPrivateKeyRadio.IsChecked = false;
            OverlayExportPasswordPanel.IsVisible = false;
            OverlayExportPasswordBox.Text = string.Empty;
            OverlayExportConfirmBox.Text = string.Empty;
            OverlayExportErrorText.IsVisible = false;
            SingleViewKeyExportOverlay.IsVisible = true;
        });

        using var reg = cancellationToken.Register(() =>
        {
            tcs.TrySetResult(null);
            Dispatcher.UIThread.Post(() => SingleViewKeyExportOverlay.IsVisible = false);
        });

        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            Interlocked.CompareExchange(ref _overlayExportTcs, null, tcs);
            Dispatcher.UIThread.Post(() => SingleViewKeyExportOverlay.IsVisible = false);
        }
    }

    private void OnOverlayExportTypeChanged(object? sender, RoutedEventArgs e)
    {
        OverlayExportPasswordPanel.IsVisible = OverlayPrivateKeyRadio.IsChecked == true;
        OverlayExportErrorText.IsVisible = false;
    }

    private void OnOverlayExportSubmitClicked(object? sender, RoutedEventArgs e)
    {
        var exportPrivate = OverlayPrivateKeyRadio.IsChecked == true;
        if (!exportPrivate)
        {
            SingleViewKeyExportOverlay.IsVisible = false;
            Interlocked.Exchange(ref _overlayExportTcs, null)?.TrySetResult(new KeyExportChoice(false, null));
            return;
        }

        var pw = OverlayExportPasswordBox.Text ?? string.Empty;
        var confirm = OverlayExportConfirmBox.Text ?? string.Empty;
        if ((!string.IsNullOrEmpty(pw) || !string.IsNullOrEmpty(confirm)) && pw != confirm)
        {
            OverlayExportErrorText.Text = "Passphrase and confirmation do not match.";
            OverlayExportErrorText.IsVisible = true;
            return;
        }

        SingleViewKeyExportOverlay.IsVisible = false;
        Interlocked.Exchange(ref _overlayExportTcs, null)?.TrySetResult(
            new KeyExportChoice(true, string.IsNullOrEmpty(pw) ? null : pw));
    }

    private void OnOverlayExportCancelClicked(object? sender, RoutedEventArgs e)
    {
        SingleViewKeyExportOverlay.IsVisible = false;
        Interlocked.Exchange(ref _overlayExportTcs, null)?.TrySetResult(null);
    }

    private async Task<bool> ShowOverlayConfirmAsync(
        string title,
        string message,
        string confirmButtonText,
        bool isDestructive,
        string cancelButtonText)
    {
        var stale = Interlocked.Exchange(ref _overlayConfirmTcs, null);
        stale?.TrySetResult(false);

        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _overlayConfirmTcs = tcs;

        Dispatcher.UIThread.Post(() =>
        {
            OverlayConfirmTitle.Text = title;
            OverlayConfirmMessage.Text = message;
            OverlayConfirmAcceptButton.Content = string.IsNullOrWhiteSpace(confirmButtonText) ? "Confirm" : confirmButtonText;
            OverlayConfirmCancelButton.Content = string.IsNullOrWhiteSpace(cancelButtonText) ? "Cancel" : cancelButtonText;
            OverlayConfirmAcceptButton.Classes.Remove("accent");
            OverlayConfirmAcceptButton.Classes.Remove("danger");
            OverlayConfirmAcceptButton.Classes.Add(isDestructive ? "danger" : "accent");
            SingleViewConfirmOverlay.IsVisible = true;
        });

        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            Interlocked.CompareExchange(ref _overlayConfirmTcs, null, tcs);
            Dispatcher.UIThread.Post(() => SingleViewConfirmOverlay.IsVisible = false);
        }
    }

    private void OnOverlayConfirmAcceptClicked(object? sender, RoutedEventArgs e)
    {
        SingleViewConfirmOverlay.IsVisible = false;
        Interlocked.Exchange(ref _overlayConfirmTcs, null)?.TrySetResult(true);
    }

    private void OnOverlayConfirmCancelClicked(object? sender, RoutedEventArgs e)
    {
        SingleViewConfirmOverlay.IsVisible = false;
        Interlocked.Exchange(ref _overlayConfirmTcs, null)?.TrySetResult(false);
    }

    private async Task<ConnectionExportChoice?> ShowOverlayConnectionExportAsync(
        ConnectionExportPromptRequest request,
        CancellationToken cancellationToken)
    {
        var stale = Interlocked.Exchange(ref _overlayConnExportTcs, null);
        stale?.TrySetResult(null);

        var tcs = new TaskCompletionSource<ConnectionExportChoice?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _overlayConnExportTcs = tcs;

        Dispatcher.UIThread.Post(() =>
        {
            OverlayConnExportTitle.Text = $"Export Connection: {request.ProfileName}";
            OverlayConnExportSshKeyRow.IsVisible = request.HasSavedSshKey;
            OverlayConnExportSshKeyLabel.Text = request.SshKeyLabel ?? string.Empty;
            OverlayConnExportPasswordRow.IsVisible = request.HasSavedPassword;
            OverlayConnExportTotpRow.IsVisible = request.HasSavedTotpKey;

            OverlayConnExportSshKeyToggle.IsChecked = false;
            OverlayConnExportPasswordToggle.IsChecked = false;
            OverlayConnExportTotpToggle.IsChecked = false;

            var hasAny = request.HasSavedSshKey || request.HasSavedPassword || request.HasSavedTotpKey;
            OverlayConnExportOptionsPanel.IsVisible = hasAny;
            OverlayConnExportNoSecretsText.IsVisible = !hasAny;
            SingleViewConnectionExportOverlay.IsVisible = true;
        });

        using var reg = cancellationToken.Register(() =>
        {
            tcs.TrySetResult(null);
            Dispatcher.UIThread.Post(() => SingleViewConnectionExportOverlay.IsVisible = false);
        });

        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            Interlocked.CompareExchange(ref _overlayConnExportTcs, null, tcs);
            Dispatcher.UIThread.Post(() => SingleViewConnectionExportOverlay.IsVisible = false);
        }
    }

    private void OnOverlayConnExportSubmitClicked(object? sender, RoutedEventArgs e)
    {
        SingleViewConnectionExportOverlay.IsVisible = false;
        Interlocked.Exchange(ref _overlayConnExportTcs, null)?.TrySetResult(new ConnectionExportChoice(
            IncludeSshKey: OverlayConnExportSshKeyRow.IsVisible && OverlayConnExportSshKeyToggle.IsChecked == true,
            IncludePassword: OverlayConnExportPasswordRow.IsVisible && OverlayConnExportPasswordToggle.IsChecked == true,
            IncludeTotpKey: OverlayConnExportTotpRow.IsVisible && OverlayConnExportTotpToggle.IsChecked == true));
    }

    private void OnOverlayConnExportCancelClicked(object? sender, RoutedEventArgs e)
    {
        SingleViewConnectionExportOverlay.IsVisible = false;
        Interlocked.Exchange(ref _overlayConnExportTcs, null)?.TrySetResult(null);
    }

    private async Task<ProfileSyncReviewResponse?> ShowOverlaySyncReviewAsync(
        ProfileSyncReviewRequest request,
        CancellationToken cancellationToken)
    {
        var stale = Interlocked.Exchange(ref _overlaySyncReviewTcs, null);
        stale?.TrySetResult(null);

        var tcs = new TaskCompletionSource<ProfileSyncReviewResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _overlaySyncReviewTcs = tcs;

        Dispatcher.UIThread.Post(() =>
        {
            OverlaySyncReviewTargetText.Text = $"Target: {request.SyncTargetLabel}";
            _overlaySyncDecisions = ProfileSyncReviewDialog.PopulateReviewCards(
                OverlaySyncReviewItemsHost,
                request,
                OverlaySyncReviewAutoBanner);
            SingleViewSyncReviewOverlay.IsVisible = true;
        });

        using var reg = cancellationToken.Register(() =>
        {
            tcs.TrySetResult(null);
            Dispatcher.UIThread.Post(() => SingleViewSyncReviewOverlay.IsVisible = false);
        });

        try
        {
            return await tcs.Task.ConfigureAwait(false);
        }
        finally
        {
            Interlocked.CompareExchange(ref _overlaySyncReviewTcs, null, tcs);
            Dispatcher.UIThread.Post(() => SingleViewSyncReviewOverlay.IsVisible = false);
        }
    }

    private void OnOverlaySyncReviewConfirmClicked(object? sender, RoutedEventArgs e)
    {
        var decisions = _overlaySyncDecisions is not null
            ? new Dictionary<Guid, ProfileSyncDecision>(_overlaySyncDecisions)
            : [];
        SingleViewSyncReviewOverlay.IsVisible = false;
        Interlocked.Exchange(ref _overlaySyncReviewTcs, null)?.TrySetResult(new ProfileSyncReviewResponse(decisions));
    }

    private void OnOverlaySyncReviewCancelClicked(object? sender, RoutedEventArgs e)
    {
        SingleViewSyncReviewOverlay.IsVisible = false;
        Interlocked.Exchange(ref _overlaySyncReviewTcs, null)?.TrySetResult(null);
    }
}
