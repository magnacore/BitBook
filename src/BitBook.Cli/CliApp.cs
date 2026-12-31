// SPDX-License-Identifier: GPL-3.0-or-later
using System.CommandLine;
using BitBook.Contracts;
using Grpc.Net.Client;

namespace BitBook.Cli;

/// <summary>
/// <c>bitbook</c>, the command-line client (TODO 4.2): every command is a call to the folder's daemon (<c>bitbookd</c>)
/// over its local socket. It holds no state of its own and never touches the folder.
/// </summary>
public static class CliApp
{
    /// <summary>Builds the command tree.</summary>
    /// <param name="session">The terminal and the daemon connection the commands use.</param>
    public static RootCommand Build(CliSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        RootCommand root = new("""
            bitbook: your BitBook from the command line. It talks to the daemon (bitbookd) of your folder.

            Exit codes: 0 done, 1 the daemon refused (the reason is printed), 2 a wrong command line or missing input,
            3 no daemon runs for the folder.
            """);
        root.Options.Add(session.Folder);
        root.Options.Add(session.AsJson);
        foreach (Command command in AccountCommands.Build(session).Concat(FriendCommands.Build(session)).Concat(PostCommands.Build(session)).Concat(DeviceCommands.Build(session)).Concat(PluginCommands.Build(session)).Concat(BoxCommands.Build(session)))
        {
            root.Subcommands.Add(command);
        }

        return root;
    }

    /// <summary>Runs one command line.</summary>
    /// <param name="args">The arguments.</param>
    /// <param name="terminal">Where output goes and input comes from.</param>
    /// <param name="connect">Opens a channel to a folder's daemon (default: its socket).</param>
    /// <param name="cancellationToken">Interrupts the command.</param>
    public static async Task<int> RunAsync(string[] args, ITerminal terminal, Func<string, GrpcChannel>? connect, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(terminal);
        CliSession session = new(terminal, connect ?? DaemonChannel.ForFolder);
        ParseResult parse = Build(session).Parse(args);
        return await parse.InvokeAsync(new InvocationConfiguration { Output = terminal.Out, Error = terminal.Err }, cancellationToken).ConfigureAwait(false) switch
        {
            1 when parse.Errors.Count > 0 => ExitCodes.Usage,
            int code => code,
        };
    }
}
