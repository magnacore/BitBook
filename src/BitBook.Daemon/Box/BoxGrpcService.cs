// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts.Box.V1;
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

    private static Place ToMessage(PlaceInfo place)
    {
        return new Place { Name = place.Name, Folder = place.Folder, Running = place.Running, Restarts = (uint)place.Restarts, Bytes = (ulong)place.Bytes };
    }
}
