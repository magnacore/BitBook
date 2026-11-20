// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Diagnostics;
using BitBook.App.Services;
using BitBook.Media.Mpv;

namespace BitBook.Media.Tests;

/// <summary>
/// The libmpv engine plays for real (TODO 4.6b): a clip loads paused, plays, pauses, seeks, plays to its end and is
/// released, all through asynchronous commands and observed properties.
/// </summary>
public sealed class MpvEngineTests : IDisposable
{
    /// <summary>Where this machine's libmpv is, for development (the app ships its own, TODO 5.7).</summary>
    private const string DevelopmentLibmpv = "/opt/anaconda3/envs/bitbook-tools/lib/libmpv.so.2";

    private readonly string _folder = Path.Combine(AppContext.BaseDirectory, "media-" + Guid.NewGuid().ToString("N")[..8]);

    static MpvEngineTests()
    {
        if (Environment.GetEnvironmentVariable("BITBOOK_LIBMPV") is not { Length: > 0 } && File.Exists(DevelopmentLibmpv))
        {
            Environment.SetEnvironmentVariable("BITBOOK_LIBMPV", DevelopmentLibmpv);
        }
    }

    public void Dispose()
    {
        if (Directory.Exists(_folder))
        {
            Directory.Delete(_folder, recursive: true);
        }
    }

    [Fact]
    public async Task AClipLoadsPausedPlaysSeeksAndEnds()
    {
        MpvEngine engine = new(headless: true);
        Assert.SkipUnless(engine.IsAvailable, "libmpv isn't available (set BITBOOK_LIBMPV).");
        string clip = await ClipAsync();
        await using IMediaPlayer player = engine.CreatePlayer();
        ConcurrentQueue<MediaStatus> seen = new();
        player.StatusChanged += (_, s) => seen.Enqueue(s);

        // Loaded paused: it knows its length and doesn't play (no autoplay).
        player.Open(clip);
        MediaStatus loaded = await UntilAsync(seen, s => s.Duration > TimeSpan.Zero);
        Assert.InRange(loaded.Duration.TotalSeconds, 1.8, 2.2);
        Assert.False(loaded.Playing);

        player.Play();
        await UntilAsync(seen, s => s.Playing && s.Position > TimeSpan.FromSeconds(0.3));
        player.Pause();
        await UntilAsync(seen, s => !s.Playing);

        player.Seek(TimeSpan.FromSeconds(1.5));
        await UntilAsync(seen, s => Math.Abs(s.Position.TotalSeconds - 1.5) < 0.25);
        player.SetVolume(10);
        player.SetMuted(true);
        player.Play();
        MediaStatus ended = await UntilAsync(seen, s => s.Ended);
        Assert.False(ended.Playing);
        Assert.Null(ended.Error);
    }

    [Fact]
    public async Task AFileThatIsntMediaReportsAnError()
    {
        MpvEngine engine = new(headless: true);
        Assert.SkipUnless(engine.IsAvailable, "libmpv isn't available (set BITBOOK_LIBMPV).");
        Directory.CreateDirectory(_folder);
        string junk = Path.Combine(_folder, "junk.mp4");
        await File.WriteAllTextAsync(junk, "not a video", TestContext.Current.CancellationToken);
        await using IMediaPlayer player = engine.CreatePlayer();
        ConcurrentQueue<MediaStatus> seen = new();
        player.StatusChanged += (_, s) => seen.Enqueue(s);
        player.Open(junk);
        MediaStatus failed = await UntilAsync(seen, s => s.Error is not null);
        Assert.False(failed.Playing);
    }

    [Theory]
    [InlineData(2160, 24, true)]
    [InlineData(1440, 60, true)]
    [InlineData(1440, 30, false)]
    [InlineData(1080, 60, false)]
    [InlineData(0, 0, false)]
    public void BigOrFastVideoUsesTheFastProfile(long height, double fps, bool fast)
    {
        Assert.Equal(fast, MpvPlayer.NeedsFastProfile(height, fps));
    }

    [Fact]
    public void AnotherEnginesPlayerHasNoSurfaceHere()
    {
        MpvEngine engine = new(headless: true);
        Assert.Equal("mpv", engine.Name);
        Assert.Throws<ArgumentException>(() => engine.CreateVideoSurface(new NotMpv()));
    }

    private async Task<string> ClipAsync()
    {
        string? ffmpeg = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator).Select(d => Path.Combine(d, "ffmpeg")).FirstOrDefault(File.Exists);
        Assert.SkipWhen(ffmpeg is null, "FFmpeg makes the test clip, and it isn't installed.");
        Directory.CreateDirectory(_folder);
        string clip = Path.Combine(_folder, "clip.mp4");
        ProcessStartInfo start = new(ffmpeg!) { RedirectStandardError = true, UseShellExecute = false };
        foreach (string arg in new[] { "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "testsrc=duration=2:size=160x120:rate=25", "-f", "lavfi", "-i", "sine=frequency=440:duration=2", "-shortest", "-pix_fmt", "yuv420p", clip })
        {
            start.ArgumentList.Add(arg);
        }

        using Process process = Process.Start(start)!;
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.True(process.ExitCode == 0, await process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken));
        return clip;
    }

    private static async Task<MediaStatus> UntilAsync(ConcurrentQueue<MediaStatus> seen, Func<MediaStatus, bool> condition)
    {
        DateTime deadline = DateTime.UtcNow.AddSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            if (seen.FirstOrDefault(condition) is { } match)
            {
                seen.Clear();
                return match;
            }

            await Task.Delay(20, TestContext.Current.CancellationToken);
        }

        throw new TimeoutException($"No such status; last: {seen.LastOrDefault()}");
    }

    private sealed class NotMpv : IMediaPlayer
    {
        public event EventHandler<MediaStatus>? StatusChanged;

        public void Open(string path) => StatusChanged?.Invoke(this, new MediaStatus(TimeSpan.Zero, TimeSpan.Zero, false, false));

        public void Play()
        {
        }

        public void Pause()
        {
        }

        public void Seek(TimeSpan position)
        {
        }

        public void SetVolume(double volume)
        {
        }

        public void SetMuted(bool muted)
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
