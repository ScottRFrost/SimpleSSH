namespace SimpleSSH.Core.Abstractions;

/// <summary>
/// Dispatches work onto the UI thread without coupling Core to any UI framework.
/// </summary>
public interface IUiDispatcher
{
    bool CheckAccess();

    void Post(Action action);

    Task InvokeAsync(Action action);

    Task<T> InvokeAsync<T>(Func<Task<T>> asyncFunc);
}
