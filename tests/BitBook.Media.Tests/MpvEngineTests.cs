// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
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

    /// <summary>
    /// A friend's "video" may really be a playlist naming a web address: opening it must not contact anyone (invariants
    /// 7 and 8, TODO 5.26). mpv recognizes such files by what's in them, whatever they're called.
    /// </summary>
    [Theory]
    [InlineData("playlist.mp4", "#EXTM3U\n#EXTINF:1,x\n{0}\n")]
    [InlineData("stream.mp4", "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:4\n#EXT-X-MEDIA-SEQUENCE:0\n#EXTINF:4,\n{0}\n#EXT-X-ENDLIST\n")]
    [InlineData("stream.m3u8", "#EXTM3U\n#EXT-X-VERSION:3\n#EXT-X-TARGETDURATION:4\n#EXT-X-MEDIA-SEQUENCE:0\n#EXTINF:4,\n{0}\n#EXT-X-ENDLIST\n")]
    [InlineData("edit-list.mp4", "# mpv EDL v0\n{0},0,5\n")]
    [InlineData("list.mp3", "[playlist]\nFile1={0}\nNumberOfEntries=1\n")]
    [InlineData("concat.mkv", "ffconcat version 1.0\nfile {0}\n")]
    public async Task AFileNamingAWebAddressContactsNobody(string name, string content)
    {
        MpvEngine engine = new(headless: true);
        Assert.SkipUnless(engine.IsAvailable, "libmpv isn't available (set BITBOOK_LIBMPV).");
        CancellationToken ct = TestContext.Current.CancellationToken;
        using TcpListener web = new(IPAddress.Loopback, 0);
        web.Start();
        Task<TcpClient> contacted = web.AcceptTcpClientAsync(ct).AsTask();
        Directory.CreateDirectory(_folder);
        string file = Path.Combine(_folder, name);
        await File.WriteAllTextAsync(file, content.Replace("{0}", $"http://127.0.0.1:{((IPEndPoint)web.LocalEndpoint).Port}/clip.ts", StringComparison.Ordinal), ct);

        await using IMediaPlayer player = engine.CreatePlayer();
        ConcurrentQueue<MediaStatus> seen = new();
        player.StatusChanged += (_, s) => seen.Enqueue(s);
        player.Open(file);
        player.Play();

        Task refused = UntilAsync(seen, s => s.Error is not null);
        Assert.True(await Task.WhenAny(contacted, refused) == refused, $"{name} made the player contact a web address.");
        await refused;
        Assert.False(web.Pending());
    }

    /// <summary>Files beside the one played stay closed: a friend chooses the names of what they post.</summary>
    [Fact]
    public async Task ASubtitleFileBesideTheClipIsntOpened()
    {
        MpvEngine engine = new(headless: true);
        Assert.SkipUnless(engine.IsAvailable && Environment.GetEnvironmentVariable("BITBOOK_LIBMPV") is { Length: > 0 }, "libmpv isn't available (set BITBOOK_LIBMPV).");
        string clip = await ClipAsync();
        await File.WriteAllTextAsync(Path.ChangeExtension(clip, ".srt"), "1\n00:00:00,000 --> 00:00:01,000\nhello\n", TestContext.Current.CancellationToken);
        await using MpvPlayer player = (MpvPlayer)engine.CreatePlayer();
        ConcurrentQueue<MediaStatus> seen = new();
        player.StatusChanged += (_, s) => seen.Enqueue(s);
        player.Open(clip);
        await UntilAsync(seen, s => s.Duration > TimeSpan.Zero);
        Assert.Equal("2", await Task.Run(() => Read(player, "track-list/count"), TestContext.Current.CancellationToken));      // the picture and the sound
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

    [Theory]
    [InlineData(2160, 30, true, "vaapi,nvdec")]
    [InlineData(1440, 60, true, "vaapi,nvdec")]
    [InlineData(1080, 60, true, "auto-safe")]
    [InlineData(0, 0, true, "auto-safe")]       // the file doesn't say
    [InlineData(2160, 60, false, "auto-safe")]
    public void BigVideoIsntCopiedBackFromTheGraphicsCardOnLinux(long height, double fps, bool linux, string expected)
    {
        Assert.Equal(expected, MpvPlayer.DecodingFor(height, fps, linux));
    }

    /// <summary>
    /// Copying decoded 4K frames back from the graphics card can't keep up (10 to 48 of 60 frames a second, V13), where the
    /// processor alone can. The first picture must be there too: a decoder changed under way waited for the next key frame.
    /// </summary>
    [Fact]
    public async Task A4KVideoIsDecodedByTheProcessorWhereTheCardWouldCopy()
    {
        MpvEngine engine = new(headless: true);
        Assert.SkipUnless(OperatingSystem.IsLinux() && engine.IsAvailable && Environment.GetEnvironmentVariable("BITBOOK_LIBMPV") is { Length: > 0 }, "Needs Linux and libmpv (set BITBOOK_LIBMPV).");
        CancellationToken ct = TestContext.Current.CancellationToken;
        string small = await ClipAsync("640x480", "small.mp4");
        string big = await ClipAsync("3840x2160", "big.mp4", seconds: 0.4);
        await using MpvPlayer player = (MpvPlayer)engine.CreatePlayer();
        player.Open(small);
        string? first = await DecoderAsync(player, d => d is not null);

        // What the player asked for, whatever this machine then does with it: a wrong choice must not pass as a skip.
        Assert.Equal("auto-safe", await Task.Run(() => Read(player, "hwdec"), ct));
        Assert.SkipUnless(first?.EndsWith("-copy", StringComparison.Ordinal) == true, $"This machine's graphics card doesn't decode H.264 here ({first ?? "nothing decoded"}).");

        player.Open(big);
        Assert.Equal("no", await DecoderAsync(player, d => d == "no"));
        Assert.Equal("vaapi,nvdec", await Task.Run(() => Read(player, "hwdec"), ct));
        Assert.Equal("2160", await Task.Run(() => Read(player, "height"), ct));

        player.Open(small);     // and a small one after it is decoded by the card again
        Assert.Equal(first, await DecoderAsync(player, d => d == first));

        // The decoder once it's the expected one, or the last one seen.
        static async Task<string?> DecoderAsync(MpvPlayer player, Func<string?, bool> expected)
        {
            DateTime deadline = DateTime.UtcNow.AddSeconds(30);
            string? decoder;
            do
            {
                decoder = await Task.Run(() => Read(player, "hwdec-current"), TestContext.Current.CancellationToken);
                if (expected(decoder))
                {
                    break;
                }

                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
            while (DateTime.UtcNow < deadline);

            return decoder;
        }
    }

    /// <summary>mpv waits for the player's choice of decoder: a player closed in that moment must still close.</summary>
    [Fact]
    public async Task APlayerClosesWhileItOpensAFile()
    {
        MpvEngine engine = new(headless: true);
        Assert.SkipUnless(engine.IsAvailable && Environment.GetEnvironmentVariable("BITBOOK_LIBMPV") is { Length: > 0 }, "libmpv isn't available (set BITBOOK_LIBMPV).");
        string clip = await ClipAsync();
        for (int i = 0; i < 40; i++)
        {
            MpvPlayer player = (MpvPlayer)engine.CreatePlayer();
            player.Open(clip);
            await Task.Delay(i, TestContext.Current.CancellationToken);
            await Task.Run(async () => await player.DisposeAsync(), TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public void AnotherEnginesPlayerHasNoSurfaceHere()
    {
        MpvEngine engine = new(headless: true);
        Assert.Equal("mpv", engine.Name);
        Assert.Throws<ArgumentException>(() => engine.CreateVideoSurface(new NotMpv()));
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate IntPtr GetPropertyString(IntPtr context, IntPtr name);

    /// <summary>One mpv property, read synchronously (which only tests may do: it waits for mpv's core thread).</summary>
    private static string? Read(MpvPlayer player, string property)
    {
        IntPtr library = NativeLibrary.Load(Environment.GetEnvironmentVariable("BITBOOK_LIBMPV")!);
        IntPtr name = Marshal.StringToCoTaskMemUTF8(property);
        try
        {
            GetPropertyString get = Marshal.GetDelegateForFunctionPointer<GetPropertyString>(NativeLibrary.GetExport(library, "mpv_get_property_string"));
            return Marshal.PtrToStringUTF8(get(player.Handle, name));
        }
        finally
        {
            Marshal.FreeCoTaskMem(name);
        }
    }

    private async Task<string> ClipAsync(string size = "160x120", string name = "clip.mp4", double seconds = 2)
    {
        string? ffmpeg = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty).Split(Path.PathSeparator).Select(d => Path.Combine(d, OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg")).FirstOrDefault(File.Exists);
        Assert.SkipWhen(ffmpeg is null, "FFmpeg makes the test clip, and it isn't installed.");
        Directory.CreateDirectory(_folder);
        string clip = Path.Combine(_folder, name);
        ProcessStartInfo start = new(ffmpeg!) { RedirectStandardError = true, UseShellExecute = false };
        string length = seconds.ToString(CultureInfo.InvariantCulture);
        foreach (string arg in new[] { "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", $"testsrc=duration={length}:size={size}:rate=25", "-f", "lavfi", "-i", $"sine=frequency=440:duration={length}", "-shortest", "-pix_fmt", "yuv420p", clip })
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
