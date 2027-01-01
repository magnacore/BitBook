// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Core.Keys;

namespace BitBook.Daemon.Tests;

/// <summary>Changing the passphrase and backing up the folder (TODO 4.1): the keys never leave, never break.</summary>
public sealed class KeysAndBackupTests : IDisposable
{
    private readonly string _root = Directory.CreateDirectory(TestHost.NewScratch()).FullName;

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    [Theory]
    [InlineData(false)] // the passphrase opens the identity key, which opens the device key
    [InlineData(true)] // the identity key is offline: the passphrase opens the device key
    public void ThePassphraseChangesAndTheKeysStayTheSame(bool identityOffline)
    {
        KeyStore keys = new(Options(identityOffline ? "offline" : "online"));
        using (PendingIdentity pending = keys.Prepare("old passphrase", identityOffline))
        {
            keys.Commit(pending);
        }

        Assert.True(keys.TryUnlock("old passphrase", out DeviceSecrets? before, out _));
        Assert.False(keys.TryChangePassphrase("wrong", "new passphrase", out UnlockFailure failure));
        Assert.Equal(UnlockFailure.WrongPassphrase, failure);
        Assert.True(keys.TryChangePassphrase("old passphrase", "new passphrase", out _));

        Assert.False(keys.TryUnlock("old passphrase", out _, out failure));
        Assert.Equal(UnlockFailure.WrongPassphrase, failure);
        Assert.True(keys.TryUnlock("new passphrase", out DeviceSecrets? after, out _));
        Assert.Equal(before!.SigningSeed.ToArray(), after!.SigningSeed.ToArray());
        Assert.Equal(before.EndpointSeed.ToArray(), after.EndpointSeed.ToArray());
        Assert.Equal(identityOffline, !keys.HoldsIdentityKey);
        Assert.Empty(Directory.GetFiles(Path.Combine(_root, identityOffline ? "offline" : "online", "identity"), "*.new"));
        before.Dispose();
        after.Dispose();
    }

    [Fact]
    public async Task ABackupHasTheFeedsAndContactsButNoKeysAndGoesOnlyWhereItsSafe()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string folder = Path.Combine(_root, "folder");
        Write(folder, "feeds/main/posts/2026/11/a.md", "post");
        Write(folder, "bitbook.toml", "[retention]\n");
        Write(folder, "identity/device-key.enc", "secret");
        Write(folder, "identity/identity.pub", "bb1…");
        Write(folder, ".local/index.db", "cache");
        Write(folder, ".local/contacts/bob.json", "contact");
        string elsewhere = Path.Combine(_root, "elsewhere.md");
        await File.WriteAllTextAsync(elsewhere, "outside", ct);
        File.CreateSymbolicLink(Path.Combine(folder, "feeds", "main", "link.md"), elsewhere);

        string backup = Path.Combine(_root, "backup");
        BackupResult result = await FolderBackup.ExportAsync(folder, backup, ct);
        string[] copied = [.. Directory.EnumerateFiles(backup, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(backup, f).Replace(Path.DirectorySeparatorChar, '/')).Order(StringComparer.Ordinal)];
        Assert.Equal([".local/contacts/bob.json", "bitbook.toml", "feeds/main/posts/2026/11/a.md"], copied);
        Assert.Equal((3L, 23L), (result.Files, result.Bytes));
        if (!OperatingSystem.IsWindows())
        {
            // Nobody else on this computer may read what friends wrote.
            const UnixFileMode mine = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            foreach (string directory in Directory.EnumerateDirectories(backup, "*", SearchOption.AllDirectories).Append(backup))
            {
                Assert.Equal(mine, File.GetUnixFileMode(directory));
            }
        }

        // Never into the folder, nor over anything, nor at a relative path.
        await Assert.ThrowsAsync<ArgumentException>(() => FolderBackup.ExportAsync(folder, Path.Combine(folder, "inside"), ct));
        await Assert.ThrowsAsync<ArgumentException>(() => FolderBackup.ExportAsync(folder, backup, ct));
        await Assert.ThrowsAsync<ArgumentException>(() => FolderBackup.ExportAsync(folder, "relative", ct));
        await Assert.ThrowsAsync<ArgumentException>(() => FolderBackup.ExportAsync(folder, _root, ct));
        Assert.False(Directory.Exists(Path.Combine(folder, "inside")));
    }

    [Fact]
    public void ANewFolderIsForItsUserAloneAndAnExistingOneStaysAsItIs()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "On Windows the user's profile folder keeps others out.");
        if (!OperatingSystem.IsWindows())
        {
            const UnixFileMode mine = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
            string made = Path.Combine(_root, "made");
            using (FolderLock.Acquire(made))
            {
                Assert.Equal(mine, File.GetUnixFileMode(made));
                Assert.Equal(mine, File.GetUnixFileMode(Path.Combine(made, ".local")));
            }

            string shared = Path.Combine(_root, "shared");
            Directory.CreateDirectory(shared, mine | UnixFileMode.GroupRead | UnixFileMode.GroupExecute);
            using (FolderLock.Acquire(shared))
            {
                Assert.Equal(mine | UnixFileMode.GroupRead | UnixFileMode.GroupExecute, File.GetUnixFileMode(shared));
            }
        }
    }

    private DaemonOptions Options(string name)
    {
        string folder = Path.Combine(_root, name);
        Directory.CreateDirectory(folder);
        return new DaemonOptions(folder, _root, "bitbook-net", Path.Combine(_root, $"{name}.id"), new KdfSettings(2, 65536));
    }

    private static void Write(string folder, string path, string text)
    {
        string full = Path.Combine(folder, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }
}
