// SPDX-License-Identifier: GPL-3.0-or-later
using System.CommandLine;
using System.Globalization;
using System.Security.Cryptography;
using BitBook.Contracts;
using BitBook.Contracts.Box.V1;
using BitBook.Contracts.Daemon.V1;
using Grpc.Core;
using Grpc.Net.Client;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Cli;

/// <summary>
/// A box, one always-on computer that holds devices for several people (TODO 5.10a, docs/design/friend-group-node.md):
/// <c>box list</c>, <c>add</c>, <c>remove</c> and <c>config</c>, run on the box itself.
/// </summary>
internal static class BoxCommands
{
    /// <summary>How long a new place's daemon may take to answer.</summary>
    private static readonly TimeSpan StartWait = TimeSpan.FromSeconds(60);

    /// <summary>Builds the group's commands.</summary>
    public static IEnumerable<Command> Build(CliSession s)
    {
        Option<string?> folder = new("--box") { Description = "The box's folder (default: $BITBOOK_BOX, else ~/BitBookBox).", Recursive = true };
        Command box = new("box", "An always-on computer for a circle of friends: it keeps encrypted copies for each of them. Run on that computer.");
        box.Options.Add(folder);
        box.Subcommands.Add(List(s, folder));
        box.Subcommands.Add(Add(s, folder));
        box.Subcommands.Add(Remove(s, folder));
        box.Subcommands.Add(AccountCommands.Config(
            s,
            "Show the box's settings, or one of them; change one with: bitbook box config set <key> <value>.",
            "Change one setting for every device on the box, now and later. They start again with it.",
            (parse, call) => OnBoxAsync(s, parse, folder, client => call(new SettingsCalls(
                async ct => await client.GetSettingsAsync(new GetSettingsRequest(), cancellationToken: ct),
                async (request, ct) => await client.SetSettingAsync(request, cancellationToken: ct))))));
        yield return box;
    }

    private static Command List(CliSession s, Option<string?> box)
    {
        Command list = new("list", "Whose devices are on this box, and how they are.");
        list.SetAction((parse, ct) => OnBoxAsync(s, parse, box, async client =>
        {
            PlaceList places = await client.ListPlacesAsync(new ListPlacesRequest(), cancellationToken: ct);
            if (parse.GetValue(s.AsJson))
            {
                s.Print(parse, places, _ => { });
                return ExitCodes.Ok;
            }

            if (places.Places.Count == 0)
            {
                s.Terminal.Out.WriteLine("Nobody yet. Add someone with: bitbook box add <name>");
            }

            foreach (Place place in places.Places)
            {
                s.Terminal.Out.WriteLine($"{place.Name,-20} {await DescribeAsync(s, place, ct)}");
            }

            return ExitCodes.Ok;
        }));
        return list;
    }

    private static Command Add(CliSession s, Option<string?> box)
    {
        Argument<string> name = new("name") { Description = "Whose device it is, for example Asha. Only you see this name." };
        Option<bool> node = new("--node") { Description = "Your own device, which also keeps readable copies of your posts, chats and friends' posts. Only on a computer of yours." };
        Option<string?> device = new("--device-name") { Description = "The name they see in their list of devices (default: \"Always-on box\")." };
        Command add = new("add", "Add someone's device to this box: they scan a code in their BitBook, and you both compare six digits.") { name, node, device };
        add.SetAction((parse, ct) => OnBoxAsync(s, parse, box, async client =>
        {
            Place place = await client.AddPlaceAsync(new AddPlaceRequest { Name = parse.GetValue(name)! }, cancellationToken: ct);
            DeviceRole role = parse.GetValue(node) ? DeviceRole.Node : DeviceRole.Storage;
            return await s.CallAsync(place.Folder, channel => PairAsync(s, place, new Daemon.DaemonClient(channel), role, parse.GetValue(device), ct), $"the daemon of {place.Name} doesn't answer. The box's log says why.");
        }));
        return add;
    }

    private static Command Remove(CliSession s, Option<string?> box)
    {
        Argument<string> name = new("name") { Description = "The name shown by: bitbook box list" };
        Command remove = new("remove", "Take someone's device off this box. Its folder is moved to removed/, not deleted.") { name };
        remove.SetAction((parse, ct) => OnBoxAsync(s, parse, box, async client =>
        {
            string who = parse.GetValue(name)!;
            RemovePlaceResponse removed = await client.RemovePlaceAsync(new RemovePlaceRequest { Name = who }, cancellationToken: ct);
            s.Print(parse, removed, o =>
            {
                o.WriteLine($"{who} is off this box. Its folder is now {removed.MovedTo}: delete it when you're sure.");
                o.WriteLine("They should also remove the device from their account, in BitBook under Me, Devices (Revoke).");
            });
            return ExitCodes.Ok;
        }));
        return remove;
    }

    /// <summary>Pairs a new place with the account of the person it's for.</summary>
    private static async Task<int> PairAsync(CliSession s, Place place, Daemon.DaemonClient client, DeviceRole role, string? deviceName, CancellationToken ct)
    {
        Status status = await FirstAnswerAsync(client, ct);
        if (status.State == DaemonState.Pairing)
        {
            // An earlier try was interrupted: its code is withdrawn, and a new one is shown.
            status = await client.CancelJoinAsync(new CancelJoinRequest(), cancellationToken: ct);
        }

        if (status.State != DaemonState.NoIdentity)
        {
            s.Terminal.Err.WriteLine($"bitbook: {place.Name} already has a device on this box. To start over, take it off first: bitbook box remove \"{place.Name}\"");
            return ExitCodes.Refused;
        }

        // Nobody will ever type this passphrase: the box's settings (unlock.mode = "plaintext") replace it at once.
        StartJoinRequest request = new()
        {
            Passphrase = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
            DeviceName = deviceName is { Length: > 0 } ? deviceName : "Always-on box",
            OnlyRole = role,
        };
        string scan = role == DeviceRole.Node
            ? "In BitBook on your own computer, open Me, Devices, Add a device, scan this code or paste the link, and choose the always-on node:"
            : $"{place.Name} opens Me, Devices, Add a device in BitBook, scans this code or pastes the link, and chooses the storage device:";
        Status? joined = await Joining.RunAsync(s, client, request, scan, $"Does {(role == DeviceRole.Node ? "your BitBook" : $"{place.Name}'s BitBook")} show the same code?", ct);
        if (joined is null)
        {
            s.Terminal.Err.WriteLine($"To try again: bitbook box add \"{place.Name}\"");
            return ExitCodes.Refused;
        }

        if (joined.State != DaemonState.Running)
        {
            s.Terminal.Err.WriteLine($"bitbook: {(joined.Problem.Length > 0 ? joined.Problem : "the device didn't start.")}");
            return ExitCodes.Refused;
        }

        s.Terminal.Out.WriteLine(role == DeviceRole.Node
            ? $"{place.Name} is on this box. It keeps readable copies of everything you can read, and passes your posts on while your computers are off."
            : $"{place.Name} is on this box. It keeps encrypted copies of their posts, which this box can't read, and passes them on while their computers are off.");
        return ExitCodes.Ok;
    }

    /// <summary>The first answer of a daemon that was only just started.</summary>
    private static async Task<Status> FirstAnswerAsync(Daemon.DaemonClient client, CancellationToken ct)
    {
        DateTime deadline = DateTime.UtcNow + StartWait;
        while (true)
        {
            try
            {
                return await client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct);
            }
            catch (RpcException e) when (CliSession.NothingAnswers(e) && DateTime.UtcNow < deadline)
            {
                await Task.Delay(200, ct);
            }
        }
    }

    /// <summary>One place in words: what its own daemon says, and its size.</summary>
    private static async Task<string> DescribeAsync(CliSession s, Place place, CancellationToken ct)
    {
        string size = $"{place.Bytes / 1e9:0.0} GB".ToString(CultureInfo.InvariantCulture);
        try
        {
            using GrpcChannel channel = s.Connect(place.Folder);
            Daemon.DaemonClient client = new(channel);
            Status status = await client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct);
            if (status.State != DaemonState.Running)
            {
                return status.State switch
                {
                    DaemonState.NoIdentity => $"not paired yet (bitbook box add \"{place.Name}\")",
                    DaemonState.Pairing => "waiting for its code to be scanned",
                    DaemonState.Starting => "starting",
                    _ => $"not running: {(status.Problem.Length > 0 ? status.Problem : status.State.ToString())}",
                };
            }

            DeviceListResponse devices = await client.ListDevicesAsync(new ListDevicesRequest(), cancellationToken: ct);
            string kind = devices.Devices.FirstOrDefault(d => d.ThisDevice) switch
            {
                { Revoked: true } => "removed from its account",
                { Role: DeviceRole.Storage } => "encrypted copies",
                _ => "readable copies",
            };
            string full = status.CopiesWaiting > 0 ? $", full: {status.CopiesWaiting} copies wait for room" : string.Empty;
            return $"running, {kind}, {size}{full}";
        }
        catch (RpcException e) when (CliSession.NothingAnswers(e))
        {
            return place.Restarts > 0 ? $"stopped, started again {place.Restarts} times: the box's log says why" : "starting";
        }
    }

    private static Task<int> OnBoxAsync(CliSession s, ParseResult parse, Option<string?> box, Func<Box.BoxClient, Task<int>> call)
    {
        string folder = parse.GetValue(box) is { Length: > 0 } given ? Path.GetFullPath(given)
            : Environment.GetEnvironmentVariable("BITBOOK_BOX") is { Length: > 0 } fromEnv ? Path.GetFullPath(fromEnv)
            : DaemonEndpoint.DefaultBoxFolder();
        return s.CallAsync(folder, channel => call(new Box.BoxClient(channel)), $"no box runs for {folder}. Start it with: bitbookd --box \"{folder}\"");
    }
}
