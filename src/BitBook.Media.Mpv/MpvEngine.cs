// SPDX-License-Identifier: GPL-3.0-or-later
using Avalonia.Controls;
using BitBook.App.Services;

namespace BitBook.Media.Mpv;

/// <summary>
/// The libmpv engine (ADR-0012, D4, TODO 4.6b). Available when libmpv 2.x loads (<c>BITBOOK_LIBMPV</c>, next to the app,
/// or the system's); otherwise the app opens media in the system's player.
/// </summary>
public sealed class MpvEngine : IMediaEngine
{
    private readonly bool _headless;

    /// <summary>The engine.</summary>
    public MpvEngine()
        : this(headless: false)
    {
    }

    /// <summary>An engine whose players render and sound nothing (tests).</summary>
    internal MpvEngine(bool headless)
    {
        _headless = headless;
    }

    /// <inheritdoc />
    public string Name => "mpv";

    /// <inheritdoc />
    public bool IsAvailable => MpvNative.IsLoaded;

    /// <inheritdoc />
    public IMediaPlayer CreatePlayer()
    {
        return new MpvPlayer(_headless);
    }

    /// <inheritdoc />
    public Control CreateVideoSurface(IMediaPlayer player)
    {
        return player is MpvPlayer mpv ? new MpvVideoSurface(mpv) : throw new ArgumentException("Not one of this engine's players.", nameof(player));
    }
}
