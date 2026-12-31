// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.Text.RegularExpressions;
using BitBook.App.Services;

namespace BitBook.Desktop;

/// <summary>
/// Scans a QR code with the webcam (TODO 4.3c, owner decision 2026-11-05): FFmpeg grabs greyscale frames from the
/// system's camera API (V4L2 on Linux, AVFoundation on macOS, DirectShow on Windows) into this process through a pipe,
/// and ZXing.Net reads each one. No frame is written to disk or kept once read. Without FFmpeg (or a camera) the app
/// offers pasting the link or opening a picture instead.
/// </summary>
public sealed partial class WebcamQrScanner : IQrScanner
{
    /// <summary>Frame width, in pixels.</summary>
    public const int Width = 640;

    /// <summary>Frame height, in pixels.</summary>
    public const int Height = 480;

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);
    private readonly string? _ffmpeg = Executables.Find("ffmpeg", AppContext.BaseDirectory);

    /// <inheritdoc />
    public bool CanScanCamera => _ffmpeg is not null && (!OperatingSystem.IsLinux() || File.Exists("/dev/video0"));

    /// <inheritdoc />
    public string? Decode(ReadOnlyMemory<byte> image)
    {
        return QrDecoder.FromImage(image);
    }

    /// <inheritdoc />
    public async Task<string?> ScanCameraAsync(CancellationToken cancellationToken)
    {
        if (!CanScanCamera || await InputAsync(cancellationToken).ConfigureAwait(false) is not { } input)
        {
            return null;
        }

        ProcessStartInfo start = new(_ffmpeg!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (string arg in Arguments(input))
        {
            start.ArgumentList.Add(arg);
        }

        using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(Limit);
        using Process process = Process.Start(start) ?? throw new InvalidOperationException("ffmpeg didn't start");
        _ = process.StandardError.ReadToEndAsync(limit.Token);
        try
        {
            byte[] frame = new byte[Width * Height];
            Stream frames = process.StandardOutput.BaseStream;
            while (!limit.IsCancellationRequested)
            {
                await frames.ReadExactlyAsync(frame, limit.Token).ConfigureAwait(false);
                if (QrDecoder.FromGray(frame, Width, Height) is { } text)
                {
                    return text;
                }
            }
        }
        catch (Exception e) when (e is OperationCanceledException or EndOfStreamException or IOException)
        {
            // Cancelled, timed out, or the camera stopped: no code.
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }

        return null;
    }

    /// <summary>
    /// FFmpeg's arguments: the camera <paramref name="input"/> (format and device), then 5 greyscale frames a second at
    /// <see cref="Width"/>×<see cref="Height"/>, letterboxed to keep the picture's shape, raw on standard output.
    /// </summary>
    public static IReadOnlyList<string> Arguments(IReadOnlyList<string> input)
    {
        ArgumentNullException.ThrowIfNull(input);
        return
        [
            "-hide_banner", "-loglevel", "error", "-nostdin",
            .. input,
            "-an",
            "-vf", $"fps=5,scale={Width}:{Height}:force_original_aspect_ratio=decrease,pad={Width}:{Height}:(ow-iw)/2:(oh-ih)/2",
            "-pix_fmt", "gray", "-f", "rawvideo", "pipe:1",
        ];
    }

    /// <summary>The first video device in FFmpeg's DirectShow device list (Windows), or <see langword="null"/>.</summary>
    public static string? FirstDirectShowCamera(string listing)
    {
        ArgumentNullException.ThrowIfNull(listing);
        return listing.Split('\n').Select(l => DirectShowDevice().Match(l)).FirstOrDefault(m => m.Success)?.Groups[1].Value;
    }

    private async Task<IReadOnlyList<string>?> InputAsync(CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsLinux())
        {
            return ["-f", "v4l2", "-i", "/dev/video0"];
        }

        if (OperatingSystem.IsMacOS())
        {
            return ["-f", "avfoundation", "-framerate", "30", "-i", "0:none"];
        }

        if (OperatingSystem.IsWindows())
        {
            ProcessStartInfo list = new(_ffmpeg!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
            foreach (string arg in new[] { "-hide_banner", "-list_devices", "true", "-f", "dshow", "-i", "dummy" })
            {
                list.ArgumentList.Add(arg);
            }

            using Process process = Process.Start(list) ?? throw new InvalidOperationException("ffmpeg didn't start");
            string listing = await process.StandardError.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return FirstDirectShowCamera(listing) is { } camera ? ["-f", "dshow", "-i", $"video={camera}"] : null;
        }

        return null;
    }

    [GeneratedRegex("\"([^\"]+)\"\\s*\\(video\\)", RegexOptions.CultureInvariant)]
    private static partial Regex DirectShowDevice();
}
