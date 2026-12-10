using Avalonia.Threading;
using SimpleSSH.Core.Abstractions;

namespace SimpleSSH.Services;

/// <summary>
/// Marshals actions and async delegates onto the Avalonia UI thread.
/// </summary>
public sealed class AvaloniaUiDispatcher : IUiDispatcher
{
    public bool CheckAccess() => Dispatcher.UIThread.CheckAccess();

    public void Post(Action action) => Dispatcher.UIThread.Post(action);

    public Task InvokeAsync(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            action();
            return Task.CompletedTask;
        }

        return Dispatcher.UIThread.InvokeAsync(action).GetTask();
    }

    public Task<T> InvokeAsync<T>(Func<Task<T>> asyncFunc)
    {
        if (Dispatcher.UIThread.CheckAccess())
        {
            return asyncFunc();
        }

        return Dispatcher.UIThread.InvokeAsync(asyncFunc);
    }
}
