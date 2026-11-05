// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Daemon;

// bitbookd [--folder <path>] [--sidecar <path>] [--headless]: one daemon per BitBook folder (TODO 2.4, 4.10).
DaemonOptions options;
try
{
    options = DaemonOptions.FromArgs(args);
}
catch (ArgumentException e)
{
    await Console.Error.WriteLineAsync($"bitbookd: {e.Message}\nusage: bitbookd [--folder <path>] [--sidecar <path>] [--headless]").ConfigureAwait(false);
    return 2;
}

WebApplication app;
try
{
    app = DaemonHost.Build(options);
}
catch (Exception e) when (e is InvalidOperationException or PlatformNotSupportedException or IOException or UnauthorizedAccessException)
{
    await Console.Error.WriteLineAsync($"bitbookd: {e.Message}").ConfigureAwait(false);
    return 1;
}

await using (app.ConfigureAwait(false))
{
    await app.RunAsync().ConfigureAwait(false);
}

return 0;
