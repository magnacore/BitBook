// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Encodings;
using BitBook.Core.Invites;
using BitBook.Daemon.Invites;

namespace BitBook.Daemon.Tests;

/// <summary>The outstanding invites in <c>.local/invites.json</c> (SPEC §9.2): single use, expiry, persistence.</summary>
[System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
public sealed class InviteStoreTests : IDisposable
{
    private static readonly IdentityKey Identity = IdentityKey.Parse("bb1yczn0lgzf9xdtnaud35n5zxruky80acte5sxzzfze7aa5278prvq6ex8l2");
    private static readonly EndpointKey Endpoint = EndpointKey.Parse("bbe1zu00ktnwwe65mkp0dtycfen8a8geq8wjlde0fk8wpfgycu683lqqt84q9m");
    private readonly string _folder = Path.Combine(AppContext.BaseDirectory, "invites", Guid.NewGuid().ToString("N")[..8]);
    private readonly ManualClock _clock = new(Rfc3339.Parse("2026-10-21T08:00:00Z"));

    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public void ATokenWorksOnceAndOnlyBeforeItExpires()
    {
        InviteStore store = new(_folder, _clock);
        OutstandingInvite first = store.Add(NewInvite());
        OutstandingInvite second = store.Add(NewInvite());
        Assert.Equal(TokenCheck.Accepted, store.TryConsume(first.Token));
        Assert.Equal(TokenCheck.Unknown, store.TryConsume(first.Token)); // single use
        Assert.Equal(TokenCheck.Unknown, store.TryConsume("never-issued"));

        _clock.Now += TimeSpan.FromHours(25);
        Assert.Equal(TokenCheck.Expired, store.TryConsume(second.Token));
        Assert.Empty(store.List());
    }

    [Fact]
    public void InvitesSurviveARestartAndRevokedOnesDont()
    {
        InviteStore store = new(_folder, _clock);
        OutstandingInvite kept = store.Add(NewInvite());
        OutstandingInvite revoked = store.Add(NewInvite());
        Assert.True(store.Revoke(revoked.Token));
        Assert.False(store.Revoke(revoked.Token));

        InviteStore reloaded = new(_folder, _clock);
        Assert.Equal([kept], reloaded.List());
        Assert.Equal(TokenCheck.Unknown, reloaded.TryConsume(revoked.Token));
        Assert.Equal(TokenCheck.Accepted, reloaded.TryConsume(kept.Token));
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Path.Combine(_folder, ".local", "invites.json")));
        }
    }

    [Fact]
    public void ADamagedFileIsSetAsideNotDeleted()
    {
        Directory.CreateDirectory(Path.Combine(_folder, ".local"));
        string path = Path.Combine(_folder, ".local", "invites.json");
        File.WriteAllText(path, "{ not json");
        InviteStore store = new(_folder, _clock);
        Assert.Empty(store.List());
        Assert.Equal("{ not json", File.ReadAllText(path + ".damaged"));
        store.Add(NewInvite());
        Assert.Single(new InviteStore(_folder, _clock).List());
    }

    private Invite NewInvite()
    {
        return Invite.Create(Identity, "Alice", [Endpoint], ["192.168.1.20:41641"], null, _clock.GetUtcNow());
    }

    /// <summary>A clock the test moves by hand.</summary>
    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }
}
