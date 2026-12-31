// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Daemon;
using BitBook.Daemon.Box;

// bitbookd [--folder <path>] [--sidecar <path>] [--headless]: one daemon per BitBook folder (TODO 2.4, 4.10).
// bitbookd --box <path> [--sidecar <path>]: a box, one daemon for each device on it (TODO 5.10a).
const string Usage = "usage: bitbookd [--folder <path>] [--sidecar <path>] [--headless]\n       bitbookd --box <path> [--sidecar <path>]";
WebApplication app;
DaemonOptions? options = null;
try
{
    if (BoxOptions.Asked(args))
    {
        app = BoxHost.Build(BoxOptions.FromArgs(args));
    }
    else
    {
        options = DaemonOptions.FromArgs(args);
        app = DaemonHost.Build(options);
    }
}
catch (ArgumentException e)
{
    await Console.Error.WriteLineAsync($"bitbookd: {e.Message}\n{Usage}").ConfigureAwait(false);
    return 2;
}
catch (Exception e) when (e is InvalidOperationException or PlatformNotSupportedException or IOException or UnauthorizedAccessException)
{
    await Console.Error.WriteLineAsync($"bitbookd: {e.Message}").ConfigureAwait(false);
    return 1;
}

await using (app.ConfigureAwait(false))
{
    if (options is { Supervised: true })
    {
        StopWhenInputEnds(app.Lifetime);
    }

    await app.RunAsync().ConfigureAwait(false);
}

return 0;

// The box keeps this program's standard input open: its end means the box stops, or is gone.
static void StopWhenInputEnds(IHostApplicationLifetime lifetime)
{
    Thread watcher = new(() =>
    {
        using Stream input = Console.OpenStandardInput();
        Span<byte> buffer = stackalloc byte[256];
        while (input.Read(buffer) > 0)
        {
        }

        lifetime.StopApplication();
    })
    { IsBackground = true, Name = "box watcher" };
    watcher.Start();
}
