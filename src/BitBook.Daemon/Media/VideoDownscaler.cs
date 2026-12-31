// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using System.Diagnostics;
using System.Globalization;

namespace BitBook.Daemon.Media;

/// <summary>Makes a 1080p copy of a video before it's posted (TODO 3.2, <c>media.downscale_video_1080p</c>).</summary>
public interface IVideoDownscaler
{
    /// <summary>
    /// Writes a copy of <paramref name="source"/> that fits 1920×1080 (or 1080×1920 upright) to <paramref name="target"/>
    /// as H.264 and AAC in MP4, and returns whether it did. A video that already fits, a file that isn't one, or a missing
    /// tool gets no copy: the original is posted. The source is only read.
    /// </summary>
    public Task<bool> DownscaleAsync(string source, string target, CancellationToken cancellationToken);
}

/// <summary>
/// The 1080p copy by FFmpeg, with <c>ffprobe</c> (beside it) reading the size first. Both run without a shell, on local
/// files only (<c>-protocol_whitelist file</c>), and only ever on the user's own attachments, as they post.
/// </summary>
/// <param name="options">The daemon options (<see cref="DaemonOptions.Ffmpeg"/>).</param>
/// <param name="logger">Logging.</param>
public sealed partial class FfmpegDownscaler(DaemonOptions options, ILogger<FfmpegDownscaler> logger) : IVideoDownscaler
{
    /// <summary>The longest and the shortest side of 1080p.</summary>
    private const int LongSide = 1920;

    private const int ShortSide = 1080;

    /// <summary>Re-encoding a long video takes a while: this only stops one that hangs.</summary>
    private static readonly TimeSpan Limit = TimeSpan.FromHours(2);

    /// <inheritdoc />
    public async Task<bool> DownscaleAsync(string source, string target, CancellationToken cancellationToken)
    {
        (int Width, int Height)? size = await ProbeAsync(source, cancellationToken).ConfigureAwait(false);
        if (size is not { } s || (Math.Max(s.Width, s.Height) <= LongSide && Math.Min(s.Width, s.Height) <= ShortSide))
        {
            return false;
        }

        string fit = $"scale=w='if(gte(iw,ih),min({LongSide},iw),min({ShortSide},iw))':h='if(gte(iw,ih),min({ShortSide},ih),min({LongSide},ih))'"
            + ":force_original_aspect_ratio=decrease:force_divisible_by=2";
        string[] arguments =
        [
            "-nostdin", "-hide_banner", "-loglevel", "error", "-protocol_whitelist", "file", "-i", source,
            "-map", "0:v:0", "-map", "0:a:0?", "-vf", fit, "-c:v", "libx264", "-preset", "medium", "-crf", "23", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", "160k", "-movflags", "+faststart", "-f", "mp4", "-y", target,
        ];
        (int? exit, string errors) = await RunAsync(Ffmpeg, arguments, cancellationToken).ConfigureAwait(false);
        if (exit == 0 && File.Exists(target) && new FileInfo(target).Length > 0)
        {
            return true;
        }

        string file = Path.GetFileName(source);
        LogFailed(logger, file, errors);
        PatientFile.Delete(target);
        return false;
    }

    private string Ffmpeg => options.Ffmpeg ?? "ffmpeg";

    /// <summary><c>ffprobe</c> where FFmpeg is (they ship together).</summary>
    private string Ffprobe => options.Ffmpeg is string path ? Path.Combine(Path.GetDirectoryName(path) ?? string.Empty, "ffprobe" + Path.GetExtension(path)) : "ffprobe";

    /// <summary>The first video stream's width and height, or <see langword="null"/> if there's none (or no ffprobe).</summary>
    private async Task<(int, int)?> ProbeAsync(string source, CancellationToken cancellationToken)
    {
        string[] arguments = ["-v", "error", "-protocol_whitelist", "file", "-select_streams", "v:0", "-show_entries", "stream=width,height", "-of", "csv=p=0:s=x", source];
        (int? exit, string output) = await RunAsync(Ffprobe, arguments, cancellationToken, readOutput: true).ConfigureAwait(false);
        string[] parts = output.Trim().Split('x');
        return exit == 0 && parts.Length == 2
            && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out int width)
            && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out int height)
            ? (width, height)
            : null;
    }

    /// <summary>Runs a tool; returns its exit code (<see langword="null"/> if it can't run or hung) and its output or errors.</summary>
    private async Task<(int? Exit, string Text)> RunAsync(string tool, string[] arguments, CancellationToken cancellationToken, bool readOutput = false)
    {
        ProcessStartInfo start = new(tool)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException($"{tool} didn't start.");
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            LogMissing(logger, tool, e.Message);
            return (null, string.Empty);
        }

        using (process)
        {
            process.StandardInput.Close();
            Task<string> output = process.StandardOutput.ReadToEndAsync(cancellationToken);
            Task<string> errors = process.StandardError.ReadToEndAsync(cancellationToken);
            using CancellationTokenSource limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            limit.CancelAfter(Limit);
            try
            {
                await process.WaitForExitAsync(limit.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                cancellationToken.ThrowIfCancellationRequested();
                return (null, "it took too long");
            }

            await Task.WhenAll(output, errors).ConfigureAwait(false);
            return (process.ExitCode, readOutput ? await output.ConfigureAwait(false) : (await errors.ConfigureAwait(false)).Trim());
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Videos are posted as they are: {Tool} can't be run ({Reason}).")]
    private static partial void LogMissing(ILogger logger, string tool, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "{File} is posted as it is: the 1080p copy failed ({Reason}).")]
    private static partial void LogFailed(ILogger logger, string file, string reason);
}
