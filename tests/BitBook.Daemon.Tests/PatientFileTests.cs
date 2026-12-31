// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;

namespace BitBook.Daemon.Tests;

/// <summary>Replacing, moving and deleting files that someone has open for a moment (Windows refuses; TODO 5.7d).</summary>
public sealed class PatientFileTests : IDisposable
{
    private const int AccessDenied = unchecked((int)0x80070005);
    private const int SharingViolation = unchecked((int)0x80070020);
    private const int NotEmpty = unchecked((int)0x80070091);
    private readonly string _folder = Directory.CreateDirectory(TestHost.NewScratch()).FullName;

    public void Dispose()
    {
        Directory.Delete(_folder, recursive: true);
    }

    [Fact]
    public async Task AFileBeingReadIsReplacedOnceItsReaderIsDone()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string target = Path.Combine(_folder, "head.json");
        string next = Path.Combine(_folder, "next");
        await File.WriteAllTextAsync(target, "old", ct);
        await File.WriteAllTextAsync(next, "new", ct);
        Task replacing;
        await using (FileStream reader = new(target, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            replacing = Task.Run(() => PatientFile.Move(next, target, overwrite: true), ct);
            await Task.Delay(200, ct);
        }

        await replacing;
        Assert.Equal("new", await File.ReadAllTextAsync(target, ct));
        Assert.False(File.Exists(next));
    }

    [Fact]
    public async Task AFileBeingReadIsDeletedAndAFolderMovedOnceItsReaderIsDone()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string file = Path.Combine(_folder, "a", "file");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "x", ct);
        Task moving;
        await using (FileStream reader = new(file, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            moving = Task.Run(() => PatientFile.MoveDirectory(Path.Combine(_folder, "a"), Path.Combine(_folder, "b")), ct);
            await Task.Delay(200, ct);
        }

        await moving;
        string moved = Path.Combine(_folder, "b", "file");
        Task deleting;
        await using (FileStream reader = new(moved, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            deleting = Task.Run(() => PatientFile.Delete(moved), ct);
            await Task.Delay(200, ct);
        }

        await deleting;
        Assert.False(File.Exists(moved));
    }

    [Fact]
    public async Task AFolderIsDeletedWithEverythingInItOnceItsFilesReaderIsDone()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string plugin = Path.Combine(_folder, "plugin");
        string library = Path.Combine(plugin, "1.0.0", "library.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(library)!);
        await File.WriteAllTextAsync(library, "x", ct);
        await File.WriteAllTextAsync(Path.Combine(plugin, "1.0.0", "other.dll"), "y", ct);
        Task deleting;
        await using (FileStream reader = new(library, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            deleting = Task.Run(() => PatientFile.DeleteDirectory(plugin), ct);
            await Task.Delay(200, ct);
        }

        await deleting;
        Assert.False(Directory.Exists(plugin));
        PatientFile.DeleteDirectory(plugin); // it's gone already: fine
    }

    [Theory]
    [InlineData(AccessDenied)]
    [InlineData(SharingViolation)]
    [InlineData(NotEmpty)]
    public void AMomentsRefusalIsTriedAgain(int hresult)
    {
        int attempts = 0;
        List<TimeSpan> waits = [];
        PatientFile.Patiently(() =>
        {
            if (++attempts < 4)
            {
                throw new IOException("in use", hresult);
            }
        }, waits.Add);
        Assert.Equal(4, attempts);
        Assert.Equal(3, waits.Count);
    }

    [Fact]
    public void ARefusalThatStaysIsReportedAfterAboutTwoSeconds()
    {
        List<TimeSpan> waits = [];
        UnauthorizedAccessException refused = new("Access to the path is denied.");
        Assert.Same(refused, Assert.Throws<UnauthorizedAccessException>(() => PatientFile.Patiently(() => throw refused, waits.Add)));
        Assert.InRange(waits.Sum(w => w.TotalSeconds), 1.5, 2.5);
    }

    [Fact]
    public void OtherFailuresArentRetried()
    {
        List<TimeSpan> waits = [];
        Assert.Throws<FileNotFoundException>(() => PatientFile.Patiently(() => throw new FileNotFoundException(), waits.Add));
        Assert.Throws<IOException>(() => PatientFile.Patiently(() => throw new IOException("already exists", unchecked((int)0x800700B7)), waits.Add));
        Assert.Empty(waits);
    }

    [Fact]
    public void AnExistingFileIsReplacedOnlyWhenAsked()
    {
        string source = Path.Combine(_folder, "source");
        string target = Path.Combine(_folder, "target");
        File.WriteAllText(source, "new");
        File.WriteAllText(target, "old");
        Assert.Throws<IOException>(() => PatientFile.Move(source, target));
        Assert.Equal("old", File.ReadAllText(target));
        Assert.True(File.Exists(source));
    }
}
