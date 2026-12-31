// SPDX-License-Identifier: GPL-3.0-or-later
using BitBook.Contracts;
using System.Diagnostics;
using BitBook.Core;

namespace BitBook.Daemon.Media;

/// <summary>Makes the thumbnail of an attachment (SPEC §6.8: WebP, at most 256 KiB), or says there's none.</summary>
public interface IThumbnails
{
    /// <summary>
    /// Writes a thumbnail of <paramref name="source"/> to <paramref name="target"/> and returns whether it did. Images and
    /// videos get one; anything else, or a file the tool can't read, gets none (a post never fails for a thumbnail).
    /// </summary>
    public Task<bool> MakeAsync(string source, string mime, string target, CancellationToken cancellationToken);
}

/// <summary>
/// Thumbnails by FFmpeg (owner decision 2026-11-02: one tool for images and videos), run as a separate process without a
/// shell, on local files only (<c>-protocol_whitelist file</c>: a crafted playlist can't make it reach the network), with
/// a time limit. Only the user's own attachments are ever given to it, when they post. A missing FFmpeg means no
/// thumbnails, said once in the log.
/// </summary>
/// <param name="options">The daemon options (<see cref="DaemonOptions.Ffmpeg"/>).</param>
/// <param name="logger">Logging.</param>
public sealed partial class FfmpegThumbnails(DaemonOptions options, ILogger<FfmpegThumbnails> logger) : IThumbnails
{
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(60);

    /// <summary>Each try: the longest side in pixels and the WebP quality; a smaller one follows a thumbnail that's too big.</summary>
    private static readonly (int Side, int Quality)[] Tries = [(512, 75), (384, 60), (256, 45)];

    private int _missingLogged;

    /// <inheritdoc />
    public async Task<bool> MakeAsync(string source, string mime, string target, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(mime);
        bool video = mime.StartsWith("video/", StringComparison.Ordinal);
        if (!video && !mime.StartsWith("image/", StringComparison.Ordinal))
        {
            return false;
        }

        foreach ((int side, int quality) in Tries)
        {
            bool tooBig = false;

            // A video's frame one second in (past a black first frame), or its first frame if it's shorter; an image's only frame.
            foreach (string? seek in video ? new[] { "1", null } : [null])
            {
                if (await RunAsync(source, target, seek, side, quality, cancellationToken).ConfigureAwait(false) is not int exit)
                {
                    break;
                }

                long size = exit == 0 && File.Exists(target) ? new FileInfo(target).Length : 0;
                if (size > 0 && size <= Limits.ThumbBytes && IsWebP(target))
                {
                    return true;
                }

                if (size > Limits.ThumbBytes)
                {
                    tooBig = true;
                    break;
                }
            }

            // Only a thumbnail that came out too big is tried again, smaller; a file FFmpeg can't read isn't.
            if (!tooBig)
            {
                break;
            }
        }

        PatientFile.Delete(target);
        return false;
    }

    /// <summary>Whether a file starts like WebP: <c>RIFF</c>, a size, <c>WEBP</c>.</summary>
    public static bool IsWebP(ReadOnlySpan<byte> start)
    {
        return start.Length >= 12 && start[..4].SequenceEqual("RIFF"u8) && start[8..12].SequenceEqual("WEBP"u8);
    }

    private static bool IsWebP(string path)
    {
        Span<byte> start = stackalloc byte[12];
        using FileStream stream = File.OpenRead(path);
        return stream.ReadAtLeast(start, 12, throwOnEndOfStream: false) == 12 && IsWebP(start);
    }

    /// <summary>Runs FFmpeg once and returns its exit code; <see langword="null"/> if it can't run (missing, or past its time limit).</summary>
    private async Task<int?> RunAsync(string source, string target, string? seek, int side, int quality, CancellationToken cancellationToken)
    {
        ProcessStartInfo start = new(options.Ffmpeg ?? "ffmpeg")
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (string argument in new[] { "-nostdin", "-hide_banner", "-loglevel", "error", "-protocol_whitelist", "file" })
        {
            start.ArgumentList.Add(argument);
        }

        if (seek is not null)
        {
            start.ArgumentList.Add("-ss");
            start.ArgumentList.Add(seek);
        }

        foreach (string argument in new[]
        {
            "-i", source, "-frames:v", "1", "-vf", $"scale='min({side},iw)':'min({side},ih)':force_original_aspect_ratio=decrease",
            "-c:v", "libwebp", "-quality", quality.ToString(System.Globalization.CultureInfo.InvariantCulture), "-f", "webp", "-y", target,
        })
        {
            start.ArgumentList.Add(argument);
        }

        Process process;
        try
        {
            process = Process.Start(start) ?? throw new InvalidOperationException("FFmpeg didn't start.");
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            if (Interlocked.Exchange(ref _missingLogged, 1) == 0)
            {
                LogMissing(logger, start.FileName, e.Message);
            }

            return null;
        }

        using (process)
        {
            process.StandardInput.Close();
            Task<string> errors = process.StandardError.ReadToEndAsync(cancellationToken);
            Task<string> output = process.StandardOutput.ReadToEndAsync(cancellationToken);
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
                string file = Path.GetFileName(source);
                LogTimedOut(logger, file);
                return null;
            }

            await Task.WhenAll(errors, output).ConfigureAwait(false);
            if (process.ExitCode != 0)
            {
                string file = Path.GetFileName(source);
                string reason = (await errors.ConfigureAwait(false)).Trim();
                LogFailed(logger, file, reason);
            }

            return process.ExitCode;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "No thumbnails: FFmpeg ({Path}) can't be run ({Reason}). Posts go out without them.")]
    private static partial void LogMissing(ILogger logger, string path, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "No thumbnail for {File}: FFmpeg took too long.")]
    private static partial void LogTimedOut(ILogger logger, string file);

    [LoggerMessage(Level = LogLevel.Information, Message = "No thumbnail for {File}: {Reason}")]
    private static partial void LogFailed(ILogger logger, string file, string reason);
}
