// SPDX-License-Identifier: GPL-3.0-or-later
namespace BitBook.Daemon.Box;

/// <summary>A place, as the box sees it.</summary>
/// <param name="Name">Its name.</param>
/// <param name="Folder">Its BitBook folder.</param>
/// <param name="Running">Whether its daemon runs.</param>
/// <param name="Restarts">How many times its daemon was started again.</param>
/// <param name="Bytes">What it takes on the disk.</param>
internal sealed record PlaceInfo(string Name, string Folder, bool Running, int Restarts, long Bytes);

/// <summary>
/// The box (docs/design/friend-group-node.md): one daemon per place, kept running, and the only writer of the box folder
/// outside the places. It holds no keys and opens no network connection.
/// </summary>
/// <param name="folder">The box folder.</param>
/// <param name="launcher">Starts the places' daemons.</param>
/// <param name="timings">How they're kept running.</param>
/// <param name="clock">The clock.</param>
/// <param name="logger">The log, with what each place's daemon writes.</param>
internal sealed class BoxSupervisor(BoxFolder folder, IPlaceLauncher launcher, BoxTimings timings, TimeProvider clock, ILogger<BoxSupervisor> logger) : IHostedService, IDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly SortedDictionary<string, PlaceKeeper> _places = new(StringComparer.OrdinalIgnoreCase);
    private bool _stopped;

    /// <inheritdoc />
    public async Task StartAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            foreach (string name in folder.Names())
            {
                Keep(name);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops every place's daemon, all at once.</summary>
    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            _stopped = true;
            await Task.WhenAll(_places.Values.Select(p => p.DisposeAsync().AsTask())).ConfigureAwait(false);
            _places.Clear();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <inheritdoc />
    public void Dispose() => _gate.Dispose();

    /// <summary>Every place, by name.</summary>
    public async Task<IReadOnlyList<PlaceInfo>> ListAsync(CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return [.. _places.Select(p => Describe(p.Key, p.Value))];
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Makes a place and starts its daemon; one that's there is returned as it is.</summary>
    /// <exception cref="DaemonRefusedException">A name that can't be used, or settings that can't.</exception>
    public async Task<PlaceInfo> AddAsync(string name, CancellationToken cancellationToken)
    {
        if (BoxFolder.NameProblem(name) is { } problem)
        {
            throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, problem);
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_stopped)
            {
                throw new DaemonRefusedException(DaemonRefusal.WrongState, "The box is stopping.");
            }

            if (!_places.TryGetValue(name, out PlaceKeeper? place))
            {
                try
                {
                    folder.Add(name);
                }
                catch (Exception e) when (e is InvalidOperationException or IOException or UnauthorizedAccessException)
                {
                    throw new DaemonRefusedException(DaemonRefusal.WrongState, e.Message);
                }

                return Describe(name, Keep(name));
            }

            // The name as it was first written: "asha" is Asha's place.
            return Describe(_places.Keys.First(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)), place);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops a place's daemon and moves its folder to <c>removed/</c>; where it is now.</summary>
    /// <exception cref="DaemonRefusedException">There's no such place, or its folder can't be moved (its daemon is started again).</exception>
    public async Task<string> RemoveAsync(string name, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            string known = _places.Keys.FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase))
                ?? throw new DaemonRefusedException(DaemonRefusal.NotFound, $"There's no place called {name} on this box.");
            await _places[known].DisposeAsync().ConfigureAwait(false);
            _places.Remove(known);
            try
            {
                return folder.Remove(known);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Keep(known);
                throw new DaemonRefusedException(DaemonRefusal.WrongState, $"Its folder couldn't be moved: {e.Message}");
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private PlaceKeeper Keep(string name)
    {
        PlaceKeeper place = new(name, folder.FolderOf(name), launcher, timings, clock, logger);
        _places.Add(name, place);
        return place;
    }

    private PlaceInfo Describe(string name, PlaceKeeper place) => new(name, folder.FolderOf(name), place.IsRunning, place.Restarts, folder.SizeOf(name));
}
