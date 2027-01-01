// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.App.Localization;
using BitBook.App.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using Grpc.Core;

namespace BitBook.App.ViewModels;

/// <summary>Runs work on the UI thread: Avalonia's dispatcher in the app, at once in view-model tests.</summary>
public interface IUiThread
{
    /// <summary>Runs <paramref name="action"/> on the UI thread, soon.</summary>
    public void Post(Action action);
}

/// <summary>Avalonia's UI thread.</summary>
public sealed class AvaloniaUiThread : IUiThread
{
    /// <inheritdoc />
    public void Post(Action action)
    {
        Avalonia.Threading.Dispatcher.UIThread.Post(action);
    }
}

/// <summary>
/// What every page shares: the platform services, a busy flag, and an error line. Daemon refusals become the error line
/// (their reason, in the daemon's plain words), never an exception in the UI.
/// </summary>
/// <param name="services">The platform services.</param>
/// <param name="ui">The UI thread.</param>
public abstract partial class PageViewModel(PlatformServices services, IUiThread ui) : ObservableObject
{
    private int _started;
    private int _shown;

    /// <summary>The platform services.</summary>
    protected PlatformServices Services { get; } = services;

    /// <summary>The UI thread.</summary>
    protected IUiThread Ui { get; } = ui;

    /// <summary>The daemon API.</summary>
    protected Contracts.Daemon.V1.Daemon.DaemonClient Daemon => Services.Daemon.Client;

    /// <summary>Whether a call is running (buttons disable, a progress indicator shows).</summary>
    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    /// <summary>The last refusal or error, in plain words; empty when there's none.</summary>
    [ObservableProperty]
    public partial string Error { get; set; } = string.Empty;

    /// <summary>The page's title.</summary>
    public abstract string Title { get; }

    /// <summary>Loads (or reloads) what the page shows.</summary>
    public virtual Task LoadAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// Runs the calls of a load, like <see cref="RunAsync"/>. Returns whether to show their answer: not if they failed, or if
    /// a load that started later was shown already. Loads overlap (a page reloads on every change the daemon reports, and after
    /// what the user does), and the older answer may come last; it would stay until the next change (TODO 5.40). Show the
    /// answer without awaiting anything in between.
    /// </summary>
    protected async Task<bool> RunLoadAsync(Func<Task> calls)
    {
        int load = ++_started;
        if (!await RunAsync(calls).ConfigureAwait(true) || load < _shown)
        {
            return false;
        }

        _shown = load;
        return true;
    }

    /// <summary>Runs a daemon call with the busy flag on; a refusal sets <see cref="Error"/>. Returns whether it succeeded.</summary>
    protected async Task<bool> RunAsync(Func<Task> call)
    {
        ArgumentNullException.ThrowIfNull(call);
        IsBusy = true;
        Error = string.Empty;
        try
        {
            await call().ConfigureAwait(true);
            return true;
        }
        catch (RpcException e) when (e.StatusCode != StatusCode.Cancelled)
        {
            Error = e.StatusCode == StatusCode.Unavailable && e.Status.DebugException is HttpRequestException ? Strings.ServiceNotRunning : e.Status.Detail;
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }
}
