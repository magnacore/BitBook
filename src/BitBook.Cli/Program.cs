// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Cli;

// bitbook <command> [options]: a thin client of the folder's daemon (TODO 4.2). Ctrl-C interrupts the command.
using CancellationTokenSource interrupted = new();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    interrupted.Cancel();
};

return await CliApp.RunAsync(args, new SystemTerminal(), null, interrupted.Token).ConfigureAwait(false);
