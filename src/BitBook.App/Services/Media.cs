// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Controls;

namespace BitBook.App.Services;

/// <summary>
/// The media engine (ADR-0012, TODO 4.6b): plays audio and video inside the app, with BitBook's own controls drawn over
/// the picture (DESIGN.md §7). The shared UI never references an engine; a head registers one
/// (<see cref="PlatformServices.Media"/>), and without one, media opens in the system's own player.
/// </summary>
public interface IMediaEngine
{
    /// <summary>The engine's name, for diagnostics ("mpv").</summary>
    public string Name { get; }

    /// <summary>Whether it can play here (its native library loaded); if not, media opens in the system's player.</summary>
    public bool IsAvailable { get; }

    /// <summary>A new player, with nothing loaded.</summary>
    public IMediaPlayer CreatePlayer();

    /// <summary>A control that shows <paramref name="player"/>'s picture (only one at a time, for one player).</summary>
    public Control CreateVideoSurface(IMediaPlayer player);
}

/// <summary>
/// One player. Calls never block the caller (they're queued to the engine); what it does comes back through
/// <see cref="StatusChanged"/>, raised on an engine thread.
/// </summary>
public interface IMediaPlayer : IAsyncDisposable
{
    /// <summary>Loads a local file, paused at its start.</summary>
    public void Open(string path);

    /// <summary>Plays.</summary>
    public void Play();

    /// <summary>Pauses.</summary>
    public void Pause();

    /// <summary>Jumps to <paramref name="position"/>.</summary>
    public void Seek(TimeSpan position);

    /// <summary>Sets the volume, 0 to 100.</summary>
    public void SetVolume(double volume);

    /// <summary>Mutes or unmutes.</summary>
    public void SetMuted(bool muted);

    /// <summary>What the player is doing (raised on an engine thread).</summary>
    public event EventHandler<MediaStatus>? StatusChanged;
}

/// <summary>A player's state.</summary>
/// <param name="Position">Where it is.</param>
/// <param name="Duration">How long the media is (zero until known).</param>
/// <param name="Playing">Whether it plays (not paused, not ended).</param>
/// <param name="Ended">Whether it reached the end.</param>
/// <param name="Error">Why it can't play, if it can't.</param>
public sealed record MediaStatus(TimeSpan Position, TimeSpan Duration, bool Playing, bool Ended, string? Error = null);
