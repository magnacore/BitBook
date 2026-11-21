// SPDX-License-Identifier: GPL-3.0-or-later
using System.CommandLine;
using BitBook.Contracts.Daemon.V1;
using Grpc.Core;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Cli;

/// <summary>The account and the daemon: <c>init</c> (new, <c>--join</c>, <c>--restore</c>), <c>unlock</c>, <c>lock</c>, <c>status</c>, <c>shutdown</c>, <c>passphrase</c>, <c>export</c>, <c>config</c>, <c>events</c>.</summary>
internal static class AccountCommands
{
    /// <summary>How long <c>init --join</c> waits for the existing device and for the account to arrive.</summary>
    private static readonly TimeSpan PairingWait = TimeSpan.FromMinutes(10);

    public static IEnumerable<Command> Build(CliSession s)
    {
        yield return Init(s);
        yield return Simple(s, "unlock", "Unlock this device's keys and start syncing.", async (parse, client) =>
            Status(s, parse, await client.UnlockAsync(new UnlockRequest { Passphrase = s.Passphrase("Passphrase") })));
        yield return Simple(s, "lock", "Stop syncing and forget the keys until the next unlock.", async (parse, client) =>
            Status(s, parse, await client.LockAsync(new LockRequest())));
        yield return Simple(s, "status", "Show the daemon's state.", async (parse, client) =>
            Status(s, parse, await client.GetStatusAsync(new GetStatusRequest())));
        yield return Simple(s, "shutdown", "Stop the daemon.", async (parse, client) =>
        {
            await client.ShutdownAsync(new ShutdownRequest());
            s.Terminal.Out.WriteLine("The daemon is stopping.");
            return ExitCodes.Ok;
        });
        yield return Simple(s, "passphrase", "Change the passphrase that opens this device's keys.", async (parse, client) =>
        {
            string current = s.Passphrase("Current passphrase");
            string next = s.Passphrase("New passphrase", confirm: true);
            await client.ChangePassphraseAsync(new ChangePassphraseRequest { Current = current, Next = next });
            s.Terminal.Out.WriteLine("The passphrase is changed.");
            return ExitCodes.Ok;
        });
        yield return Export(s);
        yield return Config(s);
        yield return Events(s);
    }

    /// <summary>A command with no arguments of its own, calling the daemon.</summary>
    public static Command Simple(CliSession s, string name, string description, Func<ParseResult, Daemon.DaemonClient, Task<int>> call)
    {
        Command command = new(name, description);
        command.SetAction((parse, _) => s.CallAsync(parse, client => call(parse, client)));
        return command;
    }

    private static int Status(CliSession s, ParseResult parse, Status status)
    {
        s.Print(parse, status, o =>
        {
            o.WriteLine($"State: {Name(status.State)}");
            o.WriteLine($"Folder: {status.Folder}");
            if (status.Identity.Length > 0)
            {
                o.WriteLine($"Identity: {status.Identity}");
            }

            if (status.Endpoint.Length > 0)
            {
                o.WriteLine($"This device: {status.Endpoint}");
            }

            if (status.Problem.Length > 0)
            {
                o.WriteLine($"Problem: {status.Problem}");
            }

            o.WriteLine($"Daemon {status.DaemonVersion}, API {status.ApiVersion}");
        });
        return ExitCodes.Ok;
    }

    /// <summary>A daemon state in plain words.</summary>
    public static string Name(DaemonState state)
    {
        return state switch
        {
            DaemonState.NoIdentity => "no identity yet (bitbook init)",
            DaemonState.Locked => "locked (bitbook unlock)",
            DaemonState.Starting => "starting",
            DaemonState.Running => "running",
            DaemonState.MovedOrCopied => "moved or copied: decide first (bitbook devices moved | copied)",
            DaemonState.Failed => "failed",
            DaemonState.Pairing => "pairing",
            DaemonState.Restoring => "restoring: scan a friend's invite (bitbook devices recover <invite>)",
            DaemonState.DuplicateDevice => "this device's keys run elsewhere: re-key it (bitbook devices rekey)",
            _ => state.ToString(),
        };
    }

    private static Command Init(CliSession s)
    {
        Option<string> name = new("--name") { Description = "Your name, as friends will see it." };
        Option<string> device = new("--device-name") { Description = "This device's name, for example \"Laptop\"." };
        Option<bool> join = new("--join") { Description = "Add this device to your existing account (pair with a device that has it)." };
        Option<bool> restore = new("--restore") { Description = "Restore your account from its recovery phrase (into a backup, or an empty folder)." };
        Option<bool> offline = new("--identity-offline") { Description = "Don't keep the identity key on this device (it can't add devices then)." };
        Command command = new("init", "Create your identity, or join or restore an existing one, in this folder.") { name, device, join, restore, offline };
        command.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            if (parse.GetValue(join))
            {
                return await JoinAsync(s, parse, client, parse.GetValue(device) ?? string.Empty, ct);
            }

            if (parse.GetValue(restore))
            {
                string phrase = s.Terminal.ReadSecret("Recovery phrase (24 words): ") ?? throw new InputEndedException("no recovery phrase given");
                string passphrase = s.Passphrase("New passphrase for this device", confirm: true);
                Status restored = await client.RestoreAsync(new RestoreRequest { RecoveryPhrase = phrase.Trim(), Passphrase = passphrase, DeviceName = parse.GetValue(device) ?? string.Empty, IdentityOffline = parse.GetValue(offline) }, cancellationToken: ct);
                return Status(s, parse, restored);
            }

            string secret = s.Passphrase("Choose a passphrase", confirm: true);
            InitResponse created = await client.InitAsync(new InitRequest { Passphrase = secret, Name = parse.GetValue(name) ?? string.Empty, DeviceName = parse.GetValue(device) ?? string.Empty, IdentityOffline = parse.GetValue(offline) }, cancellationToken: ct);
            s.Print(parse, created, o =>
            {
                o.WriteLine($"Your identity: {created.Identity}");
                o.WriteLine();
                o.WriteLine("Your recovery phrase, shown only now. Write it down and keep it safe: with it, anyone can become you,");
                o.WriteLine("and without it a lost device can't be replaced.");
                o.WriteLine();
                o.WriteLine($"    {created.RecoveryPhrase}");
                o.WriteLine();
                o.WriteLine("The passphrase protects your keys; your posts and photos are ordinary files. Turn on your computer's");
                o.WriteLine("disk encryption (BitLocker, FileVault or LUKS) to protect them if it's lost or stolen.");
                o.WriteLine();
            });
            return Status(s, parse, await client.UnlockAsync(new UnlockRequest { Passphrase = secret }, cancellationToken: ct));
        }));
        return command;
    }

    /// <summary><c>init --join</c>: shows the pairing code, waits for the existing device, compares codes, waits for the account.</summary>
    private static async Task<int> JoinAsync(CliSession s, ParseResult parse, Daemon.DaemonClient client, string deviceName, CancellationToken ct)
    {
        string passphrase = s.Passphrase("Choose a passphrase for this device", confirm: true);
        Status status = await client.StartJoinAsync(new StartJoinRequest { Passphrase = passphrase, DeviceName = deviceName }, cancellationToken: ct);
        s.Terminal.Out.WriteLine("On a device of your account, scan this code (or run: bitbook devices pair <code>):");
        s.Terminal.Out.WriteLine(QrText.Render(status.Pairing.Uri));
        s.Terminal.Out.WriteLine(status.Pairing.Uri);
        DateTime deadline = DateTime.UtcNow + PairingWait;
        while (status.Pairing is not { Code.Length: > 0 } && status.State == DaemonState.Pairing)
        {
            if (DateTime.UtcNow > deadline)
            {
                await client.CancelJoinAsync(new CancelJoinRequest(), cancellationToken: ct);
                s.Terminal.Err.WriteLine("bitbook: no device scanned the code in time.");
                return ExitCodes.Refused;
            }

            await Task.Delay(500, ct);
            status = await client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct);
        }

        s.Terminal.Out.WriteLine($"Account: {status.Pairing.Identity}");
        s.Terminal.Out.WriteLine($"Code: {status.Pairing.Code}");
        bool match = s.Confirm("Does the other device show the same code?");
        status = await client.ConfirmJoinAsync(new ConfirmJoinRequest { CodesMatch = match }, cancellationToken: ct);
        if (!match)
        {
            s.Terminal.Err.WriteLine("bitbook: pairing cancelled.");
            return ExitCodes.Refused;
        }

        // Paired, the daemon passes through STARTING on its way to RUNNING.
        while (status.State is DaemonState.Pairing or DaemonState.Starting && DateTime.UtcNow < deadline)
        {
            await Task.Delay(500, ct);
            status = await client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct);
        }

        return Status(s, parse, status);
    }

    private static Command Export(CliSession s)
    {
        Argument<string> destination = new("destination") { Description = "A new or empty directory, outside the folder." };
        Command command = new("export", "Back up the folder: your feeds, settings and contacts, no keys (restore it with: bitbook init --restore).") { destination };
        command.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            ExportBackupResponse done = await client.ExportBackupAsync(new ExportBackupRequest { Destination = Path.GetFullPath(parse.GetValue(destination)!) }, cancellationToken: ct);
            s.Print(parse, done, o => o.WriteLine($"Backed up {done.Files} files ({done.Bytes / 1024.0 / 1024.0:0.0} MiB)."));
            return ExitCodes.Ok;
        }));
        return command;
    }

    private static Command Config(CliSession s)
    {
        Argument<string?> key = new("key") { Description = "One setting, for example retention.months.", Arity = ArgumentArity.ZeroOrOne };
        Command show = new("config", "Show the settings, or one of them; change one with: bitbook config set <key> <value>.") { key };
        show.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            SettingsResponse all = await client.GetSettingsAsync(new GetSettingsRequest(), cancellationToken: ct);
            string? wanted = parse.GetValue(key);
            if (wanted is not null && all.Settings.All(x => x.Key != wanted))
            {
                s.Terminal.Err.WriteLine($"bitbook: {wanted} is an unknown setting.");
                return ExitCodes.Usage;
            }

            SettingsResponse shown = new() { Problem = all.Problem };
            shown.Settings.AddRange(all.Settings.Where(x => wanted is null || x.Key == wanted));
            s.Print(parse, shown, o =>
            {
                if (all.Problem.Length > 0)
                {
                    o.WriteLine($"Problem: {all.Problem}");
                }

                foreach (Setting setting in shown.Settings)
                {
                    o.WriteLine($"{setting.Key} = {Text(setting.Value)}{(setting.Shared ? "    (shared)" : string.Empty)}{(wanted is null ? string.Empty : $"\n  {setting.Rule}")}");
                }
            });
            return ExitCodes.Ok;
        }));

        Argument<string> setKey = new("key") { Description = "The setting." };
        Argument<string> value = new("value") { Description = "Its new value. Lists are comma-separated (an empty value is an empty list)." };
        Command set = new("set", "Change one setting. Shared ones also change on your other devices.") { setKey, value };
        set.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            string name = parse.GetValue(setKey)!;
            Setting? current = (await client.GetSettingsAsync(new GetSettingsRequest(), cancellationToken: ct)).Settings.FirstOrDefault(x => x.Key == name);
            if (current is null)
            {
                s.Terminal.Err.WriteLine($"bitbook: {name} is an unknown setting.");
                return ExitCodes.Usage;
            }

            if (Parse(current.Value.ValueCase, parse.GetValue(value)!) is not SettingValue parsed)
            {
                s.Terminal.Err.WriteLine($"bitbook: {name} takes {current.Rule}.");
                return ExitCodes.Usage;
            }

            SetSettingResponse changed = await client.SetSettingAsync(new SetSettingRequest { Key = name, Value = parsed }, cancellationToken: ct);
            s.Print(parse, changed, o => o.WriteLine($"{name} = {Text(changed.Setting.Value)}{(changed.AppliesNow ? string.Empty : "    (takes effect at the next unlock)")}"));
            return ExitCodes.Ok;
        }));
        show.Subcommands.Add(set);
        return show;
    }

    /// <summary>A setting's value as text: what <c>config set</c> takes back.</summary>
    public static string Text(SettingValue value)
    {
        return value.ValueCase switch
        {
            SettingValue.ValueOneofCase.Integer => value.Integer.ToString(System.Globalization.CultureInfo.InvariantCulture),
            SettingValue.ValueOneofCase.Flag => value.Flag ? "true" : "false",
            SettingValue.ValueOneofCase.Text => value.Text,
            SettingValue.ValueOneofCase.List => string.Join(",", value.List.Items),
            _ => string.Empty,
        };
    }

    /// <summary>Text as a value of the same kind as the setting's current one, or <see langword="null"/>.</summary>
    public static SettingValue? Parse(SettingValue.ValueOneofCase kind, string text)
    {
        return kind switch
        {
            SettingValue.ValueOneofCase.Integer => long.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long i) ? new SettingValue { Integer = i } : null,
            SettingValue.ValueOneofCase.Flag => text.ToLowerInvariant() switch { "true" or "yes" or "on" => new SettingValue { Flag = true }, "false" or "no" or "off" => new SettingValue { Flag = false }, _ => null },
            SettingValue.ValueOneofCase.Text => new SettingValue { Text = text },
            SettingValue.ValueOneofCase.List => new SettingValue { List = new StringList { Items = { text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) } } },
            _ => null,
        };
    }

    private static Command Events(CliSession s)
    {
        Command command = new("events", "Follow the daemon's events (one JSON object per line) until interrupted.");
        command.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            Google.Protobuf.JsonFormatter json = new(Google.Protobuf.JsonFormatter.Settings.Default);
            using AsyncServerStreamingCall<DaemonEvent> events = client.WatchEvents(new WatchEventsRequest(), cancellationToken: ct);
            try
            {
                while (await events.ResponseStream.MoveNext(ct))
                {
                    s.Terminal.Out.WriteLine(json.Format(events.ResponseStream.Current));
                }
            }
            catch (RpcException e) when (e.StatusCode == StatusCode.Cancelled)
            {
                // Interrupted.
            }

            return ExitCodes.Ok;
        }));
        return command;
    }
}
