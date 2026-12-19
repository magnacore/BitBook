// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using BitBook.Contracts.Daemon.V1;
using BitBook.Core.Encodings;
using BitBook.Core.Layout;
using BitBook.Daemon.Tests;
using BitBook.Daemon.Media;
using Grpc.Core;
using Status = BitBook.Contracts.Daemon.V1.Status;

namespace BitBook.Integration.Tests;

/// <summary>
/// Profile photos (TODO 5.18, SPEC 1.3.1 §6.5): a picture becomes a small WebP in the profile's own batch, reaches
/// friends with the profile, stays when only the name changes, and leaves the feed (here and at friends) when removed.
/// </summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class ProfilePhotoTests : IAsyncLifetime
{
    /// <summary>A 1×1 PNG.</summary>
    private static readonly byte[] Png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==");

    private readonly World _world = new() { Thumbnails = true };

    public ValueTask InitializeAsync() => _world.InitializeAsync();

    public ValueTask DisposeAsync() => _world.DisposeAsync();

    [Fact]
    public async Task APhotoReachesFriendsStaysWithANewNameAndLeavesWhenRemoved()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RequireFfmpeg();
        (RunningDaemon alice, Status aliceStatus, RunningDaemon bob, Status bobStatus) = await _world.BefriendAsync(ct);
        IdentityKey aliceId = IdentityKey.Parse(aliceStatus.Identity);
        GetProfileRequest aliceProfile = new() { Identity = aliceStatus.Identity };
        string name = (await alice.Client.GetProfileAsync(aliceProfile, cancellationToken: ct)).Name;
        string picture = Path.Combine(Path.GetDirectoryName(alice.Options.Folder)!, "holiday.png");
        await File.WriteAllBytesAsync(picture, Png, ct);

        // The picture becomes media/…/avatar.webp in Alice's main feed; her own file stays as it was.
        // (The daemon indexes after it answers: what GetProfile says follows a moment later.)
        await alice.Client.SetProfileAsync(new SetProfileRequest { Name = name, AvatarFile = picture }, cancellationToken: ct);
        string avatar = string.Empty;
        await World.EventuallyAsync(async () => (avatar = (await alice.Client.GetProfileAsync(aliceProfile, cancellationToken: ct)).Avatar).Length > 0, ct, TimeSpan.FromSeconds(30));
        Assert.Matches("^media/[0-9]{4}/[0-9]{2}/[0-9A-HJKMNP-TV-Z]{26}/avatar.webp$", avatar);
        string alicesCopy = new FolderLayout(alice.Options.Folder, aliceId).FileInFeed(aliceId, FeedName.Main, avatar);
        Assert.True(FfmpegThumbnails.IsWebP(await File.ReadAllBytesAsync(alicesCopy, ct)));
        Assert.Equal(Png, await File.ReadAllBytesAsync(picture, ct));

        // Bob gets the profile and the picture with it.
        string bobsCopy = new FolderLayout(bob.Options.Folder, IdentityKey.Parse(bobStatus.Identity)).FileInFeed(aliceId, FeedName.Main, avatar);
        await World.EventuallyAsync(
            async () =>
            {
                await bob.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
                return await AvatarAsync(bob, aliceProfile, ct) == avatar && File.Exists(bobsCopy);
            },
            ct,
            TimeSpan.FromSeconds(60));

        // A new name alone keeps the photo.
        await alice.Client.SetProfileAsync(new SetProfileRequest { Name = name + " B", Bio = "Hello." }, cancellationToken: ct);
        await World.EventuallyAsync(async () => (await alice.Client.GetProfileAsync(aliceProfile, cancellationToken: ct)) is { Bio: "Hello." } renamed && renamed.Avatar == avatar, ct, TimeSpan.FromSeconds(30));

        // Not a picture, or a new photo and none at once: refused.
        string text = Path.Combine(Path.GetDirectoryName(alice.Options.Folder)!, "notes.txt");
        await File.WriteAllTextAsync(text, "not a picture", ct);
        Assert.Equal(StatusCode.InvalidArgument, (await Assert.ThrowsAsync<RpcException>(async () => await alice.Client.SetProfileAsync(new SetProfileRequest { Name = name, AvatarFile = text }, cancellationToken: ct))).StatusCode);
        Assert.Equal(StatusCode.InvalidArgument, (await Assert.ThrowsAsync<RpcException>(async () => await alice.Client.SetProfileAsync(new SetProfileRequest { Name = name, AvatarFile = picture, RemoveAvatar = true }, cancellationToken: ct))).StatusCode);

        // Removed: gone from her feed, and from Bob's copy of it.
        await alice.Client.SetProfileAsync(new SetProfileRequest { Name = name, RemoveAvatar = true }, cancellationToken: ct);
        Assert.False(File.Exists(alicesCopy));
        await World.EventuallyAsync(async () => (await alice.Client.GetProfileAsync(aliceProfile, cancellationToken: ct)).Avatar.Length == 0, ct, TimeSpan.FromSeconds(30));
        await World.EventuallyAsync(
            async () =>
            {
                await bob.Client.SyncNowAsync(new SyncNowRequest(), cancellationToken: ct);
                return await AvatarAsync(bob, aliceProfile, ct) is { Length: 0 } && !File.Exists(bobsCopy);
            },
            ct,
            TimeSpan.FromSeconds(60));
    }

    /// <summary>
    /// The avatar <paramref name="reader"/> holds for someone, or <see langword="null"/> for a moment while it indexes their
    /// feed again (GetProfile answers NOT_FOUND then; the app waits for the next change, as this does).
    /// </summary>
    private static async Task<string?> AvatarAsync(RunningDaemon reader, GetProfileRequest whose, CancellationToken ct)
    {
        try
        {
            return (await reader.Client.GetProfileAsync(whose, cancellationToken: ct)).Avatar;
        }
        catch (RpcException e) when (e.StatusCode == StatusCode.NotFound)
        {
            return null;
        }
    }

    private static void RequireFfmpeg()
    {
        try
        {
            using Process? probe = Process.Start(new ProcessStartInfo("ffmpeg", "-version") { RedirectStandardOutput = true, UseShellExecute = false });
            probe?.WaitForExit();
            Assert.SkipUnless(probe?.ExitCode == 0, "FFmpeg isn't installed here.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Assert.Skip("FFmpeg isn't installed here.");
        }
    }
}
