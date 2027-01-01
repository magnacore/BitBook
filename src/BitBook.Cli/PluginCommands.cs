// SPDX-License-Identifier: GPL-3.0-or-later
using System.CommandLine;
using BitBook.Contracts.Daemon.V1;

namespace BitBook.Cli;

/// <summary>
/// Plugins (TODO 4.17): <c>plugin install|list|enable|disable|remove|grant|revoke|commands|run</c>. Installing shows
/// what the GUI's consent dialog shows (who signed it, its hash, how it's confined here, each permission in plain words)
/// and asks for each permission; nothing is granted that the user didn't say yes to.
/// </summary>
internal static class PluginCommands
{
    /// <summary>The largest package a URL may give (the daemon refuses larger ones anyway).</summary>
    private const long MaxDownload = 50L * 1024 * 1024;

    public static IEnumerable<Command> Build(CliSession s)
    {
        Command plugin = new("plugin", "Install and manage plugins: programs that add to BitBook, with only the permissions you grant.");
        plugin.Subcommands.Add(Install(s));
        plugin.Subcommands.Add(List(s));
        plugin.Subcommands.Add(Enable(s, "enable", "Turn a plugin on.", enabled: true));
        plugin.Subcommands.Add(Enable(s, "disable", "Turn a plugin off (it stays installed).", enabled: false));
        plugin.Subcommands.Add(Remove(s));
        plugin.Subcommands.Add(Grant(s, "grant", "Give a plugin one of the permissions it asks for.", granted: true));
        plugin.Subcommands.Add(Grant(s, "revoke", "Take a permission back from a plugin.", granted: false));
        plugin.Subcommands.Add(Commands(s));
        plugin.Subcommands.Add(Run(s));
        yield return plugin;
    }

    private static Command Install(CliSession s)
    {
        Argument<string> source = new("package") { Description = "A .bbplugin file, or an https:// link to one." };
        Option<string[]> grants = new("--grant") { Description = "Grant this permission without asking (repeatable, e.g. --grant posts.write:main).", AllowMultipleArgumentsPerToken = false };
        Option<bool> grantAll = new("--grant-all") { Description = "Grant every permission it asks for without asking." };
        Option<bool> yes = new("--yes") { Description = "Don't ask to confirm an unsigned or unsandboxed plugin." };
        Command install = new("install", "Install or update a plugin, after showing who made it and what it asks for.") { source, grants, grantAll, yes };
        install.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            string from = parse.GetValue(source)!;
            string? downloaded = null;
            try
            {
                string path = from;
                if (from.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    downloaded = await DownloadAsync(s, from, ct);
                    path = downloaded;
                }
                else if (from.Contains("://", StringComparison.Ordinal))
                {
                    s.Terminal.Err.WriteLine("bitbook: plugins come from a file or an https:// link.");
                    return ExitCodes.Usage;
                }
                else
                {
                    path = Path.GetFullPath(from);
                }

                PluginPreview preview = await client.PreviewPluginAsync(new PreviewPluginRequest { Path = path }, cancellationToken: ct);
                PrintPreview(s, preview);
                if (preview.Signature == "invalid")
                {
                    s.Terminal.Err.WriteLine($"bitbook: not installed: its signature doesn't verify ({preview.SignatureProblem}).");
                    return ExitCodes.Refused;
                }

                List<string> granted = [];
                string[] given = parse.GetValue(grants) ?? [];
                foreach (PluginPermission permission in preview.Permissions)
                {
                    if (parse.GetValue(grantAll) || given.Contains(permission.Scope)
                        || (given.Length == 0 && s.Confirm($"Allow it to {Lower(permission.Consent)} ({permission.Scope}){(permission.New ? ", new in this version" : string.Empty)}?")))
                    {
                        granted.Add(permission.Scope);
                    }
                }

                bool confirmed = parse.GetValue(yes);
                if (!confirmed && (!preview.Sandboxed || preview.Signature == "unsigned" || preview.AuthorChanged))
                {
                    if (!s.Confirm(preview.AuthorChanged ? "It may be by someone else than the version you have (see above). Replace that one anyway?"
                        : preview.Sandboxed ? "It's unsigned: nobody vouches for who made it. Install anyway?" : "It isn't sandboxed here (see above). Install anyway?"))
                    {
                        s.Terminal.Err.WriteLine("bitbook: not installed.");
                        return ExitCodes.Refused;
                    }

                    confirmed = true;
                }

                PluginInfo info = await client.InstallPluginAsync(new InstallPluginRequest { Path = path, PackageHash = preview.PackageHash, Grants = { granted }, Confirmed = confirmed }, cancellationToken: ct);
                s.Print(parse, info, o => o.WriteLine($"Installed {info.Name} {info.Version} ({info.State}), with {(granted.Count == 0 ? "no permissions" : string.Join(", ", granted))}."));
                return ExitCodes.Ok;
            }
            finally
            {
                if (downloaded is not null)
                {
                    File.Delete(downloaded);
                }
            }
        }));
        return install;
    }

    private static void PrintPreview(CliSession s, PluginPreview preview)
    {
        TextWriter o = s.Terminal.Err;
        o.WriteLine($"{preview.Name} {preview.Version}{(preview.InstalledVersion.Length > 0 ? $" (installed: {preview.InstalledVersion})" : string.Empty)}");
        o.WriteLine($"  {preview.Description}");
        o.WriteLine($"  By:        {string.Join(", ", preview.Authors)}");
        o.WriteLine($"  Signature: {(preview.Signature == "signed" ? $"signed by {preview.Author}" : preview.Signature == "invalid" ? $"INVALID: {preview.SignatureProblem}" : "unsigned")}");
        if (preview.AuthorChanged)
        {
            o.WriteLine($"  WARNING:   the installed version is {(preview.InstalledAuthor.Length > 0 ? $"signed by {preview.InstalledAuthor}" : "unsigned")}: this one may be by someone else, and would get that one's data.");
        }

        o.WriteLine($"  License:   {preview.License}");
        if (preview.Homepage.Length > 0)
        {
            o.WriteLine($"  Homepage:  {preview.Homepage}");
        }

        o.WriteLine($"  Package:   {preview.PackageHash}");
        o.WriteLine($"  {preview.Confinement}");
        o.WriteLine(preview.Permissions.Count == 0 ? "  It asks for no permissions." : "  It asks to:");
        foreach (PluginPermission permission in preview.Permissions)
        {
            o.WriteLine($"    - {permission.Consent} ({permission.Scope}){(permission.New ? "  NEW" : string.Empty)}");
        }
    }

    private static async Task<string> DownloadAsync(CliSession s, string url, CancellationToken cancellationToken)
    {
        await s.Terminal.Err.WriteLineAsync($"Downloading {url}…").ConfigureAwait(false);
        using HttpClient http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(2) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("bitbook");
        using HttpResponseMessage response = await http.GetAsync(new Uri(url), HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        string path = Path.Combine(Path.GetTempPath(), $"bitbook-{Guid.NewGuid():N}.bbplugin");
        await using (Stream body = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
        await using (FileStream file = new(path, FileMode.CreateNew, FileAccess.Write))
        {
            byte[] buffer = new byte[81920];
            long total = 0;
            int read;
            while ((read = await body.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                total += read;
                if (total > MaxDownload)
                {
                    file.Close();
                    File.Delete(path);
                    throw new InputEndedException("the package is larger than 50 MiB");
                }

                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }
        }

        return path;
    }

    private static Command List(CliSession s)
    {
        Command list = new("list", "Show installed plugins, how they run and what they may do.");
        list.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            PluginList plugins = await client.ListPluginsAsync(new ListPluginsRequest(), cancellationToken: ct);
            s.Print(parse, plugins, o =>
            {
                o.WriteLine(plugins.Confinement);
                if (plugins.Plugins.Count == 0)
                {
                    o.WriteLine("No plugins installed.");
                }

                foreach (PluginInfo p in plugins.Plugins)
                {
                    o.WriteLine($"{p.Id} {p.Version}  {p.Name}  {p.State}  {p.Signature}{(p.LastError.Length > 0 ? $"  ({p.LastError})" : string.Empty)}");
                    foreach (PluginPermission permission in p.Permissions)
                    {
                        o.WriteLine($"    [{(permission.Granted ? "x" : " ")}] {permission.Consent} ({permission.Scope})");
                    }
                }
            });
            return ExitCodes.Ok;
        }));
        return list;
    }

    private static Command Enable(CliSession s, string name, string description, bool enabled)
    {
        Argument<string> id = new("id") { Description = "The plugin (its id, from bitbook plugin list)." };
        Command command = new(name, description) { id };
        command.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            PluginInfo info = await client.SetPluginEnabledAsync(new SetPluginEnabledRequest { Id = parse.GetValue(id)!, Enabled = enabled }, cancellationToken: ct);
            s.Print(parse, info, o => o.WriteLine($"{info.Name}: {info.State}."));
            return ExitCodes.Ok;
        }));
        return command;
    }

    private static Command Remove(CliSession s)
    {
        Argument<string> id = new("id") { Description = "The plugin." };
        Option<bool> yes = new("--yes") { Description = "Don't ask to confirm." };
        Command remove = new("remove", "Remove a plugin. Its data moves to .local/trash in your folder.") { id, yes };
        remove.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            if (!parse.GetValue(yes) && !s.Confirm($"Remove {parse.GetValue(id)}?"))
            {
                s.Terminal.Err.WriteLine("bitbook: not removed.");
                return ExitCodes.Refused;
            }

            PluginList left = await client.RemovePluginAsync(new PluginRequest { Id = parse.GetValue(id)! }, cancellationToken: ct);
            s.Print(parse, left, o => o.WriteLine($"Removed. {left.Plugins.Count} plugin{(left.Plugins.Count == 1 ? string.Empty : "s")} left."));
            return ExitCodes.Ok;
        }));
        return remove;
    }

    private static Command Grant(CliSession s, string name, string description, bool granted)
    {
        Argument<string> id = new("id") { Description = "The plugin." };
        Argument<string> scope = new("permission") { Description = "As bitbook plugin list shows it, e.g. posts.write:main." };
        Command command = new(name, description) { id, scope };
        command.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            PluginInfo info = await client.SetPluginGrantAsync(new SetPluginGrantRequest { Id = parse.GetValue(id)!, Scope = parse.GetValue(scope)!, Granted = granted }, cancellationToken: ct);
            s.Print(parse, info, o => o.WriteLine($"{info.Name}: {(granted ? "granted" : "revoked")} {parse.GetValue(scope)}."));
            return ExitCodes.Ok;
        }));
        return command;
    }

    private static Command Commands(CliSession s)
    {
        Command commands = new("commands", "Show the commands running plugins offer.");
        commands.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            ContributionList list = await client.ListContributionsAsync(new ListContributionsRequest(), cancellationToken: ct);
            s.Print(parse, list, o =>
            {
                foreach (PluginCommandInfo c in list.Commands)
                {
                    o.WriteLine($"{c.Title}  (bitbook plugin run {c.PluginId} {c.Id})");
                }

                if (list.Commands.Count == 0)
                {
                    o.WriteLine("No commands.");
                }
            });
            return ExitCodes.Ok;
        }));
        return commands;
    }

    private static Command Run(CliSession s)
    {
        Argument<string> id = new("id") { Description = "The plugin." };
        Argument<string> command = new("command") { Description = "Its command (from bitbook plugin commands)." };
        Option<string[]> fields = new("--field") { Description = "A field value as name=value (repeatable)." };
        Command run = new("run", "Run a plugin's command.") { id, command, fields };
        run.SetAction((parse, ct) => s.CallAsync(parse, async client =>
        {
            InvokePluginRequest request = new() { PluginId = parse.GetValue(id)!, Command = parse.GetValue(command)! };
            foreach (string field in parse.GetValue(fields) ?? [])
            {
                int equals = field.IndexOf('=', StringComparison.Ordinal);
                if (equals <= 0)
                {
                    s.Terminal.Err.WriteLine($"bitbook: --field {field}: write name=value.");
                    return ExitCodes.Usage;
                }

                request.Fields[field[..equals]] = field[(equals + 1)..];
            }

            InvokePluginReply reply = await client.InvokePluginAsync(request, cancellationToken: ct);
            s.Print(parse, reply, o => o.WriteLine(reply.Message.Length > 0 ? reply.Message : reply.Ok ? "Done." : "It failed."));
            return reply.Ok ? ExitCodes.Ok : ExitCodes.Refused;
        }));
        return run;
    }

    private static string Lower(string consent) => consent.Length > 0 ? char.ToLowerInvariant(consent[0]) + consent[1..] : consent;
}
