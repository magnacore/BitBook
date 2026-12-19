// SPDX-License-Identifier: GPL-3.0-or-later
using System.CommandLine;
using BitBook.Contracts.Daemon.V1;

namespace BitBook.Cli;

/// <summary>Friends, face to face: <c>invite</c>, <c>accept</c>, <c>approve</c>, <c>reject</c>, <c>friends</c>, <c>unfriend</c>, <c>block</c>, <c>unblock</c>, <c>profile</c>.</summary>
internal static class FriendCommands
{
    public static IEnumerable<Command> Build(CliSession s)
    {
        yield return Invite(s);
        yield return Accept(s);
        yield return Approve(s);
        yield return Action(s, "reject", "Reject a friend request.", (client, request) => client.RejectFriendAsync(request).ResponseAsync);
        yield return Action(s, "unfriend", "End a friendship: they stop receiving your posts, and yours leave theirs.", (client, request) => client.RemoveFriendAsync(request).ResponseAsync);
        yield return Action(s, "block", "Block someone: no requests or messages from them.", (client, request) => client.BlockIdentityAsync(request).ResponseAsync);
        yield return Action(s, "unblock", "Unblock someone.", (client, request) => client.UnblockIdentityAsync(request).ResponseAsync);
        yield return Friends(s);
        yield return Profile(s);
    }

    private static Command Invite(CliSession s)
    {
        Option<string> name = new("--name") { Description = "A note for yourself: who the invite is for." };
        Option<int> minutes = new("--valid") { Description = "How long it stays valid, in minutes (default 15).", DefaultValueFactory = _ => 15 };
        Command invite = new("invite", "Make an invite for a friend you're with: they scan the QR code, or use the link.") { name, minutes };
        invite.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            InviteInfo made = await client.CreateInviteAsync(new CreateInviteRequest { Name = parse.GetValue(name) ?? string.Empty, ValidSeconds = (uint)Math.Max(1, parse.GetValue(minutes)) * 60 }, cancellationToken: ct);
            s.Print(parse, made, o =>
            {
                o.WriteLine(QrText.Render(made.Uri));
                o.WriteLine(made.Uri);
                o.WriteLine($"Valid until {made.Expires}. On their device: bitbook accept <link>");
            });
            return ExitCodes.Ok;
        }));

        Command list = new("list", "Show the invites still open.");
        list.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            ListInvitesResponse open = await client.ListInvitesAsync(new ListInvitesRequest(), cancellationToken: ct);
            s.Print(parse, open, o =>
            {
                foreach (InviteInfo i in open.Invites)
                {
                    o.WriteLine($"{i.Token}  until {i.Expires}");
                }
            });
            return ExitCodes.Ok;
        }));
        Argument<string> token = new("token") { Description = "The invite's token (from bitbook invite list)." };
        Command revoke = new("revoke", "Withdraw an open invite.") { token };
        revoke.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            await client.RevokeInviteAsync(new RevokeInviteRequest { Token = parse.GetValue(token)! }, cancellationToken: ct);
            s.Terminal.Out.WriteLine("Withdrawn.");
            return ExitCodes.Ok;
        }));
        invite.Subcommands.Add(list);
        invite.Subcommands.Add(revoke);
        return invite;
    }

    private static Command Accept(CliSession s)
    {
        Argument<string> link = new("invite") { Description = "The invite link (bitbook:invite?…) from a friend's device." };
        Command command = new("accept", "Use a friend's invite: sends them a friend request.") { link };
        command.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            SendFriendRequestResponse sent = await client.SendFriendRequestAsync(new SendFriendRequestRequest { InviteUri = parse.GetValue(link)! }, cancellationToken: ct);
            s.Print(parse, sent, o =>
            {
                o.WriteLine($"Request sent to {(sent.Name.Length > 0 ? sent.Name : CliSession.Abbreviate(sent.Identity))}.");
                o.WriteLine($"Check that their device shows the code {sent.Code}.");
            });
            return ExitCodes.Ok;
        }));
        return command;
    }

    private static Command Approve(CliSession s)
    {
        Argument<string> identity = new("identity") { Description = "Who asked (bb1…, from bitbook friends)." };
        Option<string[]> audiences = new("--audience") { Description = "Also add them to these audiences (main is always included).", AllowMultipleArgumentsPerToken = true };
        Command command = new("approve", "Approve a friend request.") { identity, audiences };
        command.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            FriendActionResponse done = await client.AcceptFriendAsync(new AcceptFriendRequest { Identity = parse.GetValue(identity)!, Audiences = { parse.GetValue(audiences) ?? [] } }, cancellationToken: ct);
            s.Print(parse, done, o => o.WriteLine(done.Delivered ? "Approved; they know." : "Approved; they'll know once their device is reachable."));
            return ExitCodes.Ok;
        }));
        return command;
    }

    private static Command Action(CliSession s, string name, string description, Func<Daemon.DaemonClient, FriendActionRequest, Task<FriendActionResponse>> call)
    {
        Argument<string> identity = new("identity") { Description = "Who (bb1…)." };
        Command command = new(name, description) { identity };
        command.SetAction((parse, _) => s.CallAsync(parse, async client =>
        {
            FriendActionResponse done = await call(client, new FriendActionRequest { Identity = parse.GetValue(identity)! });
            s.Print(parse, done, o => o.WriteLine(done.Delivered ? "Done; they know." : "Done."));
            return ExitCodes.Ok;
        }));
        return command;
    }

    private static Command Friends(CliSession s)
    {
        Command command = new("friends", "Show your friends, requests and blocks.");
        command.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            FriendList list = await client.ListFriendsAsync(new ListFriendsRequest(), cancellationToken: ct);
            s.Print(parse, list, o =>
            {
                foreach (Friend f in list.Friends)
                {
                    string synced = f.LastSynced.Length > 0 ? $"synced {f.LastSynced}" : "not synced yet";
                    o.WriteLine($"{f.Name,-20} {f.Identity}  {synced}{(f.AwaitingDelivery ? "  (approval not delivered yet)" : string.Empty)}");
                }

                foreach (ReceivedFriendRequest r in list.PendingIn)
                {
                    o.WriteLine($"asks you: {r.Name} {r.Identity} (code {r.Code})  bitbook approve|reject {r.Identity}");
                }

                foreach (SentFriendRequest r in list.PendingOut)
                {
                    o.WriteLine($"you asked: {r.Identity} on {r.Sent}");
                }

                foreach (string blocked in list.Blocked)
                {
                    o.WriteLine($"blocked: {blocked}");
                }

                if (list.Friends.Count + list.PendingIn.Count + list.PendingOut.Count + list.Blocked.Count == 0)
                {
                    o.WriteLine("No friends yet: meet one and run bitbook invite.");
                }
            });
            return ExitCodes.Ok;
        }));
        return command;
    }

    private static Command Profile(CliSession s)
    {
        Argument<string?> identity = new("identity") { Description = "Whose profile (default: yours).", Arity = ArgumentArity.ZeroOrOne };
        Command show = new("profile", "Show a profile (yours by default); change yours with: bitbook profile set.") { identity };
        show.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            string who = parse.GetValue(identity) ?? (await client.GetStatusAsync(new GetStatusRequest(), cancellationToken: ct)).Identity;
            Profile profile = await client.GetProfileAsync(new GetProfileRequest { Identity = who }, cancellationToken: ct);
            s.Print(parse, profile, o =>
            {
                o.WriteLine(profile.Name);
                o.WriteLine(profile.Identity);
                if (profile.Avatar.Length > 0)
                {
                    o.WriteLine($"Photo: {profile.Avatar}");
                }

                if (profile.Bio.Length > 0)
                {
                    o.WriteLine();
                    o.WriteLine(profile.Bio);
                }
            });
            return ExitCodes.Ok;
        }));

        Option<string> name = new("--name") { Description = "Your name (1 to 64 bytes).", Required = true };
        Option<string> bio = new("--bio") { Description = "A few words about you (at most 4 KiB)." };
        Option<string> photo = new("--photo") { Description = "A picture to use as your photo (copied as a small WebP, without its location data; needs FFmpeg)." };
        Option<bool> removePhoto = new("--remove-photo") { Description = "Remove your photo." };
        Command set = new("set", "Change your profile: friends see it after the next sync. Your photo stays unless --photo or --remove-photo.") { name, bio, photo, removePhoto };
        set.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            string? picture = parse.GetValue(photo);
            await client.SetProfileAsync(
                new SetProfileRequest
                {
                    Name = parse.GetValue(name)!,
                    Bio = parse.GetValue(bio) ?? string.Empty,
                    AvatarFile = string.IsNullOrEmpty(picture) ? string.Empty : Path.GetFullPath(picture),
                    RemoveAvatar = parse.GetValue(removePhoto),
                },
                cancellationToken: ct);
            s.Terminal.Out.WriteLine("Profile updated.");
            return ExitCodes.Ok;
        }));
        show.Subcommands.Add(set);
        return show;
    }
}
