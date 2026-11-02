// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using BitBook.Core;
using BitBook.Core.Keys;
using BitBook.Daemon.Media;
using Microsoft.Extensions.Logging.Abstractions;

namespace BitBook.Daemon.Tests;

/// <summary>
/// Thumbnails by FFmpeg (SPEC §6.8, TODO 3.1): WebP of at most 256 KiB for images and videos, none for anything else,
/// and never a failure. These run the real FFmpeg, made test inputs with it too, and are skipped where it's missing.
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
