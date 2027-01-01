// SPDX-License-Identifier: GPL-3.0-or-later
using System.CommandLine;
using BitBook.Contracts.Daemon.V1;
using Grpc.Core;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Cli;

/// <summary>Devices, sync and media: <c>devices …</c>, <c>sync</c>, <c>media fetch|policy</c>.</summary>
internal static class DeviceCommands
{
    public static IEnumerable<Command> Build(CliSession s)
    {
        yield return Devices(s);
        yield return Sync(s);
        yield return Media(s);
    }

    private static Command Devices(CliSession s)
    {
        Command devices = new("devices", "Show this account's devices.");
        devices.SetAction((parse, ct) => s.CallAsync(parse, async client => PrintDevices(s, parse, await client.ListDevicesAsync(new ListDevicesRequest(), cancellationToken: ct))));

        Argument<string> code = new("code") { Description = "The pairing code (bitbook:pair?…) the new device shows." };
        Option<bool> canAdd = new("--can-add-devices") { Description = "Give the new device the identity key, so it can add devices too." };
        Option<bool> node = new("--node") { Description = "Add it as an always-on node (it serves and stores, but doesn't post)." };
        Option<bool> storage = new("--storage") { Description = "Add it as a storage device (it keeps encrypted copies of your posts, which it can't read)." };
        Command pair = new("pair", "Add a new device to this account: compare the codes both devices show.") { code, canAdd, node, storage };
        pair.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            if (parse.GetValue(storage) && (parse.GetValue(node) || parse.GetValue(canAdd)))
            {
                s.Terminal.Err.WriteLine("bitbook: a storage device is only that: it never adds devices or serves as a node.");
                return ExitCodes.Usage;
            }

            string uri = parse.GetValue(code)!;
            DevicePreview preview = await client.PreviewDeviceAsync(new PreviewDeviceRequest { PairingUri = uri }, cancellationToken: ct);
            s.Terminal.Out.WriteLine($"Device: {preview.Name}");
            s.Terminal.Out.WriteLine($"Code: {preview.Code}");
            if (!s.Confirm("Does the new device show the same code?"))
            {
                s.Terminal.Err.WriteLine("bitbook: not added.");
                return ExitCodes.Refused;
            }

            (string passphrase, string phrase) = await s.IdentityUnlockAsync(client, ct);
            AddDeviceResponse added = await client.AddDeviceAsync(new AddDeviceRequest
            {
                PairingUri = uri,
                Passphrase = passphrase,
                RecoveryPhrase = phrase,
                CanAddDevices = parse.GetValue(canAdd),
                Role = parse.GetValue(storage) ? DeviceRole.Storage : parse.GetValue(node) ? DeviceRole.Node : DeviceRole.Full,
            }, cancellationToken: ct);
            s.Print(parse, added, o => o.WriteLine($"Added {added.Device.Name}."));
            return ExitCodes.Ok;
        }));

        Argument<string> lost = new("endpoint") { Description = "The device (its endpoint, bbe1…, from bitbook devices)." };
        Option<string> lostAt = new("--lost-at") { Description = "When you last had it (RFC 3339); what it wrote after that stops counting. Default: now." };
        Command revoke = new("revoke", "Revoke a lost device: it can't connect or post any more.") { lost, lostAt };
        revoke.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            (string passphrase, string phrase) = await s.IdentityUnlockAsync(client, ct);
            DeviceInfo device = await client.RevokeDeviceAsync(
                new RevokeDeviceRequest { Endpoint = parse.GetValue(lost)!, LostAt = parse.GetValue(lostAt) ?? string.Empty, Passphrase = passphrase, RecoveryPhrase = phrase }, cancellationToken: ct);
            s.Print(parse, device, o => o.WriteLine($"Revoked {device.Name}."));
            return ExitCodes.Ok;
        }));

        Argument<string> primary = new("endpoint") { Description = "The device to become primary (bbe1…)." };
        Command makePrimary = new("primary", "Make another device the primary (it keeps your audiences up to date).") { primary };
        makePrimary.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            (string passphrase, string phrase) = await s.IdentityUnlockAsync(client, ct);
            DeviceInfo device = await client.MakePrimaryAsync(new MakePrimaryRequest { Endpoint = parse.GetValue(primary)!, Passphrase = passphrase, RecoveryPhrase = phrase }, cancellationToken: ct);
            s.Print(parse, device, o => o.WriteLine($"{device.Name} is the primary now."));
            return ExitCodes.Ok;
        }));

        Command merge = AccountCommands.Simple(s, "merge", "Merge two versions of your device list that disagree (after a warning).", async (parse, client) =>
        {
            (string passphrase, string phrase) = await s.IdentityUnlockAsync(client, CancellationToken.None);
            return PrintDevices(s, parse, await client.MergeDevicesAsync(new MergeDevicesRequest { Passphrase = passphrase, RecoveryPhrase = phrase }));
        });

        Option<string> device = new("--device-name") { Description = "This device's name." };
        Command rekey = new("rekey", "Give this device new keys after its keys were seen on another machine; then pair it again.") { device };
        rekey.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            Status status = await client.ResolveDuplicateAsync(new ResolveDuplicateRequest { Passphrase = s.Passphrase("Passphrase"), DeviceName = parse.GetValue(device) ?? string.Empty }, cancellationToken: ct);
            return PrintPairing(s, parse, status);
        }));

        Command moved = Origin(s, "moved", "This folder was moved here: bind its keys to this computer and unlock.", FolderOrigin.Moved);
        Command copied = Origin(s, "copied", "This folder was copied to add this computer: set the copied keys aside and pair as a new device.", FolderOrigin.Copied);

        Argument<string> invite = new("invite") { Description = "An invite from a friend you met again (bitbook:invite?…)." };
        Command recover = new("recover", "After a restore without a backup: get your account back through a friend.") { invite };
        recover.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            (string passphrase, string phrase) = await s.IdentityUnlockAsync(client, ct);
            Status status = await client.RecoverWithFriendAsync(new RecoverWithFriendRequest { InviteUri = parse.GetValue(invite)!, Passphrase = passphrase, RecoveryPhrase = phrase }, cancellationToken: ct);
            s.Print(parse, status, o => o.WriteLine($"{AccountCommands.Name(status.State)}. Ask your friend to approve your new device."));
            return ExitCodes.Ok;
        }));

        Command requests = new("requests", "Show friends' new devices waiting for your approval.");
        requests.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            DeviceRequestList list = await client.ListDeviceRequestsAsync(new ListDeviceRequestsRequest(), cancellationToken: ct);
            s.Print(parse, list, o =>
            {
                foreach (PendingDeviceList r in list.Requests)
                {
                    o.WriteLine($"{r.Identity}: {string.Join(", ", r.NewDevices.Select(d => d.Name))}  (bitbook devices approve|deny {r.Identity} --list {r.List})");
                }

                if (list.Requests.Count == 0)
                {
                    o.WriteLine("None.");
                }
            });
            return ExitCodes.Ok;
        }));

        devices.Subcommands.Add(pair);
        devices.Subcommands.Add(revoke);
        devices.Subcommands.Add(makePrimary);
        devices.Subcommands.Add(merge);
        devices.Subcommands.Add(rekey);
        devices.Subcommands.Add(moved);
        devices.Subcommands.Add(copied);
        devices.Subcommands.Add(recover);
        devices.Subcommands.Add(requests);
        devices.Subcommands.Add(Decide(s, "approve", "Approve a friend's new devices.", approve: true));
        devices.Subcommands.Add(Decide(s, "deny", "Refuse a friend's new devices.", approve: false));
        return devices;
    }

    private static Command Origin(CliSession s, string name, string description, FolderOrigin origin)
    {
        Option<string> device = new("--device-name") { Description = "This device's name (when pairing as a new device)." };
        Command command = new(name, description) { device };
        command.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            Status status = await client.ResolveMoveOrCopyAsync(new ResolveMoveOrCopyRequest { Origin = origin, Passphrase = s.Passphrase("Passphrase"), DeviceName = parse.GetValue(device) ?? string.Empty }, cancellationToken: ct);
            return PrintPairing(s, parse, status);
        }));
        return command;
    }

    private static int PrintPairing(CliSession s, ParseResult parse, Status status)
    {
        s.Print(parse, status, o =>
        {
            o.WriteLine(AccountCommands.Name(status.State));
            if (status.Pairing is { Uri.Length: > 0 } pairing)
            {
                o.WriteLine("On a device of your account, scan this code (or run: bitbook devices pair <code>):");
                o.WriteLine(QrText.Render(pairing.Uri));
                o.WriteLine(pairing.Uri);
            }
        });
        return ExitCodes.Ok;
    }

    private static Command Decide(CliSession s, string verb, string description, bool approve)
    {
        Argument<string> identity = new("identity") { Description = "The friend (bb1…)." };
        Option<string> shown = new("--list") { Description = "The list bitbook devices requests showed: if another one came meanwhile, nothing is decided." };
        Command command = new(verb, description) { identity, shown };
        command.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            string friend = parse.GetValue(identity)!;
            string? list = parse.GetValue(shown);
            if (list is null)
            {
                // Show what it's about first, and decide only that.
                DeviceRequestList waiting = await client.ListDeviceRequestsAsync(new ListDeviceRequestsRequest(), cancellationToken: ct);
                if (waiting.Requests.FirstOrDefault(r => r.Identity == friend) is { } request)
                {
                    s.Terminal.Err.WriteLine($"New devices of {friend}: {string.Join(", ", request.NewDevices.Select(d => $"{d.Name} ({d.Endpoint})"))}");
                    list = request.List;
                }
            }

            DecideDeviceRequestResponse decided = await client.DecideDeviceRequestAsync(new DecideDeviceRequestRequest { Identity = friend, Approve = approve, List = list ?? string.Empty }, cancellationToken: ct);
            s.Print(parse, decided, o => o.WriteLine(decided.Decided ? "Decided." : "Nothing was waiting."));
            return ExitCodes.Ok;
        }));
        return command;
    }

    private static int PrintDevices(CliSession s, ParseResult parse, DeviceListResponse list)
    {
        s.Print(parse, list, o =>
        {
            foreach (DeviceInfo d in list.Devices)
            {
                string role = d.Role switch { DeviceRole.Node => "node", DeviceRole.Storage => "storage", _ => "full" };
                o.WriteLine($"{d.Name,-16} {role,-7} {d.Endpoint}{(d.Primary ? "  primary" : string.Empty)}{(d.ThisDevice ? "  (this device)" : string.Empty)}{(d.Revoked ? "  revoked" : string.Empty)}");
            }
        });
        return ExitCodes.Ok;
    }

    private static Command Sync(CliSession s)
    {
        Option<bool> watch = new("--watch") { Description = "Then follow downloads until interrupted." };
        Command sync = new("sync", "Ask friends for news now.") { watch };
        sync.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            SyncNowResponse done = await client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
            s.Print(parse, done, o => o.WriteLine($"Reached {done.FriendsReached} friends."));
            if (!parse.GetValue(watch))
            {
                return ExitCodes.Ok;
            }

            using AsyncServerStreamingCall<DaemonEvent> events = client.WatchEvents(new WatchEventsRequest(), cancellationToken: ct);
            try
            {
                while (await events.ResponseStream.MoveNext(ct))
                {
                    if (events.ResponseStream.Current.Transfer is TransferProgress t)
                    {
                        s.Print(parse, t, o => o.WriteLine(Transfer(t)));
                    }
                }
            }
            catch (RpcException e) when (e.StatusCode == StatusCode.Cancelled)
            {
                // Interrupted.
            }

            return ExitCodes.Ok;
        }));

        Command transfers = new("transfers", "Show the downloads running now.");
        transfers.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            TransferList list = await client.ListTransfersAsync(new ListTransfersRequest(), cancellationToken: ct);
            s.Print(parse, list, o =>
            {
                foreach (TransferProgress t in list.Transfers)
                {
                    o.WriteLine(Transfer(t));
                }

                if (list.Transfers.Count == 0)
                {
                    o.WriteLine("Nothing downloading.");
                }
            });
            return ExitCodes.Ok;
        }));

        Command warnings = new("warnings", "Show what sync set aside, and the friends it paused.");
        warnings.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            SyncWarningList list = await client.ListSyncWarningsAsync(new ListSyncWarningsRequest(), cancellationToken: ct);
            s.Print(parse, list, o =>
            {
                foreach (SyncWarning w in list.Warnings)
                {
                    o.WriteLine($"{w.Time}  {w.Kind}  {CliSession.Abbreviate(w.Owner)} {w.Feed}: {w.Detail}{(w.Evidence.Length > 0 ? $"  (kept in {w.Evidence})" : string.Empty)}");
                }

                if (list.Warnings.Count == 0)
                {
                    o.WriteLine("No warnings.");
                }
            });
            return ExitCodes.Ok;
        }));
        sync.Subcommands.Add(transfers);
        sync.Subcommands.Add(warnings);
        return sync;
    }

    /// <summary>A download as one line: the file, how far, the post's and the friend's totals, from whom and how.</summary>
    public static string Transfer(TransferProgress t)
    {
        double percent = t.BytesTotal == 0 ? 0 : 100.0 * t.BytesDone / t.BytesTotal;
        string via = t.Connection switch { ConnectionKind.Direct => "direct", ConnectionKind.Relay => "relayed", _ => "connecting" };
        string from = t.ProviderIdentity.Length > 0 ? CliSession.Abbreviate(t.ProviderIdentity) : CliSession.Abbreviate(t.Provider);
        string state = t.State switch { TransferState.Done => "done", TransferState.Failed => $"failed: {t.Error}", _ => $"{percent:0}%" };
        return $"{t.Path}  {state}  from {from} ({via})  post {t.RecordTotals.BytesDone / 1048576.0:0.0}/{t.RecordTotals.BytesTotal / 1048576.0:0.0} MiB";
    }

    private static Command Media(CliSession s)
    {
        Command media = new("media", "Fetch media left for you to ask for, or change the download policy.");

        Argument<string> owner = new("owner") { Description = "Whose feed (bb1…)." };
        Argument<string> feed = new("feed") { Description = "Which feed (main, aud-…)." };
        Argument<string> path = new("path") { Description = "The attachment's path, as bitbook show lists it." };
        Command fetch = new("fetch", "Download an attachment that's over your automatic limit.") { owner, feed, path };
        fetch.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            FetchMediaResponse done = await client.FetchMediaAsync(new FetchMediaRequest { FeedOwner = parse.GetValue(owner)!, Feed = parse.GetValue(feed)!, Path = parse.GetValue(path)! }, cancellationToken: ct);
            s.Print(parse, done, o => o.WriteLine(done.Path));
            return ExitCodes.Ok;
        }));

        Option<long?> auto = new("--auto-mb") { Description = "Download friends' media up to this size on its own." };
        Option<long?> close = new("--close-friends-mb") { Description = "The same, for friends in your close audience." };
        Option<long?> max = new("--max-attachment-mb") { Description = "The largest file you can attach (shared with your devices)." };
        Command policy = new("policy", "Show or change what downloads on its own.") { auto, close, max };
        policy.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            foreach ((string key, long? value) in new[] { ("media.auto_download_mb", parse.GetValue(auto)), ("media.close_friends_auto_download_mb", parse.GetValue(close)), ("media.max_attachment_mb", parse.GetValue(max)) })
            {
                if (value is long v)
                {
                    await client.SetSettingAsync(new SetSettingRequest { Key = key, Value = new SettingValue { Integer = v } }, cancellationToken: ct);
                }
            }

            SettingsResponse all = await client.GetSettingsAsync(new GetSettingsRequest(), cancellationToken: ct);
            SettingsResponse shown = new();
            shown.Settings.AddRange(all.Settings.Where(x => x.Key.StartsWith("media.", StringComparison.Ordinal)));
            s.Print(parse, shown, o =>
            {
                foreach (Setting x in shown.Settings)
                {
                    o.WriteLine($"{x.Key} = {AccountCommands.Text(x.Value)}");
                }
            });
            return ExitCodes.Ok;
        }));
        media.Subcommands.Add(fetch);
        media.Subcommands.Add(policy);
        return media;
    }
}
