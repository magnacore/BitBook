// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Daemon.V1;
using BitBook.Daemon.Devices;
using Grpc.Core;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Daemon;

/// <summary>The daemon API (<c>daemon.proto</c>): a thin mapping onto <see cref="DaemonCore"/>.</summary>
/// <param name="core">The state machine.</param>
/// <param name="lifetime">Stops the host on Shutdown.</param>
/// <param name="plugins">The plugin host (TODO 4.14).</param>
public sealed partial class DaemonGrpcService(DaemonCore core, IHostApplicationLifetime lifetime, BitBook.Plugins.Host.PluginManager plugins) : Contracts.Daemon.V1.Daemon.DaemonBase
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
        return Refusals(() => core.InitAsync(request.Passphrase, request.IdentityOffline, request.Name, request.DeviceName.Length == 0 ? null : request.DeviceName, context.CancellationToken));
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
            await foreach (DaemonEvent item in core.WatchAsync(ends, statusFirst: true).ConfigureAwait(false))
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

    /// <inheritdoc />
    public override Task<SetProfileResponse> SetProfile(SetProfileRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(async () =>
        {
            await core.SetProfileAsync(request.Name, request.Bio, context.CancellationToken, request.AvatarFile, request.RemoveAvatar).ConfigureAwait(false);
            return new SetProfileResponse();
        });
    }

    /// <inheritdoc />
    public override Task<SendFriendRequestResponse> SendFriendRequest(SendFriendRequestRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.Friends.SendRequestAsync(request.InviteUri, context.CancellationToken));
    }

    /// <inheritdoc />
    public override Task<FriendList> ListFriends(ListFriendsRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.ListFriendsAsync(context.CancellationToken));
    }

    /// <inheritdoc />
    public override Task<FriendActionResponse> AcceptFriend(AcceptFriendRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(async () => new FriendActionResponse
        {
            Delivered = await core.Friends.AcceptAsync(Identity(request.Identity), [.. request.Audiences], context.CancellationToken).ConfigureAwait(false),
        });
    }

    /// <inheritdoc />
    public override Task<FriendActionResponse> RejectFriend(FriendActionRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(async () => new FriendActionResponse { Delivered = await core.Friends.RejectAsync(Identity(request.Identity), context.CancellationToken).ConfigureAwait(false) });
    }

    /// <inheritdoc />
    public override Task<FriendActionResponse> RemoveFriend(FriendActionRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(async () => new FriendActionResponse { Delivered = await core.Friends.RemoveAsync(Identity(request.Identity), context.CancellationToken).ConfigureAwait(false) });
    }

    /// <inheritdoc />
    public override Task<FriendActionResponse> BlockIdentity(FriendActionRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(async () =>
        {
            await core.Friends.BlockAsync(Identity(request.Identity), context.CancellationToken).ConfigureAwait(false);
            return new FriendActionResponse();
        });
    }

    /// <inheritdoc />
    public override Task<FriendActionResponse> UnblockIdentity(FriendActionRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(async () =>
        {
            await core.Friends.UnblockAsync(Identity(request.Identity), context.CancellationToken).ConfigureAwait(false);
            return new FriendActionResponse();
        });
    }

    /// <inheritdoc />
    public override Task<CreatePostResponse> CreatePost(CreatePostRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(async () =>
        {
            Publishing.PublishedPost post = await core.CreatePostAsync(request.Audience, request.Body, [.. request.AttachmentFiles], context.CancellationToken).ConfigureAwait(false);
            return new CreatePostResponse { Id = post.Id.ToString(), Path = post.Path, Seq = (ulong)post.Seq };
        });
    }

    /// <inheritdoc />
    public override Task<TimelineResponse> Timeline(TimelineRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.TimelineAsync((int)request.Limit, request.Before, context.CancellationToken));
    }

    /// <inheritdoc />
    public override Task<SyncNowResponse> SyncNow(SyncNowRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(async () => new SyncNowResponse { FriendsReached = (uint)await core.SyncNowAsync(context.CancellationToken).ConfigureAwait(false) });
    }

    /// <inheritdoc />
    public override Task<SendChatResponse> SendChat(SendChatRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(async () =>
        {
            Publishing.PublishedPost sent = await core.SendChatAsync(Identity(request.Friend), request.Body, [.. request.AttachmentFiles], context.CancellationToken).ConfigureAwait(false);
            return new SendChatResponse { Id = sent.Id.ToString(), Seq = (ulong)sent.Seq };
        });
    }

    /// <inheritdoc />
    public override Task<ChatResponse> Chat(ChatRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.ChatAsync(Identity(request.Friend), (int)request.Limit, request.Before, context.CancellationToken));
    }

    /// <inheritdoc />
    public override Task<CommentResponse> Comment(CommentRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(async () => new CommentResponse
        {
            Id = (await core.CommentAsync(Post(request.PostAuthor, request.PostId), request.Body, context.CancellationToken).ConfigureAwait(false)).Id.ToString(),
        });
    }

    /// <inheritdoc />
    public override Task<CommentResponse> React(ReactRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(async () => new CommentResponse
        {
            Id = (await core.ReactAsync(Post(request.PostAuthor, request.PostId), request.Reaction, context.CancellationToken).ConfigureAwait(false)).ToString(),
        });
    }

    /// <inheritdoc />
    public override Task<UnreactResponse> Unreact(ReactRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(async () => new UnreactResponse
        {
            Removed = (uint)await core.UnreactAsync(Post(request.PostAuthor, request.PostId), request.Reaction, context.CancellationToken).ConfigureAwait(false),
        });
    }

    /// <inheritdoc />
    public override Task<CommentsResponse> Comments(CommentsRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.CommentsAsync(Post(request.PostAuthor, request.PostId), context.CancellationToken));
    }

    /// <inheritdoc />
    public override Task<CommentResponse> EditRecord(EditRecordRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(async () => new CommentResponse
        {
            Id = (await core.EditAsync(Id(request.Id), request.Body, [.. request.KeepAttachments], [.. request.AttachmentFiles], context.CancellationToken).ConfigureAwait(false)).Id.ToString(),
        });
    }

    /// <inheritdoc />
    public override Task<CommentResponse> DeleteRecord(DeleteRecordRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(async () => new CommentResponse { Id = (await core.DeleteAsync(Id(request.Id), context.CancellationToken).ConfigureAwait(false)).Id.ToString() });
    }

    /// <inheritdoc />
    public override Task<Status> StartJoin(StartJoinRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.StartJoinAsync(request.Passphrase, request.DeviceName.Length == 0 ? null : request.DeviceName, context.CancellationToken, request.OnlyRole));
    }

    /// <inheritdoc />
    public override Task<Status> ConfirmJoin(ConfirmJoinRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.ConfirmJoinAsync(request.CodesMatch, context.CancellationToken));
    }

    /// <inheritdoc />
    public override Task<Status> CancelJoin(CancelJoinRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.CancelJoinAsync(context.CancellationToken));
    }

    /// <inheritdoc />
    public override Task<DevicePreview> PreviewDevice(PreviewDeviceRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        return Refusals(() => Task.FromResult(core.PreviewDevice(request.PairingUri)));
    }

    /// <inheritdoc />
    public override Task<AddDeviceResponse> AddDevice(AddDeviceRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(async () => new AddDeviceResponse
        {
            Device = await core.AddDeviceAsync(request.PairingUri, request.Role, new IdentityUnlock(request.Passphrase, request.RecoveryPhrase), request.CanAddDevices, context.CancellationToken).ConfigureAwait(false),
        });
    }

    /// <inheritdoc />
    public override Task<Status> ResolveMoveOrCopy(ResolveMoveOrCopyRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => request.Origin switch
        {
            FolderOrigin.Moved => core.ResolveMoveOrCopyAsync(true, request.Passphrase, null, context.CancellationToken),
            FolderOrigin.Copied => core.ResolveMoveOrCopyAsync(false, request.Passphrase, request.DeviceName.Length == 0 ? null : request.DeviceName, context.CancellationToken),
            _ => throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "Say whether the folder was moved or copied."),
        });
    }

    /// <inheritdoc />
    public override Task<AudienceList> ListAudiences(ListAudiencesRequest request, ServerCallContext context)
    {
        return Refusals(() => Task.FromResult(core.ListAudiences()));
    }

    /// <inheritdoc />
    public override Task<AudienceInfo> CreateAudience(CreateAudienceRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(async () =>
        {
            string name = await core.Friends.CreateAudienceAsync(request.Name, [.. request.Members.Select(Identity)], request.Mesh, context.CancellationToken).ConfigureAwait(false);
            return core.ListAudiences().Audiences.Single(a => a.Name == name);
        });
    }

    /// <inheritdoc />
    public override Task<AudienceList> DeleteAudience(AudienceRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(async () =>
        {
            await core.Friends.DeleteAudienceAsync(request.Name, context.CancellationToken).ConfigureAwait(false);
            return core.ListAudiences();
        });
    }

    /// <inheritdoc />
    public override Task<AudienceList> SetAudienceMember(SetAudienceMemberRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(async () =>
        {
            await core.Friends.SetAudienceMemberAsync(request.Name, Identity(request.Identity), request.Member, context.CancellationToken).ConfigureAwait(false);
            return core.ListAudiences();
        });
    }

    /// <inheritdoc />
    public override Task<AudienceList> SetAudienceMesh(SetAudienceMeshRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(async () =>
        {
            await core.Friends.SetAudienceMeshAsync(request.Name, request.Mesh, context.CancellationToken).ConfigureAwait(false);
            return core.ListAudiences();
        });
    }

    /// <inheritdoc />
    public override Task<Status> ResolveDuplicate(ResolveDuplicateRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.ResolveDuplicateAsync(request.Passphrase, request.DeviceName.Length == 0 ? null : request.DeviceName, context.CancellationToken));
    }

    /// <inheritdoc />
    public override Task<Status> Restore(RestoreRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.RestoreAsync(request.RecoveryPhrase, request.Passphrase, request.DeviceName.Length == 0 ? null : request.DeviceName, request.IdentityOffline, context.CancellationToken));
    }

    /// <inheritdoc />
    public override Task<Status> RecoverWithFriend(RecoverWithFriendRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.RecoverWithFriendAsync(request.InviteUri, new IdentityUnlock(request.Passphrase, request.RecoveryPhrase), context.CancellationToken));
    }

    /// <inheritdoc />
    public override Task<DeviceRequestList> ListDeviceRequests(ListDeviceRequestsRequest request, ServerCallContext context)
    {
        return Refusals(() => Task.FromResult(core.ListDeviceRequests()));
    }

    /// <inheritdoc />
    public override Task<DecideDeviceRequestResponse> DecideDeviceRequest(DecideDeviceRequestRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(async () => new DecideDeviceRequestResponse
        {
            Decided = await core.DecideDeviceRequestAsync(Identity(request.Identity), request.Approve, request.List, context.CancellationToken).ConfigureAwait(false),
        });
    }

    /// <inheritdoc />
    public override Task<DeviceInfo> MakePrimary(MakePrimaryRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.MakePrimaryAsync(request.Endpoint, new IdentityUnlock(request.Passphrase, request.RecoveryPhrase), context.CancellationToken));
    }

    /// <inheritdoc />
    public override Task<FetchMediaResponse> FetchMedia(FetchMediaRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.FetchMediaAsync(request.FeedOwner, request.Feed, request.Path, context.CancellationToken));
    }

    /// <inheritdoc />
    public override Task<TransferList> ListTransfers(ListTransfersRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Task.FromResult(core.ListTransfers());
    }

    /// <inheritdoc />
    public override Task<TimelinePost> GetRecord(GetRecordRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.GetRecordAsync(new Core.Records.RecordTarget(Identity(request.Author), Id(request.Id)), context.CancellationToken));
    }

    /// <inheritdoc />
    public override Task<SearchResponse> Search(SearchRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.SearchAsync(request.Words, (int)Math.Min(request.Limit, 500), context.CancellationToken));
    }

    /// <inheritdoc />
    public override Task<MarkReadResponse> MarkRead(MarkReadRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() =>
        {
            Core.Layout.FeedName feed = Core.Layout.FeedName.TryParse(request.Feed, out Core.Layout.FeedName? f) ? f : throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "feed must be a feed name.");
            Core.Encodings.Ulid upto = Core.Encodings.Ulid.TryParse(request.Upto, out Core.Encodings.Ulid u) ? u : throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "upto must be a ULID.");
            return core.MarkReadAsync(Identity(request.FeedOwner), feed, upto, context.CancellationToken);
        });
    }

    /// <inheritdoc />
    public override Task<UnreadResponse> Unread(UnreadRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.UnreadAsync(context.CancellationToken));
    }

    /// <inheritdoc />
    public override Task<Profile> GetProfile(GetProfileRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.GetProfileAsync(Identity(request.Identity), context.CancellationToken));
    }

    /// <inheritdoc />
    public override Task<SyncWarningList> ListSyncWarnings(ListSyncWarningsRequest request, ServerCallContext context)
    {
        return Refusals(() => Task.FromResult(core.ListSyncWarnings()));
    }

    /// <inheritdoc />
    public override Task<ChangePassphraseResponse> ChangePassphrase(ChangePassphraseRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.ChangePassphraseAsync(request.Current, request.Next, context.CancellationToken));
    }

    /// <inheritdoc />
    public override Task<ExportBackupResponse> ExportBackup(ExportBackupRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.ExportBackupAsync(request.Destination, context.CancellationToken));
    }

    /// <inheritdoc />
    public override Task<SettingsResponse> GetSettings(GetSettingsRequest request, ServerCallContext context)
    {
        return Task.FromResult(core.GetSettings());
    }

    /// <inheritdoc />
    public override Task<SetSettingResponse> SetSetting(SetSettingRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.SetSettingAsync(request.Key, ToValue(request.Value), context.CancellationToken));
    }

    /// <summary>A setting's value as the settings file takes it.</summary>
    /// <exception cref="DaemonRefusedException">There's none.</exception>
    internal static Core.Formats.JsonValue ToValue(SettingValue? value)
    {
        return value?.ValueCase switch
        {
            SettingValue.ValueOneofCase.Integer => new Core.Formats.JsonInt(value.Integer),
            SettingValue.ValueOneofCase.Flag => new Core.Formats.JsonBool(value.Flag),
            SettingValue.ValueOneofCase.Text => new Core.Formats.JsonString(value.Text),
            SettingValue.ValueOneofCase.List => new Core.Formats.JsonArray([.. value.List.Items.Select(i => (Core.Formats.JsonValue)new Core.Formats.JsonString(i))]),
            _ => throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "Give the setting a value."),
        };
    }

    /// <inheritdoc />
    public override Task<DeviceListResponse> MergeDevices(MergeDevicesRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() => core.MergeDevicesAsync(new IdentityUnlock(request.Passphrase, request.RecoveryPhrase), context.CancellationToken));
    }

    /// <inheritdoc />
    public override Task<DeviceInfo> RevokeDevice(RevokeDeviceRequest request, ServerCallContext context)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        return Refusals(() =>
        {
            DateTimeOffset? lostAt = null;
            if (request.LostAt.Length > 0)
            {
                lostAt = Core.Encodings.Rfc3339.TryParse(request.LostAt, out DateTimeOffset at) ? at : throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "lost_at must be an RFC 3339 time.");
            }

            return core.RevokeDeviceAsync(request.Endpoint, lostAt, new IdentityUnlock(request.Passphrase, request.RecoveryPhrase), context.CancellationToken);
        });
    }

    /// <inheritdoc />
    public override Task<DeviceListResponse> ListDevices(ListDevicesRequest request, ServerCallContext context)
    {
        return Refusals(() => Task.FromResult(core.ListDevices()));
    }

    private static Core.Encodings.Ulid Id(string id)
    {
        return Core.Encodings.Ulid.TryParse(id, out Core.Encodings.Ulid ulid) ? ulid : throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "id must be a ULID.");
    }

    private static Core.Records.RecordTarget Post(string author, string id)
    {
        return Core.Encodings.Ulid.TryParse(id, out Core.Encodings.Ulid ulid)
            ? new Core.Records.RecordTarget(Identity(author), ulid)
            : throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "post_id must be a ULID.");
    }

    private static Core.Encodings.IdentityKey Identity(string text)
    {
        return Core.Encodings.IdentityKey.TryParse(text, out Core.Encodings.IdentityKey identity)
            ? identity
            : throw new DaemonRefusedException(DaemonRefusal.InvalidArgument, "That isn't an identity (bb1…).");
    }

    private static InviteInfo Info(Invites.OutstandingInvite invite)
    {
        return new InviteInfo { Uri = invite.Uri, Token = invite.Token, Expires = Core.Encodings.Rfc3339.Format(invite.Expires) };
    }

    internal static async Task<T> Refusals<T>(Func<Task<T>> call)
    {
        try
        {
            return await call().ConfigureAwait(false);
        }
        catch (DaemonRefusedException e)
        {
            throw new RpcException(new Grpc.Core.Status(CodeOf(e.Kind), e.Message));
        }
    }

    /// <summary>The gRPC status for a refusal.</summary>
    internal static StatusCode CodeOf(DaemonRefusal kind) => kind switch
    {
        DaemonRefusal.WrongPassphrase => StatusCode.PermissionDenied,
        DaemonRefusal.AlreadyExists => StatusCode.AlreadyExists,
        DaemonRefusal.InvalidArgument => StatusCode.InvalidArgument,
        DaemonRefusal.Unavailable => StatusCode.Unavailable,
        DaemonRefusal.NotFound => StatusCode.NotFound,
        _ => StatusCode.FailedPrecondition,
    };
}
