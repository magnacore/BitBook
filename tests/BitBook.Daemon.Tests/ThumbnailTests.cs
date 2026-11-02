// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using BitBook.Core;
using BitBook.Core.Keys;
using BitBook.Daemon.Media;
using Microsoft.Extensions.Logging.Abstractions;

namespace BitBook.Daemon.Tests;

/// <summary>
/// Thumbnails by FFmpeg (SPEC §6.8, TODO 3.1): WebP of at most 256 KiB for images and videos, none for anything else,
/// and never a failure; and the 1080p copy of a larger video (TODO 3.2). These run the real FFmpeg, made test inputs with it too, and are skipped where it's missing.
/// </summary>
public sealed class ThumbnailTests : IDisposable
{
    private static readonly string[] Quiet = ["-nostdin", "-hide_banner", "-loglevel", "error"];
    private readonly string _root = Directory.CreateDirectory(TestHost.NewScratch()).FullName;

    public void Dispose()
    {
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task ImagesAndVideosGetASmallWebPThumbnail()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        RequireFfmpeg();
        string photo = await MakeAsync("photo.jpg", ["-f", "lavfi", "-i", "testsrc=size=4000x3000", "-frames:v", "1"], ct);
        string video = await MakeAsync("clip.mp4", ["-f", "lavfi", "-i", "testsrc=size=1920x1080:rate=25", "-t", "3", "-pix_fmt", "yuv420p"], ct);
        string shortVideo = await MakeAsync("blink.mp4", ["-f", "lavfi", "-i", "testsrc=size=640x480:rate=25", "-t", "0.2", "-pix_fmt", "yuv420p"], ct);
        FfmpegThumbnails thumbnails = new(Options(), NullLogger<FfmpegThumbnails>.Instance);

        foreach ((string source, string mime) in new[] { (photo, "image/jpeg"), (video, "video/mp4"), (shortVideo, "video/mp4") })
        {
            string target = Path.Combine(_root, Path.GetFileName(source) + ".webp");
            Assert.True(await thumbnails.MakeAsync(source, mime, target, ct), source);
            byte[] bytes = await File.ReadAllBytesAsync(target, ct);
            Assert.True(FfmpegThumbnails.IsWebP(bytes));
            Assert.InRange(bytes.Length, 1, Limits.ThumbBytes);
        }
    }

    [Fact]
    public async Task OtherFilesUnreadableFilesAndAMissingFfmpegGetNone()
    {
        CancellationToken ct = TestContext.Current.CancellationToken;
        string text = Path.Combine(_root, "notes.txt");
        await File.WriteAllTextAsync(text, "not a picture", ct);
        string broken = Path.Combine(_root, "broken.jpg");
        await File.WriteAllBytesAsync(broken, [1, 2, 3, 4, 5], ct);
        string target = Path.Combine(_root, "out.webp");

        FfmpegThumbnails missing = new(Options() with { Ffmpeg = Path.Combine(_root, "no-ffmpeg-here") }, NullLogger<FfmpegThumbnails>.Instance);
        Assert.False(await missing.MakeAsync(broken, "image/jpeg", target, ct));
        Assert.False(await new FfmpegThumbnails(Options(), NullLogger<FfmpegThumbnails>.Instance).MakeAsync(text, "text/plain", target, ct));

        RequireFfmpeg();
        Assert.False(await new FfmpegThumbnails(Options(), NullLogger<FfmpegThumbnails>.Instance).MakeAsync(broken, "image/jpeg", target, ct));
        Assert.False(File.Exists(target));
    }

    [Fact]
    public async Task ALargerVideoGetsA1080pCopyAndOneThatFitsNone()
    {
        // TODO 3.2: 1440p landscape and portrait videos fit 1920x1080 (or 1080x1920) after; 720p and text get no copy.
        CancellationToken ct = TestContext.Current.CancellationToken;
        RequireFfmpeg();
        string wide = await MakeAsync("wide.mov", ["-f", "lavfi", "-i", "testsrc=size=2560x1440:rate=25", "-f", "lavfi", "-i", "sine=frequency=440", "-t", "2", "-pix_fmt", "yuv420p", "-shortest"], ct);
        string tall = await MakeAsync("tall.mp4", ["-f", "lavfi", "-i", "testsrc=size=1440x2560:rate=25", "-t", "1", "-pix_fmt", "yuv420p"], ct);
        string small = await MakeAsync("small.mp4", ["-f", "lavfi", "-i", "testsrc=size=1280x720:rate=25", "-t", "1", "-pix_fmt", "yuv420p"], ct);
        FfmpegDownscaler downscaler = new(Options(), NullLogger<FfmpegDownscaler>.Instance);

        foreach ((string source, int width, int height) in new[] { (wide, 1920, 1080), (tall, 1080, 1920) })
        {
            string target = Path.Combine(_root, Path.GetFileNameWithoutExtension(source) + "-1080p.mp4");
            Assert.True(await downscaler.DownscaleAsync(source, target, ct), source);
            Assert.Equal($"{width}x{height}", await ProbeAsync(target, ct));
        }

        string none = Path.Combine(_root, "none.mp4");
        Assert.False(await downscaler.DownscaleAsync(small, none, ct));
        string text = Path.Combine(_root, "notes.txt");
        await File.WriteAllTextAsync(text, "not a video", ct);
        Assert.False(await downscaler.DownscaleAsync(text, none, ct));
        Assert.False(await new FfmpegDownscaler(Options() with { Ffmpeg = Path.Combine(_root, "nope", "ffmpeg") }, NullLogger<FfmpegDownscaler>.Instance).DownscaleAsync(wide, none, ct));
        Assert.False(File.Exists(none));
    }

    [Fact]
    public void WebPIsRecognisedByItsHeader()
    {
        Assert.True(FfmpegThumbnails.IsWebP("RIFF\x10\0\0\0WEBPVP8 "u8));
        Assert.False(FfmpegThumbnails.IsWebP("RIFF\x10\0\0\0WAVEfmt "u8));
        Assert.False(FfmpegThumbnails.IsWebP("RIFF"u8));
    }

    private DaemonOptions Options()
    {
        return new DaemonOptions(_root, _root, "bitbook-net", Path.Combine(_root, "id"), new KdfSettings(2, 65536));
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

    private static async Task<string> ProbeAsync(string path, CancellationToken ct)
    {
        ProcessStartInfo start = new("ffprobe") { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (string argument in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "csv=p=0:s=x", path })
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(start)!;
        string output = await process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        return output.Trim();
    }

    private async Task<string> MakeAsync(string name, string[] input, CancellationToken ct)
    {
        string path = Path.Combine(_root, name);
        ProcessStartInfo start = new("ffmpeg") { UseShellExecute = false, RedirectStandardError = true };
        foreach (string argument in Quiet.Concat(input).Append("-y").Append(path))
        {
            start.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(start)!;
        await process.WaitForExitAsync(ct);
        Assert.Equal(0, process.ExitCode);
        return path;
    }
}
