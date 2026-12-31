// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Box.V1;
using BitBook.Contracts.Daemon.V1;
using Grpc.Core;

namespace BitBook.Daemon.Box;

/// <summary>The box's API (<c>box.proto</c>): what it asks of the <see cref="BoxSupervisor"/>.</summary>
/// <param name="supervisor">The box.</param>
internal sealed class BoxGrpcService(BoxSupervisor supervisor) : Contracts.Box.V1.Box.BoxBase
{
    /// <inheritdoc />
    public override Task<PlaceList> ListPlaces(ListPlacesRequest request, ServerCallContext context)
    {
        return DaemonGrpcService.Refusals(async () =>
        {
            PlaceList list = new();
            list.Places.AddRange((await supervisor.ListAsync(context.CancellationToken).ConfigureAwait(false)).Select(ToMessage));
            return list;
        });
    }

    /// <inheritdoc />
    public override Task<Place> AddPlace(AddPlaceRequest request, ServerCallContext context)
    {
        return DaemonGrpcService.Refusals(async () => ToMessage(await supervisor.AddAsync(request.Name, context.CancellationToken).ConfigureAwait(false)));
    }

    /// <inheritdoc />
    public override Task<RemovePlaceResponse> RemovePlace(RemovePlaceRequest request, ServerCallContext context)
    {
        return DaemonGrpcService.Refusals(async () => new RemovePlaceResponse { MovedTo = await supervisor.RemoveAsync(request.Name, context.CancellationToken).ConfigureAwait(false) });
    }

    /// <inheritdoc />
    public override Task<SettingsResponse> GetSettings(GetSettingsRequest request, ServerCallContext context)
    {
        return DaemonGrpcService.Refusals(async () =>
        {
            SettingsResponse response = new();
            response.Settings.AddRange((await supervisor.SettingsAsync(context.CancellationToken).ConfigureAwait(false)).Select(ToMessage));
            return response;
        });
    }

    /// <inheritdoc />
    public override Task<SetSettingResponse> SetSetting(SetSettingRequest request, ServerCallContext context)
    {
        return DaemonGrpcService.Refusals(async () => new SetSettingResponse
        {
            Setting = ToMessage(await supervisor.SetSettingAsync(request.Key, DaemonGrpcService.ToValue(request.Value), context.CancellationToken).ConfigureAwait(false)),
            AppliesNow = true,
        });
    }

    /// <summary>A box's setting is its own: nothing carries it to other devices, and the places start again with it.</summary>
    private static Setting ToMessage(Core.Settings.SettingValue setting)
    {
        Setting message = DaemonCore.ToSetting(setting);
        (message.Shared, message.Live) = (false, true);
        return message;
    }

    private static Place ToMessage(PlaceInfo place)
    {
        return new Place { Name = place.Name, Folder = place.Folder, Running = place.Running, Restarts = (uint)place.Restarts, Bytes = (ulong)place.Bytes };
    }
}
