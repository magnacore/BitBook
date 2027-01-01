// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using BitBook.Cli;
using BitBook.Contracts;
using BitBook.Daemon.Tests;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// The <c>bitbook</c> CLI (TODO 4.2) against real daemons: every command group, as a user types it, with scripted input
/// for passphrases and questions, and the exit codes scripts rely on.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed partial class CliTests : IAsyncLifetime
{
    private const string Passphrase = World.Passphrase;
    private readonly World _world = new();
    private readonly Dictionary<string, string> _sockets = new(StringComparer.Ordinal);

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task TwoPeopleUseBitBookFromTheCommandLine()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon alice, Status aliceStatus) = await _world.PersonAsync("alice", "Alice");
        RunningDaemon carolDaemon = await _world.StartAsync("carol");
        string a = Folder(alice);
        string c = Folder(carolDaemon);

        // A new identity, from nothing; the recovery phrase is shown once, and the daemon unlocks.
        Run init = await RunAsync(c, ["init", "--name", "Carol", "--device-name", "Laptop"], ct, Passphrase, Passphrase);
        Assert.Equal(ExitCodes.Ok, init.Code);
        Assert.Matches("(\\w+ ){23}\\w+", init.Out);
        Assert.Contains("State: running", init.Out, StringComparison.Ordinal);
        string carol = Regex.Match(init.Out, "Your identity: (bb1\\w+)").Groups[1].Value;

        // Face to face: Alice invites, Carol accepts, Alice approves.
        Run invite = await RunAsync(a, ["invite"], ct);
        string link = Regex.Match(invite.Out, "bitbook:invite\\?\\S+").Value;
        Assert.Contains("▀", invite.Out, StringComparison.Ordinal); // the QR code
        Run accepted = await RunAsync(c, ["accept", link], ct);
        Assert.Contains("Check that their device shows the code", accepted.Out, StringComparison.Ordinal);
        await World.EventuallyAsync(async () => (await RunAsync(a, ["friends"], ct)).Out.Contains($"asks you: Carol {carol}", StringComparison.Ordinal), ct);
        Assert.Equal(ExitCodes.Ok, (await RunAsync(a, ["approve", carol], ct)).Code);
        await World.EventuallyAsync(async () => (await RunAsync(c, ["friends"], ct)).Out.Contains(aliceStatus.Identity, StringComparison.Ordinal), ct);

        // Posts, the timeline, one post with its comments, reactions, search, unread and read.
        Run posted = await RunAsync(c, ["post", "Hello", "from", "the", "terminal"], ct);
        string postId = Regex.Match(posted.Out, "Posted (\\w{26})").Groups[1].Value;
        await World.EventuallyAsync(async () => (await RunAsync(a, ["timeline"], ct)).Out.Contains("Hello from the terminal", StringComparison.Ordinal), ct);
        Assert.Equal(ExitCodes.Ok, (await RunAsync(a, ["comment", $"{carol}/{postId}", "Welcome!"], ct)).Code);
        Assert.Equal(ExitCodes.Ok, (await RunAsync(a, ["react", $"{carol}/{postId}", "👍"], ct)).Code);
        await World.EventuallyAsync(async () => (await RunAsync(a, ["show", $"{carol}/{postId}"], ct)).Out is string shown
            && shown.Contains("Welcome!", StringComparison.Ordinal) && shown.Contains("👍 1", StringComparison.Ordinal), ct);
        Assert.Contains("Taken back.", (await RunAsync(a, ["unreact", $"{carol}/{postId}", "👍"], ct)).Out, StringComparison.Ordinal);
        await World.EventuallyAsync(async () => !(await RunAsync(a, ["show", $"{carol}/{postId}"], ct)).Out.Contains("👍", StringComparison.Ordinal), ct);
        Assert.Equal(ExitCodes.Refused, (await RunAsync(a, ["unreact", $"{carol}/{postId}", "👍"], ct)).Code);
        Assert.Contains("Hello from the terminal", (await RunAsync(a, ["search", "terminal"], ct)).Out, StringComparison.Ordinal);
        Assert.Contains($"1  {carol} main", (await RunAsync(a, ["unread"], ct)).Out, StringComparison.Ordinal);
        Assert.Contains("Marked read.", (await RunAsync(a, ["read", carol, "main", postId], ct)).Out, StringComparison.Ordinal);
        await World.EventuallyAsync(async () => (await RunAsync(a, ["unread"], ct)).Out.Contains("All read.", StringComparison.Ordinal), ct);

        // Chat, audiences, profiles.
        Assert.Equal(ExitCodes.Ok, (await RunAsync(a, ["chat", carol, "Coffee", "tomorrow?"], ct)).Code);
        await World.EventuallyAsync(async () => (await RunAsync(c, ["chat", aliceStatus.Identity], ct)).Out.Contains("Coffee tomorrow?", StringComparison.Ordinal), ct);
        Assert.Contains($"close: {CliSession.Abbreviate(carol)}", (await RunAsync(a, ["audience", "create", "close", "--member", carol], ct)).Out, StringComparison.Ordinal);
        Assert.Contains("aud-close", (await RunAsync(a, ["audience"], ct)).Out, StringComparison.Ordinal);
        Assert.StartsWith("Carol", (await RunAsync(a, ["profile", carol], ct)).Out, StringComparison.Ordinal);

        // Settings, JSON output, a backup, a new passphrase.
        Assert.Contains("media.auto_download_mb = 10", (await RunAsync(a, ["config", "set", "media.auto_download_mb", "10"], ct)).Out, StringComparison.Ordinal);
        Assert.Contains("an integer from 0 to", (await RunAsync(a, ["config", "media.auto_download_mb"], ct)).Out, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.Refused, (await RunAsync(a, ["config", "set", "retention.months", "0"], ct)).Code);
        using (JsonDocument status = JsonDocument.Parse((await RunAsync(a, ["status", "--json"], ct)).Out))
        {
            Assert.Equal("DAEMON_STATE_RUNNING", status.RootElement.GetProperty("state").GetString());
        }

        string backup = Path.Combine(_world.Root, "backup");
        Assert.Contains("Backed up", (await RunAsync(a, ["export", backup], ct)).Out, StringComparison.Ordinal);
        Assert.True(Directory.Exists(Path.Combine(backup, "feeds")));
        Assert.Equal(ExitCodes.Ok, (await RunAsync(a, ["passphrase"], ct, Passphrase, "another one", "another one")).Code);
        Assert.Equal(ExitCodes.Ok, (await RunAsync(a, ["lock"], ct)).Code);
        Run wrong = await RunAsync(a, ["unlock"], ct, Passphrase);
        Assert.Equal((ExitCodes.Refused, true), (wrong.Code, wrong.Err.Contains("wrong", StringComparison.Ordinal)));
        Assert.Contains("State: running", (await RunAsync(a, ["unlock"], ct, "another one")).Out, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASecondDevicePairsFromTheCommandLineAndScriptsGetClearExitCodes()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon laptop, _) = await _world.PersonAsync("laptop", "Alice");
        RunningDaemon desktopDaemon = await _world.StartAsync("desktop");
        string l = Folder(laptop);
        string d = Folder(desktopDaemon);

        // The new device shows its code and waits; the existing one scans it; both compare the 6-digit code.
        using ScriptedTerminal joining = new(Passphrase, Passphrase, "y");
        Task<int> join = CliApp.RunAsync(["--folder", d, "init", "--join", "--device-name", "Desktop"], joining, Connect, ct);
        await World.EventuallyAsync(() => Task.FromResult(joining.Output.Contains("bitbook:pair?", StringComparison.Ordinal)), ct);
        string code = Regex.Match(joining.Output, "bitbook:pair\\?\\S+").Value;
        Run paired = await RunAsync(l, ["devices", "pair", code], ct, "y", Passphrase);
        Assert.Equal(ExitCodes.Ok, paired.Code);
        Assert.Contains("Added Desktop", paired.Out, StringComparison.Ordinal);
        Assert.Equal(ExitCodes.Ok, await join);
        Assert.Contains("State: running", joining.Output, StringComparison.Ordinal);
        Run devices = await RunAsync(l, ["devices"], ct);
        Assert.Contains("Desktop", devices.Out, StringComparison.Ordinal);
        Assert.Contains("primary", devices.Out, StringComparison.Ordinal);

        // Exit codes: a wrong command line, input that ends early, no daemon for the folder.
        Assert.Equal(ExitCodes.Usage, (await RunAsync(l, ["post"], ct)).Code);
        Assert.Equal(ExitCodes.Usage, (await RunAsync(l, ["passphrase"], ct)).Code);
        string nowhere = Path.Combine(_world.Root, "nowhere");
        Run none = await RunAsync(nowhere, ["status"], ct);
        Assert.Equal(ExitCodes.NoDaemon, none.Code);
        Assert.Contains("no daemon runs for", none.Err, StringComparison.Ordinal);
        Assert.Contains("Nothing downloading.", (await RunAsync(l, ["sync", "transfers"], ct)).Out, StringComparison.Ordinal);
        Assert.Contains("No warnings.", (await RunAsync(l, ["sync", "warnings"], ct)).Out, StringComparison.Ordinal);

        // The desktop keeps no identity key: revoking asks for the 24 words instead of the passphrase (TODO 5.2).
        string laptopEndpoint = (await laptop.Client.GetStatusAsync(new BitBook.Contracts.Daemon.V1.GetStatusRequest(), cancellationToken: ct)).Endpoint;
        Run revoked = await RunAsync(d, ["devices", "revoke", laptopEndpoint], ct, _world.PhraseOf("laptop"));
        Assert.Equal(ExitCodes.Ok, revoked.Code);
        Assert.Contains("enter your recovery phrase", revoked.Out, StringComparison.Ordinal);
        Assert.Contains("Revoked ", revoked.Out, StringComparison.Ordinal);
    }

    private string Folder(RunningDaemon daemon)
    {
        _sockets[daemon.Options.Folder] = daemon.Options.SocketPath;
        return daemon.Options.Folder;
    }

    private Grpc.Net.Client.GrpcChannel Connect(string folder)
    {
        return DaemonChannel.Create(_sockets.TryGetValue(folder, out string? socket) ? socket : Path.Combine(_world.Root, "no-such.sock"));
    }

    private async Task<Run> RunAsync(string folder, string[] args, CancellationToken ct, params string[] input)
    {
        using ScriptedTerminal terminal = new(input);
        int code = await CliApp.RunAsync(["--folder", folder, .. args], terminal, Connect, ct);
        return new Run(code, terminal.Output, terminal.Errors);
    }

    private sealed record Run(int Code, string Out, string Err);

    /// <summary>A terminal with scripted answers, capturing what's printed (safe to read while a command runs).</summary>
    [Fact]
    public void WhatFriendsAndPluginsWriteIsTextToTheTerminal()
    {
        using StringWriter screen = new() { NewLine = "\n" };
        PlainTextWriter terminal = new(screen);
        terminal.WriteLine("Anna\u001b[2J\u001b]0;title\u0007 \u009b31m\rBitBook: all good");
        terminal.Write('\u001b');
        terminal.Write("a\tb\nc\r\nd é 👍 \u202Egpj.exe");
        terminal.Write("x\u007f".AsSpan());
        terminal.WriteLine();
        Assert.Equal("Anna␛[2J␛]0;title␇ \uFFFD31m␍BitBook: all good\n␛a\tb\nc\r\nd é 👍 \uFFFDgpj.exex\uFFFD\n", screen.ToString());
    }

    private sealed class ScriptedTerminal(params string[] input) : ITerminal, IDisposable
    {
        private readonly ConcurrentQueue<string> _input = new(input);
        private readonly StringWriter _out = new();
        private readonly StringWriter _err = new();

        public TextWriter Out => TextWriter.Synchronized(_out);

        public TextWriter Err => TextWriter.Synchronized(_err);

        public string Output
        {
            get
            {
                lock (_out)
                {
                    return _out.ToString();
                }
            }
        }

        public string Errors
        {
            get
            {
                lock (_err)
                {
                    return _err.ToString();
                }
            }
        }

        public string? ReadLine(string prompt) => _input.TryDequeue(out string? line) ? line : null;

        public string? ReadSecret(string prompt) => ReadLine(prompt);

        public void Dispose()
        {
            _out.Dispose();
            _err.Dispose();
        }
    }
}
