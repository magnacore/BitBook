// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.RegularExpressions;
using BitBook.Cli;
using BitBook.Contracts;
using BitBook.Contracts.Box.V1;
using BitBook.Contracts.Daemon.V1;
using BitBook.Daemon.Box;
using BitBook.Daemon.Tests;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;

namespace BitBook.Integration.Tests;

/// <summary>A box for a circle of friends (TODO 5.10a), as its host uses it: <c>bitbook box</c> against a real supervisor.</summary>
public sealed partial class CliTests
{
    private string Sockets => Path.Combine(_world.Root, "r");

    /// <summary>Every folder's daemon by its usual socket name, in the test's own runtime directory: places are found this way.</summary>
    private GrpcChannel ConnectByFolder(string folder) => DaemonChannel.Create(DaemonEndpoint.SocketPath(folder, Sockets));

    private async Task<Run> BoxAsync(string[] args, CancellationToken ct, params string[] input)
    {
        using ScriptedTerminal terminal = new(input);
        int code = await CliApp.RunAsync(["box", "--box", BoxPath, .. args], terminal, ConnectByFolder, ct);
        return new Run(code, terminal.Output, terminal.Errors);
    }

    private string BoxPath => Path.Combine(_world.Root, "box");

    [Fact]
    public async Task AFriendJoinsABoxWithEncryptedCopiesOnlyAndComesBackAfterARestart()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        (RunningDaemon asha, _) = await _world.PersonAsync("asha", "Asha");
        _world.SetTimings(Path.Combine("box", "places", "Asha"), World.Fast with { StorageFetchInterval = TimeSpan.FromSeconds(1) });
        const string Secret = "The key is under the blue pot.";
        await asha.Client.CreatePostAsync(new CreatePostRequest { Body = Secret }, cancellationToken: ct);

        // No box yet: the command says how to start one.
        Run none = await BoxAsync(["list"], ct);
        Assert.Equal((ExitCodes.NoDaemon, true), (none.Code, none.Err.Contains("bitbookd --box", StringComparison.Ordinal)));

        WebApplication box = BoxHost.Build(new BoxOptions(BoxPath, Sockets), services => services.AddSingleton<IPlaceLauncher>(new InProcess(_world)));
        await using (box)
        {
            await box.StartAsync(ct);
            Assert.Contains("Nobody yet", (await BoxAsync(["list"], ct)).Out, StringComparison.Ordinal);
            Run bad = await BoxAsync(["add", "../asha"], ct);
            Assert.Equal((ExitCodes.Refused, true), (bad.Code, bad.Err.Contains("only letters", StringComparison.Ordinal)));

            // The host adds a place; Asha scans its code, and both compare the six digits.
            using ScriptedTerminal host = new("y");
            Task<int> adding = CliApp.RunAsync(["box", "add", "Asha", "--box", BoxPath], host, ConnectByFolder, ct);
            await World.EventuallyAsync(() => Task.FromResult(host.Output.Contains("bitbook:pair?", StringComparison.Ordinal)), ct, TimeSpan.FromSeconds(30));
            string code = Regex.Match(host.Output, "bitbook:pair\\?\\S+").Value;

            // Asha picks the wrong kind of device first. The box refuses: it never takes readable copies of a friend's posts.
            RpcException wrong = await Assert.ThrowsAsync<RpcException>(async () => await asha.Client.AddDeviceAsync(
                new AddDeviceRequest { PairingUri = code, Passphrase = Passphrase, Role = DeviceRole.Node }, cancellationToken: ct));
            Assert.Contains("only joins as a storage device", wrong.Status.Detail, StringComparison.Ordinal);
            string place = Path.Combine(BoxPath, "places", "Asha");
            Assert.False(Directory.Exists(Path.Combine(place, "identity")));
            Assert.Single((await asha.Client.ListDevicesAsync(new ListDevicesRequest(), cancellationToken: ct)).Devices);

            await asha.Client.AddDeviceAsync(new AddDeviceRequest { PairingUri = code, Passphrase = Passphrase, Role = DeviceRole.Storage }, cancellationToken: ct);
            Assert.True(await adding == ExitCodes.Ok, host.Errors);
            Assert.Contains("which this box can't read", host.Output, StringComparison.Ordinal);
            Assert.Contains("Always-on box", (await asha.Client.ListDevicesAsync(new ListDevicesRequest(), cancellationToken: ct)).Devices.Select(d => d.Name));

            // Its key opens without a passphrase from the first moment, so a power cut never leaves it locked.
            Assert.Contains("\"alg\":\"none\"", await File.ReadAllTextAsync(Path.Combine(place, "identity", "device-key.enc"), ct), StringComparison.Ordinal);
            await World.EventuallyAsync(async () => Regex.IsMatch((await BoxAsync(["list"], ct)).Out, "Asha +running, encrypted copies, "), ct, TimeSpan.FromSeconds(30));

            // Adding her again changes nothing.
            Run again = await BoxAsync(["add", "asha"], ct);
            Assert.Equal((ExitCodes.Refused, true), (again.Code, again.Err.Contains("already has a device on this box", StringComparison.Ordinal)));
            await World.EventuallyAsync(() => Task.FromResult(Directory.EnumerateDirectories(place, "mirror-*", SearchOption.AllDirectories).Any()), ct, TimeSpan.FromSeconds(60));

            // The host gives everyone on the box more room: her device starts again with it.
            Assert.Contains("storage.disk_cap_gb = 50", (await BoxAsync(["config"], ct)).Out, StringComparison.Ordinal);
            Run more = await BoxAsync(["config", "set", "storage.disk_cap_gb", "200"], ct);
            Assert.True(more.Code == ExitCodes.Ok, more.Err);
            Assert.Equal("storage.disk_cap_gb = 200", more.Out.Trim());
            Assert.Contains("disk_cap_gb = 200", await File.ReadAllTextAsync(Path.Combine(place, "bitbook.toml"), ct), StringComparison.Ordinal);
            await World.EventuallyAsync(async () => Regex.IsMatch((await BoxAsync(["list"], ct)).Out, "Asha +running, encrypted copies, "), ct, TimeSpan.FromSeconds(30));
            Assert.Equal(ExitCodes.Usage, (await BoxAsync(["config", "set", "unlock.mode", "passphrase"], ct)).Code);
            await box.StopAsync(ct);
        }

        // The box starts again: her device runs by itself, and nothing on the box is readable.
        box = BoxHost.Build(new BoxOptions(BoxPath, Sockets), services => services.AddSingleton<IPlaceLauncher>(new InProcess(_world)));
        await using (box)
        {
            await box.StartAsync(ct);
            await World.EventuallyAsync(async () => (await BoxAsync(["list"], ct)).Out.Contains("running, encrypted copies", StringComparison.Ordinal), ct, TimeSpan.FromSeconds(30));
            int read = 0;
            foreach (string file in Directory.EnumerateFiles(BoxPath, "*", SearchOption.AllDirectories).Where(f => Path.GetFileName(f) != "daemon.lock"))
            {
                try
                {
                    Assert.False((await File.ReadAllBytesAsync(file, ct)).AsSpan().IndexOf("blue pot"u8) >= 0, $"{file} is readable");
                    read++;
                }
                catch (FileNotFoundException)
                {
                    // Her device runs: what it was just writing under another name has its own by now.
                }
            }

            Assert.InRange(read, 10, int.MaxValue);

            Run removed = await BoxAsync(["remove", "Asha"], ct);
            Assert.True(removed.Code == ExitCodes.Ok, removed.Err);
            Assert.Contains("Revoke", removed.Out, StringComparison.Ordinal);
            Assert.True(Directory.Exists(Path.Combine(Assert.Single(Directory.EnumerateDirectories(Path.Combine(BoxPath, "removed"))), "identity")));
            Assert.Contains("Nobody yet", (await BoxAsync(["list"], ct)).Out, StringComparison.Ordinal);
            await box.StopAsync(ct);
        }
    }

    [Fact]
    public async Task ABoxsDaemonsAreProgramsOfTheirOwnThatNeverOutliveIt()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        BoxOptions options = new(BoxPath, Sockets, TestHost.SidecarBinary());
        Recording launcher = new(new PlaceLauncher(options));
        // It would end a daemon that doesn't stop only after an hour, so within this test one stops only by itself.
        WebApplication box = BoxHost.Build(options, services => services.AddSingleton<IPlaceLauncher>(launcher).AddSingleton(BoxTimings.Default with { Patience = TimeSpan.FromHours(1) }));
        await using (box)
        {
            await box.StartAsync(ct);
            using GrpcChannel channel = ConnectByFolder(BoxPath);
            Place place = await new Box.BoxClient(channel).AddPlaceAsync(new AddPlaceRequest { Name = "Asha" }, cancellationToken: ct);
            await AnswersAsync(place.Folder, ct);
            int first = Assert.Single(launcher.Started);
            Assert.NotEqual(Environment.ProcessId, first);

            // Killed, it's started again.
            using (Process killed = Process.GetProcessById(first))
            {
                killed.Kill();
            }

            await World.EventuallyAsync(() => Task.FromResult(launcher.Started.Count == 2), ct, TimeSpan.FromSeconds(30));
            await AnswersAsync(place.Folder, ct);
            Assert.True(IsRunning(launcher.Started.Last()));

            // Its input closes when the box stops, as when the box crashes: it stops by itself.
            Task stopping = box.StopAsync(ct);
            try
            {
                await stopping.WaitAsync(TimeSpan.FromSeconds(60), ct);
            }
            finally
            {
                if (IsRunning(launcher.Started.Last()))
                {
                    using Process left = Process.GetProcessById(launcher.Started.Last());
                    left.Kill();
                }
            }
        }

        Assert.False(IsRunning(launcher.Started.Last()));
    }

    /// <summary>Waits until a place's daemon answers.</summary>
    private Task AnswersAsync(string folder, CancellationToken ct)
    {
        return World.EventuallyAsync(
            async () =>
            {
                using GrpcChannel channel = ConnectByFolder(folder);
                try
                {
                    return (await new Contracts.Daemon.V1.Daemon.DaemonClient(channel).GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).State == DaemonState.NoIdentity;
                }
                catch (RpcException)
                {
                    return false;
                }
            },
            ct,
            TimeSpan.FromSeconds(30));
    }

    private static bool IsRunning(int id)
    {
        try
        {
            using Process process = Process.GetProcessById(id);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>Notes the process ID of every daemon started.</summary>
    private sealed class Recording(IPlaceLauncher inner) : IPlaceLauncher
    {
        public ConcurrentQueue<int> Started { get; } = [];

        public IPlaceProcess Start(string folder, Action<string> log)
        {
            IPlaceProcess process = inner.Start(folder, log);
            Started.Enqueue(process.Id);
            return process;
        }
    }

    /// <summary>Runs places' daemons in this process, on the test's in-memory network.</summary>
    private sealed class InProcess(World world) : IPlaceLauncher
    {
        public IPlaceProcess Start(string folder, Action<string> log) => new Hosted(world, Path.GetRelativePath(world.Root, folder));

        private sealed class Hosted : IPlaceProcess
        {
            private readonly World _world;
            private readonly TaskCompletionSource _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly Task<RunningDaemon> _started;

            public Hosted(World world, string who)
            {
                _world = world;
                _started = Task.Run(() => world.StartAsync(who, machine: "box", headless: true));
            }

            public int Id => 0;

            public Task Exited => _ended.Task;

            public async Task StopAsync(TimeSpan patience)
            {
                await _world.StopAsync(await _started);
                _ended.TrySetResult();
            }

            public void Dispose()
            {
            }
        }
    }
}
