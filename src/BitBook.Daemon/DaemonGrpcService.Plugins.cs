// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Plugins.Abstractions;
using Grpc.Core;
using Host = BitBook.Plugins.Host;

namespace BitBook.Daemon;

/// <summary>The plugin calls of the daemon API (API 4, TODO 4.14 and 4.17): a thin mapping onto the plugin host.</summary>
public sealed partial class DaemonGrpcService
{
    /// <inheritdoc />
    public override Task<PluginPreview> PreviewPlugin(PreviewPluginRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        return PluginCall(() =>
        {
            Host.PluginPreview preview = plugins.Preview(request.Path);
            PluginManifest manifest = preview.Manifest;
            HashSet<string> granted = preview.Installed is { } installed ? [.. installed.Granted] : [];
            PluginPreview reply = new()
            {
                Id = manifest.Id,
                Name = manifest.Name,
                Version = manifest.Version.ToString(3),
                Description = manifest.Description,
                Homepage = manifest.Homepage ?? string.Empty,
                License = manifest.License,
                Authors = { manifest.Authors },
                PackageHash = preview.PackageHash,
                Signature = SignatureName(preview.Signature.State),
                Author = preview.Signature.Author ?? string.Empty,
                SignatureProblem = preview.Signature.Problem ?? string.Empty,
                Sandboxed = preview.Confinement.Sandboxed,
                Confinement = preview.Confinement.Description,
                InstalledVersion = preview.Installed?.Version ?? string.Empty,
                AuthorChanged = preview.AuthorChanged,
                InstalledAuthor = preview.Installed?.Author ?? string.Empty,
            };
            reply.Permissions.AddRange(manifest.Permissions.Select(p => new PluginPermission
            {
                Scope = p.ToString(),
                Consent = p.ConsentText(),
                New = preview.NewPermissions.Contains(p),
                Granted = granted.Contains(p.ToString()),
            }));
            return Task.FromResult(reply);
        });
    }

    /// <inheritdoc />
    public override Task<PluginInfo> InstallPlugin(InstallPluginRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return PluginCall(async () =>
        {
            RequireRunning();
            return Info(await plugins.InstallAsync(request.Path, request.PackageHash, [.. request.Grants], request.Confirmed, context.CancellationToken).ConfigureAwait(false));
        });
    }

    /// <inheritdoc />
    public override Task<PluginList> ListPlugins(ListPluginsRequest request, ServerCallContext context)
    {
        PluginList list = new() { Sandboxed = plugins.Confinement.Sandboxed, Confinement = plugins.Confinement.Description };
        list.Plugins.AddRange(plugins.List().Select(Info));
        return Task.FromResult(list);
    }

    /// <inheritdoc />
    public override Task<PluginInfo> SetPluginEnabled(SetPluginEnabledRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return PluginCall(async () =>
        {
            RequireRunning();
            return Info(await plugins.SetEnabledAsync(request.Id, request.Enabled, context.CancellationToken).ConfigureAwait(false));
        });
    }

    /// <inheritdoc />
    public override Task<PluginInfo> SetPluginGrant(SetPluginGrantRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return PluginCall(async () =>
        {
            RequireRunning();
            return Info(await plugins.SetGrantAsync(request.Id, request.Scope, request.Granted, context.CancellationToken).ConfigureAwait(false));
        });
    }

    /// <inheritdoc />
    public override Task<PluginList> RemovePlugin(PluginRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return PluginCall(async () =>
        {
            RequireRunning();
            if (plugins.Status(request.Id) is null)
            {
                throw new DaemonRefusedException(DaemonRefusal.NotFound, $"{request.Id} isn't installed.");
            }

            await plugins.RemoveAsync(request.Id, context.CancellationToken).ConfigureAwait(false);
            return await ListPlugins(new ListPluginsRequest(), context).ConfigureAwait(false);
        });
    }

    /// <inheritdoc />
    public override Task<ContributionList> ListContributions(ListContributionsRequest request, ServerCallContext context)
    {
        (IReadOnlyList<Host.LiveContribution> contributions, IReadOnlyList<(string PluginId, PluginCommand Command)> commands) = plugins.Contributions();
        ContributionList list = new();
        list.Contributions.AddRange(contributions.Select(c => new ContributionInfo
        {
            PluginId = c.PluginId,
            PluginName = c.PluginName,
            Id = c.Declared.Id,
            Placement = PlacementName(c.Declared.Placement),
            Title = c.Declared.Title,
            Tree = c.Tree,
        }));
        list.Commands.AddRange(commands.Select(c => new PluginCommandInfo
        {
            PluginId = c.PluginId,
            PluginName = plugins.Status(c.PluginId)?.Manifest.Name ?? c.PluginId,
            Id = c.Command.Id,
            Title = c.Command.Title,
        }));
        return Task.FromResult(list);
    }

    /// <inheritdoc />
    public override Task<InvokePluginReply> InvokePlugin(InvokePluginRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return PluginCall(async () =>
        {
            RequireRunning();
            Contracts.Plugin.V1.Invoke invoke = new()
            {
                CallId = Guid.NewGuid().ToString("N"),
                Command = request.Command,
                Args = { request.Args },
                Fields = { request.Fields },
                PostAuthor = request.PostAuthor,
                PostId = request.PostId,
            };
            Contracts.Plugin.V1.InvokeResult result = await plugins.InvokeAsync(request.PluginId, invoke, context.CancellationToken).ConfigureAwait(false);
            return new InvokePluginReply { Ok = result.Ok, Message = result.Message };
        });
    }

    private static PluginInfo Info(Host.PluginStatus status)
    {
        PluginInfo info = new()
        {
            Id = status.Installed.Id,
            Name = status.Manifest.Name,
            Version = status.Installed.Version,
            Description = status.Manifest.Description,
            Enabled = status.Installed.Enabled,
            State = status.State,
            LastError = status.LastError ?? string.Empty,
            Signature = SignatureName(status.Installed.Signature),
            Author = status.Installed.Author ?? string.Empty,
        };
        info.Permissions.AddRange(status.Manifest.Permissions.Select(p => new PluginPermission
        {
            Scope = p.ToString(),
            Consent = p.ConsentText(),
            Granted = status.Installed.Granted.Contains(p.ToString()),
        }));
        return info;
    }

    private static string SignatureName(Host.SignatureState state) => state switch
    {
        Host.SignatureState.Verified => "signed",
        Host.SignatureState.Invalid => "invalid",
        _ => "unsigned",
    };

    private static string PlacementName(UiPlacement placement) => placement switch
    {
        UiPlacement.Panel => "panel",
        UiPlacement.PostAction => "post-action",
        UiPlacement.SettingsPage => "settings-page",
        _ => "command-palette",
    };

    private void RequireRunning()
    {
        if (core.GetStatus().State != DaemonState.Running)
        {
            throw new DaemonRefusedException(DaemonRefusal.WrongState, "Unlock first.");
        }
    }

    /// <summary>The host refuses with <see cref="InvalidOperationException"/>, whose message is for the user.</summary>
    private static Task<T> PluginCall<T>(Func<Task<T>> call)
    {
        return Refusals(async () =>
        {
            try
            {
                return await call().ConfigureAwait(false);
            }
            catch (InvalidOperationException e)
            {
                throw new DaemonRefusedException(DaemonRefusal.WrongState, e.Message);
            }
        });
    }
}
