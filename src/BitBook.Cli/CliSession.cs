// SPDX-License-Identifier: GPL-3.0-or-later
using System.CommandLine;
using System.Globalization;
using BitBook.Contracts;
using BitBook.Contracts.Daemon.V1;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;

namespace BitBook.Cli;

/// <summary>Exit codes (documented in <c>bitbook --help</c>).</summary>
public static class ExitCodes
{
    /// <summary>Done.</summary>
    public const int Ok = 0;

    /// <summary>The daemon refused (a wrong state, a wrong passphrase, an invalid value, a friend unreachable).</summary>
    public const int Refused = 1;

    /// <summary>The command line itself is wrong, or input ended early.</summary>
    public const int Usage = 2;

    /// <summary>No daemon runs for the folder.</summary>
    public const int NoDaemon = 3;
}

/// <summary>
/// What every command shares: the global options (<c>--folder</c>, <c>--json</c>), the terminal, the connection to the
/// folder's daemon, and how daemon errors become messages and exit codes.
/// </summary>
/// <param name="terminal">Where output goes and input comes from.</param>
/// <param name="connect">Opens a channel to the daemon of a folder (tests point it at their own daemons).</param>
public sealed class CliSession(ITerminal terminal, Func<string, GrpcChannel> connect)
{
    private static readonly JsonFormatter Json = new(JsonFormatter.Settings.Default.WithFormatDefaultValues(false));

    /// <summary>The terminal.</summary>
    public ITerminal Terminal { get; } = terminal;

    /// <summary><c>--folder</c>: the BitBook folder (default: <c>$BITBOOK_FOLDER</c>, else the default folder).</summary>
    public Option<string?> Folder { get; } = new("--folder", "-f") { Description = "The BitBook folder (default: $BITBOOK_FOLDER, else ~/BitBook).", Recursive = true };

    /// <summary><c>--json</c>: print responses as JSON (one object per line) instead of text.</summary>
    public Option<bool> AsJson { get; } = new("--json") { Description = "Print the daemon's answers as JSON, one object per line.", Recursive = true };

    /// <summary>Opens a channel to what answers at <paramref name="folder"/>.</summary>
    public GrpcChannel Connect(string folder) => connect(folder);

    /// <summary>The folder a command line names.</summary>
    public string FolderOf(ParseResult parse)
    {
        ArgumentNullException.ThrowIfNull(parse);
        return parse.GetValue(Folder) is { Length: > 0 } folder ? Path.GetFullPath(folder)
            : Environment.GetEnvironmentVariable("BITBOOK_FOLDER") is { Length: > 0 } fromEnv ? Path.GetFullPath(fromEnv)
            : DaemonEndpoint.DefaultFolder();
    }

    /// <summary>
    /// Runs one call against the folder's daemon: a refusal is printed (with its reason) and gives
    /// <see cref="ExitCodes.Refused"/>; no daemon gives <see cref="ExitCodes.NoDaemon"/> with how to start one.
    /// </summary>
    public async Task<int> CallAsync(ParseResult parse, Func<Daemon.DaemonClient, Task<int>> call)
    {
        ArgumentNullException.ThrowIfNull(parse);
        ArgumentNullException.ThrowIfNull(call);
        string folder = FolderOf(parse);
        return await CallAsync(folder, channel => call(new Daemon.DaemonClient(channel)), $"no daemon runs for {folder}. Start it with: bitbookd --folder \"{folder}\"").ConfigureAwait(false);
    }

    /// <summary>Runs calls against what answers at <paramref name="folder"/>: its daemon, or a box (TODO 5.10a).</summary>
    /// <param name="folder">The BitBook folder, or the box's.</param>
    /// <param name="call">The calls.</param>
    /// <param name="nobody">What to say when nothing answers there.</param>
    public async Task<int> CallAsync(string folder, Func<GrpcChannel, Task<int>> call, string nobody)
    {
        ArgumentNullException.ThrowIfNull(call);
        using GrpcChannel channel = connect(folder);
        try
        {
            return await call(channel).ConfigureAwait(false);
        }
        catch (RpcException e) when (NothingAnswers(e))
        {
            await Terminal.Err.WriteLineAsync($"bitbook: {nobody}").ConfigureAwait(false);
            return ExitCodes.NoDaemon;
        }
        catch (RpcException e) when (e.StatusCode != StatusCode.Cancelled)
        {
            await Terminal.Err.WriteLineAsync($"bitbook: {e.Status.Detail}").ConfigureAwait(false);
            return ExitCodes.Refused;
        }
        catch (InputEndedException e)
        {
            await Terminal.Err.WriteLineAsync($"bitbook: {e.Message}").ConfigureAwait(false);
            return ExitCodes.Usage;
        }
    }

    /// <summary>Whether a call failed because nothing listens there (and not because a daemon said so).</summary>
    public static bool NothingAnswers(RpcException e)
    {
        ArgumentNullException.ThrowIfNull(e);
        return e.StatusCode == StatusCode.Unavailable && e.Status.DebugException is HttpRequestException;
    }

    /// <summary>Prints a response: as one JSON line with <c>--json</c>, otherwise as <paramref name="text"/> writes it.</summary>
    public void Print(ParseResult parse, IMessage message, Action<TextWriter> text)
    {
        ArgumentNullException.ThrowIfNull(parse);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(text);
        if (parse.GetValue(AsJson))
        {
            Terminal.Out.WriteLine(Json.Format(message));
        }
        else
        {
            text(Terminal.Out);
        }
    }

    /// <summary>Asks for a passphrase; with <paramref name="confirm"/>, twice, until both match.</summary>
    /// <exception cref="InputEndedException">Input ended.</exception>
    public string Passphrase(string prompt, bool confirm = false)
    {
        while (true)
        {
            string first = Terminal.ReadSecret($"{prompt}: ") ?? throw new InputEndedException("no passphrase given");
            if (!confirm)
            {
                return first;
            }

            if (first.Length == 0)
            {
                Terminal.Err.WriteLine("The passphrase can't be empty.");
                continue;
            }

            if ((Terminal.ReadSecret("Again: ") ?? throw new InputEndedException("no passphrase given")) == first)
            {
                return first;
            }

            Terminal.Err.WriteLine("They differ; try again.");
        }
    }

    /// <summary>
    /// Asks for what opens the identity key, for one signature of the device list: the passphrase, or, on a running device
    /// that doesn't keep the key (identity offline), the 24 words, which the daemon uses once and forgets (TODO 5.2).
    /// Returns the passphrase and the phrase, one of them empty.
    /// </summary>
    /// <exception cref="InputEndedException">Input ended.</exception>
    public async Task<(string Passphrase, string RecoveryPhrase)> IdentityUnlockAsync(Daemon.DaemonClient client, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(client);
        Contracts.Daemon.V1.Status status = await client.GetStatusAsync(new GetStatusRequest(), cancellationToken: cancellationToken);
        if (status.State != DaemonState.Running || status.ApiVersion < 5 || status.HoldsIdentityKey)
        {
            return (Passphrase("Passphrase"), string.Empty);
        }

        Terminal.Out.WriteLine("This device doesn't keep the identity key: enter your recovery phrase. It's used for this once and not kept.");
        string phrase = Terminal.ReadSecret("Recovery phrase (24 words): ") ?? throw new InputEndedException("no recovery phrase given");
        return (string.Empty, phrase.Trim());
    }

    /// <summary>Asks a yes-or-no question (default no).</summary>
    /// <exception cref="InputEndedException">Input ended.</exception>
    public bool Confirm(string question)
    {
        string answer = Terminal.ReadLine($"{question} [y/N] ") ?? throw new InputEndedException("no answer given");
        return answer.Trim().ToLowerInvariant() is "y" or "yes";
    }

    /// <summary>The time a ULID was made at, for display (its first 48 bits, Crockford base32).</summary>
    public static string TimeOf(string ulid)
    {
        const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";
        if (ulid is not { Length: 26 })
        {
            return string.Empty;
        }

        long ms = 0;
        foreach (char c in ulid.AsSpan(0, 10))
        {
            int digit = Alphabet.IndexOf(char.ToUpperInvariant(c), StringComparison.Ordinal);
            if (digit < 0)
            {
                return string.Empty;
            }

            ms = (ms * 32) + digit;
        }

        return DateTimeOffset.FromUnixTimeMilliseconds(ms).ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }

    /// <summary>A long key shortened for display (<c>bb1…</c> identities, endpoints).</summary>
    public static string Abbreviate(string key)
    {
        return key is { Length: > 16 } ? $"{key[..10]}…{key[^4..]}" : key;
    }
}

/// <summary>Input ended before a needed answer.</summary>
public sealed class InputEndedException : Exception
{
    /// <summary>Creates the exception.</summary>
    public InputEndedException()
    {
    }

    /// <summary>Creates the exception with a message.</summary>
    public InputEndedException(string message)
        : base(message)
    {
    }

    /// <summary>Creates the exception with a message and a cause.</summary>
    public InputEndedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
