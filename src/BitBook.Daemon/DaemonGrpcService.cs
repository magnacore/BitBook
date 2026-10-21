// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using Grpc.Core;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Daemon;

/// <summary>The daemon API (<c>daemon.proto</c>): a thin mapping onto <see cref="DaemonCore"/>.</summary>
/// <param name="core">The state machine.</param>
/// <param name="lifetime">Stops the host on Shutdown.</param>
public sealed class DaemonGrpcService(DaemonCore core, IHostApplicationLifetime lifetime) : Contracts.Daemon.V1.Daemon.DaemonBase
{
    /// <inheritdoc />
    public override Task<Status> GetStatus(GetStatusRequest request, ServerCallContext context)
    {
        return Task.FromResult(core.GetStatus());
    }

    /// <inheritdoc />
    public override Task<InitResponse> Init(InitRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.InitAsync(request.Passphrase, request.IdentityOffline, context.CancellationToken));
    }

    /// <inheritdoc />
    public override Task<Status> Unlock(UnlockRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.UnlockAsync(request.Passphrase, context.CancellationToken));
    }

    /// <inheritdoc />
    public override Task<Status> Lock(LockRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return core.LockAsync(context.CancellationToken);
    }

    /// <inheritdoc />
    public override async Task<ShutdownResponse> Shutdown(ShutdownRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        await core.LockAsync(context.CancellationToken).ConfigureAwait(false);
        lifetime.StopApplication();
        return new ShutdownResponse();
    }

    /// <inheritdoc />
    public override async Task WatchEvents(WatchEventsRequest request, IServerStreamWriter<DaemonEvent> responseStream, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(responseStream);
        ArgumentNullException.ThrowIfNull(context);
        CancellationToken ends = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, lifetime.ApplicationStopping).Token;
        try
        {
            await foreach (DaemonEvent item in core.WatchAsync(ends).ConfigureAwait(false))
            {
                await responseStream.WriteAsync(item, ends).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // The client left, or the daemon is stopping.
        }
    }

    /// <inheritdoc />
    public override Task<InviteInfo> CreateInvite(CreateInviteRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        TimeSpan? lifetime = request.ValidSeconds == 0 ? null : TimeSpan.FromSeconds(request.ValidSeconds);
        return Refusals(async () => Info(await core.CreateInviteAsync(request.Name, lifetime, context.CancellationToken).ConfigureAwait(false)));
    }

    /// <inheritdoc />
    public override Task<ListInvitesResponse> ListInvites(ListInvitesRequest request, ServerCallContext context)
    {
        ListInvitesResponse response = new();
        response.Invites.AddRange(core.ListInvites().Select(Info));
        return Task.FromResult(response);
    }

    /// <inheritdoc />
    public override Task<RevokeInviteResponse> RevokeInvite(RevokeInviteRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Task.FromResult(new RevokeInviteResponse { Revoked = core.RevokeInvite(request.Token) });
    }

    private static InviteInfo Info(Invites.OutstandingInvite invite)
    {
        return new InviteInfo { Uri = invite.Uri, Token = invite.Token, Expires = Core.Encodings.Rfc3339.Format(invite.Expires) };
    }

    private static async Task<T> Refusals<T>(Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (DaemonRefusedException e)
        {
            StatusCode code = e.Kind switch
            {
                DaemonRefusal.WrongPassphrase => StatusCode.PermissionDenied,
                DaemonRefusal.AlreadyExists => StatusCode.AlreadyExists,
                DaemonRefusal.InvalidArgument => StatusCode.InvalidArgument,
                _ => StatusCode.FailedPrecondition,
            };
            throw new RpcException(new Grpc.Core.Status(code, e.Message));
        }
    }
}
