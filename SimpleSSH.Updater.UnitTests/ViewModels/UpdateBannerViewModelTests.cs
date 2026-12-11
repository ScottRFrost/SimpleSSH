using SimpleSSH.Updater.ViewModels;

namespace SimpleSSH.Updater.UnitTests.ViewModels;

/// <summary>
/// Tests for <see cref="UpdateBannerViewModel"/> state transitions.
/// </summary>
public sealed class UpdateBannerViewModelTests
{
    private static readonly AppUpdateInfo Update = new("1.2.0", "https://example.test/releases/v1.2.0");

    [Fact]
    public async Task CheckAsync_NoUpdate_StaysHidden()
    {
        var service = new FakeUpdateService(UpdateMode.SelfUpdate, null);

        var viewModel = new UpdateBannerViewModel(service, (_, _) => Task.CompletedTask);

        await viewModel.CheckAsync(CancellationToken.None);

        Assert.False(viewModel.IsVisible);
    }

    [Fact]
    public async Task CheckAsync_UpdateInSelfUpdateMode_ShowsRestartAction()
    {
        var service = new FakeUpdateService(UpdateMode.SelfUpdate, Update);

        var viewModel = new UpdateBannerViewModel(service, (_, _) => Task.CompletedTask);

        await viewModel.CheckAsync(CancellationToken.None);

        Assert.True(viewModel.IsVisible);

        Assert.Equal("Restart & update", viewModel.ActionText);

        Assert.Contains("1.2.0", viewModel.Message);
    }

    [Fact]
    public async Task CheckAsync_UpdateInNotifyOnlyMode_ShowsDownloadAction()
    {
        var service = new FakeUpdateService(UpdateMode.NotifyOnly, Update);

        var viewModel = new UpdateBannerViewModel(service, (_, _) => Task.CompletedTask);

        await viewModel.CheckAsync(CancellationToken.None);

        Assert.Equal("Download", viewModel.ActionText);
    }

    [Fact]
    public async Task ActAsync_SelfUpdate_AppliesUpdate()
    {
        var service = new FakeUpdateService(UpdateMode.SelfUpdate, Update);

        var viewModel = new UpdateBannerViewModel(service, (_, _) => Task.CompletedTask);

        await viewModel.CheckAsync(CancellationToken.None);

        await viewModel.ActAsync(CancellationToken.None);

        Assert.Equal(1, service.ApplyCalls);

        Assert.False(viewModel.IsBusy);
    }

    [Fact]
    public async Task ActAsync_NotifyOnly_OpensReleaseUrlWithoutApplying()
    {
        var service = new FakeUpdateService(UpdateMode.NotifyOnly, Update);

        string? opened = null;

        var viewModel = new UpdateBannerViewModel(service, (url, _) =>
        {
            opened = url;

            return Task.CompletedTask;
        });

        await viewModel.CheckAsync(CancellationToken.None);

        await viewModel.ActAsync(CancellationToken.None);

        Assert.Equal(Update.ReleaseUrl, opened);

        Assert.Equal(0, service.ApplyCalls);
    }

    [Fact]
    public async Task ActAsync_ApplyThrows_ShowsErrorAndKeepsBannerVisible()
    {
        var service = new FakeUpdateService(UpdateMode.SelfUpdate, Update)
        {
            ApplyException = new InvalidOperationException("disk full"),
        };

        var viewModel = new UpdateBannerViewModel(service, (_, _) => Task.CompletedTask);

        await viewModel.CheckAsync(CancellationToken.None);

        await viewModel.ActAsync(CancellationToken.None);

        Assert.True(viewModel.IsVisible);

        Assert.False(viewModel.IsBusy);

        Assert.Contains("disk full", viewModel.ErrorText);
    }

    [Fact]
    public async Task Dismiss_AfterUpdateFound_HidesBanner()
    {
        var service = new FakeUpdateService(UpdateMode.SelfUpdate, Update);

        var viewModel = new UpdateBannerViewModel(service, (_, _) => Task.CompletedTask);

        await viewModel.CheckAsync(CancellationToken.None);

        viewModel.Dismiss();

        Assert.False(viewModel.IsVisible);
    }

    [Fact]
    public async Task ActAsync_NotifyOnlyOpenUrlThrows_ShowsErrorAndKeepsBannerVisible()
    {
        var service = new FakeUpdateService(UpdateMode.NotifyOnly, Update);

        var viewModel = new UpdateBannerViewModel(service, (_, _) => throw new InvalidOperationException("no browser"));

        await viewModel.CheckAsync(CancellationToken.None);

        await viewModel.ActAsync(CancellationToken.None);

        Assert.True(viewModel.IsVisible);

        Assert.Contains("no browser", viewModel.ErrorText);
    }

    [Fact]
    public async Task CheckAsync_DismissedBeforeCheckCompletes_StaysHidden()
    {
        var service = new FakeUpdateService(UpdateMode.SelfUpdate, Update);

        var viewModel = new UpdateBannerViewModel(service, (_, _) => Task.CompletedTask);

        viewModel.Dismiss();

        await viewModel.CheckAsync(CancellationToken.None);

        Assert.False(viewModel.IsVisible);
    }

    [Fact]
    public async Task CheckAsync_UpdateFound_RaisesChanged()
    {
        var service = new FakeUpdateService(UpdateMode.SelfUpdate, Update);

        var viewModel = new UpdateBannerViewModel(service, (_, _) => Task.CompletedTask);

        var raised = 0;

        viewModel.Changed += (_, _) => raised++;

        await viewModel.CheckAsync(CancellationToken.None);

        Assert.True(raised > 0);
    }

    private sealed class FakeUpdateService(UpdateMode mode, AppUpdateInfo? update) : IAppUpdateService
    {
        public int ApplyCalls { get; private set; }

        public Exception? ApplyException { get; init; }

        public string? CurrentVersion => "1.0.0";

        public UpdateMode Mode => mode;

        public Task<AppUpdateInfo?> CheckForUpdateAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult(update);
        }

        public Task ApplyAndRestartAsync(CancellationToken cancellationToken)
        {
            ApplyCalls++;

            return ApplyException is null ? Task.CompletedTask : Task.FromException(ApplyException);
        }
    }
}
