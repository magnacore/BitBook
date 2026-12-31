// SPDX-License-Identifier: GPL-3.0-or-later
using System.CommandLine;
using BitBook.Contracts.Daemon.V1;

namespace BitBook.Cli;

/// <summary>
/// Posts and what hangs on them: <c>post</c>, <c>edit</c>, <c>delete</c>, <c>timeline</c>, <c>show</c>, <c>comment</c>,
/// <c>react</c>, <c>unreact</c>, <c>search</c>, <c>unread</c>, <c>read</c>; and <c>chat</c> and <c>audience</c>.
/// </summary>
internal static class PostCommands
{
    public static IEnumerable<Command> Build(CliSession s)
    {
        yield return Post(s);
        yield return Edit(s);
        yield return Delete(s);
        yield return Timeline(s);
        yield return Show(s);
        yield return Comment(s);
        yield return React(s);
        yield return Unreact(s);
        yield return Search(s);
        yield return Unread(s);
        yield return Read(s);
        yield return Chat(s);
        yield return Audience(s);
    }

    private static Argument<string[]> Body(string description)
    {
        return new Argument<string[]>("text") { Description = description, Arity = ArgumentArity.OneOrMore };
    }

    private static Option<string[]> Attach()
    {
        return new Option<string[]>("--attach", "-a") { Description = "Attach a file (repeat for more).", AllowMultipleArgumentsPerToken = true };
    }

    private static string Joined(ParseResult parse, Argument<string[]> body)
    {
        return string.Join(' ', parse.GetValue(body) ?? []);
    }

    private static string[] Files(ParseResult parse, Option<string[]> attach)
    {
        return [.. (parse.GetValue(attach) ?? []).Select(Path.GetFullPath)];
    }

    private static Command Post(CliSession s)
    {
        Argument<string[]> body = Body("The post (Markdown).");
        Option<string> audience = new("--audience") { Description = "Who sees it: main (all friends, the default) or an audience (aud-…).", DefaultValueFactory = _ => "main" };
        Option<string[]> attach = Attach();
        Command command = new("post", "Post to your friends.") { body, audience, attach };
        command.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            CreatePostResponse posted = await client.CreatePostAsync(new CreatePostRequest { Body = Joined(parse, body), Audience = parse.GetValue(audience)!, AttachmentFiles = { Files(parse, attach) } }, cancellationToken: ct);
            s.Print(parse, posted, o => o.WriteLine($"Posted {posted.Id}."));
            return ExitCodes.Ok;
        }));
        return command;
    }

    private static Command Edit(CliSession s)
    {
        Argument<string> id = new("id") { Description = "Your post, message or comment (its ULID)." };
        Argument<string[]> body = Body("The new text.");
        Option<string[]> keep = new("--keep") { Description = "An attachment to keep, by its path (the others go).", AllowMultipleArgumentsPerToken = true };
        Option<string[]> attach = Attach();
        Command command = new("edit", "Edit your post, chat message or comment (friends see the new text).") { id, body, keep, attach };
        command.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            CommentResponse edited = await client.EditRecordAsync(new EditRecordRequest { Id = parse.GetValue(id)!, Body = Joined(parse, body), KeepAttachments = { parse.GetValue(keep) ?? [] }, AttachmentFiles = { Files(parse, attach) } }, cancellationToken: ct);
            s.Print(parse, edited, o => o.WriteLine($"Edited ({edited.Id})."));
            return ExitCodes.Ok;
        }));
        return command;
    }

    private static Command Delete(CliSession s)
    {
        Argument<string> id = new("id") { Description = "Your post, message, comment or reaction (its ULID)." };
        Command command = new("delete", "Delete your post, chat message, comment or reaction (friends remove it too).") { id };
        command.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            await client.DeleteRecordAsync(new DeleteRecordRequest { Id = parse.GetValue(id)! }, cancellationToken: ct);
            s.Terminal.Out.WriteLine("Deleted.");
            return ExitCodes.Ok;
        }));
        return command;
    }

    private static Option<int> Limit()
    {
        return new Option<int>("--limit", "-n") { Description = "At most this many (1 to 500).", DefaultValueFactory = _ => 20 };
    }

    private static Command Timeline(CliSession s)
    {
        Option<int> limit = Limit();
        Option<string> before = new("--before") { Description = "Only posts older than this one (a ULID), to page back." };
        Command command = new("timeline", "Show the newest posts of you and your friends.") { limit, before };
        command.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            TimelineResponse timeline = await client.TimelineAsync(new TimelineRequest { Limit = (uint)Math.Clamp(parse.GetValue(limit), 1, 500), Before = parse.GetValue(before) ?? string.Empty }, cancellationToken: ct);
            s.Print(parse, timeline, o =>
            {
                foreach (TimelinePost post in timeline.Posts)
                {
                    Write(o, post);
                }

                if (timeline.Posts.Count == 0)
                {
                    o.WriteLine("Nothing yet.");
                }
            });
            return ExitCodes.Ok;
        }));
        return command;
    }

    /// <summary>"via &lt;plugin&gt;" when a plugin wrote it (its <c>generator</c>, SPEC §6.1), else nothing.</summary>
    public static string Via(string generator) => generator.Length > 0 ? $"  via {generator.Split('/')[0]}" : string.Empty;

    /// <summary>A post (or message, or comment) as text: who, when, its id, the body, and what's attached.</summary>
    public static void Write(TextWriter o, TimelinePost post)
    {
        o.WriteLine($"{(post.AuthorName.Length > 0 ? post.AuthorName : CliSession.Abbreviate(post.Author))}  {CliSession.TimeOf(post.Id)}  [{post.Feed}]  {post.Author}/{post.Id}{(post.Edited ? "  (edited)" : string.Empty)}{Via(post.Generator)}");
        foreach (string line in post.Body.Split('\n'))
        {
            o.WriteLine($"  {line}");
        }

        foreach (AttachmentInfo a in post.AttachmentList)
        {
            o.WriteLine($"  + {a.Path} ({a.Mime}, {a.Size / 1024.0:0} KiB, {State(a.State)})");
        }

        if (post.Comments + post.Reactions > 0)
        {
            o.WriteLine($"  {post.Comments} comments, {post.Reactions} reactions");
        }

        o.WriteLine();
    }

    private static string State(MediaState state)
    {
        return state switch
        {
            MediaState.Present => "here",
            MediaState.Downloading => "downloading",
            MediaState.Failed => "download failed: bitbook media fetch",
            _ => "not downloaded: bitbook media fetch",
        };
    }

    /// <summary>Reads <c>author/id</c> or <c>author id</c> into the two parts.</summary>
    private static (string Author, string Id) Key(ParseResult parse, Argument<string> first, Argument<string?> second)
    {
        string a = parse.GetValue(first)!;
        return parse.GetValue(second) is { Length: > 0 } b ? (a, b) : a.Split('/') is [string author, string id] ? (author, id) : (a, string.Empty);
    }

    private static (Argument<string> First, Argument<string?> Second) KeyArguments()
    {
        return (new Argument<string>("author") { Description = "The author (bb1…), or author/id as the timeline shows it." },
            new Argument<string?>("id") { Description = "The record's ULID.", Arity = ArgumentArity.ZeroOrOne });
    }

    private static Command Show(CliSession s)
    {
        (Argument<string> first, Argument<string?> second) = KeyArguments();
        Command command = new("show", "Show one post (or message, or comment) with its comments and reactions.") { first, second };
        command.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            (string author, string id) = Key(parse, first, second);
            TimelinePost post = await client.GetRecordAsync(new GetRecordRequest { Author = author, Id = id }, cancellationToken: ct);
            CommentsResponse comments = post.Kind == "post" ? await client.CommentsAsync(new CommentsRequest { PostAuthor = author, PostId = id }, cancellationToken: ct) : new CommentsResponse();
            s.Print(parse, post, o =>
            {
                Write(o, post);
                foreach (PostComment c in comments.Comments)
                {
                    o.WriteLine($"  > {(c.AuthorName.Length > 0 ? c.AuthorName : CliSession.Abbreviate(c.Author))} ({CliSession.TimeOf(c.Id)}): {c.Body.ReplaceLineEndings(" ")}");
                }

                if (comments.Reactions.Count > 0)
                {
                    o.WriteLine($"  {string.Join("  ", comments.Reactions.Select(r => $"{r.Reaction} {r.Count}"))}");
                }
            });
            return ExitCodes.Ok;
        }));
        return command;
    }

    private static Command Comment(CliSession s)
    {
        Argument<string> post = new("post") { Description = "The post, as author/id." };
        Argument<string[]> body = Body("The comment (Markdown).");
        Command command = new("comment", "Comment on a post.") { post, body };
        command.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            (string author, string id) = Split(parse.GetValue(post)!);
            CommentResponse made = await client.CommentAsync(new CommentRequest { PostAuthor = author, PostId = id, Body = Joined(parse, body) }, cancellationToken: ct);
            s.Print(parse, made, o => o.WriteLine($"Commented ({made.Id})."));
            return ExitCodes.Ok;
        }));
        return command;
    }

    private static Command React(CliSession s)
    {
        Argument<string> post = new("post") { Description = "The post, as author/id." };
        Argument<string> reaction = new("reaction") { Description = "An emoji or a short word." };
        Command command = new("react", "React to a post (`unreact` takes it back).") { post, reaction };
        command.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            (string author, string id) = Split(parse.GetValue(post)!);
            CommentResponse made = await client.ReactAsync(new ReactRequest { PostAuthor = author, PostId = id, Reaction = parse.GetValue(reaction)! }, cancellationToken: ct);
            s.Print(parse, made, o => o.WriteLine($"Reacted ({made.Id})."));
            return ExitCodes.Ok;
        }));
        return command;
    }

    private static Command Unreact(CliSession s)
    {
        Argument<string> post = new("post") { Description = "The post, as author/id." };
        Argument<string> reaction = new("reaction") { Description = "The reaction to take back, as you gave it." };
        Command command = new("unreact", "Take back your reaction to a post (friends remove it too).") { post, reaction };
        command.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            (string author, string id) = Split(parse.GetValue(post)!);
            UnreactResponse taken = await client.UnreactAsync(new ReactRequest { PostAuthor = author, PostId = id, Reaction = parse.GetValue(reaction)! }, cancellationToken: ct);
            s.Print(parse, taken, o => o.WriteLine(taken.Removed > 0 ? "Taken back." : "You have no such reaction on that post."));
            return taken.Removed > 0 ? ExitCodes.Ok : ExitCodes.Refused;
        }));
        return command;
    }

    private static (string Author, string Id) Split(string key)
    {
        return key.Split('/') is [string author, string id] ? (author, id) : (key, string.Empty);
    }

    private static Command Search(CliSession s)
    {
        Argument<string[]> words = Body("Words to find (all of them).");
        Option<int> limit = Limit();
        Command command = new("search", "Search the posts, messages and comments on this device.") { words, limit };
        command.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            SearchResponse found = await client.SearchAsync(new SearchRequest { Words = Joined(parse, words), Limit = (uint)Math.Clamp(parse.GetValue(limit), 1, 500) }, cancellationToken: ct);
            s.Print(parse, found, o =>
            {
                foreach (TimelinePost post in found.Results)
                {
                    Write(o, post);
                }

                if (found.Results.Count == 0)
                {
                    o.WriteLine("Nothing found.");
                }
            });
            return ExitCodes.Ok;
        }));
        return command;
    }

    private static Command Unread(CliSession s)
    {
        Command command = new("unread", "Show how many posts and messages you haven't read, per friend's feed.");
        command.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            UnreadResponse unread = await client.UnreadAsync(new UnreadRequest(), cancellationToken: ct);
            s.Print(parse, unread, o =>
            {
                foreach (UnreadFeed f in unread.Feeds)
                {
                    o.WriteLine($"{f.Unread,5}  {f.FeedOwner} {f.Feed}");
                }

                if (unread.Feeds.Count == 0)
                {
                    o.WriteLine("All read.");
                }
            });
            return ExitCodes.Ok;
        }));
        return command;
    }

    private static Command Read(CliSession s)
    {
        Argument<string> owner = new("owner") { Description = "Whose feed (bb1…)." };
        Argument<string> feed = new("feed") { Description = "Which feed (main, aud-…, chat-…)." };
        Argument<string> upto = new("upto") { Description = "The newest post or message read (its ULID)." };
        Command command = new("read", "Mark a feed read up to a post: your other devices follow.") { owner, feed, upto };
        command.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            MarkReadResponse marked = await client.MarkReadAsync(new MarkReadRequest { FeedOwner = parse.GetValue(owner)!, Feed = parse.GetValue(feed)!, Upto = parse.GetValue(upto)! }, cancellationToken: ct);
            s.Print(parse, marked, o => o.WriteLine(marked.Moved ? "Marked read." : "Already read that far."));
            return ExitCodes.Ok;
        }));
        return command;
    }

    private static Command Chat(CliSession s)
    {
        Argument<string> friend = new("friend") { Description = "The friend (bb1…)." };
        Argument<string[]> body = new("text") { Description = "A message to send; without one, the conversation is shown.", Arity = ArgumentArity.ZeroOrMore };
        Option<string[]> attach = Attach();
        Option<int> limit = Limit();
        Command command = new("chat", "Send a friend a message, or show your conversation.") { friend, body, attach, limit };
        command.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            string who = parse.GetValue(friend)!;
            string text = Joined(parse, body);
            string[] files = Files(parse, attach);
            if (text.Length > 0 || files.Length > 0)
            {
                SendChatResponse sent = await client.SendChatAsync(new SendChatRequest { Friend = who, Body = text, AttachmentFiles = { files } }, cancellationToken: ct);
                s.Print(parse, sent, o => o.WriteLine($"Sent ({sent.Id})."));
                return ExitCodes.Ok;
            }

            ChatResponse chat = await client.ChatAsync(new ChatRequest { Friend = who, Limit = (uint)Math.Clamp(parse.GetValue(limit), 1, 500) }, cancellationToken: ct);
            s.Print(parse, chat, o =>
            {
                foreach (ChatMessage m in chat.Messages.Reverse())
                {
                    string from = m.Author == who ? CliSession.Abbreviate(who) : "you";
                    o.WriteLine($"{CliSession.TimeOf(m.Id)}  {from}: {m.Body.ReplaceLineEndings(" ")}{(m.Attachments > 0 ? $"  (+{m.Attachments} files)" : string.Empty)}{(m.Edited ? "  (edited)" : string.Empty)}{Via(m.Generator)}");
                }

                if (chat.Messages.Count == 0)
                {
                    o.WriteLine("No messages yet.");
                }
            });
            return ExitCodes.Ok;
        }));
        return command;
    }

    private static Command Audience(CliSession s)
    {
        Command audience = new("audience", "Show your audiences: groups of friends you post to (main is all of them).");
        audience.SetAction((parse, ct) => s.CallAsync(parse, async client => PrintAudiences(s, parse, await client.ListAudiencesAsync(new ListAudiencesRequest(), cancellationToken: ct))));

        Argument<string> name = new("name") { Description = "The audience's name, for example close." };
        Option<string[]> members = new("--member") { Description = "A friend in it (repeat for more).", AllowMultipleArgumentsPerToken = true };
        Option<bool> private_ = new("--no-mesh") { Description = "Members don't pass its posts on to each other (only your devices serve them)." };
        Command create = new("create", "Create an audience.") { name, members, private_ };
        create.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            AudienceInfo made = await client.CreateAudienceAsync(new CreateAudienceRequest { Name = parse.GetValue(name)!, Members = { parse.GetValue(members) ?? [] }, Mesh = !parse.GetValue(private_) }, cancellationToken: ct);
            s.Print(parse, made, o => o.WriteLine(Line(made)));
            return ExitCodes.Ok;
        }));

        Argument<string> deleted = new("name") { Description = "The audience." };
        Command delete = new("delete", "Delete an audience: nobody gets new posts there (what's posted stays).") { deleted };
        delete.SetAction((parse, ct) => s.CallAsync(parse, async client => PrintAudiences(s, parse, await client.DeleteAudienceAsync(new AudienceRequest { Name = parse.GetValue(deleted)! }, cancellationToken: ct))));

        audience.Subcommands.Add(create);
        audience.Subcommands.Add(delete);
        audience.Subcommands.Add(Member(s, "add", "Add a friend to an audience.", member: true));
        audience.Subcommands.Add(Member(s, "remove", "Remove a friend from an audience.", member: false));

        Argument<string> meshName = new("name") { Description = "The audience (or main)." };
        Argument<bool> on = new("on") { Description = "true: members pass its posts on to each other; false: only your devices serve them." };
        Command mesh = new("mesh", "Choose whether an audience's members pass its posts on to each other.") { meshName, on };
        mesh.SetAction((parse, ct) => s.CallAsync(parse, async client => PrintAudiences(s, parse, await client.SetAudienceMeshAsync(new SetAudienceMeshRequest { Name = parse.GetValue(meshName)!, Mesh = parse.GetValue(on) }, cancellationToken: ct))));
        audience.Subcommands.Add(mesh);
        return audience;
    }

    private static Command Member(CliSession s, string verb, string description, bool member)
    {
        Argument<string> name = new("name") { Description = "The audience." };
        Argument<string> identity = new("identity") { Description = "The friend (bb1…)." };
        Command command = new(verb, description) { name, identity };
        command.SetAction((parse, ct) => s.CallAsync(parse, async client => PrintAudiences(s, parse, await client.SetAudienceMemberAsync(
            new SetAudienceMemberRequest { Name = parse.GetValue(name)!, Identity = parse.GetValue(identity)!, Member = member }, cancellationToken: ct))));
        return command;
    }

    private static int PrintAudiences(CliSession s, ParseResult parse, AudienceList list)
    {
        s.Print(parse, list, o =>
        {
            foreach (AudienceInfo a in list.Audiences)
            {
                o.WriteLine(Line(a));
            }
        });
        return ExitCodes.Ok;
    }

    private static string Line(AudienceInfo a)
    {
        return $"{a.Name}{(a.Mesh ? string.Empty : "  (no mesh)")}: {(a.Members.Count == 0 ? "nobody" : string.Join(", ", a.Members.Select(CliSession.Abbreviate)))}";
    }
}
